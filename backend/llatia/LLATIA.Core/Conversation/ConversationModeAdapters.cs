
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Ai;
using LLATIA.Core.Memory;
using LLATIA.Core.Research;
using LLATIA.Core.Subagents;
using LLATIA.Core.Web;

namespace LLATIA.Core.Conversation;

public sealed class ChatModeAdapter : IConversationModeAdapter
{
    private readonly ContextAssembler? _assembler;
    private readonly IAiEngine? _engine;
    private readonly SearchOrchestrator? _search;

    public ChatModeAdapter(ConversationExecutionMode mode,
        ContextAssembler? assembler, IAiEngine? engine, SearchOrchestrator? search = null)
    {
        if (mode is not (ConversationExecutionMode.DirectChat or ConversationExecutionMode.ChatWithMemory
            or ConversationExecutionMode.ChatWithWebContext or ConversationExecutionMode.OfflineFallback))
            throw new ArgumentOutOfRangeException(nameof(mode), "ChatModeAdapter only serves chat-tier modes.");
        Mode = mode;
        _assembler = assembler;
        _engine = engine;
        _search = search;
    }

    public ConversationExecutionMode Mode { get; }

    public async Task<ConversationAdapterResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan plan, CancellationToken ct)
    {
        if (_engine is null || !_engine.IsReady)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.ModelUnavailable)
            { Note = "chat engine not ready" };

        string? liveContext = null;
        if (Mode == ConversationExecutionMode.ChatWithWebContext && _search is not null)
        {
            try { liveContext = await _search.GetLiveContextAsync(request.Prompt, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch { liveContext = null; }
        }

        var options = new ContextAssemblyOptions
        {
            ConversationId = request.ConversationId,
            MaxMemories = plan.MemoryPolicy == "excluded" ? 0 : 6,
            ResetConversation = true,
        };

        AiChatRequest aiRequest;
        if (_assembler is not null)
        {
            aiRequest = await _assembler.BuildRequestAsync(request.Prompt, options, ct, liveContext).ConfigureAwait(false);
            await _assembler.RecordUserMessageAsync(request.Prompt, options, ct).ConfigureAwait(false);
        }
        else
        {
            aiRequest = AiChatRequest.FromUser(request.Prompt) with { ResetConversation = true };
        }

        var text = (await _engine.CompleteAsync(aiRequest, ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.Error) { Note = "no output" };

        if (_assembler is not null)
            await _assembler.RecordAssistantMessageAsync(text, options, ct).ConfigureAwait(false);

        return new ConversationAdapterResult(true, text);
    }
}

public sealed class AgenticModeAdapter : IConversationModeAdapter
{
    private readonly IAiEngine? _agentic;
    private readonly ContextAssembler? _assembler;

    public AgenticModeAdapter(IAiEngine? agenticEngine, ContextAssembler? assembler = null)
    {
        _agentic = agenticEngine;
        _assembler = assembler;
    }

    public ConversationExecutionMode Mode => ConversationExecutionMode.AgenticTools;

    public async Task<ConversationAdapterResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan plan, CancellationToken ct)
    {
        if (_agentic is null || !_agentic.IsReady)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.ModelUnavailable)
            { Note = "agentic engine not ready" };

        var aiRequest = AiChatRequest.FromUser(request.Prompt) with { ResetConversation = true };
        var text = (await _agentic.CompleteAsync(aiRequest, ct).ConfigureAwait(false)).Trim();
        if (text.Length == 0)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.Error) { Note = "no output" };

        if (_assembler is not null)
        {
            var options = new ContextAssemblyOptions { ConversationId = request.ConversationId, MaxMemories = 0 };
            await _assembler.RecordUserMessageAsync(request.Prompt, options, ct).ConfigureAwait(false);
            await _assembler.RecordAssistantMessageAsync(text, options, ct).ConfigureAwait(false);
        }
        return new ConversationAdapterResult(true, text);
    }
}

public sealed class ResearchModeAdapter : IConversationModeAdapter
{
    private readonly IResearchOrchestrator? _research;
    private readonly ContextAssembler? _assembler;

