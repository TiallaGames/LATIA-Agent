using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.SafetyTwin;

public enum SafetyTwinRisk
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3,
}

public enum SafetyTwinEffectKind
{
    File = 0,
    Process = 1,
    Network = 2,
    Credential = 3,
    ExternalSystem = 4,
    ComputerUse = 5,
}

public enum SafetyTwinReversibility
{
    Reversible = 0,
    Checkpointed = 1,
    CompensatingAction = 2,
    Irreversible = 3,
    Unknown = 4,
}

public enum SafetyTwinSimulationMode
{
    Contract = 0,
    ShadowWorkspace = 1,
    SandboxObservation = 2,
}

public enum SafetyTwinReceiptStatus
{
    Prepared = 0,
    Completed = 1,
    Rejected = 2,
    Blocked = 3,
    Failed = 4,
    Unknown = 5,
}

public sealed record SafetyTwinEffectNode(
    string Id,
    SafetyTwinEffectKind Kind,
    string Operation,
    string TargetLabel,
    SafetyTwinRisk Risk,
    SafetyTwinReversibility Reversibility,
    string RollbackPoint)
{
    public string KindText => Kind switch
    {
        SafetyTwinEffectKind.File => "File",
        SafetyTwinEffectKind.Process => "Process",
        SafetyTwinEffectKind.Network => "Network",
        SafetyTwinEffectKind.Credential => "Credential",
        SafetyTwinEffectKind.ExternalSystem => "External system",
        SafetyTwinEffectKind.ComputerUse => "Computer Use",
        _ => "Effect",
    };

    public string RiskText => Risk.ToString().ToUpperInvariant();

    public string ReversibilityText => Reversibility switch
    {
        SafetyTwinReversibility.Reversible => "reversible",
        SafetyTwinReversibility.Checkpointed => "checkpointed",
        SafetyTwinReversibility.CompensatingAction => "compensating action",
        SafetyTwinReversibility.Irreversible => "irreversible",
        _ => "reversibility unknown",
    };

    public string Summary => $"{KindText} · {Operation} · {TargetLabel}";
}

public sealed record SafetyTwinEffectEdge(
    string From,
    string To,
    string Relationship)
{
    public string Summary => $"{From} → {To} · {Relationship.Replace('_', ' ')}";
}

public sealed class SafetyTwinPlan
{
    internal SafetyTwinPlan(
        string planId,
        string sessionKey,
        string callKey,
        string toolName,
        DateTimeOffset createdUtc,
        SafetyTwinRisk risk,
        SafetyTwinSimulationMode simulationMode,
        string idempotencyKey,
        string idempotencyStrategy,
        string workspaceRoot,
        IReadOnlyList<SafetyTwinEffectNode> effects,
        IReadOnlyList<SafetyTwinEffectEdge> edges,
        IReadOnlyList<SafetyTwinEffectRule> rules,
        int omittedEffects)
    {
        PlanId = planId;
        SessionKey = sessionKey;
        CallKey = callKey;
        ToolName = toolName;
        CreatedUtc = createdUtc;
        Risk = risk;
        SimulationMode = simulationMode;
        IdempotencyKey = idempotencyKey;
        IdempotencyStrategy = idempotencyStrategy;
        WorkspaceRoot = workspaceRoot;
        Effects = effects;
        Edges = edges;
        Rules = rules;
        OmittedEffects = Math.Max(0, omittedEffects);
    }

    public string SchemaVersion => "safety-twin.v1";

    public string PlanId { get; }

    public string SessionKey { get; }

    public string CallKey { get; }

    public string ToolName { get; }

    public DateTimeOffset CreatedUtc { get; }

    public SafetyTwinRisk Risk { get; }

    public SafetyTwinSimulationMode SimulationMode { get; }

    public string IdempotencyKey { get; }

    public string IdempotencyStrategy { get; }

    public IReadOnlyList<SafetyTwinEffectNode> Effects { get; }

    public IReadOnlyList<SafetyTwinEffectEdge> Edges { get; }

    public int OmittedEffects { get; }

    public bool HasSideEffects => Effects.Count > 0;

