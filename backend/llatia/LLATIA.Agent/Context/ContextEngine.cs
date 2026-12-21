
using System.Diagnostics;
using System.Text.Json.Nodes;
using LLATIA.Agent.Memory;
using LLATIA.Agent.Providers;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;

namespace LLATIA.Agent.Context;

public sealed class ContextEngine : IContextEngine
{
    private const int AutomaticCompressionStrikeLimit = 2;
    private const int MinimumRoughGrowthTolerance = 4_096;
    private const double RoughGrowthToleranceRatio = 0.05;

    public const string CompactionStatusMarker = "Compacting context";
    public const string CompactionStatus =
        "🗜️ Compacting context — summarizing earlier conversation so I can continue...";

    private readonly SessionDb _database;
    private readonly ContextOptions _options;
    private readonly IAuxiliaryClient _auxiliary;
    private readonly ContextCompressor _compressor;
    private readonly string _model;
    private readonly string _provider;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _feasibilityGate = new(1, 1);
    private readonly SemaphoreSlim _compressionStateGate = new(1, 1);
    private int _contextLength;
    private int _lastEstimatedTokens;
    private int _lastMeasuredTokens;
    private int _lastToolTokens;
    private int _lastRealInputTokens;
    private int _lastContextUsedTokens;
    private bool _lastContextUsedIsProviderAnchored;
    private int _lastCompressionRoughTokens;
    private int _lastRoughTokensWhenRealInputFit;
    private int _cachedToolTokens = -1;
    private string? _toolCatalogFingerprint;
    private int _ineffectiveCompressionCount;
    private int _fallbackCompressionStreak;
    private bool _awaitingRealUsageAfterCompression;
    private bool _verifyCompressionClearedThreshold;
    private bool _compressionStateLoaded;
    private bool _feasibilityChecked;
    private string _activeModel;
    private string _activeProvider;
    private UsageAnchor? _usageAnchor;

    public ContextEngine(
        SessionDb database,
        ContextOptions options,
        IAuxiliaryClient? auxiliary,
        string model,
        string? provider = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        _auxiliary = auxiliary ?? UnavailableAuxiliaryClient.Instance;
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        _model = model;
        _provider = provider?.Trim() ?? string.Empty;
        _activeModel = model.Trim();
        _activeProvider = _provider;
        _contextLength = _options.ContextLength;
        ThresholdTokens = _options.GetThresholdTokens(_model, _provider);
        _compressor = new ContextCompressor(_options, _auxiliary, ThresholdTokens);
    }

    public int ThresholdTokens { get; private set; }

    public int ContextLength => Volatile.Read(ref _contextLength);

    public bool CompressionEnabled => _options.Enabled;

    public bool TryLearnContextLength(int contextLength)
    {
        string model;
        string provider;
        lock (_stateGate)
        {
            model = _activeModel;
            provider = _activeProvider;
        }

        return TryApplyRuntimeLimits(contextLength, null, model, provider);
    }

    public bool TryApplyRuntimeLimits(
        int contextLength,
        int? maxOutputTokens,
        string model,
        string provider)
    {
        if (contextLength <= 0)
        {
            return false;
        }

        lock (_stateGate)
        {
            var normalizedModel = string.IsNullOrWhiteSpace(model)
                ? _activeModel
                : model.Trim();
            var normalizedProvider = provider?.Trim() ?? string.Empty;
            if (!string.Equals(_activeModel, normalizedModel, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    _activeProvider,
                    normalizedProvider,
                    StringComparison.OrdinalIgnoreCase))
            {
                _activeModel = normalizedModel;
                _activeProvider = normalizedProvider;
                _usageAnchor = null;
                _lastContextUsedIsProviderAnchored = false;
            }

            var learnedContextLength = Math.Min(contextLength, _contextLength);
            var routeOptions = maxOutputTokens is > 0
                ? _options with { MaxOutputTokens = maxOutputTokens }
                : _options;
            var learnedThreshold = Math.Min(
                ThresholdTokens,
                routeOptions.GetThresholdTokens(
                    learnedContextLength,
                    normalizedModel,
                    normalizedProvider));
            var changed = learnedContextLength < _contextLength
                          || learnedThreshold < ThresholdTokens;
            if (changed)
            {
                _contextLength = learnedContextLength;
                ThresholdTokens = learnedThreshold;
                _compressor.UpdateContextLength(learnedContextLength);
                _compressor.UpdateThreshold(learnedThreshold);
            }

            return changed;
        }
    }

