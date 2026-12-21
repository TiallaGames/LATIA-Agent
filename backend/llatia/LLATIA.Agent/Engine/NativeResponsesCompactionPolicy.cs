using LLATIA.Agent.Context;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.Engine;

internal sealed class NativeResponsesCompactionPolicy
{
    private readonly ContextOptions _options;
    private readonly object _gate = new();
    private readonly HashSet<string> _rejectedScopes = new(StringComparer.Ordinal);

    public NativeResponsesCompactionPolicy(ContextOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public NativeResponsesCompactionAttempt? Resolve(
        IModelProvider provider,
        string model,
        int localTriggerTokens)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!_options.Enabled
            || _options.CheckpointRequired
            || _options.CompressionMode != ContextCompressionMode.Auto
            || provider.ApiMode != ModelProviderApiMode.CodexResponses
            || !_options.AllowsCodexResponsesNativeCompaction(model)
            || provider is not INativeResponsesCompactionProvider capabilityProvider
            || capabilityProvider.NativeResponsesCompactionCapability is not { } capability
            || string.IsNullOrWhiteSpace(capability.RejectionScope))
        {
            return null;
        }

        var rejectionKey = BuildRejectionKey(capability.RejectionScope, model);
        lock (_gate)
        {
            if (_rejectedScopes.Contains(rejectionKey))
            {
                return null;
            }
        }

        return new NativeResponsesCompactionAttempt(
            new NativeResponsesCompactionRequest(
                _options.ResolveCodexResponsesCompactThreshold(localTriggerTokens)),
            rejectionKey,
            capability.RejectionScope);
    }

    public bool RememberDefinitiveRejection(
        NativeResponsesCompactionAttempt attempt,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(exception);
        if (!CodexResponsesProvider.IsNativeCompactionRejection(exception))
        {
            return false;
        }

        lock (_gate)
        {
            _rejectedScopes.Add(attempt.RejectionKey);
        }
        return true;
    }

    public static bool IsRuntimeCompactionFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (CodexResponsesProvider.IsNativeCompactionRejection(exception)
            || exception is not ModelProviderException providerException)
        {
            return false;
        }

        var message = providerException.Message;
        var namesCompaction = message.Contains("compaction", StringComparison.OrdinalIgnoreCase)
                              || message.Contains(
                                  "compact turn",
                                  StringComparison.OrdinalIgnoreCase)
                              || message.Contains(
                                  "context_management",
                                  StringComparison.OrdinalIgnoreCase);
        var namesFailure = message.Contains("failed", StringComparison.OrdinalIgnoreCase)
                           || message.Contains("failure", StringComparison.OrdinalIgnoreCase)
                           || message.Contains("error", StringComparison.OrdinalIgnoreCase)
                           || message.Contains("interrupted", StringComparison.OrdinalIgnoreCase)
                           || message.Contains("aborted", StringComparison.OrdinalIgnoreCase);
        return namesCompaction && namesFailure;
    }

    private static string BuildRejectionKey(string routeScope, string model)
        => string.Concat(
            routeScope.Trim(),
            "\n",
            model.Trim().ToLowerInvariant());
}

internal sealed record NativeResponsesCompactionAttempt(
    NativeResponsesCompactionRequest Request,
    string RejectionKey,
    string ProviderStateIssuer);