    public string RiskText => Risk.ToString().ToUpperInvariant();

    public string SimulationText => SimulationMode switch
    {
        SafetyTwinSimulationMode.ShadowWorkspace => "shadow workspace",
        SafetyTwinSimulationMode.SandboxObservation => "sandbox observation",
        _ => "contract simulation",
    };

    internal string WorkspaceRoot { get; }

    internal IReadOnlyList<SafetyTwinEffectRule> Rules { get; }
}

public sealed record SafetyTwinReceipt(
    string ReceiptId,
    string PlanId,
    string SessionKey,
    string ToolName,
    DateTimeOffset TimestampUtc,
    SafetyTwinReceiptStatus Status,
    SafetyTwinRisk Risk,
    SafetyTwinSimulationMode SimulationMode,
    string IdempotencyKey,
    string IdempotencyStrategy,
    IReadOnlyList<SafetyTwinEffectNode> PlannedEffects,
    IReadOnlyList<SafetyTwinEffectEdge> PlannedEdges,
    IReadOnlyList<string> ObservedEffectIds,
    IReadOnlyList<string> ContractConfirmedEffectIds,
    int UnplannedEffects,
    int MissingObservations,
    string OutcomeCode)
{
    public string StatusText => Status.ToString().ToUpperInvariant();

    public string RiskText => Risk.ToString().ToUpperInvariant();

    public string SimulationText => SimulationMode switch
    {
        SafetyTwinSimulationMode.ShadowWorkspace => "shadow workspace",
        SafetyTwinSimulationMode.SandboxObservation => "sandbox observation",
        _ => "contract simulation",
    };

    public bool WasBlocked => Status == SafetyTwinReceiptStatus.Blocked;

    public string EvaluationSummary =>
        $"observed {ObservedEffectIds.Count}/{PlannedEffects.Count} · "
        + $"contract-confirmed {ContractConfirmedEffectIds.Count} · "
        + $"overrun {UnplannedEffects} · unobserved {MissingObservations}";
}

internal sealed record SafetyTwinEffectRule(
    string NodeId,
    SafetyTwinEffectKind Kind,
    string Operation,
    string? ExactPath = null,
    string? PathRoot = null,
    bool AllowWorkspacePaths = false,
    bool AllowAnyProcess = false,
    string? NetworkHost = null,
    string? NetworkMethod = null,
    bool AllowAnyNetwork = false);

public static class SafetyTwinReceiptHub
{
    private const int MaximumReceipts = 256;
    private static readonly ConcurrentQueue<SafetyTwinReceipt> Receipts = new();
    private static int _receiptCount;

    public static IReadOnlyList<SafetyTwinReceipt> GetRecent(
        string? sessionId,
        int maximum = 50)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Array.Empty<SafetyTwinReceipt>();
        }
        var boundedMaximum = Math.Clamp(maximum, 1, MaximumReceipts);
        var sessionKey = StableKey("session", sessionId);
        return Receipts
            .Where(receipt => string.Equals(
                receipt.SessionKey,
                sessionKey,
                StringComparison.Ordinal))
            .OrderByDescending(receipt => receipt.TimestampUtc)
            .Take(boundedMaximum)
            .ToArray();
    }

    internal static void Publish(SafetyTwinReceipt receipt)
    {
        Receipts.Enqueue(receipt);
        Interlocked.Increment(ref _receiptCount);
        while (Volatile.Read(ref _receiptCount) > MaximumReceipts
               && Receipts.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _receiptCount);
        }
    }

    internal static string StableKey(string prefix, string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return prefix + "_" + Convert.ToHexString(hash[..12]).ToLowerInvariant();
    }
}

