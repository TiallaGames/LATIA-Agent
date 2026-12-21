
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Configuration;

public sealed record SettingsApplicationPolicy
{
    public int MaxRecentResults { get; init; } = 40;
    public int MaxRecentErrors { get; init; } = 20;
}

public sealed class SettingsApplicationService : ISettingsApplicationService
{
    private readonly object _gate = new();
    private readonly SettingsApplicationPolicy _policy;
    private readonly Dictionary<string, SettingDescriptor> _descriptors;
    private readonly List<SettingDescriptor> _descriptorList;
    private readonly Dictionary<string, IRuntimeRebuildAdapter> _adaptersByKey;
    private readonly Func<bool>? _restart;
    private readonly IDomainEventBus? _bus;

    private readonly Dictionary<string, PendingRestartSetting> _pending = new(StringComparer.Ordinal);
    private readonly List<SettingApplyResult> _results = new();

    public event Action? Changed;

    public SettingsApplicationService(
        IReadOnlyList<SettingDescriptor> descriptors,
        IReadOnlyList<IRuntimeRebuildAdapter>? adapters = null,
        Func<bool>? restart = null,
        IDomainEventBus? bus = null,
        SettingsApplicationPolicy? policy = null)
    {
        _policy = policy ?? new SettingsApplicationPolicy();
        _descriptorList = (descriptors ?? Array.Empty<SettingDescriptor>()).ToList();
        _descriptors = _descriptorList
            .GroupBy(d => d.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _adaptersByKey = new Dictionary<string, IRuntimeRebuildAdapter>(StringComparer.Ordinal);
        foreach (var adapter in adapters ?? Array.Empty<IRuntimeRebuildAdapter>())
            foreach (var key in adapter.OwnedKeys)
                _adaptersByKey[key] = adapter;
        _restart = restart;
        _bus = bus;
    }

    public IReadOnlyList<SettingDescriptor> Descriptors => _descriptorList;

    public SettingDescriptor? Describe(string key) => _descriptors.TryGetValue(key, out var d) ? d : null;

    public bool CanSelfRestart => _restart is not null;

    public IReadOnlyList<PendingRestartSetting> Pending
    {
        get { lock (_gate) return _pending.Values.OrderBy(p => p.Key, StringComparer.Ordinal).ToList(); }
    }

    public IReadOnlyList<SettingApplyResult> RecentResults
    {
        get { lock (_gate) return _results.AsEnumerable().Reverse().ToList(); }
    }


    public SettingApplyPlan Plan(string key)
    {
        var d = Describe(key);
        if (d is null)
            return new SettingApplyPlan(key, SettingApplyBehavior.RestartRequired, Array.Empty<string>(),
                RequiresPersistFirst: true, HasImmediateRebuild: false, SecurityReview: false,
                WarningText: "", PlainLanguage: "This setting is not classified; assume a restart is needed.");

        var hasAdapter = d.Behavior == SettingApplyBehavior.RuntimeRebuild && _adaptersByKey.ContainsKey(key);
        return new SettingApplyPlan(
            d.Key, d.Behavior, d.AffectedServices,
            RequiresPersistFirst: d.Behavior != SettingApplyBehavior.HotReload,
            HasImmediateRebuild: hasAdapter,
            SecurityReview: d.SecurityReview,
            WarningText: d.WarningText,
            PlainLanguage: string.IsNullOrEmpty(d.PlainLanguage) ? SettingApplyBehaviorMap.PlainLabel(d.Behavior) : d.PlainLanguage);
    }


    public async Task<SettingApplyResult> ApplyAsync(string key, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var d = Describe(key);
        if (d is null)
            return Record(new SettingApplyResult(key, SettingApplyBehavior.RestartRequired,
                SettingApplyOutcome.UnknownKey, "not a classified setting", sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));

        if (d.Availability == SettingAvailability.FixedManaged)
            return Record(new SettingApplyResult(key, d.Behavior, SettingApplyOutcome.NotConfigurable,
                "fixed/managed setting — nothing to apply", sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));

        if (d.Validate is not null)
        {
            SettingValidationResult validation;
            try { validation = d.Validate() ?? SettingValidationResult.Pass(); }
            catch (Exception ex) { validation = SettingValidationResult.Fail("validation error: " + ex.GetType().Name); }
            if (!validation.Ok)
            {
                Publish(new SettingApplyValidationFailed(key) { Severity = DomainEventSeverity.Warning });
                return Record(new SettingApplyResult(key, d.Behavior, SettingApplyOutcome.ValidationFailed,
                    Clip(validation.Message, 160), sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));
            }
        }

        Publish(new SettingApplyPlanned(key, d.Behavior));

        switch (d.Behavior)
        {
            case SettingApplyBehavior.HotReload:
                Publish(new SettingAppliedHot(key));
                ClearPendingInternal(key, publish: false);
                return Record(new SettingApplyResult(key, d.Behavior, SettingApplyOutcome.AppliedHot,
                    d.SecurityReview ? "applied live (security review recommended)" : "applied live",
                    sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));

            case SettingApplyBehavior.RuntimeRebuild:
                return await RebuildAsync(d, sw, ct).ConfigureAwait(false);

            default:
                NotePending(key, CurrentSummary(d));
                return Record(new SettingApplyResult(key, d.Behavior, SettingApplyOutcome.PendingRestart,
                    "saved — restart required", sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));
        }
    }

    private async Task<SettingApplyResult> RebuildAsync(SettingDescriptor d, Stopwatch sw, CancellationToken ct)
    {
        if (!_adaptersByKey.TryGetValue(d.Key, out var adapter))
        {
            return Record(new SettingApplyResult(d.Key, d.Behavior, SettingApplyOutcome.RebuiltDeferred,
                "applies on the affected service's next use", sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow)
            { AffectedService = d.AffectedServices.FirstOrDefault() ?? "" });
        }

        Publish(new SettingRuntimeRebuildStarted(d.Key, adapter.Id));
        try
        {
            var note = await adapter.RebuildAsync(ct).ConfigureAwait(false);
            sw.Stop();
            Publish(new SettingRuntimeRebuildCompleted(d.Key, adapter.Id, sw.Elapsed.TotalMilliseconds));
            ClearPendingInternal(d.Key, publish: false);
            return Record(new SettingApplyResult(d.Key, d.Behavior, SettingApplyOutcome.Rebuilt,
                Clip(note, 160), sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow) { AffectedService = adapter.Id });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            Publish(new SettingApplyCancelled(d.Key));
            return Record(new SettingApplyResult(d.Key, d.Behavior, SettingApplyOutcome.Cancelled,
                "rebuild cancelled — previous instance kept", sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow)
            { AffectedService = adapter.Id });
        }
        catch (Exception ex)
        {
            sw.Stop();
            Publish(new SettingRuntimeRebuildFailed(d.Key, adapter.Id, ex.GetType().Name) { Severity = DomainEventSeverity.Warning });
            return Record(new SettingApplyResult(d.Key, d.Behavior, SettingApplyOutcome.RebuildFailedKeptPrevious,
                "rebuild failed (" + ex.GetType().Name + ") — previous settings still active",
                sw.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow) { AffectedService = adapter.Id });
        }
    }


    public void NotePending(string key, string savedValueSummary)
    {
        var d = Describe(key);
        if (d is null || d.Behavior != SettingApplyBehavior.RestartRequired) return;
        bool added;
        lock (_gate)
        {
            added = !_pending.ContainsKey(key);
            var since = added ? DateTimeOffset.UtcNow : _pending[key].SinceUtc;
            _pending[key] = new PendingRestartSetting(key, d.DisplayName, d.Behavior, Clip(savedValueSummary, 80), since);
        }
        if (added) Publish(new SettingRestartPending(key) { Severity = DomainEventSeverity.Warning });
        RaiseChanged();
    }

    public bool ClearPending(string key) => ClearPendingInternal(key, publish: true);

    private bool ClearPendingInternal(string key, bool publish)
    {
        bool removed;
        lock (_gate) removed = _pending.Remove(key);
        if (removed)
        {
            if (publish) Publish(new SettingRestartPendingCleared(key));
            RaiseChanged();
        }
        return removed;
    }


    public bool RequestRestart()
    {
        if (_restart is null) return false;
        Publish(new AppSelfRestartRequested { Severity = DomainEventSeverity.Warning });
        try { return _restart(); } catch { return false; }
    }

    public SettingsApplicationDiagnostics Diagnostics()
    {
        List<PendingRestartSetting> pending;
        List<SettingApplyResult> results;
        lock (_gate)
        {
            pending = _pending.Values.OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
            results = _results.AsEnumerable().Reverse().ToList();
        }
        var pendingKeys = pending.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        var values = new List<SettingValueRow>();
        foreach (var d in _descriptorList)
        {
            var summary = SafeSummary(d);
            values.Add(new SettingValueRow(d.Key, d.Behavior.ToString(), summary, pendingKeys.Contains(d.Key)));
        }

        var errors = results.Where(r => r.IsError)
            .Take(_policy.MaxRecentErrors)
            .Select(r => $"{r.Key}: {r.Outcome} — {r.RedactedNote}")
            .ToList();

        return new SettingsApplicationDiagnostics(
            DescriptorCount: _descriptorList.Count,
            HotReloadCount: _descriptorList.Count(d => d.Behavior == SettingApplyBehavior.HotReload),
            RuntimeRebuildCount: _descriptorList.Count(d => d.Behavior == SettingApplyBehavior.RuntimeRebuild),
            RestartRequiredCount: _descriptorList.Count(d => d.Behavior == SettingApplyBehavior.RestartRequired),
            Values: values,
            Pending: pending,
            RecentResults: results,
            RecentErrors: errors,
            CanSelfRestart: CanSelfRestart,
            GeneratedUtc: DateTimeOffset.UtcNow);
    }


    private SettingApplyResult Record(SettingApplyResult result)
    {
        lock (_gate)
        {
            _results.Add(result);
            while (_results.Count > _policy.MaxRecentResults) _results.RemoveAt(0);
        }
        RaiseChanged();
        return result;
    }

    private static string CurrentSummary(SettingDescriptor d) => SafeSummary(d);

    private static string SafeSummary(SettingDescriptor d)
    {
        if (d.CurrentValueSummary is null) return d.IsSecret ? "(secret)" : "(n/a)";
        try { return Clip(d.CurrentValueSummary() ?? "", 80); } catch { return "(unavailable)"; }
    }

    private static string Clip(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max] + "…";

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "SettingsApply" }); } catch { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
