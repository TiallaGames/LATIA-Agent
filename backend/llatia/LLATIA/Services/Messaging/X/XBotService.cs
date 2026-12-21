using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Recovery;
using LLATIA.Services.Agent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Messaging.X;

public sealed class XBotService : BackgroundService
{
    private const int MaximumMentionPages = 20;
    private static readonly IReadOnlySet<string> OptOutCommands = new HashSet<string>(
        [
            "stop",
            "unsubscribe",
            "opt out",
            "opt-out",
            "do not reply",
            "停止",
            "停止回复",
            "退订",
            "取消订阅",
            "不要回复",
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly AgentEngineHost _host;
    private readonly IExternalMessageDeliveryLedger _deliveryLedger;
    private readonly ILogger<XBotService> _logger;

    public XBotService(
        AgentEngineHost host,
        IExternalMessageDeliveryLedger deliveryLedger,
        ILogger<XBotService> logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _deliveryLedger = deliveryLedger ?? throw new ArgumentNullException(nameof(deliveryLedger));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        XBotOptions options;
        try
        {
            options = await XBotOptions.LoadAsync(_host.Home, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                "X Bot configuration could not be loaded ({ErrorType}).",
                exception.GetType().Name);
            return;
        }

        if (!options.Enabled)
        {
            _logger.LogDebug("X Bot is disabled.");
            return;
        }

        if (!_host.IsReady)
        {
            _logger.LogWarning("X Bot was not started because the Agent host is disabled.");
            return;
        }

        if (!options.AiReplyApprovalConfirmed
            || string.IsNullOrWhiteSpace(options.AiReplyApprovalReference))
        {
            _logger.LogError(
                "X Bot made zero network requests because written AI-reply approval was not attested with a reference.");
            return;
        }

        if (!options.AutomatedAccountLabelConfirmed)
        {
            _logger.LogError(
                "X Bot made zero network requests because the Automated Account Label was not confirmed.");
            return;
        }

        if (string.IsNullOrWhiteSpace(options.UserAccessToken))
        {
            _logger.LogError("X Bot requires X_USER_ACCESS_TOKEN.");
            return;
        }

        if (options.AllowedUserIds.Count == 0)
        {
            _logger.LogError("X Bot made zero network requests because allowed_user_ids is empty.");
            return;
        }

        var stateStore = new XBotStateStore(_host.Home);
        XBotState state;
        try
        {
            state = await stateStore.LoadAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError("X Bot state failed closed ({ErrorType}).", exception.GetType().Name);
            return;
        }

        await using var api = new XBotApiClient(options.UserAccessToken);
        XAuthenticatedUser self;
        try
        {
            self = await api.GetAuthenticatedUserAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError("X Bot identity validation failed ({ErrorType}).", exception.GetType().Name);
            return;
        }

        _logger.LogInformation("X Bot starting for account {AccountFingerprint}.", Fingerprint(self.Id));
        await RecoverPendingRepliesAsync(api, self, options, stoppingToken).ConfigureAwait(false);
        if (!state.Initialized)
        {
            try
            {
                await BootstrapCursorAsync(api, self, stateStore, state, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError("X Bot cursor bootstrap failed ({ErrorType}).", exception.GetType().Name);
                return;
            }
        }

        await RunPollingLoopAsync(api, self, options, stateStore, state, stoppingToken)
            .ConfigureAwait(false);
    }

    private async Task BootstrapCursorAsync(
        XBotApiClient api,
        XAuthenticatedUser self,
        XBotStateStore stateStore,
        XBotState state,
        CancellationToken cancellationToken)
    {
        var page = await api.GetMentionsPageAsync(
            self.Id,
            sinceId: null,
            paginationToken: null,
            maximumResults: 5,
            cancellationToken).ConfigureAwait(false);
        var newest = page.NewestId
            ?? page.Mentions.Select(mention => mention.Id).Max(XPostIdComparer.Instance);
        if (!string.IsNullOrWhiteSpace(newest))
        {
            state.AdvanceCursor(newest);
        }

        state.Initialized = true;
        await stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("X Bot cursor initialized without replying to historical mentions.");
    }

    private async Task RunPollingLoopAsync(
        XBotApiClient api,
        XAuthenticatedUser self,
        XBotOptions options,
        XBotStateStore stateStore,
        XBotState state,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var delay = options.PollInterval;
            try
            {
                await PollOnceAsync(api, self, options, stateStore, state, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (XPermissionException exception)
            {
                _logger.LogError(
                    "X Bot stopped after an authorization failure (HTTP {StatusCode}).",
                    exception.StatusCode);
                return;
            }
            catch (XRateLimitException exception)
            {
                var untilReset = exception.RetryAt - DateTimeOffset.UtcNow;
                delay = TimeSpan.FromSeconds(Math.Clamp(untilReset.TotalSeconds, 15, 15 * 60));
                _logger.LogWarning("X Bot rate limited; polling will resume after the reset window.");
            }
            catch (Exception exception)
            {
                _logger.LogWarning("X Bot poll failed ({ErrorType}).", exception.GetType().Name);
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PollOnceAsync(
        XBotApiClient api,
        XAuthenticatedUser self,
        XBotOptions options,
        XBotStateStore stateStore,
        XBotState state,
        CancellationToken cancellationToken)
    {
        var mentions = await FetchAllMentionsAsync(
            api,
            self.Id,
            state.SinceId,
            cancellationToken).ConfigureAwait(false);
        foreach (var mention in mentions
            .GroupBy(candidate => candidate.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(candidate => candidate.Id, XPostIdComparer.Instance))
        {
            if (!string.IsNullOrWhiteSpace(state.SinceId)
                && XPostIdComparer.Instance.Compare(mention.Id, state.SinceId) <= 0)
            {
                continue;
            }

            if (state.IsProcessed(mention.Id))
            {
                state.AdvanceCursor(mention.Id);
                await stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (mention.IsRetweet
                || string.Equals(mention.AuthorId, self.Id, StringComparison.Ordinal)
                || !options.AllowsUser(mention.AuthorId))
            {
                await AdvanceIgnoredAsync(stateStore, state, mention.Id, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (!TryCleanDirectedMentionText(
                    mention.Text,
                    self.Username,
                    options.MaximumInputCharacters,
                    out var text))
            {
                await AdvanceIgnoredAsync(stateStore, state, mention.Id, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (IsOptOut(text))
            {
                state.OptOut(mention.AuthorId);
                state.MarkProcessed(mention.Id);
                state.AdvanceCursor(mention.Id);
                await stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("X user {UserFingerprint} opted out.", Fingerprint(mention.AuthorId));
                continue;
            }

            if (text.Length == 0 || state.OptedOutUserIds.Contains(mention.AuthorId))
            {
                await AdvanceIgnoredAsync(stateStore, state, mention.Id, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var reply = await ((IExternalMessageAgent)_host).ReplyAsync(
                new ExternalMessageRequest
                {
                    Platform = "x",
                    AccountId = self.Id,
                    ConversationId = mention.ConversationId,
                    ConversationType = "thread",
                    SenderId = mention.AuthorId,
                    PlatformMessageId = mention.Id,
                    Text = text,
                    Title = $"X thread {Fingerprint(mention.ConversationId)}",
                    Personality = options.Personality,
                },
                cancellationToken).ConfigureAwait(false);
            var replyText = LimitReply(
                reply.Content,
                Math.Max(
                    1,
                    options.MaximumReplyCharacters
                        - ExternalMessageDeliveryLedger.RecoveredReplyMarker.Length));
            if (replyText.Length == 0)
            {
                await AdvanceIgnoredAsync(stateStore, state, mention.Id, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            ExternalDeliveryRegistration? registration = null;
            try
            {
                registration = (await _deliveryLedger.RegisterAsync(
                    [
                        new ExternalDeliveryCreate
                        {
                            SessionKey = reply.SessionId,
                            Platform = "x",
                            AccountId = self.Id,
                            DestinationId = mention.ConversationId,
                            ConversationType = "thread",
                            PlatformMessageId = mention.Id,
                            Content = replyText,
                        },
                    ],
                    cancellationToken).ConfigureAwait(false))[0];
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(
                    "X delivery ledger was unavailable ({ErrorType}); delivery was blocked for safety.",
                    exception.GetType().Name);
                continue;
            }

            state.MarkProcessed(mention.Id);
            await stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
            try
            {
                if (registration?.Disposition == ExternalDeliveryDisposition.SendNow)
                {
                    await SendRegisteredReplyAsync(
                            api,
                            mention.Id,
                            replyText,
                            registration.ObligationId,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                state.AdvanceCursor(mention.Id);
                await stateStore.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task RecoverPendingRepliesAsync(
        XBotApiClient api,
        XAuthenticatedUser self,
        XBotOptions options,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ExternalDeliveryRecovery> recoveries;
        try
        {
            recoveries = await _deliveryLedger.ClaimRecoverableAsync(
                "x",
                self.Id,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "X delivery recovery could not inspect the ledger ({ErrorType}).",
                exception.GetType().Name);
            return;
        }

        foreach (var recovery in recoveries)
        {
            var content = recovery.NeedsRecoveryMarker
                ? LimitReply(
                    ExternalMessageDeliveryLedger.RecoveredReplyMarker + recovery.Content,
                    options.MaximumReplyCharacters)
                : LimitReply(recovery.Content, options.MaximumReplyCharacters);
            try
            {
                await SendRegisteredReplyAsync(
                        api,
                        recovery.PlatformMessageId,
                        content,
                        recovery.ObligationId,
                        cancellationToken)
                    .ConfigureAwait(false);
                _logger.LogInformation(
                    "Recovered X reply after restart (attempt {RecoveryAttempt}).",
                    recovery.RecoveryAttempts);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    "Recovered X reply failed ({ErrorType}).",
                    exception.GetType().Name);
            }
        }
    }

    private async Task SendRegisteredReplyAsync(
        XBotApiClient api,
        string platformMessageId,
        string content,
        string obligationId,
        CancellationToken cancellationToken)
    {
        await _deliveryLedger.MarkAttemptingAsync(obligationId, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.GatewayBeforeSend);
            var receiptId = await api.PostReplyAsync(platformMessageId, content, cancellationToken)
                .ConfigureAwait(false);
            RecoveryFaultInjector.Hit(RecoveryFaultInjector.GatewayAfterSend);
            await TryMarkDeliveredAsync(obligationId, receiptId, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await TryMarkFailedAsync(
                    obligationId,
                    exception.GetType().Name,
                    CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryMarkDeliveredAsync(
        string obligationId,
        string receiptId,
        CancellationToken cancellationToken)
    {
        try
        {
            await _deliveryLedger.MarkDeliveredAsync(
                    obligationId,
                    receiptId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "X delivery confirmation checkpoint failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    private async Task TryMarkFailedAsync(
        string obligationId,
        string errorCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await _deliveryLedger.MarkFailedAsync(obligationId, errorCode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                "X delivery failure checkpoint failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    private static async Task<IReadOnlyList<XMention>> FetchAllMentionsAsync(
        XBotApiClient api,
        string userId,
        string? sinceId,
        CancellationToken cancellationToken)
    {
        var mentions = new List<XMention>();
        string? paginationToken = null;
        for (var pageNumber = 0; pageNumber < MaximumMentionPages; pageNumber++)
        {
            var page = await api.GetMentionsPageAsync(
                userId,
                sinceId,
                paginationToken,
                maximumResults: 100,
                cancellationToken).ConfigureAwait(false);
            mentions.AddRange(page.Mentions);
            paginationToken = page.NextToken;
            if (string.IsNullOrWhiteSpace(paginationToken))
            {
                return mentions;
            }
        }

        throw new XBotProtocolException(
            "X mention backlog exceeded 2000 posts; refusing to advance the cursor across a gap.");
    }

    private static async Task AdvanceIgnoredAsync(
        XBotStateStore stateStore,
        XBotState state,
        string postId,
        CancellationToken cancellationToken)
    {
        state.MarkProcessed(postId);
        state.AdvanceCursor(postId);
        await stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryCleanDirectedMentionText(
        string text,
        string username,
        int maximumCharacters,
        out string cleaned)
    {
        var source = text ?? string.Empty;
        var directMention = Regex.Match(
            source,
            $"^\\s*@{Regex.Escape(username)}(?![A-Za-z0-9_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
        if (!directMention.Success)
        {
            cleaned = string.Empty;
            return false;
        }

        var withoutSelfMention = source[directMention.Length..]
            .TrimStart()
            .TrimStart(',', '，', ':', '：')
            .TrimStart();
        cleaned = Regex.Replace(
            withoutSelfMention,
            "[\\t ]+",
            " ",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100)).Trim();
        if (cleaned.Length > maximumCharacters)
        {
            cleaned = cleaned[..maximumCharacters];
        }

        return true;
    }

    private static bool IsOptOut(string text)
        => OptOutCommands.Contains(text.Trim());

    private static string LimitReply(string content, int maximumCharacters)
    {
        var normalized = content?.Trim() ?? string.Empty;
        if (normalized.Length <= maximumCharacters)
        {
            return normalized;
        }

        if (maximumCharacters == 1)
        {
            return "…";
        }

        var take = maximumCharacters - 1;
        if (take > 0 && char.IsHighSurrogate(normalized[take - 1]))
        {
            take--;
        }

        return normalized[..take].TrimEnd() + "…";
    }

    private static string Fingerprint(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
}
