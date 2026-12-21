
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Security;

namespace LLATIA.Agent.Cron;

public sealed class CronStore
{
    private const int FireErrorDetailLimit = 500;
    private const string InterruptedRunError =
        "The previous scheduler stopped before this run reached a durable terminal state; whether side effects occurred is unknown.";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ICronClock _clock;
    private readonly SemaphoreSlim _lock;

    public CronStore(string cronDirectory, ICronClock? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cronDirectory);
        CronDirectory = Path.GetFullPath(cronDirectory);
        JobsPath = Path.Combine(CronDirectory, "jobs.json");
        OutputDirectory = Path.Combine(CronDirectory, "output");
        TickLockPath = Path.Combine(CronDirectory, ".tick.lock");
        _clock = clock ?? new SystemCronClock();
        _lock = PathLocks.GetOrAdd(JobsPath, static _ => new SemaphoreSlim(1, 1));
    }

    public string CronDirectory { get; }

    public string JobsPath { get; }

    public string OutputDirectory { get; }

    public string TickLockPath { get; }

    public async Task<IReadOnlyList<CronJob>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false))
                .Jobs
                .OrderBy(job => job.NextRunAt)
                .ThenBy(job => job.Id, StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<CronJob?> GetAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var jobs = await ListAsync(cancellationToken).ConfigureAwait(false);
        return jobs.FirstOrDefault(job => string.Equals(job.Id, id, StringComparison.Ordinal));
    }

    public async Task<CronJob> CreateAsync(
        CronJobCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxRuns is <= 0) throw new ArgumentOutOfRangeException(nameof(request.MaxRuns));
        ValidatePrompt(request.Prompt);
        var schedule = CronScheduleParser.Parse(request.Schedule, _clock);
        var now = _clock.UtcNow;
        ValidateSchedulableOneShot(schedule, now);
        var workdir = NormalizeWorkdir(request.Workdir);
        if (request.NoAgent && string.IsNullOrWhiteSpace(request.Script))
        {
            throw new ArgumentException("no_agent jobs require a script.", nameof(request));
        }

        var origin = request.Origin?.DeepClone() as System.Text.Json.Nodes.JsonObject;
        var job = new CronJob
        {
            Id = NewId(),
            Name = string.IsNullOrWhiteSpace(request.Name) ? "Scheduled task" : request.Name.Trim(),
            Prompt = request.Prompt.Trim(),
            Schedule = schedule,
            Enabled = request.Enabled,
            EndAt = request.EndAt,
            NextRunAt = CronScheduleParser.FirstRun(schedule, _clock),
            Deliver = string.IsNullOrWhiteSpace(request.Deliver) ? "local" : request.Deliver.Trim(),
            Skills = CleanList(request.Skills),
            Skill = NullIfWhiteSpace(request.Skill),
            Model = NullIfWhiteSpace(request.Model),
            Provider = NullIfWhiteSpace(request.Provider),
            BaseUrl = NullIfWhiteSpace(request.BaseUrl),
            Script = NullIfWhiteSpace(request.Script),
            NoAgent = request.NoAgent,
            ContextFrom = NullIfWhiteSpace(request.ContextFrom),
            Origin = origin,
            EnabledToolsets = CleanList(request.EnabledToolsets),
            Workdir = workdir,
            Profile = NullIfWhiteSpace(request.Profile),
            State = request.Enabled ? "scheduled" : "disabled",
            Repeat = schedule.Kind == "once" ? new CronRepeat { Times = 1 } : new CronRepeat { Times = request.MaxRuns },
            CreatedAt = now,
            UpdatedAt = now,
        };

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            jobs.Add(job);
            await WriteDocumentCoreAsync(jobs, now, cancellationToken).ConfigureAwait(false);
            return job;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<CronJob> UpdateAsync(
        string id,
        CronJobPatch patch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(patch);
        if (patch.MaxRuns is <= 0) throw new ArgumentOutOfRangeException(nameof(patch.MaxRuns));
        if (patch.Prompt is not null)
        {
            ValidatePrompt(patch.Prompt);
        }

        var workdir = patch.Workdir is null ? null : NormalizeWorkdir(patch.Workdir);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var index = jobs.FindIndex(job => string.Equals(job.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Cron job '{id}' was not found.");
            }

            var current = jobs[index];
            var schedule = patch.Schedule is null
                ? current.Schedule
                : CronScheduleParser.Parse(patch.Schedule, _clock);
            var changedSchedule = patch.Schedule is not null;
            var terminalOneShot = IsTerminalOneShot(current);
            if (terminalOneShot && (changedSchedule || patch.Enabled == true))
            {
                throw new CronTerminalJobException(
                    $"Cron job '{current.Name}' is a one-shot in state '{current.State}'. Use rearm with a new one-shot schedule.");
            }
            if (changedSchedule)
            {
                ValidateSchedulableOneShot(schedule, _clock.UtcNow);
            }
            var enabled = patch.Enabled ?? current.Enabled;
            var updated = current with
            {
                Name = patch.Name is null
                    ? current.Name
                    : (string.IsNullOrWhiteSpace(patch.Name) ? current.Name : patch.Name.Trim()),
                Prompt = patch.Prompt is null ? current.Prompt : patch.Prompt.Trim(),
                Schedule = schedule,
                Deliver = patch.Deliver is null
                    ? current.Deliver
                    : (string.IsNullOrWhiteSpace(patch.Deliver) ? "local" : patch.Deliver.Trim()),
                Enabled = enabled,
                EndAt = patch.ClearEndAt ? null : patch.EndAt ?? current.EndAt,
                Origin = patch.Origin?.DeepClone() as System.Text.Json.Nodes.JsonObject ?? current.Origin,
                Repeat = schedule.Kind == "once" ? new CronRepeat {Times=1,Completed=current.Repeat?.Completed??0}
                    : new CronRepeat {Times=patch.ClearMaxRuns?null:patch.MaxRuns??current.Repeat?.Times,Completed=current.Repeat?.Completed??0},
                NextRunAt = terminalOneShot || !enabled
                    ? current.NextRunAt
                    : changedSchedule || current.NextRunAt is null
                        ? CronScheduleParser.FirstRun(schedule, _clock)
                        : current.NextRunAt,
                Workdir = patch.Workdir is null ? current.Workdir : workdir,
                Skills = patch.Skills is null ? current.Skills : CleanList(patch.Skills),
                EnabledToolsets = patch.EnabledToolsets is null
                    ? current.EnabledToolsets
                    : CleanList(patch.EnabledToolsets),
                State = string.Equals(current.State, "running", StringComparison.Ordinal) ? current.State : terminalOneShot
                    ? current.State
                    : enabled ? "scheduled" : "disabled",
                UpdatedAt = _clock.UtcNow,
            };
            jobs[index] = updated;
            await WriteDocumentCoreAsync(jobs, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<CronJob> TriggerAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var index = jobs.FindIndex(job => string.Equals(job.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Cron job '{id}' was not found.");
            }

            if (IsTerminalOneShot(jobs[index]))
            {
                throw new CronTerminalJobException(
                    $"Cron job '{jobs[index].Name}' is a one-shot in state '{jobs[index].State}'. Use rearm with a new one-shot schedule.");
            }
            if (jobs[index].State == "running") throw new InvalidOperationException("The cron job is already running.");
            if (jobs[index].EndAt <= _clock.UtcNow || jobs[index].Repeat is {Times:int maximum} repeat && repeat.Completed >= maximum)
                throw new CronTerminalJobException("The cron job has reached its end date or run limit.");

            var triggered = jobs[index] with
            {
                Enabled = true,
                NextRunAt = _clock.UtcNow,
                State = "scheduled",
                UpdatedAt = _clock.UtcNow,
            };
            jobs[index] = triggered;
            await WriteDocumentCoreAsync(jobs, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return triggered;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var index = jobs.FindIndex(job => string.Equals(job.Id, id, StringComparison.Ordinal));
            if (index < 0) return false;
            if (jobs[index].State == "running") throw new InvalidOperationException("Wait for the running cron job to settle before deleting it.");
            jobs.RemoveAt(index);
            await WriteDocumentCoreAsync(jobs, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _lock.Release(); }
    }

    public async Task<CronJob> RearmOneShotAsync(
        string id,
        string scheduleText,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleText);
        var schedule = CronScheduleParser.Parse(scheduleText, _clock);
        if (!string.Equals(schedule.Kind, "once", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "rearm requires a one-shot relative duration or ISO-8601 timestamp.",
                nameof(scheduleText));
        }

        var now = _clock.UtcNow;
        ValidateSchedulableOneShot(schedule, now);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var index = jobs.FindIndex(job => string.Equals(job.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Cron job '{id}' was not found.");
            }
            if (!string.Equals(jobs[index].Schedule.Kind, "once", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Recurring jobs cannot be rearmed; use trigger or update instead.",
                    nameof(id));
            }
            if (string.Equals(jobs[index].State, "running", StringComparison.Ordinal))
            {
                throw new CronTerminalJobException(
                    $"Cron job '{jobs[index].Name}' is still running and cannot be rearmed.");
            }

            var rearmed = jobs[index] with
            {
                Schedule = schedule,
                Enabled = true,
                NextRunAt = CronScheduleParser.FirstRun(schedule, _clock),
                State = "scheduled",
                Repeat = new CronRepeat { Times = 1, Completed = 0 },
                LastError = null,
                UpdatedAt = now,
            };
            jobs[index] = rearmed;
            await WriteDocumentCoreAsync(jobs, now, cancellationToken).ConfigureAwait(false);
            return rearmed;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<CronJob>> ClaimDueAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var due = new List<CronJob>();
            var changed = false;
            for (var index = 0; index < jobs.Count; index++)
            {
                var job = jobs[index];

                if (IsRecoverableRecurringScheduleError(job))
                {
                    var recoveredNext = TryGetNextRecurringRun(
                        job.Schedule,
                        now,
                        out var recoveryError);
                    if (recoveredNext is null)
                    {
                        if (!string.Equals(job.LastError, recoveryError, StringComparison.Ordinal))
                        {
                            jobs[index] = job with
                            {
                                LastError = recoveryError,
                                UpdatedAt = now,
                            };
                            changed = true;
                        }

                        continue;
                    }

                    job = job with
                    {
                        NextRunAt = recoveredNext,
                        State = "scheduled",
                        UpdatedAt = now,
                    };
                    jobs[index] = job;
                    changed = true;
                }

                if (job.Enabled && (job.EndAt <= now || job.Repeat is {Times:int limit} completed && completed.Completed >= limit))
                {
                    jobs[index]=job with {Enabled=false,NextRunAt=null,State="completed",UpdatedAt=now};changed=true;continue;
                }
                if (!job.Enabled || job.NextRunAt is null || job.NextRunAt > now)
                {
                    continue;
                }

                if (string.Equals(job.Schedule.Kind, "once", StringComparison.Ordinal)
                    && now - job.NextRunAt.Value > CronScheduleParser.OneShotGrace)
                {
                    var missedFireDetail =
                        $"One-shot run was skipped after exceeding the {CronScheduleParser.OneShotGrace.TotalSeconds:0}-second grace window.";
                    jobs[index] = job with
                    {
                        Enabled = false,
                        NextRunAt = null,
                        State = "missed",
                        LastStatus = "missed",
                        LastError = missedFireDetail,
                        LastFireError = NewFireError(now, missedFireDetail),
                        UpdatedAt = now,
                    };
                    changed = true;
                    continue;
                }

                var repeatLimitReached = job.Repeat?.Times is int times
                    && job.Repeat.Completed + 1 >= times;
                var recurring = IsRecurring(job);
                DateTimeOffset? next = null;
                string? scheduleError = null;
                if (!repeatLimitReached)
                {
                    next = recurring
                        ? TryGetNextRecurringRun(
                            job.Schedule,
                            job.NextRunAt.Value,
                            out scheduleError)
                        : CronScheduleParser.NextRun(
                            job.Schedule,
                            job.NextRunAt.Value,
                            hasRun: true,
                            _clock.TimeZone);
                }
                var needsScheduleRecovery = recurring
                                            && !repeatLimitReached
                                            && next is null;
                var claimed = job with
                {
                    Enabled = !repeatLimitReached && (next is not null || recurring),
                    NextRunAt = repeatLimitReached ? null : next,
                    LastRunAt = now,
                    LastError = needsScheduleRecovery ? scheduleError : job.LastError,
                    State = "running",
                    UpdatedAt = now,
                };
                jobs[index] = claimed;
                due.Add(claimed);
                changed = true;
            }

            if (changed)
            {
                await WriteDocumentCoreAsync(jobs, now, cancellationToken).ConfigureAwait(false);
            }

            return due;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task CompleteRunAsync(
        string id,
        bool succeeded,
        string? error,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var index = jobs.FindIndex(job => string.Equals(job.Id, id, StringComparison.Ordinal));
            if (index < 0)
            {
                return;
            }

            var current = jobs[index];
            if (!string.Equals(current.State, "running", StringComparison.Ordinal))
            {
                return;
            }

            var repeat = current.Repeat is null
                ? null
                : current.Repeat with { Completed = current.Repeat.Completed + 1 };
            var needsScheduleRecovery = NeedsRecurringScheduleRecovery(current);
            var executionError = succeeded
                ? null
                : NullIfWhiteSpace(error) ?? "Cron execution failed.";
            jobs[index] = current with
            {
                Repeat = repeat,
                LastStatus = succeeded ? "success" : "failed",
                LastError = needsScheduleRecovery
                    ? JoinErrors(current.LastError, executionError)
                    : executionError,
                LastFireError = succeeded ? null : current.LastFireError,
                State = needsScheduleRecovery
                    ? "error"
                    : current.Enabled && current.NextRunAt is not null
                        ? "scheduled"
                        : (succeeded ? "completed" : "failed"),
                UpdatedAt = _clock.UtcNow,
            };
            await WriteDocumentCoreAsync(jobs, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<CronStoreDocument> ReadDocumentCoreAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(JobsPath))
        {
            return new CronStoreDocument { UpdatedAt = _clock.UtcNow };
        }

        var json = await File.ReadAllTextAsync(
            JobsPath,
            Encoding.UTF8,
            cancellationToken).ConfigureAwait(false);
        if (json.Length == 0)
        {
            return new CronStoreDocument { UpdatedAt = _clock.UtcNow };
        }

        var root = JsonNode.Parse(json)
            ?? throw new JsonException("Cron job store contains no JSON value.");
        if (root is JsonObject canonical
            && canonical["jobs"] is JsonArray)
        {
            var document = canonical.Deserialize<CronStoreDocument>(JsonOptions);
            return document is null
                ? new CronStoreDocument { UpdatedAt = _clock.UtcNow }
                : document with { Jobs = NormalizeStoredJobs(document.Jobs) };
        }

        if (!TryReadLegacyJobs(root, out var migrated))
        {
            throw new JsonException(
                "Cron job store must contain a 'jobs' array or a legacy id-keyed job map.");
        }

        var migratedAt = _clock.UtcNow;
        await WriteDocumentCoreAsync(migrated, migratedAt, cancellationToken).ConfigureAwait(false);
        return new CronStoreDocument { Jobs = migrated, UpdatedAt = migratedAt };
    }

    private IReadOnlyList<CronJob> NormalizeStoredJobs(IReadOnlyList<CronJob>? jobs)
    {
        if (jobs is null || jobs.Count == 0)
        {
            return Array.Empty<CronJob>();
        }

        var normalized = new List<CronJob>(jobs.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (job is null
                || string.IsNullOrWhiteSpace(job.Id)
                || string.IsNullOrWhiteSpace(job.Prompt)
                || job.Schedule is null
                || string.IsNullOrWhiteSpace(job.Schedule.Kind)
                || !ids.Add(job.Id))
            {
                continue;
            }

            try
            {
                if (job.Schedule.Kind is not ("once" or "interval" or "cron")
                    || job.Schedule.Kind == "once" && job.Schedule.RunAt is null)
                {
                    continue;
                }

                _ = CronScheduleParser.NextRun(
                    job.Schedule,
                    _clock.UtcNow,
                    hasRun: false,
                    _clock.TimeZone);
            }
            catch (Exception exception) when (
                exception is ArgumentException
                    or FormatException
                    or InvalidOperationException
                    or OverflowException)
            {
                continue;
            }

            normalized.Add(job with
            {
                Name = string.IsNullOrWhiteSpace(job.Name) ? "Scheduled task" : job.Name,
                Skills = job.Skills ?? Array.Empty<string>(),
                EnabledToolsets = job.EnabledToolsets ?? Array.Empty<string>(),
                LastFireError = job.LastFireError is { Detail: { } detail }
                                && !string.IsNullOrWhiteSpace(detail)
                    ? NewFireError(job.LastFireError.At, detail)
                    : null,
            });
        }

        return normalized;
    }

    private async Task WriteDocumentCoreAsync(
        IReadOnlyList<CronJob> jobs,
        DateTimeOffset updatedAt,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(CronDirectory);
        var temporary = JobsPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16_384,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    new CronStoreDocument { Jobs = jobs, UpdatedAt = updatedAt },
                    JsonOptions,
                    cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary, JobsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static void ValidatePrompt(string prompt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var findings = PromptThreatScanner.Scan(prompt, PromptThreatScope.Strict);
        if (findings.Count > 0)
        {
            throw new CronPromptRejectedException(findings);
        }
    }

    private static void ValidateSchedulableOneShot(CronSchedule schedule, DateTimeOffset now)
    {
        if (string.Equals(schedule.Kind, "once", StringComparison.Ordinal)
            && schedule.RunAt is { } runAt
            && now - runAt > CronScheduleParser.OneShotGrace)
        {
            throw new ArgumentException(
                $"One-shot schedule is more than {CronScheduleParser.OneShotGrace.TotalSeconds:0} seconds in the past and will not be run.");
        }
    }

    public async Task<int> ReleaseUnstartedRunsAsync(
        IReadOnlyList<CronJob> claims,
        DateTimeOffset retryAt,
        CancellationToken cancellationToken = default,
        string? fireError = null)
    {
        ArgumentNullException.ThrowIfNull(claims);
        var expected = claims
            .Where(job => !string.IsNullOrWhiteSpace(job.Id) && job.LastRunAt is not null)
            .GroupBy(job => job.Id, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Last().LastRunAt!.Value,
                StringComparer.Ordinal);
        if (expected.Count == 0)
        {
            return 0;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var changed = 0;
            for (var index = 0; index < jobs.Count; index++)
            {
                var current = jobs[index];
                if (!expected.TryGetValue(current.Id, out var claimedAt)
                    || !string.Equals(current.State, "running", StringComparison.Ordinal)
                    || current.LastRunAt != claimedAt)
                {
                    continue;
                }

                jobs[index] = current with
                {
                    Enabled = true,
                    NextRunAt = retryAt,
                    State = "scheduled",
                    LastFireError = string.IsNullOrWhiteSpace(fireError)
                        ? current.LastFireError
                        : NewFireError(retryAt, fireError),
                    UpdatedAt = retryAt,
                };
                changed++;
            }

            if (changed == 0)
            {
                return 0;
            }

            await WriteDocumentCoreAsync(jobs, retryAt, cancellationToken).ConfigureAwait(false);
            return changed;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> ReconcileInterruptedRunsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var document = await ReadDocumentCoreAsync(cancellationToken).ConfigureAwait(false);
            var jobs = document.Jobs.ToList();
            var changed = 0;
            for (var index = 0; index < jobs.Count; index++)
            {
                var current = jobs[index];
                if (!string.Equals(current.State, "running", StringComparison.Ordinal))
                {
                    continue;
                }

                var repeat = current.Repeat is null
                    ? null
                    : current.Repeat with { Completed = current.Repeat.Completed + 1 };
                var repeatLimitReached = repeat is { Times: int times }
                    && repeat.Completed >= times;
                var recurring = IsRecurring(current);
                DateTimeOffset? next = null;
                string? scheduleError = null;
                if (recurring && !repeatLimitReached)
                {
                    next = current.NextRunAt;
                    if (next is null || next <= now)
                    {
                        next = TryGetNextRecurringRun(current.Schedule, now, out scheduleError);
                    }
                }

                var canContinue = recurring && !repeatLimitReached;
                jobs[index] = current with
                {
                    Repeat = repeat,
                    Enabled = canContinue,
                    NextRunAt = canContinue ? next : null,
                    LastStatus = "unknown",
                    LastError = JoinErrors(current.LastError, JoinErrors(
                        InterruptedRunError,
                        scheduleError)),
                    State = canContinue
                        ? next is null ? "error" : "scheduled"
                        : "failed",
                    UpdatedAt = now,
                };
                changed++;
            }

            if (changed > 0)
            {
                await WriteDocumentCoreAsync(jobs, now, cancellationToken).ConfigureAwait(false);
            }

            return changed;
        }
        finally
        {
            _lock.Release();
        }
    }

    private DateTimeOffset? TryGetNextRecurringRun(
        CronSchedule schedule,
        DateTimeOffset from,
        out string? error)
    {
        try
        {
            var next = CronScheduleParser.NextRun(
                schedule,
                from,
                hasRun: true,
                _clock.TimeZone);
            error = next is null && IsRecurring(schedule)
                ? "Recurring schedule produced no future occurrence. It will be retried on a later scheduler tick."
                : null;
            return next;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            error =
                $"Could not compute the next recurring occurrence ({exception.GetType().Name}). It will be retried on a later scheduler tick.";
            return null;
        }
    }

    private static bool IsRecoverableRecurringScheduleError(CronJob job)
        => string.Equals(job.State, "error", StringComparison.Ordinal)
           && NeedsRecurringScheduleRecovery(job);

    private static bool NeedsRecurringScheduleRecovery(CronJob job)
        => job.Enabled
           && job.NextRunAt is null
           && IsRecurring(job)
           && !(job.Repeat?.Times is int times && job.Repeat.Completed >= times);

    private static bool IsRecurring(CronJob job) => IsRecurring(job.Schedule);

    private static bool IsRecurring(CronSchedule schedule)
        => schedule.Kind is "cron" or "interval";

    private static string? JoinErrors(string? scheduleError, string? executionError)
    {
        if (string.IsNullOrWhiteSpace(scheduleError))
        {
            return executionError;
        }

        if (string.IsNullOrWhiteSpace(executionError))
        {
            return scheduleError;
        }

        return scheduleError + " " + executionError;
    }

    private static CronFireError NewFireError(DateTimeOffset at, string detail)
    {
        var normalized = detail.Trim();
        if (normalized.Length > FireErrorDetailLimit)
        {
            normalized = normalized[..FireErrorDetailLimit];
        }

        return new CronFireError
        {
            At = at,
            Detail = normalized,
        };
    }

    private static bool IsTerminalOneShot(CronJob job)
    {
        if (!string.Equals(job.Schedule.Kind, "once", StringComparison.Ordinal))
        {
            return false;
        }

        return job.State is "completed" or "failed" or "missed" or "running"
               || job.Repeat?.Times is int times && job.Repeat.Completed >= times
               || (!job.Enabled && job.NextRunAt is null && job.LastRunAt is not null);
    }

    private static bool TryReadLegacyJobs(JsonNode root, out IReadOnlyList<CronJob> jobs)
    {
        IEnumerable<KeyValuePair<string, JsonNode?>> candidates;
        switch (root)
        {
            case JsonArray array:
                candidates = array.Select((node, index) =>
                    new KeyValuePair<string, JsonNode?>(string.Empty, node));
                break;
            case JsonObject wrapper when wrapper["jobs"] is JsonObject map:
                candidates = map;
                break;
            case JsonObject map when !map.ContainsKey("jobs"):
                candidates = map;
                break;
            default:
                jobs = Array.Empty<CronJob>();
                return false;
        }

        var parsed = new List<CronJob>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in candidates)
        {
            if (pair.Value is not JsonObject source)
            {
                continue;
            }

            var normalized = source.DeepClone().AsObject();
            var existingId = normalized["id"] is JsonValue idValue
                             && idValue.TryGetValue<string>(out var idText)
                ? idText
                : null;
            if (string.IsNullOrWhiteSpace(existingId)
                && !string.IsNullOrWhiteSpace(pair.Key))
            {
                normalized["id"] = pair.Key;
            }

            CronJob? job;
            try
            {
                job = normalized.Deserialize<CronJob>(JsonOptions);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
                continue;
            }

            if (job is null
                || string.IsNullOrWhiteSpace(job.Id)
                || string.IsNullOrWhiteSpace(job.Prompt)
                || job.Schedule is null
                || string.IsNullOrWhiteSpace(job.Schedule.Kind)
                || !ids.Add(job.Id))
            {
                continue;
            }

            parsed.Add(job with
            {
                Name = string.IsNullOrWhiteSpace(job.Name) ? "Scheduled task" : job.Name,
                Skills = job.Skills ?? Array.Empty<string>(),
                EnabledToolsets = job.EnabledToolsets ?? Array.Empty<string>(),
            });
        }

        jobs = parsed;
        return parsed.Count > 0
               || root is JsonArray { Count: 0 }
               || root is JsonObject { Count: 0 }
               || root is JsonObject emptyWrapper
               && emptyWrapper["jobs"] is JsonObject { Count: 0 };
    }

    private static string? NormalizeWorkdir(string? workdir)
    {
        if (string.IsNullOrWhiteSpace(workdir))
        {
            return null;
        }

        var resolved = Path.GetFullPath(Environment.ExpandEnvironmentVariables(workdir.Trim()));
        if (!Directory.Exists(resolved))
        {
            throw new DirectoryNotFoundException($"Cron workdir does not exist: {resolved}");
        }

        return resolved;
    }

    private static IReadOnlyList<string> CleanList(IEnumerable<string>? values)
        => values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray()
            ?? Array.Empty<string>();

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NewId()
    {
        Span<byte> bytes = stackalloc byte[6];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexStringLower(bytes);
    }
}