internal static class SafetyTwinJson
{
    public static JsonObject ToApprovalPayload(SafetyTwinPlan plan)
    {
        var effects = new JsonArray();
        foreach (var effect in plan.Effects.Take(32))
        {
            effects.Add(new JsonObject
            {
                ["id"] = effect.Id,
                ["kind"] = Wire(effect.Kind),
                ["operation"] = effect.Operation,
                ["target"] = effect.TargetLabel,
                ["risk"] = Wire(effect.Risk),
                ["reversibility"] = Wire(effect.Reversibility),
                ["rollback_point"] = effect.RollbackPoint,
            });
        }

        var edges = new JsonArray();
        foreach (var edge in plan.Edges.Take(48))
        {
            edges.Add(new JsonObject
            {
                ["from"] = edge.From,
                ["to"] = edge.To,
                ["relationship"] = edge.Relationship,
            });
        }

        return new JsonObject
        {
            ["schema"] = plan.SchemaVersion,
            ["plan_id"] = plan.PlanId,
            ["risk"] = Wire(plan.Risk),
            ["simulation"] = Wire(plan.SimulationMode),
            ["idempotency_key"] = plan.IdempotencyKey,
            ["idempotency_strategy"] = plan.IdempotencyStrategy,
            ["omitted_effects"] = plan.OmittedEffects,
            ["effects"] = effects,
            ["edges"] = edges,
        };
    }

    public static JsonObject ToReceiptPayload(SafetyTwinReceipt receipt) => new()
    {
        ["schema"] = "safety-twin-receipt.v1",
        ["receipt_id"] = receipt.ReceiptId,
        ["plan_id"] = receipt.PlanId,
        ["status"] = Wire(receipt.Status),
        ["risk"] = Wire(receipt.Risk),
        ["simulation"] = Wire(receipt.SimulationMode),
        ["idempotency_key"] = receipt.IdempotencyKey,
        ["idempotency_strategy"] = receipt.IdempotencyStrategy,
        ["planned_effects"] = receipt.PlannedEffects.Count,
        ["planned_edges"] = receipt.PlannedEdges.Count,
        ["observed_effects"] = receipt.ObservedEffectIds.Count,
        ["contract_confirmed_effects"] = receipt.ContractConfirmedEffectIds.Count,
        ["unplanned_effects"] = receipt.UnplannedEffects,
        ["missing_observations"] = receipt.MissingObservations,
        ["outcome"] = receipt.OutcomeCode,
    };

    internal static string Wire(SafetyTwinRisk value) => value switch
    {
        SafetyTwinRisk.Low => "low",
        SafetyTwinRisk.Medium => "medium",
        SafetyTwinRisk.High => "high",
        SafetyTwinRisk.Critical => "critical",
        _ => "unknown",
    };

    internal static string Wire(SafetyTwinEffectKind value) => value switch
    {
        SafetyTwinEffectKind.File => "file",
        SafetyTwinEffectKind.Process => "process",
        SafetyTwinEffectKind.Network => "network",
        SafetyTwinEffectKind.Credential => "credential",
        SafetyTwinEffectKind.ExternalSystem => "external_system",
        SafetyTwinEffectKind.ComputerUse => "computer_use",
        _ => "unknown",
    };

    internal static string Wire(SafetyTwinReversibility value) => value switch
    {
        SafetyTwinReversibility.Reversible => "reversible",
        SafetyTwinReversibility.Checkpointed => "checkpointed",
        SafetyTwinReversibility.CompensatingAction => "compensating_action",
        SafetyTwinReversibility.Irreversible => "irreversible",
        _ => "unknown",
    };

    internal static string Wire(SafetyTwinSimulationMode value) => value switch
    {
        SafetyTwinSimulationMode.Contract => "contract",
        SafetyTwinSimulationMode.ShadowWorkspace => "shadow_workspace",
        SafetyTwinSimulationMode.SandboxObservation => "sandbox_observation",
        _ => "unknown",
    };

    internal static string Wire(SafetyTwinReceiptStatus value) => value switch
    {
        SafetyTwinReceiptStatus.Prepared => "prepared",
        SafetyTwinReceiptStatus.Completed => "completed",
        SafetyTwinReceiptStatus.Rejected => "rejected",
        SafetyTwinReceiptStatus.Blocked => "blocked",
        SafetyTwinReceiptStatus.Failed => "failed",
        SafetyTwinReceiptStatus.Unknown => "unknown",
        _ => "unknown",
    };
}
