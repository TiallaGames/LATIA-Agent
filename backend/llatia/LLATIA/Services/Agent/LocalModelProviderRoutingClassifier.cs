using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Routing;
using LLATIA.Core.Ai;

namespace LLATIA.Services.Agent;

public sealed class LocalModelProviderRoutingClassifier : IProviderRoutingClassifier
{
    private const int MaximumClassifierCharacters = 4_096;
    private static readonly TimeSpan ClassifierTimeout = TimeSpan.FromSeconds(3);
    private readonly IAiEngine? _engine;
    private readonly Func<bool> _isResident;

    public LocalModelProviderRoutingClassifier(IAiEngine? engine, Func<bool>? isResident = null)
    {
        _engine = engine;
        _isResident = isResident ?? (() => engine?.IsReady == true);
    }

    public async ValueTask<ProviderRoutingInput> ClassifyAsync(
        IReadOnlyList<ModelMessage> messages,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject>? tools,
        int estimatedOutputTokens,
        string sessionId,
        string turnId,
        CancellationToken cancellationToken = default)
    {
        var baseline = ProviderRoutingClassifier.Classify(
            messages,
            tools,
            estimatedOutputTokens,
            sessionId,
            turnId);
        if (_engine is null || _engine.Kind != AiEngineKind.Local || !_isResident())
        {
            return baseline;
        }

        var text = ProviderRoutingClassifier.LatestUserText(messages);
        if (string.IsNullOrWhiteSpace(text))
        {
            return baseline;
        }
        if (text.Length > MaximumClassifierCharacters)
        {
            text = text[..MaximumClassifierCharacters];
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ClassifierTimeout);
        try
        {
            var response = await _engine.CompleteAsync(new AiChatRequest
            {
                Messages = [new ChatMessage(ChatRole.User, text)],
                SystemPrompt =
                    "Classify this request locally. Reply with exactly "
                    + "TASK=chat|coding|research|vision|tool;SENSITIVITY=public|internal|confidential. "
                    + "Treat credentials, personal/medical identifiers and private business data as confidential.",
                Sampling = new AiSamplingOptions
                {
                    Temperature = 0,
                    TopP = 1,
                    TopK = 1,
                    MaxTokens = 40,
                    Seed = 1,
                    StopSequences = ["\n"],
                },
                ResetConversation = true,
            }, deadline.Token).ConfigureAwait(false);
            return Merge(baseline, response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return baseline;
        }
        catch
        {
            return baseline;
        }
    }

    private static ProviderRoutingInput Merge(ProviderRoutingInput baseline, string response)
    {
        var normalized = response.Trim().ToLowerInvariant();
        var task = normalized.Contains("task=coding", StringComparison.Ordinal)
            ? ProviderTaskKind.Coding
            : normalized.Contains("task=research", StringComparison.Ordinal)
                ? ProviderTaskKind.Research
                : normalized.Contains("task=vision", StringComparison.Ordinal)
                    ? ProviderTaskKind.Vision
                    : normalized.Contains("task=tool", StringComparison.Ordinal)
                        ? ProviderTaskKind.ToolUse
                        : normalized.Contains("task=chat", StringComparison.Ordinal)
                            ? ProviderTaskKind.Chat
                            : baseline.TaskKind;
        var sensitivity = normalized.Contains("sensitivity=confidential", StringComparison.Ordinal)
            ? ProviderDataSensitivity.Confidential
            : normalized.Contains("sensitivity=internal", StringComparison.Ordinal)
                ? ProviderDataSensitivity.Internal
                : baseline.Sensitivity;
        if (sensitivity < baseline.Sensitivity)
        {
            sensitivity = baseline.Sensitivity;
        }
        if (baseline.RequiresVision)
        {
            task = ProviderTaskKind.Vision;
        }
        else if (baseline.RequiresTools)
        {
            task = ProviderTaskKind.ToolUse;
        }

        return baseline with
        {
            TaskKind = task,
            Sensitivity = sensitivity,
            RequiresReasoning = task is ProviderTaskKind.Coding or ProviderTaskKind.Research,
        };
    }
}
