using System;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Connectors;
using LLATIA.Core.Memory.Curator;
using LLATIA.Core.Skills;
using LLATIA.Core.Subagents;

namespace LLATIA.Core.Automations;

public enum AutomationPreflightDisposition
{
    Ready,
    Indeterminate,
    BlockedConfiguration,
}

public sealed record AutomationPreflightContext(
    AutomationDefinition Definition,
    AutomationTrigger Trigger);

public sealed record AutomationPreflightResult(
    AutomationPreflightDisposition Disposition,
    string? Reason = null,
    string? ReasonCode = null)
{
    public bool IsBlocked => Disposition == AutomationPreflightDisposition.BlockedConfiguration;

    public static AutomationPreflightResult Ready { get; } = new(
        AutomationPreflightDisposition.Ready);

    public static AutomationPreflightResult Indeterminate { get; } = new(
        AutomationPreflightDisposition.Indeterminate);

    public static AutomationPreflightResult Blocked(string reason, string reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        return new AutomationPreflightResult(
            AutomationPreflightDisposition.BlockedConfiguration,
            reason.Trim(),
            reasonCode.Trim());
    }
}

public interface IAutomationPreflightValidator
{
    ValueTask<AutomationPreflightResult> ValidateAsync(
        AutomationPreflightContext context,
        CancellationToken cancellationToken = default);
}

public sealed class AutomationDependencyPreflightValidator : IAutomationPreflightValidator
{
    private readonly IAgentSkillService? _skills;
    private readonly IAgentConnectorService? _connectors;
    private readonly ISubagentSupervisor? _subagents;
    private readonly IMemoryCurator? _curator;
    private readonly Func<bool>? _subagentModelReady;

    public AutomationDependencyPreflightValidator(
        IAgentSkillService? skills = null,
        IAgentConnectorService? connectors = null,
        ISubagentSupervisor? subagents = null,
        IMemoryCurator? curator = null,
        Func<bool>? subagentModelReady = null)
    {
        _skills = skills;
        _connectors = connectors;
        _subagents = subagents;
        _curator = curator;
        _subagentModelReady = subagentModelReady;
    }

    public ValueTask<AutomationPreflightResult> ValidateAsync(
        AutomationPreflightContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var action = context.Definition.Action;
        var indeterminate = false;
        foreach (var check in new Func<AutomationPreflightResult>[]
                 {
                     () => ValidateSkill(action),
                     () => ValidateConnector(action),
                     () => ValidateSubagent(action),
                 })
        {
            try
            {
                var result = check();
                if (result.IsBlocked)
                {
                    return ValueTask.FromResult(result);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                indeterminate = true;
            }
        }

        return ValueTask.FromResult(indeterminate
            ? AutomationPreflightResult.Indeterminate
            : AutomationPreflightResult.Ready);
    }

    private AutomationPreflightResult ValidateSkill(AutomationAction action)
    {
        if (string.IsNullOrWhiteSpace(action.SkillId))
        {
            return AutomationPreflightResult.Ready;
        }

        var skillId = AgentSkillId.From(action.SkillId);
        if (skillId.IsEmpty)
        {
            return AutomationPreflightResult.Blocked(
                "The attached skill id is invalid.",
                "skill.invalid_id");
        }

        if (_skills is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached skill '{skillId}' cannot be resolved because the skill service is unavailable.",
                "skill.service_unavailable");
        }

        var skill = _skills.GetSkill(skillId);
        if (skill is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached skill '{skillId}' was not found.",
                "skill.not_found");
        }

        if (skill.Status == AgentSkillStatus.Disabled)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached skill '{skillId}' is disabled.",
                "skill.disabled");
        }

        if (skill.Status == AgentSkillStatus.Invalid)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached skill '{skillId}' is invalid: {skill.Error ?? "manifest validation failed"}.",
                "skill.invalid");
        }

        var load = _skills.LoadSkillInstructions(skillId);
        return load.Success
            ? AutomationPreflightResult.Ready
            : AutomationPreflightResult.Blocked(
                $"Attached skill '{skillId}' is not readable: {load.Error ?? "instructions unavailable"}.",
                "skill.instructions_unavailable");
    }

    private AutomationPreflightResult ValidateConnector(AutomationAction action)
    {
        if (string.IsNullOrWhiteSpace(action.ConnectorId))
        {
            return AutomationPreflightResult.Ready;
        }

        var connectorId = AgentConnectorId.From(action.ConnectorId);
        if (connectorId.IsEmpty)
        {
            return AutomationPreflightResult.Blocked(
                "The attached connector id is invalid.",
                "connector.invalid_id");
        }

        if (_connectors is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' cannot be resolved because the connector service is unavailable.",
                "connector.service_unavailable");
        }

        var connector = _connectors.GetConnector(connectorId);
        if (connector is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' was not found.",
                "connector.not_found");
        }

        if (!connector.Auth.Configured)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' is missing its configured authentication.",
                "connector.authentication_missing");
        }

        if (!connector.Enabled)
        {
            return AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' is disabled.",
                "connector.disabled");
        }

        return connector.Status switch
        {
            AgentConnectorStatus.NotConfigured => AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' is not configured.",
                "connector.not_configured"),
            AgentConnectorStatus.Disabled or AgentConnectorStatus.Stopped
                => AutomationPreflightResult.Blocked(
                    $"Attached connector '{connectorId}' is not running.",
                    "connector.not_running"),
            AgentConnectorStatus.Failed => AutomationPreflightResult.Blocked(
                $"Attached connector '{connectorId}' failed to start: {connector.Error?.Message ?? "unknown connector error"}.",
                "connector.failed"),
            _ => AutomationPreflightResult.Ready,
        };
    }

    private AutomationPreflightResult ValidateSubagent(AutomationAction action)
    {
        var subagentName = RequiredSubagent(action);
        if (subagentName is null)
        {
            return AutomationPreflightResult.Ready;
        }

        var subagentId = SubagentId.From(subagentName);
        if (_subagents is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Required subagent '{subagentId}' cannot run because the subagent supervisor is unavailable.",
                "subagent.supervisor_unavailable");
        }

        if (!_subagents.Enabled)
        {
            return AutomationPreflightResult.Blocked(
                $"Required subagent '{subagentId}' cannot run because the subagent supervisor is disabled.",
                "subagent.supervisor_disabled");
        }

        var subagent = _subagents.GetSubagent(subagentId);
        if (subagent is null)
        {
            return AutomationPreflightResult.Blocked(
                $"Required subagent '{subagentId}' was not found.",
                "subagent.not_found");
        }

        if (!subagent.Enabled || subagent.Status == SubagentStatus.Disabled)
        {
            return AutomationPreflightResult.Blocked(
                $"Required subagent '{subagentId}' is disabled.",
                "subagent.disabled");
        }

        if (_subagentModelReady is not null && !_subagentModelReady())
        {
            return AutomationPreflightResult.Blocked(
                "No model is loaded for automation subagent execution.",
                "model.not_ready");
        }

        return AutomationPreflightResult.Ready;
    }

    private string? RequiredSubagent(AutomationAction action)
    {
        string? fallback = action.Target switch
        {
            AutomationTarget.MemoryMaintenance when _curator is null => "memory-curator-agent",
            AutomationTarget.WebResearch => "web-research-agent",
            AutomationTarget.Diagnostic => "diagnostics-agent",
            _ => null,
        };
        return fallback is null
            ? null
            : string.IsNullOrWhiteSpace(action.SubagentId)
                ? fallback
                : action.SubagentId.Trim();
    }
}
