using System;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Context;
using LLATIA.Agent.Providers;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Agent;

public sealed partial class AgentEngineHost
{
    public async Task<AgentSideQuestionResult> AskSideQuestionAsync(
        string sessionId,
        string question,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        var normalizedQuestion = question.Trim();
        if (normalizedQuestion.Length > SideQuestionSnapshot.MaximumQuestionCharacters)
        {
            throw new ArgumentException(
                $"Side questions are limited to {SideQuestionSnapshot.MaximumQuestionCharacters:N0} characters.",
                nameof(question));
        }

        await EnsureWorkspaceReadyAsync(cancellationToken).ConfigureAwait(false);
        var requested = await Sessions.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (requested is null || requested.Archived != 0)
        {
            throw new InvalidOperationException("The target session is unavailable.");
        }

        var lineage = await Sessions.GetCompressionLineageAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        var resolvedSessionId = lineage.Count == 0 ? sessionId : lineage[^1];
        var resolvedRecord = string.Equals(resolvedSessionId, sessionId, StringComparison.Ordinal)
            ? requested
            : await Sessions.GetSessionAsync(resolvedSessionId, cancellationToken).ConfigureAwait(false)
              ?? requested;
        var page = await Sessions.GetMessagesBeforeAsync(
                resolvedSessionId,
                limit: SideQuestionSnapshot.MaximumMessages,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var snapshotAt = DateTimeOffset.UtcNow;

        var liveConfiguration = await AgentConfigSnapshot.LoadAsync(
            Home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var route = ToSnapshot(resolvedRecord);
        var auxiliary = new AuxiliaryClient(
            liveConfiguration,
            CreateProviderResolverForDesktop(liveConfiguration),
            new ModelMetadataCatalog(
                Home,
                _modelMetadataHttpClient
                ?? throw new InvalidOperationException("Model metadata network client is unavailable.")),
            CreateProvider,
            route.Provider,
            route.Model);
        var completion = await auxiliary.CompleteDetailedAsync(
                "side_question",
                SideQuestionSnapshot.CreateMessages(normalizedQuestion, page.Messages),
                maxOutputTokens: 2_048,
                timeout: TimeSpan.FromMinutes(3),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        await RecordSideQuestionUsageBestEffortAsync(
                sessionId,
                completion,
                cancellationToken)
            .ConfigureAwait(false);

        return new AgentSideQuestionResult(
            completion.Text.Trim(),
            completion.Provider,
            completion.Model,
            snapshotAt);
    }

    private async Task RecordSideQuestionUsageBestEffortAsync(
        string sessionId,
        AuxiliaryCompletionResult completion,
        CancellationToken cancellationToken)
    {
        if (completion.Usage is not { } usage)
        {
            return;
        }

        try
        {
            var cost = usage.Cost;
            await Sessions.RecordAuxiliaryUsageAsync(
                    sessionId,
                    "side_question",
                    model: completion.Model,
                    billingProvider: cost?.BillingProvider ?? completion.Provider,
                    billingBaseUrl: cost?.BillingBaseUrl,
                    billingMode: cost?.BillingMode,
                    inputTokens: usage.InputTokens ?? 0,
                    outputTokens: usage.OutputTokens ?? 0,
                    cacheReadTokens: usage.CacheReadTokens ?? 0,
                    cacheWriteTokens: usage.CacheWriteTokens ?? 0,
                    reasoningTokens: usage.ReasoningTokens ?? 0,
                    apiCalls: Math.Max(1, usage.ApiCalls),
                    estimatedCostUsd: cost?.AmountUsd is { } amount ? (double)amount : null,
                    costStatus: cost?.Status,
                    costSource: cost?.Source,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "Could not record side-question usage for session {SessionId}: {ErrorType}",
                sessionId,
                exception.GetType().Name);
        }
    }
}
