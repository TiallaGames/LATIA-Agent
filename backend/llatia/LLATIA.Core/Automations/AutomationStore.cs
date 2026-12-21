
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Automations;

public sealed class AutomationStore
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    private readonly string _path;

    public AutomationStore(string path) => _path = path ?? throw new ArgumentNullException(nameof(path));

    public void EnsureSeeded()
    {
        try
        {
            if (File.Exists(_path)) return;
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Save(new[] { AutomationPresets.HealthCheck(), AutomationPresets.DailyMemoryCuration() });
        }
        catch {                                                   }
    }

    public IReadOnlyList<AutomationDefinition> Load(out IReadOnlyList<string> errors)
    {
        var errs = new List<string>();
        errors = errs;
        if (!File.Exists(_path)) return Array.Empty<AutomationDefinition>();

        AutomationFileDto? file;
        try { file = JsonSerializer.Deserialize<AutomationFileDto>(File.ReadAllText(_path), ReadOpts); }
        catch (Exception ex) { errs.Add($"automations.json is invalid: {ex.Message}"); return Array.Empty<AutomationDefinition>(); }

        var list = new List<AutomationDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in file?.Automations ?? new List<AutomationDto>())
        {
            var id = AutomationId.From(dto.Id);
            if (id.IsEmpty || !seen.Add(id.Value)) { errs.Add($"Skipped an automation with a missing/duplicate id."); continue; }
            try { list.Add(FromDto(id, dto)); }
            catch (Exception ex) { errs.Add($"Automation '{id}' is invalid: {ex.Message}"); }
        }
        return list;
    }

    public void Save(IReadOnlyList<AutomationDefinition> definitions)
        => TrySave(definitions);

    public bool TrySave(IReadOnlyList<AutomationDefinition> definitions)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var file = new AutomationFileDto { Automations = definitions.Select(ToDto).ToList() };
            File.WriteAllText(_path, JsonSerializer.Serialize(file, WriteOpts), new UTF8Encoding(false));
            return true;
        }
        catch { return false; }
    }

    private static AutomationDefinition FromDto(AutomationId id, AutomationDto d)
    {
        Enum.TryParse<AutomationStatus>(d.Status ?? "", true, out var status);
        Enum.TryParse<AutomationApprovalPolicy>(d.ApprovalPolicy ?? "", true, out var policy);
        var s = d.Schedule ?? new ScheduleDto();
        Enum.TryParse<AutomationScheduleType>(s.Type ?? "", true, out var stype);
        var a = d.Action ?? new ActionDto();
        Enum.TryParse<AutomationTarget>(a.Target ?? "", true, out var target);

        var days = new List<DayOfWeek>();
        foreach (var dn in s.DaysOfWeek ?? new List<string>())
            if (Enum.TryParse<DayOfWeek>(dn, true, out var dow) && !days.Contains(dow)) days.Add(dow);

        return new AutomationDefinition
        {
            Id = id,
            Name = d.Name ?? id.Value,
            Description = d.Description ?? "",
            Status = status,
            ApprovalPolicy = policy,
            AllowOverlap = d.AllowOverlap,
            LastRunUtc = d.LastRunUtc,
            NextRunUtc = d.NextRunUtc,
            LastStatusSummary = d.LastStatusSummary,
            ConfigurationBlockReason = d.ConfigurationBlockReason,
            ConfigurationBlockFingerprint = d.ConfigurationBlockFingerprint,
            Monitor = FromMonitorDto(d.Monitor),
            MonitorState = FromMonitorStateDto(d.MonitorState),
            CreatedUtc = d.CreatedUtc ?? DateTimeOffset.UtcNow,
            Schedule = new AutomationSchedule
            {
                Type = stype,
                RunAt = s.RunAt,
                IntervalMinutes = s.IntervalMinutes ?? 60,
                DailyHour = s.DailyHour ?? 9,
                DailyMinute = s.DailyMinute ?? 0,
                DaysOfWeek = days,
                RunMissedOnStartup = s.RunMissedOnStartup,
            },
            Action = new AutomationAction
            {
                Target = target,
                SubagentId = a.SubagentId,
                Prompt = a.Prompt,
                SkillId = a.SkillId,
                ConnectorId = a.ConnectorId,
                ThreadId = a.ThreadId,
            },
        };
    }

    private static AutomationDto ToDto(AutomationDefinition def) => new()
    {
        Id = def.Id.Value,
        Name = def.Name,
        Description = def.Description,
        Status = def.Status.ToString(),
        ApprovalPolicy = def.ApprovalPolicy.ToString(),
        AllowOverlap = def.AllowOverlap,
        LastRunUtc = def.LastRunUtc,
        NextRunUtc = def.NextRunUtc,
        LastStatusSummary = def.LastStatusSummary,
        ConfigurationBlockReason = def.ConfigurationBlockReason,
        ConfigurationBlockFingerprint = def.ConfigurationBlockFingerprint,
        Monitor = ToMonitorDto(def.Monitor),
        MonitorState = ToMonitorStateDto(def.MonitorState),
        CreatedUtc = def.CreatedUtc,
        Schedule = new ScheduleDto
        {
            Type = def.Schedule.Type.ToString(),
            RunAt = def.Schedule.RunAt,
            IntervalMinutes = def.Schedule.IntervalMinutes,
            DailyHour = def.Schedule.DailyHour,
            DailyMinute = def.Schedule.DailyMinute,
            DaysOfWeek = def.Schedule.DaysOfWeek.Select(d => d.ToString()).ToList(),
            RunMissedOnStartup = def.Schedule.RunMissedOnStartup,
        },
        Action = new ActionDto
        {
            Target = def.Action.Target.ToString(),
            SubagentId = def.Action.SubagentId,
            Prompt = def.Action.Prompt,
            SkillId = def.Action.SkillId,
            ConnectorId = def.Action.ConnectorId,
            ThreadId = def.Action.ThreadId,
        },
    };

    private static AutomationMonitorDefinition? FromMonitorDto(MonitorDto? monitor)
    {
        if (monitor is null) return null;
        Enum.TryParse<AutomationMonitorSourceKind>(monitor.SourceKind ?? "", true, out var sourceKind);
        return new AutomationMonitorDefinition
        {
            SourceKind = sourceKind,
            Source = Clip(monitor.Source ?? "", AutomationMonitorLimits.MaximumSourceCharacters),
            MaximumBytes = Math.Clamp(
                monitor.MaximumBytes ?? AutomationMonitorLimits.DefaultMaximumBytes,
                1,
                AutomationMonitorLimits.AbsoluteMaximumBytes),
            TimeoutSeconds = Math.Clamp(
                monitor.TimeoutSeconds ?? AutomationMonitorLimits.DefaultTimeoutSeconds,
                1,
                AutomationMonitorLimits.MaximumTimeoutSeconds),
        };
    }

    private static AutomationMonitorState? FromMonitorStateDto(MonitorStateDto? state)
    {
        if (state is null) return null;
        var snapshot = state.BoundedSnapshot ?? "";
        var snapshotExceededLimit = snapshot.Length
            > AutomationMonitorLimits.MaximumSnapshotCharacters;
        return new AutomationMonitorState
        {
            SourceFingerprint = Clip(state.SourceFingerprint ?? "", 128),
            LastContentHash = Clip(state.LastContentHash ?? "", 128),
            BoundedSnapshot = Clip(
                snapshot,
                AutomationMonitorLimits.MaximumSnapshotCharacters),
            SnapshotTruncated = state.SnapshotTruncated || snapshotExceededLimit,
            LastChangedUtc = state.LastChangedUtc ?? DateTimeOffset.MinValue,
        };
    }

    private static MonitorDto? ToMonitorDto(AutomationMonitorDefinition? monitor)
        => monitor is null ? null : new MonitorDto
        {
            SourceKind = monitor.SourceKind.ToString(),
            Source = Clip(monitor.Source, AutomationMonitorLimits.MaximumSourceCharacters),
            MaximumBytes = monitor.ResolvedMaximumBytes,
            TimeoutSeconds = monitor.ResolvedTimeoutSeconds,
        };

    private static MonitorStateDto? ToMonitorStateDto(AutomationMonitorState? state)
        => state is null ? null : new MonitorStateDto
        {
            SourceFingerprint = Clip(state.SourceFingerprint, 128),
            LastContentHash = Clip(state.LastContentHash, 128),
            BoundedSnapshot = Clip(
                state.BoundedSnapshot,
                AutomationMonitorLimits.MaximumSnapshotCharacters),
            SnapshotTruncated = state.SnapshotTruncated,
            LastChangedUtc = state.LastChangedUtc,
        };

    private static string Clip(string value, int maximum)
        => value.Length <= maximum ? value : value[..maximum];

    private sealed class AutomationFileDto { public List<AutomationDto> Automations { get; set; } = new(); }

    private sealed class AutomationDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Status { get; set; }
        public string? ApprovalPolicy { get; set; }
        public bool AllowOverlap { get; set; }
        public DateTimeOffset? LastRunUtc { get; set; }
        public DateTimeOffset? NextRunUtc { get; set; }
        public string? LastStatusSummary { get; set; }
        public string? ConfigurationBlockReason { get; set; }
        public string? ConfigurationBlockFingerprint { get; set; }
        public MonitorDto? Monitor { get; set; }
        public MonitorStateDto? MonitorState { get; set; }
        public DateTimeOffset? CreatedUtc { get; set; }
        public ScheduleDto? Schedule { get; set; }
        public ActionDto? Action { get; set; }
    }

    private sealed class ScheduleDto
    {
        public string? Type { get; set; }
        public DateTimeOffset? RunAt { get; set; }
        public int? IntervalMinutes { get; set; }
        public int? DailyHour { get; set; }
        public int? DailyMinute { get; set; }
        public List<string>? DaysOfWeek { get; set; }
        public bool RunMissedOnStartup { get; set; }
    }

    private sealed class ActionDto
    {
        public string? Target { get; set; }
        public string? SubagentId { get; set; }
        public string? Prompt { get; set; }
        public string? SkillId { get; set; }
        public string? ConnectorId { get; set; }
        public string? ThreadId { get; set; }
    }

    private sealed class MonitorDto
    {
        public string? SourceKind { get; set; }
        public string? Source { get; set; }
        public int? MaximumBytes { get; set; }
        public int? TimeoutSeconds { get; set; }
    }

    private sealed class MonitorStateDto
    {
        public string? SourceFingerprint { get; set; }
        public string? LastContentHash { get; set; }
        public string? BoundedSnapshot { get; set; }
        public bool SnapshotTruncated { get; set; }
        public DateTimeOffset? LastChangedUtc { get; set; }
    }
}