    public ResearchModeAdapter(IResearchOrchestrator? research, ContextAssembler? assembler = null)
    {
        _research = research;
        _assembler = assembler;
    }

    public ConversationExecutionMode Mode => ConversationExecutionMode.Research;

    public async Task<ConversationAdapterResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan plan, CancellationToken ct)
    {
        if (_research is null)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.ToolUnavailable)
            { Note = "research orchestrator unavailable" };

        var result = await _research.RunAsync(new ResearchRequest { Question = request.Prompt }, ct).ConfigureAwait(false);

        if (result.Status == ResearchRunStatus.Cancelled)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.Cancelled) { Note = "research cancelled" };

        var answer = (result.Synthesis?.Answer ?? "").Trim();
        if (result.Status != ResearchRunStatus.Completed || answer.Length == 0 || result.Sources.Count == 0)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.InsufficientEvidence)
            { Note = $"status {result.Status}; {result.Sources.Count} source(s)" };

        var citations = result.Synthesis!.Citations
            .Select(c => string.IsNullOrWhiteSpace(c.Reference) ? $"[{c.Id}] {c.Title}" : $"[{c.Id}] {c.Title} — {c.Reference}")
            .ToList();

        var verification = Trust.ResearchVerification.Assess(result);
        if (!verification.Verified)
        {
            var caveat = verification.HasConflicts
                ? "Note: sources disagree on parts of this; treat the conclusion as uncertain."
                : verification.EffectiveIndependentSources <= 1
                    ? "Note: this rests on a single independent source and is not yet corroborated."
                    : "Note: this is not yet independently corroborated; verify before relying on it.";
            answer = caveat + "\n\n" + answer;
        }

        if (_assembler is not null)
        {
            var options = new ContextAssemblyOptions { ConversationId = request.ConversationId, MaxMemories = 0 };
            await _assembler.RecordUserMessageAsync(request.Prompt, options, ct).ConfigureAwait(false);
            await _assembler.RecordAssistantMessageAsync(answer, options, ct).ConfigureAwait(false);
        }
        return new ConversationAdapterResult(true, answer) { Citations = citations };
    }
}

public sealed class SubagentModeAdapter : IConversationModeAdapter
{
    private readonly ISubagentCoordinator? _coordinator;
    private readonly ContextAssembler? _assembler;

    public SubagentModeAdapter(ISubagentCoordinator? coordinator, ContextAssembler? assembler = null)
    {
        _coordinator = coordinator;
        _assembler = assembler;
    }

    public ConversationExecutionMode Mode => ConversationExecutionMode.SubagentCoordination;

    public async Task<ConversationAdapterResult> ExecuteAsync(
        ConversationRequest request, ConversationExecutionPlan plan, CancellationToken ct)
    {
        if (_coordinator is null)
            return new ConversationAdapterResult(false, "", ConversationAdapterFailure.ToolUnavailable)
            { Note = "subagent coordinator unavailable" };

        var aggregate = await _coordinator.CoordinateAsync(
            SubagentSelectionRequest.For("conversation", request.Prompt, request.Surface),
            explicitTeam: null, parentTaskId: request.TaskId, cancellationToken: ct).ConfigureAwait(false);

        var summary = (aggregate.Summary ?? "").Trim();
        if (!aggregate.Success || summary.Length == 0)
            return new ConversationAdapterResult(false, "",
                aggregate.Requested == 0 ? ConversationAdapterFailure.ToolUnavailable : ConversationAdapterFailure.Error)
            { Note = $"subagents {aggregate.Succeeded}/{aggregate.Requested} succeeded" };

        if (_assembler is not null)
        {
            var options = new ContextAssemblyOptions { ConversationId = request.ConversationId, MaxMemories = 0 };
            await _assembler.RecordUserMessageAsync(request.Prompt, options, ct).ConfigureAwait(false);
            await _assembler.RecordAssistantMessageAsync(summary, options, ct).ConfigureAwait(false);
        }
        return new ConversationAdapterResult(true, summary);
    }
}
