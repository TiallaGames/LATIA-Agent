
using System;
using System.Collections.Generic;
using System.Linq;
using LLATIA.Core.Agents;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Routing;

public sealed class ModelRouter : IModelRouter
{
    private readonly ModelRoutePolicyStore _policies;
    private readonly IModelEndpointRegistry _registry;
    private readonly IDomainEventBus? _bus;
    private readonly IAgentTaskService? _tasks;

    public ModelRouter(ModelRoutePolicyStore policies, IModelEndpointRegistry registry,
        IDomainEventBus? bus = null, IAgentTaskService? tasks = null)
    {
        _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _bus = bus;
        _tasks = tasks;
    }

    public ModelRoutePolicy Policy => _policies.Get();
    public IModelEndpointRegistry Registry => _registry;
    public void SetPolicy(ModelRoutePolicy policy) => _policies.Set(policy);

    public ModelRouteDecision Decide(ModelRouteRequest request)
    {
        request ??= new ModelRouteRequest();
        var policy = Policy;
        var localOnly = policy.RequireLocalOnly || request.RequireLocalOnly;
        var profile = policy.Profiles.FirstOrDefault(p => p.Kind == request.Kind);
        var required = request.RequiredCapabilities | (profile?.RequiredCapabilities ?? ModelCapability.None) | ImpliedCapabilities(request.Kind);

        var chain = new List<string>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidateId in Candidates(request, policy, profile, localOnly))
        {
            if (string.IsNullOrWhiteSpace(candidateId) || !seen.Add(candidateId)) continue;
            chain.Add(candidateId);

            var ep = _registry.Get(candidateId);
            if (ep is null) { skipped.Add($"{candidateId}: not registered"); continue; }
            if (localOnly && !ep.IsLocal) { skipped.Add($"{candidateId}: skipped (local-only)"); continue; }
            if (!ep.IsLocal && !policy.AllowCloudFallback) { skipped.Add($"{candidateId}: cloud fallback disabled"); continue; }
            if (!ep.IsAvailable) { skipped.Add($"{candidateId}: unavailable ({ep.RedactedDetail})"); continue; }
            var missing = required & ~ep.Capabilities;
            if (missing != ModelCapability.None) { skipped.Add($"{candidateId}: missing {missing}"); continue; }

            var fallbackUsed = skipped.Count > 0;
            var reason =
                (policy.Enabled ? "" : "advanced routing disabled — built-in default; ") +
                $"kind={request.Kind}; chose '{ep.Id}' ({ep.Provider})" +
                (fallbackUsed ? $" after {skipped.Count} skipped: {string.Join("; ", skipped)}" : "");
            return new ModelRouteDecision
            {
                Kind = request.Kind,
                EndpointId = ep.Id,
                Provider = ep.Provider,
                ModelId = ep.ModelId,
                Availability = ep.IsLocal ? ModelRouteAvailability.Local : ModelRouteAvailability.Cloud,
                Reason = Clip(reason, 300),
                FallbackChain = chain,
                FallbackUsed = fallbackUsed,
                Capabilities = ep.Capabilities,
                LatencyClass = ep.LatencyClass,
                CostClass = ep.CostClass,
            };
        }

        var why = skipped.Count == 0
            ? $"no candidate endpoint for kind={request.Kind}"
            : $"kind={request.Kind}; no endpoint satisfied the route — {string.Join("; ", skipped)}";
        return ModelRouteDecision.Unavailable(request.Kind, Clip(why, 300), chain);

        static IEnumerable<string> Candidates(ModelRouteRequest req, ModelRoutePolicy pol, ModelRouteProfile? prof, bool localOnlyFlag)
        {
            if (!string.IsNullOrWhiteSpace(req.PreferredEndpointId)) yield return req.PreferredEndpointId!;
            if (!string.IsNullOrWhiteSpace(prof?.PreferredEndpointId)) yield return prof!.PreferredEndpointId!;

            foreach (var id in KindDefaults(req.Kind, pol)) yield return id;
            foreach (var id in pol.FallbackOrder) yield return id;

            if (!localOnlyFlag && pol.AllowCloudFallback && !string.IsNullOrWhiteSpace(pol.DefaultCloudEndpointId))
                yield return pol.DefaultCloudEndpointId;
        }
    }

    public ModelRouteDecision Report(ModelRouteRequest request)
    {
        var decision = Decide(request);
        try
        {
            _bus?.Publish(new ModelRouteDecidedEvent(
                decision.Kind.ToString(), decision.EndpointId, decision.Availability.ToString(),
                decision.Reason, decision.FallbackUsed)
            {
                Source = "ModelRouter",
                CorrelationId = request?.CorrelationId,
                Severity = decision.IsSatisfied ? DomainEventSeverity.Info : DomainEventSeverity.Warning,
            });
        }
        catch { }
        try
        {
            if (_tasks is not null && request?.TaskId is { } tid && Guid.TryParse(tid, out var g))
                _tasks.AddSource(new AgentTaskId(g), new AgentTaskSource("model-route",
                    decision.IsSatisfied ? decision.EndpointId : "(unavailable)", Clip(decision.Reason, 160)));
        }
        catch { }
        return decision;
    }

    private static ModelCapability ImpliedCapabilities(ModelRouteKind kind) => kind switch
    {
        ModelRouteKind.Embedding => ModelCapability.Embeddings,
        ModelRouteKind.Vision => ModelCapability.Vision,
        ModelRouteKind.Audio => ModelCapability.AudioInput,
        _ => ModelCapability.Chat,
    };

    private static IEnumerable<string> KindDefaults(ModelRouteKind kind, ModelRoutePolicy p)
    {
        var local = p.DefaultLocalEndpointId;
        var small = p.SmallFastEndpointId;
        var hasSmall = !string.IsNullOrWhiteSpace(small);

        switch (kind)
        {
            case ModelRouteKind.Embedding:
                yield return p.EmbeddingEndpointId;
                yield break;

            case ModelRouteKind.AgentPlanning:
            case ModelRouteKind.ToolSynthesis:
                if (hasSmall && p.LatencyPreference == ModelLatencyPreference.Fast) yield return small;
                yield return ModelEndpointIds.AgenticLoop;
                if (hasSmall && p.LatencyPreference != ModelLatencyPreference.Fast) yield return small;
                yield return local;
                yield break;

            case ModelRouteKind.Summarization:
            case ModelRouteKind.MemoryExtraction:
            case ModelRouteKind.EmotionClassification:
                if (hasSmall && p.LatencyPreference != ModelLatencyPreference.Quality) yield return small;
                yield return local;
                if (hasSmall && p.LatencyPreference == ModelLatencyPreference.Quality) yield return small;
                yield break;

            default:
                yield return local;
                yield break;
        }
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
}

public sealed class ModelRouteAgenticBridge : IDisposable
{
    private readonly IDisposable? _subscription;
    public ModelRouteAgenticBridge(IModelRouter router, IDomainEventBus bus)
    {
        if (router is null || bus is null) return;
        _subscription = bus.Subscribe<AgentTaskStartedEvent>((evt, _) =>
        {
            try
            {
                if (string.Equals(evt.Kind, "AgenticSearch", StringComparison.OrdinalIgnoreCase))
                    router.Report(new ModelRouteRequest { Kind = ModelRouteKind.AgentPlanning, CorrelationId = evt.CorrelationId });
            }
            catch { }
            return System.Threading.Tasks.Task.CompletedTask;
        });
    }

    public void Dispose() { try { _subscription?.Dispose(); } catch { } }
}