    public void UpdateToolCatalogEstimate(
        string? fingerprint,
        IReadOnlyList<JsonObject> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            lock (_stateGate)
            {
                _toolCatalogFingerprint = null;
                _cachedToolTokens = -1;
            }

            return;
        }

        lock (_stateGate)
        {
            if (string.Equals(
                    _toolCatalogFingerprint,
                    fingerprint,
                    StringComparison.Ordinal)
                && _cachedToolTokens >= 0)
            {
                return;
            }

            _cachedToolTokens = ContextTokenEstimator.EstimateJson(tools);
            _toolCatalogFingerprint = fingerprint;
        }
    }

    public bool ShouldCompress(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(tools);
        var toolTokens = ResolveToolTokens(tools);
        var (estimate, providerAnchored) = ResolveContextTokens(
            messages,
            systemPrompt,
            tools,
            toolTokens);
        return ShouldCompressEstimate(estimate, providerAnchored, toolTokens);
    }

    public bool ShouldCompressUsingWireEstimate(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools,
        int wireInputTokens)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(tools);
        var toolTokens = ResolveToolTokens(tools);
        var estimate = Math.Max(0, wireInputTokens);
        return ShouldCompressEstimate(estimate, providerAnchored: false, toolTokens);
    }

    private bool ShouldCompressEstimate(
        int estimate,
        bool providerAnchored,
        int toolTokens)
    {
        Volatile.Write(ref _lastToolTokens, toolTokens);
        Volatile.Write(ref _lastEstimatedTokens, estimate);
        Volatile.Write(ref _lastContextUsedTokens, estimate);
        lock (_stateGate)
        {
            _lastContextUsedIsProviderAnchored = providerAnchored;
        }
        if (!_options.Enabled || estimate < ThresholdTokens)
        {
            return false;
        }

        lock (_stateGate)
        {
            if (_awaitingRealUsageAfterCompression
                && estimate < ContextLength)
            {
                return false;
            }

            if (providerAnchored)
            {
                return true;
            }

            if (_lastRealInputTokens is <= 0 || _lastRealInputTokens >= ThresholdTokens)
            {
                return true;
            }

            var baseline = _lastRoughTokensWhenRealInputFit > 0
                ? _lastRoughTokensWhenRealInputFit
                : _lastCompressionRoughTokens;
            if (baseline <= 0)
            {
                return true;
            }

            var growth = Math.Max(0, estimate - baseline);
            var toleratedGrowth = Math.Max(
                MinimumRoughGrowthTolerance,
                (int)(ThresholdTokens * RoughGrowthToleranceRatio));
            if (growth > toleratedGrowth)
            {
                return true;
            }

            _lastRoughTokensWhenRealInputFit = Math.Max(baseline, estimate);
            return false;
        }
    }

    public bool ShouldProactivelyPrune(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(tools);
        if (!_options.Enabled || _options.ProactivePruneTokens <= 0)
        {
            return false;
        }

        var toolTokens = ResolveToolTokens(tools);
        var (estimate, providerAnchored) = ResolveContextTokens(
            messages,
            systemPrompt,
            tools,
            toolTokens);
        Volatile.Write(ref _lastEstimatedTokens, estimate);
        Volatile.Write(ref _lastContextUsedTokens, estimate);
        lock (_stateGate)
        {
            _lastContextUsedIsProviderAnchored = providerAnchored;
        }
        return estimate >= _options.ProactivePruneTokens
               && messages.Count > _options.ProtectFirstN + _options.ProtectLastN;
    }

    private int ResolveToolTokens(IReadOnlyList<JsonObject> tools)
    {
        var cached = Volatile.Read(ref _cachedToolTokens);
        return cached >= 0
            ? cached
            : ContextTokenEstimator.EstimateJson(tools);
    }

    private (int Tokens, bool ProviderAnchored) ResolveContextTokens(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        IReadOnlyList<JsonObject> tools,
        int toolTokens)
    {
        string toolCatalogFingerprint;
        lock (_stateGate)
        {
            toolCatalogFingerprint = _toolCatalogFingerprint ?? string.Empty;
        }

        if (toolCatalogFingerprint.Length == 0)
        {
            toolCatalogFingerprint = PromptComponentFingerprint.Compute(
                tools.Select(tool => tool.ToJsonString()));
        }

        return TryResolveUsageAnchor(
            messages,
            systemPrompt,
            toolCatalogFingerprint,
            out var anchoredTokens)
            ? (anchoredTokens, true)
            : (ContextTokenEstimator.EstimateRequest(
                messages,
                systemPrompt,
                toolTokens), false);
    }

    private bool TryResolveUsageAnchor(
        IReadOnlyList<MessageRecord> messages,
        string systemPrompt,
        string toolCatalogFingerprint,
        out int tokens)
    {
        UsageAnchor? anchor;
        string activeModel;
        string activeProvider;
        lock (_stateGate)
        {
            anchor = _usageAnchor;
            activeModel = _activeModel;
            activeProvider = _activeProvider;
        }

        tokens = 0;
        if (anchor is null
            || anchor.Snapshot.MessageCount < 0
            || messages.Count < anchor.Snapshot.MessageCount
            || !string.Equals(
                anchor.Snapshot.SystemPromptFingerprint,
                PromptComponentFingerprint.Compute([systemPrompt]),
                StringComparison.Ordinal)
            || !string.Equals(
                anchor.Snapshot.ToolCatalogFingerprint,
                toolCatalogFingerprint,
                StringComparison.Ordinal)
            || !string.Equals(
                anchor.Snapshot.Model,
                activeModel,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                anchor.Snapshot.Provider,
                activeProvider,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var baseCount = anchor.Snapshot.MessageCount;
        if (baseCount > 0)
        {
            var baseMessage = messages[baseCount - 1];
            if (baseMessage.Id != anchor.Snapshot.LastMessageId
                || !string.Equals(
                    baseMessage.Role,
                    anchor.Snapshot.LastMessageRole,
                    StringComparison.Ordinal)
                || !string.Equals(
                    baseMessage.SessionId,
                    anchor.Snapshot.SessionId,
                    StringComparison.Ordinal))
            {
                return false;
            }
        }
        else if (anchor.Snapshot.LastMessageId != 0)
        {
            return false;
        }

        var total = anchor.PromptTokens + anchor.CompletionTokens;
        var deltaIndex = baseCount;
        if (deltaIndex < messages.Count
            && string.Equals(messages[deltaIndex].Role, "assistant", StringComparison.Ordinal))
        {
            deltaIndex++;
        }

        for (; deltaIndex < messages.Count; deltaIndex++)
        {
            total += ContextTokenEstimator.EstimateMessage(messages[deltaIndex]);
            if (total >= int.MaxValue)
            {
                tokens = int.MaxValue;
                return true;
            }
        }

        tokens = (int)Math.Max(0, total);
        return true;
    }

    public async Task<ContextToolPruneResult> PruneToolResultsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!_options.Enabled || _options.ProactivePruneTokens <= 0)
        {
            return ContextToolPruneResult.NoChange;
        }

        var holder = $"pid={Environment.ProcessId}:tid={Environment.CurrentManagedThreadId}:"
            + $"engine={GetHashCode():x}:prune={Guid.NewGuid():N}";
        var acquired = await _database.TryAcquireCompressionLockAsync(
            sessionId,
            holder,
            _options.LockLease,
            cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            return ContextToolPruneResult.NoChange;
        }

        try
        {
            var session = await _database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (session is null || session.EndedAt is not null)
            {
                return ContextToolPruneResult.NoChange;
            }

            var messages = await _database.GetMessagesAsync(
                sessionId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var plan = _compressor.PruneToolResultsOnly(
                messages,
                Volatile.Read(ref _lastEstimatedTokens));
            if (!plan.MadeProgress)
            {
                return ContextToolPruneResult.NoChange;
            }

            var stillOwnsLease = await _database.RefreshCompressionLockAsync(
                sessionId,
                holder,
                _options.LockLease,
                cancellationToken).ConfigureAwait(false);
            if (!stillOwnsLease)
            {
                return ContextToolPruneResult.NoChange;
            }

            await _database.ArchiveAndCompactAsync(
                sessionId,
                plan.Messages.Select(message => ToPreservedDraft(message, sessionId)).ToArray(),
                session.CompressionFallbackStreak,
                cancellationToken).ConfigureAwait(false);
            InvalidateUsageAnchor();
            Volatile.Write(
                ref _lastEstimatedTokens,
                Math.Max(0, Volatile.Read(ref _lastEstimatedTokens) - plan.ReclaimedTokens));
            Volatile.Write(
                ref _lastContextUsedTokens,
                Math.Max(0, Volatile.Read(ref _lastContextUsedTokens) - plan.ReclaimedTokens));
            return new ContextToolPruneResult(
                true,
                plan.PrunedToolResults,
                plan.ReclaimedTokens);
        }
        finally
        {
            await _database.ReleaseCompressionLockAsync(
                sessionId,
                holder,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static MessageDraft ToPreservedDraft(MessageRecord message, string sessionId)
        => new()
        {
            SessionId = sessionId,
            Role = message.Role,
            Content = message.Content,
            ToolCallId = message.ToolCallId,
            ToolCalls = message.ToolCalls,
            ToolName = message.ToolName,
            EffectDisposition = message.EffectDisposition,
            Timestamp = message.Timestamp,
            TokenCount = message.TokenCount,
            FinishReason = message.FinishReason,
            Reasoning = message.Reasoning,
            ReasoningContent = message.ReasoningContent,
            ReasoningDetails = message.ReasoningDetails,
            CodexReasoningItems = message.CodexReasoningItems,
            CodexMessageItems = message.CodexMessageItems,
            PlatformMessageId = message.PlatformMessageId,
            Observed = message.Observed == 1,
            ApiContent = message.ApiContent,
        };

    public async Task<ContextCompressionResult> CompressAsync(
        string sessionId,
        string systemPrompt,
        string? focusTopic = null,
        bool force = false,
        Func<CancellationToken, ValueTask>? onStarted = null,
        CancellationToken cancellationToken = default,
        string? providerContext = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        if (!_options.Enabled && !force)
        {
            return ContextCompressionResult.NoChange(sessionId);
        }

        await EnsureCompressionStateLoadedAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!force)
        {
            lock (_stateGate)
            {
                if (_awaitingRealUsageAfterCompression
                    && Volatile.Read(ref _lastEstimatedTokens) < ContextLength)
                {
                    return ContextCompressionResult.NoChange(sessionId);
                }
            }
        }

        await EnsureCompressionFeasibleAsync(cancellationToken).ConfigureAwait(false);
        var holder = $"pid={Environment.ProcessId}:tid={Environment.CurrentManagedThreadId}:"
            + $"engine={GetHashCode():x}:nonce={Guid.NewGuid():N}";
        var acquired = await _database.TryAcquireCompressionLockAsync(
            sessionId,
            holder,
            _options.LockLease,
            cancellationToken).ConfigureAwait(false);
        if (!acquired)
        {
            return ContextCompressionResult.NoChange(sessionId, lockContended: true);
        }

        using var refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? refresh = null;
        try
        {
            var lockedSession = await _database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (lockedSession is null || lockedSession.EndedAt is not null)
            {
                return ContextCompressionResult.NoChange(sessionId);
            }

            if (!force
                && lockedSession.CompressionFailureCooldownUntil is { } cooldown
                && cooldown > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d)
            {
                return ContextCompressionResult.NoChange(sessionId, cooldownActive: true);
            }

            if (!force)
            {
                RefreshDurableCompressionState(lockedSession);
                lock (_stateGate)
                {
                    if (_awaitingRealUsageAfterCompression
                        && Volatile.Read(ref _lastEstimatedTokens) < ContextLength)
                    {
                        return ContextCompressionResult.NoChange(sessionId);
                    }
                }
            }

            var records = await _database.GetMessagesAsync(
                sessionId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            string toolCatalogFingerprint;
            lock (_stateGate)
            {
                toolCatalogFingerprint = _toolCatalogFingerprint ?? string.Empty;
            }

            var anchoredEstimate = 0;
            var providerAnchored = toolCatalogFingerprint.Length > 0
                                   && TryResolveUsageAnchor(
                                       records,
                                       systemPrompt,
                                       toolCatalogFingerprint,
                                       out anchoredEstimate);
            var lockedEstimate = providerAnchored
                ? anchoredEstimate
                : ContextTokenEstimator.EstimateText(systemPrompt)
                  + ContextTokenEstimator.EstimateMessages(records)
                  + Volatile.Read(ref _lastToolTokens);
            Volatile.Write(ref _lastEstimatedTokens, lockedEstimate);
            Volatile.Write(ref _lastContextUsedTokens, lockedEstimate);
            lock (_stateGate)
            {
                _lastContextUsedIsProviderAnchored = providerAnchored;
            }
            if (!force && lockedEstimate < ThresholdTokens)
            {
                return ContextCompressionResult.NoChange(sessionId);
            }

            refresh = RefreshLeaseAsync(sessionId, holder, refreshCancellation.Token);
            if (onStarted is not null)
            {
                await onStarted(cancellationToken).ConfigureAwait(false);
            }

            ContextCompressionPlan plan;
            try
            {
                plan = await _compressor.CompressAsync(
                    records,
                    focusTopic,
                    cancellationToken,
                    providerContext).ConfigureAwait(false);
            }
            catch (AuxiliaryTimeoutException exception)
            {
                try
                {
                    await _database.SetCompressionFailureAsync(
                            sessionId,
                            DateTimeOffset.UtcNow + _options.CompressionFailureCooldown,
                            exception.Message,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                }

                return ContextCompressionResult.NoChange(sessionId, timedOut: true);
            }
            if (plan.SummaryEmptyContentFailure)
            {
                await RecordCompressionFailureAsync(
                        sessionId,
                        "Context summary provider returned empty content; the original transcript was preserved.",
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return ContextCompressionResult.NoChange(
                    sessionId,
                    summaryEmptyContentFailure: true);
            }

            if (!plan.MadeProgress || !MadeSemanticProgress(records, plan.Messages))
            {
                await RecordIneffectiveCompressionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                return ContextCompressionResult.NoChange(sessionId);
            }

            var stillOwnsLease = await _database.RefreshCompressionLockAsync(
                sessionId,
                holder,
                _options.LockLease,
                cancellationToken).ConfigureAwait(false);
            if (!stillOwnsLease)
            {
                return ContextCompressionResult.NoChange(sessionId, lockContended: true);
            }

            var nextFallbackStreak = GetNextFallbackCompressionStreak(plan.UsedFallback);
            var compressedEstimate = ContextTokenEstimator.EstimateMessages(plan.Messages)
                + ContextTokenEstimator.EstimateText(systemPrompt)
                + Volatile.Read(ref _lastToolTokens);

            if (_options.CompressionInPlace)
            {
                await _database.ArchiveAndCompactAsync(
                    sessionId,
                    plan.Messages.Select(message => message.ToDraft(sessionId)).ToArray(),
                    nextFallbackStreak,
                    cancellationToken).ConfigureAwait(false);
                RecordCompletedCompression(
                    compressedEstimate,
                    nextFallbackStreak);
                await _database.SetCompressionFailureAsync(
                        sessionId,
                        null,
                        null,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                return new ContextCompressionResult(
                    true,
                    true,
                    false,
                    sessionId,
                    sessionId,
                    plan.Messages,
                    plan.PrunedToolResults);
            }

            var nextSessionId = CreateContinuationId();
            await RotateAsync(
                sessionId,
                nextSessionId,
                systemPrompt,
                plan.Messages,
                nextFallbackStreak,
                cancellationToken).ConfigureAwait(false);
            RecordCompletedCompression(
                compressedEstimate,
                nextFallbackStreak);
            await _database.SetCompressionFailureAsync(
                    nextSessionId,
                    null,
                    null,
                    CancellationToken.None)
                .ConfigureAwait(false);
            return new ContextCompressionResult(
                true,
                false,
                false,
                sessionId,
                nextSessionId,
                plan.Messages,
                plan.PrunedToolResults);
        }
        finally
        {
            refreshCancellation.Cancel();
            if (refresh is not null)
            {
                try
                {
                    await refresh.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            await _database.ReleaseCompressionLockAsync(
                sessionId,
                holder,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    public void AllowFollowupCompression()
    {
        lock (_stateGate)
        {
            _awaitingRealUsageAfterCompression = false;
        }
    }

    public void UpdateFromResponse(ModelUsage usage)
        => ApplyResponseUsage(usage);

    public async Task UpdateFromResponseAsync(
        ModelUsage usage,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var changedIneffectiveCount = ApplyResponseUsage(usage);
        if (changedIneffectiveCount is { } count)
        {
            await _database.SetCompressionIneffectiveCountAsync(
                sessionId,
                count,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public void CaptureUsageAnchor(
        ModelUsage usage,
        ContextUsageAnchorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(snapshot);
        var promptTokens = usage.PromptTokens;
        if (promptTokens is not > 0
            || snapshot.MessageCount < 0
            || string.IsNullOrWhiteSpace(snapshot.SessionId)
            || string.IsNullOrWhiteSpace(snapshot.SystemPromptFingerprint)
            || string.IsNullOrWhiteSpace(snapshot.ToolCatalogFingerprint))
        {
            return;
        }

        var completionTokens = Math.Max(0, usage.OutputTokens ?? 0);
        var contextUsed = Math.Min(
            int.MaxValue,
            promptTokens.Value + completionTokens);
        lock (_stateGate)
        {
            if (!string.Equals(
                    snapshot.Model,
                    _activeModel,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    snapshot.Provider,
                    _activeProvider,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _usageAnchor = new UsageAnchor(
                promptTokens.Value,
                completionTokens,
                snapshot);
            _lastContextUsedIsProviderAnchored = true;
        }

        Volatile.Write(ref _lastContextUsedTokens, (int)contextUsed);
    }

    public void InvalidateUsageAnchor()
    {
        lock (_stateGate)
        {
            _usageAnchor = null;
            _lastContextUsedIsProviderAnchored = false;
        }
    }

    public async Task<bool> IsCompressionFailureCooldownActiveAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        try
        {
            var session = await _database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            return session?.CompressionFailureCooldownUntil is { } cooldown
                   && cooldown > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task RecordCompressionFailureAsync(
        string sessionId,
        string error,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var safeError = LLATIA.Trust.SecretRedactor.Redact(error ?? string.Empty).Trim();
        if (safeError.Length == 0)
        {
            safeError = "Provider-native context compaction failed.";
        }
        else if (safeError.Length > 600)
        {
            safeError = safeError[..600];
        }

        try
        {
            await _database.SetCompressionFailureAsync(
                    sessionId,
                    DateTimeOffset.UtcNow + _options.CompressionFailureCooldown,
                    safeError,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
    }

    public async Task ClearCompressionFailureAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        try
        {
            await _database.SetCompressionFailureAsync(
                    sessionId,
                    null,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }
    }

    private int? ApplyResponseUsage(ModelUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var promptTokens = usage.PromptTokens;
        var measured = promptTokens is > 0 and <= int.MaxValue
            ? (int)promptTokens.Value
            : 0;
        if (measured > 0)
        {
            Volatile.Write(ref _lastMeasuredTokens, measured);
            var completion = Math.Max(0, usage.OutputTokens ?? 0);
            Volatile.Write(
                ref _lastContextUsedTokens,
                (int)Math.Min(int.MaxValue, (long)measured + completion));
        }

        lock (_stateGate)
        {
            int? changedIneffectiveCount = null;
            if (measured > 0)
            {
                _lastRealInputTokens = measured;
                if (measured < ThresholdTokens)
                {
                    if (_ineffectiveCompressionCount != 0)
                    {
                        _ineffectiveCompressionCount = 0;
                        changedIneffectiveCount = 0;
                    }
                    _lastRoughTokensWhenRealInputFit = _lastCompressionRoughTokens > 0
                        ? _lastCompressionRoughTokens
                        : Volatile.Read(ref _lastEstimatedTokens);
                }
                else
                {
                    _lastRoughTokensWhenRealInputFit = 0;
                    if (_verifyCompressionClearedThreshold)
                    {
                        var next = Math.Min(
                            AutomaticCompressionStrikeLimit,
                            _ineffectiveCompressionCount + 1);
                        if (next != _ineffectiveCompressionCount)
                        {
                            _ineffectiveCompressionCount = next;
                            changedIneffectiveCount = next;
                        }
                    }
                }
            }
            else if (_verifyCompressionClearedThreshold
                     && _lastCompressionRoughTokens >= ThresholdTokens)
            {
                var next = Math.Min(
                    AutomaticCompressionStrikeLimit,
                    _ineffectiveCompressionCount + 1);
                if (next != _ineffectiveCompressionCount)
                {
                    _ineffectiveCompressionCount = next;
                    changedIneffectiveCount = next;
                }
            }

            _verifyCompressionClearedThreshold = false;
            _awaitingRealUsageAfterCompression = false;
            return changedIneffectiveCount;
        }
    }

    internal static bool MadeSemanticProgress(
        IReadOnlyList<MessageRecord> before,
        IReadOnlyList<ContextMessage> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }

        for (var index = 0; index < before.Count; index++)
        {
            if (ContextMessage.FromRecord(before[index]) != after[index])
            {
                return true;
            }
        }

        return false;
    }

    public ContextUsage GetUsage()
    {
        var measured = Volatile.Read(ref _lastMeasuredTokens);
        var estimated = Volatile.Read(ref _lastEstimatedTokens);
        var resolved = Volatile.Read(ref _lastContextUsedTokens);
        var used = resolved > 0
            ? resolved
            : measured > 0
                ? measured
                : Math.Max(0, estimated);
        bool providerGrounded;
        lock (_stateGate)
        {
            providerGrounded = _lastContextUsedIsProviderAnchored;
        }
        return new ContextUsage(
            used,
            ContextLength,
            ThresholdTokens,
            ContextLength > 0
                ? Math.Clamp((int)Math.Round(used * 100d / ContextLength), 0, 100)
                : 0,
            _compressor.CompressionCount,
            providerGrounded || measured > 0);
    }

    public ContextBreakdown GetContextBreakdown(
        SystemPromptParts prompt,
        MemoryTurnSnapshot memory,
        IReadOnlyList<JsonObject> tools,
        IReadOnlyList<MessageRecord> messages,
        string model)
    {
        var toolTokens = ResolveToolTokens(tools);
        var (resolvedTokens, providerAnchored) = ResolveContextTokens(
            messages,
            prompt.Render(),
            tools,
            toolTokens);
        if (!providerAnchored)
        {
            var measured = Volatile.Read(ref _lastMeasuredTokens);
            if (measured > 0)
            {
                resolvedTokens = measured;
            }
        }

        Volatile.Write(ref _lastContextUsedTokens, resolvedTokens);
        lock (_stateGate)
        {
            _lastContextUsedIsProviderAnchored = providerAnchored;
        }
        return ContextBreakdownCalculator.Compute(
            prompt,
            memory,
            tools,
            messages,
            ContextLength,
            resolvedTokens,
            model);
    }

    private async Task EnsureCompressionFeasibleAsync(CancellationToken cancellationToken)
    {
        if (_feasibilityChecked)
        {
            return;
        }

        await _feasibilityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_feasibilityChecked)
            {
                return;
            }

            var auxiliary = await _auxiliary.ResolveAsync("compression", cancellationToken)
                .ConfigureAwait(false);
            if (ContextLength < ContextOptions.MinimumCompressionModelContextLength
                && (!auxiliary.Available || auxiliary.ContextLength < ContextOptions.MinimumCompressionModelContextLength))
            {
                _compressor.EnableBoundedLocalSummary();
                _feasibilityChecked = true;
                return;
            }
            if (auxiliary.Available)
            {
                if (auxiliary.ContextLength < ContextOptions.MinimumCompressionModelContextLength)
                {
                    throw new InvalidOperationException(
                        $"Auxiliary compression model context ({auxiliary.ContextLength}) is below "
                        + $"the required {ContextOptions.MinimumCompressionModelContextLength} tokens.");
                }
                _compressor.SetAuxiliaryContextLength(auxiliary.ContextLength);

                if (auxiliary.ContextLength < ThresholdTokens)
                {
                    lock (_stateGate)
                    {
                        ThresholdTokens = auxiliary.ContextLength;
                        _compressor.UpdateThreshold(ThresholdTokens);
                    }
                }
            }

            _feasibilityChecked = true;
        }
        finally
        {
            _feasibilityGate.Release();
        }
    }

    private async Task RefreshLeaseAsync(
        string sessionId,
        string holder,
        CancellationToken cancellationToken)
    {
        var interval = _options.LockRefreshInterval
            ?? TimeSpan.FromSeconds(Math.Max(1, Math.Min(60, _options.LockLease.TotalSeconds / 2)));
        var maximumFailures = Math.Max(1, (int)(_options.LockLease.TotalSeconds / interval.TotalSeconds));
        var failures = 0;
        while (true)
        {
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            var refreshed = await _database.RefreshCompressionLockAsync(
                sessionId,
                holder,
                _options.LockLease,
                cancellationToken).ConfigureAwait(false);
            if (refreshed)
            {
                failures = 0;
                continue;
            }

            failures++;
            if (failures >= maximumFailures)
            {
                return;
            }
        }
    }

    private async Task RotateAsync(
        string oldSessionId,
        string newSessionId,
        string systemPrompt,
        IReadOnlyList<ContextMessage> messages,
        long compressionFallbackStreak,
        CancellationToken cancellationToken)
    {
        var parent = await _database.GetSessionAsync(oldSessionId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("The session being compressed no longer exists.");
        if (parent.EndedAt is not null
            || !await _database.TryEndSessionAsync(
                    oldSessionId,
                    "compression",
                    cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Compression parent already ended: {oldSessionId}");
        }

        try
        {
            await _database.CreateSessionAsync(
                new SessionCreate
                {
                    Id = newSessionId,
                    Source = parent.Source,
                    UserId = parent.UserId,
                    SessionKey = parent.SessionKey,
                    ChatId = parent.ChatId,
                    ChatType = parent.ChatType,
                    ThreadId = parent.ThreadId,
                    OriginJson = parent.OriginJson,
                    Model = parent.Model ?? _model,
                    ModelConfig = parent.ModelConfig,
                    SystemPrompt = systemPrompt,
                    ParentSessionId = oldSessionId,
                    Cwd = parent.Cwd,
                    CompressionFallbackStreak = compressionFallbackStreak,
                    CompressionIneffectiveCount = parent.CompressionIneffectiveCount,
                    ProfileName = parent.ProfileName,
                },
                cancellationToken).ConfigureAwait(false);
            await _database.AppendMessagesAsync(
                    messages.Select(message => message.ToDraft(newSessionId)).ToArray(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (await _database.GetSessionAsync(newSessionId, CancellationToken.None).ConfigureAwait(false)
                    is not null)
                {
                    await _database.DeleteSessionAsync(newSessionId, CancellationToken.None).ConfigureAwait(false);
                }

                await _database.ReopenSessionAsync(oldSessionId, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch
            {
            }

            throw;
        }
    }

    private static string CreateContinuationId()
        => DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..6];

    private async Task EnsureCompressionStateLoadedAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (_compressionStateLoaded)
        {
            return;
        }

        await _compressionStateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_compressionStateLoaded)
            {
                return;
            }

            var session = await _database.GetSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            RefreshDurableCompressionState(session);
        }
        finally
        {
            _compressionStateGate.Release();
        }
    }

    private void RefreshDurableCompressionState(SessionRecord? session)
    {
        lock (_stateGate)
        {
            _fallbackCompressionStreak = (int)Math.Clamp(
                session?.CompressionFallbackStreak ?? 0,
                0,
                AutomaticCompressionStrikeLimit);
            _ineffectiveCompressionCount = (int)Math.Clamp(
                session?.CompressionIneffectiveCount ?? 0,
                0,
                AutomaticCompressionStrikeLimit);
            _compressionStateLoaded = true;
        }
    }

    private async Task RecordIneffectiveCompressionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        int? changedIneffectiveCount = null;
        lock (_stateGate)
        {
            var next = Math.Min(
                AutomaticCompressionStrikeLimit,
                _ineffectiveCompressionCount + 1);
            if (next != _ineffectiveCompressionCount)
            {
                _ineffectiveCompressionCount = next;
                changedIneffectiveCount = next;
            }
        }

        if (changedIneffectiveCount is { } count)
        {
            await _database.SetCompressionIneffectiveCountAsync(
                sessionId,
                count,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private long GetNextFallbackCompressionStreak(bool usedFallback)
    {
        lock (_stateGate)
        {
            return usedFallback
                ? Math.Min(AutomaticCompressionStrikeLimit, _fallbackCompressionStreak + 1)
                : 0;
        }
    }

    private void RecordCompletedCompression(
        int compressedEstimate,
        long fallbackCompressionStreak)
    {
        Volatile.Write(ref _lastEstimatedTokens, compressedEstimate);
        Volatile.Write(ref _lastMeasuredTokens, 0);
        Volatile.Write(ref _lastContextUsedTokens, compressedEstimate);
        lock (_stateGate)
        {
            _usageAnchor = null;
            _lastContextUsedIsProviderAnchored = false;
            _fallbackCompressionStreak = (int)Math.Clamp(
                fallbackCompressionStreak,
                0,
                AutomaticCompressionStrikeLimit);
            _lastCompressionRoughTokens = compressedEstimate;
            _lastRoughTokensWhenRealInputFit = 0;
            _lastRealInputTokens = 0;
            _verifyCompressionClearedThreshold = true;
            _awaitingRealUsageAfterCompression = true;
        }
    }

    private sealed record UsageAnchor(
        long PromptTokens,
        long CompletionTokens,
        ContextUsageAnchorSnapshot Snapshot);
}
