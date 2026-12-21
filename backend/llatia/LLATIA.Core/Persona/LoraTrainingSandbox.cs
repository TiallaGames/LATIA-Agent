
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Ai;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Text;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Persona;

public enum LoraAdapterValidationState { Unverified = 0, Validated = 1, Invalid = 2 }

public sealed record LoraTrainingCommand(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    public string PreviewRedacted =>
        SecretRedactor.Redact(Executable + " " + string.Join(" ", Arguments.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a)))
        ?? "";
}

public sealed record LoraTrainingRunRequest
{
    public required string PersonaId { get; init; }
    public required string Executable { get; init; }
    public required string ScriptPath { get; init; }
    public IReadOnlyList<string> ScriptArguments { get; init; } = Array.Empty<string>();
    public string? WorkingDirectory { get; init; }
    public string? DatasetPath { get; init; }
    public string? BaseModelPath { get; init; }
    public required string OutputRoot { get; init; }
    public float LoraScale { get; init; } = 1.0f;
    public TimeSpan? Timeout { get; init; }
    public string? CorrelationId { get; init; }
}

public sealed record LoraTrainingPathPolicy
{
    public IReadOnlyList<string> ScriptRoots { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> DatasetRoots { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ModelRoots { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AllowedScriptExtensions { get; init; } = new[] { ".py" };
    public IReadOnlyList<string> AllowedAdapterExtensions { get; init; } = new[] { ".gguf", ".safetensors", ".bin" };
}

public sealed record LoraTrainingEnvironmentPolicy
{
    public IReadOnlyList<string> AllowedVariables { get; init; } = new[]
    { "PATH", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "PYTHONIOENCODING", "CUDA_VISIBLE_DEVICES", "HF_HOME" };
    public IReadOnlyDictionary<string, string> SetVariables { get; init; } = new Dictionary<string, string>
    { ["HF_HUB_OFFLINE"] = "1", ["TRANSFORMERS_OFFLINE"] = "1", ["PYTHONIOENCODING"] = "utf-8" };
    public bool OfflineEnvFlags { get; init; } = true;
}

public sealed record LoraTrainingResourcePolicy
{
    public TimeSpan MaxRuntime { get; init; } = TimeSpan.FromHours(2);
    public int GraceKillSeconds { get; init; } = 10;
    public int MaxLogLines { get; init; } = 2000;
    public int MaxLogLineChars { get; init; } = 400;
    public long MaxAdapterBytes { get; init; } = 2L * 1024 * 1024 * 1024;
    public long MinAdapterBytes { get; init; } = 1024;
    public double MinFreeDiskGb { get; init; } = 2.0;
    public int MaxDatasetFiles { get; init; } = 10_000;
    public long MaxDatasetBytes { get; init; } = 4L * 1024 * 1024 * 1024;
}

public sealed record LoraTrainingSandboxPolicy
{
    public LoraTrainingPathPolicy Paths { get; init; } = new();
    public LoraTrainingEnvironmentPolicy Environment { get; init; } = new();
    public LoraTrainingResourcePolicy Resources { get; init; } = new();
}

public sealed record LoraTrainingValidationResult(
    bool Ok,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    LoraTrainingCommand? Command,
    string? RunDirectory,
    string EnvironmentPreview,
    string DatasetSummary,
    string NetworkPolicyNote);

public sealed record LoraAdapterValidationResult(
    LoraAdapterValidationState State,
    string? AdapterPath,
    long SizeBytes,
    string? Sha256,
    IReadOnlyList<string> Issues,
    string? ManifestArtifactId);

public sealed record LoraTrainingRunResult(
    bool Success,
    bool Cancelled,
    string Message,
    string RunId,
    string? RunDirectory,
    LoraAdapterValidationResult? Adapter);

public interface ILoraTrainingSandbox
{
    LoraTrainingSandboxPolicy Policy { get; }
    bool IsRunning { get; }
    LoraTrainingValidationResult Validate(LoraTrainingRunRequest request);
    Task<LoraTrainingRunResult> RunAsync(LoraTrainingRunRequest request, CancellationToken cancellationToken = default);
    void Cancel();
    Task<(bool Ok, string Message)> ReloadValidatedAdapterAsync(string personaId, CancellationToken cancellationToken = default);
    LoraAdapterValidationResult? LastAdapter { get; }
    string? LastAdapterPersonaId { get; }
    event Action? Changed;
    event Action<string>? OutputLine;
    event Action<double>? ProgressChanged;
}


public sealed record LoraTrainingValidatedEvent(string PersonaId, bool Ok, int Errors, int Warnings) : DomainEvent
{
    public override string EventName => "LoraTrainingValidated";
    public override string Summary => $"LoRA training validated ({PersonaId}): {(Ok ? "OK" : $"{Errors} error(s)")}, {Warnings} warning(s)";
}

public sealed record LoraTrainingApprovalRequestedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "LoraTrainingApprovalRequested";
    public override string Summary => $"LoRA training approval requested ({PersonaId})";
}

public sealed record LoraTrainingStartedEvent(string PersonaId, string RunId) : DomainEvent
{
    public override string EventName => "LoraTrainingStarted";
    public override string Summary => $"LoRA training started ({PersonaId}; run {RunId})";
}

public sealed record LoraTrainingProgressedEvent(string RunId, int Percent) : DomainEvent
{
    public override string EventName => "LoraTrainingProgressed";
    public override string Summary => $"LoRA training {Percent}% (run {RunId})";
}

public sealed record LoraTrainingCancelledEvent(string RunId) : DomainEvent
{
    public override string EventName => "LoraTrainingCancelled";
    public override string Summary => $"LoRA training cancelled (run {RunId})";
}

public sealed record LoraTrainingCompletedEvent(string RunId, long AdapterBytes) : DomainEvent
{
    public override string EventName => "LoraTrainingCompleted";
    public override string Summary => $"LoRA training completed (run {RunId}; adapter {AdapterBytes / 1024} KB)";
}

public sealed record LoraTrainingFailedEvent(string RunId, string Reason) : DomainEvent
{
    public override string EventName => "LoraTrainingFailed";
    public override string Summary => $"LoRA training FAILED (run {RunId}): {Reason}";
}

public sealed record LoraAdapterValidatedEvent(string RunId, string State, long SizeBytes) : DomainEvent
{
    public override string EventName => "LoraAdapterValidated";
    public override string Summary => $"LoRA adapter {State} (run {RunId}; {SizeBytes / 1024} KB)";
}


public sealed class LoraTrainingSandbox : ILoraTrainingSandbox, IDisposable
{
    private readonly object _gate = new();
    private readonly IToolPermissionService? _permissions;
    private readonly IAgentTaskService? _tasks;
    private readonly IArtifactStore? _artifacts;
    private readonly ICheckpointService? _checkpoints;
    private readonly IDomainEventBus? _bus;
    private readonly LoraWrapper? _lora;
    private readonly AiEngineFactory? _factory;

    private CancellationTokenSource? _cts;
    private Process? _process;
    private volatile bool _running;
    private readonly List<string> _logTail = new();
    private string? _lastReloadedAdapter;
    private bool _disposed;

    public LoraTrainingSandbox(
        LoraTrainingSandboxPolicy? policy = null,
        IToolPermissionService? permissions = null,
        IAgentTaskService? tasks = null,
        IArtifactStore? artifacts = null,
        ICheckpointService? checkpoints = null,
        IDomainEventBus? bus = null,
        LoraWrapper? lora = null,
        AiEngineFactory? factory = null)
    {
        Policy = policy ?? new LoraTrainingSandboxPolicy();
        _permissions = permissions;
        _tasks = tasks;
        _artifacts = artifacts;
        _checkpoints = checkpoints;
        _bus = bus;
        _lora = lora;
        _factory = factory;
    }

    public LoraTrainingSandboxPolicy Policy { get; }
    public bool IsRunning => _running;
    public LoraAdapterValidationResult? LastAdapter { get; private set; }
    public string? LastAdapterPersonaId { get; private set; }
    public event Action? Changed;
    public event Action<string>? OutputLine;
    public event Action<double>? ProgressChanged;

    public void Cancel() { try { _cts?.Cancel(); } catch { } }

    public LoraTrainingValidationResult Validate(LoraTrainingRunRequest request)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var datasetSummary = "(no dataset reference)";

        try
        {
            ArgumentNullException.ThrowIfNull(request);

            var exe = (request.Executable ?? "").Trim();
            if (exe.Length == 0) errors.Add("Executable is required.");
            else if (exe.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                if (!File.Exists(exe)) errors.Add("Executable path does not exist.");
                else if (IsSymlink(exe)) errors.Add("Executable is a symlink/junction — not allowed.");
            }
            else if (exe.Contains("..")) errors.Add("Executable contains path traversal.");

            string? scriptFull = null;
            var script = (request.ScriptPath ?? "").Trim();
            if (script.Length == 0) errors.Add("Training script path is required.");
            else
            {
                scriptFull = SafeFullPath(script, errors, "Script");
                if (scriptFull is not null)
                {
                    if (!File.Exists(scriptFull)) errors.Add("Training script not found.");
                    else
                    {
                        if (!Policy.Paths.AllowedScriptExtensions.Contains(Path.GetExtension(scriptFull), StringComparer.OrdinalIgnoreCase))
                            errors.Add($"Script extension must be one of: {string.Join(", ", Policy.Paths.AllowedScriptExtensions)}.");
                        if (IsSymlink(scriptFull)) errors.Add("Training script is a symlink/junction — not allowed.");
                        if (!InsideRoots(scriptFull, Policy.Paths.ScriptRoots, fallbackOwnDirectory: true))
                            errors.Add("Training script is outside the allowed script roots.");
                    }
                }
            }

            string? datasetFull = null;
            if (!string.IsNullOrWhiteSpace(request.DatasetPath))
            {
                datasetFull = SafeFullPath(request.DatasetPath!, errors, "Dataset");
                if (datasetFull is not null)
                {
                    if (!File.Exists(datasetFull) && !Directory.Exists(datasetFull)) errors.Add("Dataset path not found.");
                    else if (!InsideRoots(datasetFull, Policy.Paths.DatasetRoots, fallbackOwnDirectory: true))
                        errors.Add("Dataset is outside the allowed dataset roots.");
                    else if (IsSymlink(datasetFull)) errors.Add("Dataset is a symlink/junction — not allowed.");
                    else datasetSummary = SummarizeDataset(datasetFull, warnings, errors);
                }
            }

            string? modelFull = null;
            if (!string.IsNullOrWhiteSpace(request.BaseModelPath))
            {
                modelFull = SafeFullPath(request.BaseModelPath!, errors, "Base model");
                if (modelFull is not null)
                {
                    if (!File.Exists(modelFull)) errors.Add("Base model file not found.");
                    else if (!InsideRoots(modelFull, Policy.Paths.ModelRoots, fallbackOwnDirectory: true))
                        errors.Add("Base model is outside the allowed model roots.");
                }
            }

            string? runDir = null;
            var outRoot = (request.OutputRoot ?? "").Trim();
            if (outRoot.Length == 0) errors.Add("Output root is required.");
            else
            {
                var outFull = SafeFullPath(outRoot, errors, "Output root");
                if (outFull is not null)
                {
                    if (datasetFull is not null && PathStartsWith(datasetFull, outFull))
                        errors.Add("Output root would contain the dataset — choose a separate folder (inputs are never overwritten).");
                    if (modelFull is not null && PathStartsWith(modelFull, outFull))
                        errors.Add("Output root would contain the base model — choose a separate folder.");
                    runDir = Path.Combine(outFull, "run_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss"));
                    var free = FreeDiskGb(outFull);
                    if (free is { } f && f < Policy.Resources.MinFreeDiskGb)
                        errors.Add($"Not enough free disk space ({f:0.0} GB free; {Policy.Resources.MinFreeDiskGb:0.0} GB required).");
                    else if (free is null) warnings.Add("Free disk space could not be determined.");
                }
            }

            var args = new List<string> { scriptFull ?? script };
            foreach (var raw in request.ScriptArguments ?? Array.Empty<string>())
            {
                var a = raw ?? "";
                if (a.Contains('\n') || a.Contains('\r')) { errors.Add("Arguments must not contain newlines."); continue; }
                a = a.Replace("{output}", runDir is null ? "{output}" : Path.Combine(runDir, "adapter"), StringComparison.OrdinalIgnoreCase)
                     .Replace("{dataset}", datasetFull ?? "{dataset}", StringComparison.OrdinalIgnoreCase)
                     .Replace("{model}", modelFull ?? "{model}", StringComparison.OrdinalIgnoreCase);
                args.Add(a);
            }
            if (!request.ScriptArguments.Any(a => a?.Contains("{output}", StringComparison.OrdinalIgnoreCase) == true))
                warnings.Add("No {output} placeholder in the arguments — make sure the script writes into the isolated run directory, or the adapter will not be found/validated.");

            var workDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? (scriptFull is null ? Environment.CurrentDirectory : Path.GetDirectoryName(scriptFull) ?? Environment.CurrentDirectory)
                : request.WorkingDirectory!.Trim();

            var command = errors.Count == 0 && scriptFull is not null
                ? new LoraTrainingCommand(exe, args, workDir)
                : null;

            var envPreview = BuildEnvironmentPreview();
            var networkNote = Policy.Environment.OfflineEnvFlags
                ? "Offline env flags set (HF_HUB_OFFLINE/TRANSFORMERS_OFFLINE). LIMITATION: no OS-level network sandbox exists — a script that ignores these flags can still access the network."
                : "No offline flags — the script may access the network.";

            var result = new LoraTrainingValidationResult(errors.Count == 0, errors, warnings, command, runDir, envPreview, datasetSummary, networkNote);
            Publish(new LoraTrainingValidatedEvent(request.PersonaId, result.Ok, errors.Count, warnings.Count)
            { Severity = result.Ok ? DomainEventSeverity.Info : DomainEventSeverity.Warning, CorrelationId = request.CorrelationId });
            return result;
        }
        catch (Exception ex)
        {
            errors.Add("Validation failed: " + (SecretRedactor.Redact(ex.Message) ?? "error"));
            return new LoraTrainingValidationResult(false, errors, warnings, null, null, "", datasetSummary, "");
        }
    }

    public async Task<LoraTrainingRunResult> RunAsync(LoraTrainingRunRequest request, CancellationToken cancellationToken = default)
    {
        var runId = "lora_" + Guid.NewGuid().ToString("N")[..8];
        lock (_gate)
        {
            if (_running) return new LoraTrainingRunResult(false, false, "A training run is already in progress.", runId, null, null);
            _running = true;
        }
        RaiseChanged();

        AgentTaskId? taskId = null;
        var sw = Stopwatch.StartNew();
        try
        {
            if (_tasks is not null)
            {
                try
                {
                    taskId = _tasks.CreateTask(AgentTaskKind.Diagnostic, $"LoRA training: {request.PersonaId}", "LoraSandbox", request.CorrelationId).Id;
                    _tasks.Start(taskId.Value, "validating");
                }
                catch { }
            }
            Phase(taskId, "validating");

            var validation = Validate(request);
            if (!validation.Ok || validation.Command is null || validation.RunDirectory is null)
            {
                var msg = "Validation failed: " + string.Join(" · ", validation.Errors.Take(4));
                Fail(taskId, runId, msg, request.CorrelationId);
                return new LoraTrainingRunResult(false, false, msg, runId, null, null);
            }

            Phase(taskId, "awaiting approval");
            Publish(new LoraTrainingApprovalRequestedEvent(request.PersonaId) { CorrelationId = request.CorrelationId });
            if (_permissions is not null)
            {
                var verdict = await _permissions.EvaluateAsync(ToolPermissionRequest.Create(
                    ToolPermissionCategory.ExternalScript, "lora_train_sandboxed", "Run LoRA training script (sandboxed)",
                    "script", PermissionText.ShortenPath(request.ScriptPath), ToolRiskLevel.High,
                    reason: $"Fine-tune persona '{request.PersonaId}' — command preview shown in Persona Lab"),
                    cancellationToken).ConfigureAwait(false);
                if (!verdict.IsAllowed)
                {
                    var msg = "Permission denied: " + verdict.Reason;
                    Fail(taskId, runId, msg, request.CorrelationId);
                    return new LoraTrainingRunResult(false, false, msg, runId, null, null);
                }
            }

            Directory.CreateDirectory(validation.RunDirectory);
            Directory.CreateDirectory(Path.Combine(validation.RunDirectory, "adapter"));
            Directory.CreateDirectory(Path.Combine(validation.RunDirectory, "logs"));

            var psi = new ProcessStartInfo
            {
                FileName = validation.Command.Executable,
                WorkingDirectory = validation.Command.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            Utf8Text.ConfigureRedirectedStandardStreams(psi);
            foreach (var a in validation.Command.Arguments) psi.ArgumentList.Add(a);

            psi.EnvironmentVariables.Clear();
            foreach (var name in Policy.Environment.AllowedVariables)
            {
                var v = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(v)) psi.EnvironmentVariables[name] = v;
            }
            if (Policy.Environment.OfflineEnvFlags)
                foreach (var (k, v) in Policy.Environment.SetVariables) psi.EnvironmentVariables[k] = v;
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            lock (_gate) { _logTail.Clear(); }
            Emit($"$ {validation.Command.PreviewRedacted}");
            Emit($"[sandbox] run dir: {PermissionText.ShortenPath(validation.RunDirectory)} · {validation.NetworkPolicyNote}");

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _cts.CancelAfter(request.Timeout ?? Policy.Resources.MaxRuntime);
            var ct = _cts.Token;

            Phase(taskId, "training");
            Publish(new LoraTrainingStartedEvent(request.PersonaId, runId) { CorrelationId = request.CorrelationId });
            RaiseChanged();

            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var lastPercent = -1;
            void OnLine(string? line)
            {
                if (line is null) return;
                Emit(line);
                if (TryParseProgress(line, out var f))
                {
                    try { ProgressChanged?.Invoke(f); } catch { }
                    var pct = (int)(f * 100);
                    if (pct >= lastPercent + 10) { lastPercent = pct; Publish(new LoraTrainingProgressedEvent(runId, pct) { CorrelationId = request.CorrelationId }); }
                }
            }
            _process.OutputDataReceived += (_, e) => OnLine(e.Data);
            _process.ErrorDataReceived += (_, e) => OnLine(e.Data);

            if (!_process.Start())
            {
                Fail(taskId, runId, "Failed to start the training process.", request.CorrelationId);
                return new LoraTrainingRunResult(false, false, "Failed to start the training process.", runId, validation.RunDirectory, null);
            }
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();

            await using var reg = ct.Register(() => TerminateProcess(_process));
            await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            var exitCode = _process.HasExited ? _process.ExitCode : -1;

            WriteLogFile(validation.RunDirectory);

            if (ct.IsCancellationRequested)
            {
                Publish(new LoraTrainingCancelledEvent(runId) { CorrelationId = request.CorrelationId });
                if (taskId is { } cId) Try(() => _tasks!.Cancel(cId, "Training cancelled"));
                PersistSummaryArtifact(request, runId, validation, "cancelled", sw.Elapsed);
                return new LoraTrainingRunResult(false, true, "Training cancelled (process tree terminated).", runId, validation.RunDirectory, null);
            }
            if (exitCode != 0)
            {
                var msg = $"Training failed (exit code {exitCode}).";
                Fail(taskId, runId, msg, request.CorrelationId);
                PersistSummaryArtifact(request, runId, validation, $"failed (exit {exitCode})", sw.Elapsed);
                return new LoraTrainingRunResult(false, false, msg, runId, validation.RunDirectory, null);
            }

            Phase(taskId, "validating adapter");
            var adapter = ValidateAdapter(runId, validation.RunDirectory, request);
            LastAdapter = adapter;
            LastAdapterPersonaId = request.PersonaId;
            Publish(new LoraAdapterValidatedEvent(runId, adapter.State.ToString(), adapter.SizeBytes)
            { Severity = adapter.State == LoraAdapterValidationState.Validated ? DomainEventSeverity.Info : DomainEventSeverity.Warning, CorrelationId = request.CorrelationId });

            if (adapter.State != LoraAdapterValidationState.Validated)
            {
                var msg = "Training finished but the adapter failed validation: " + string.Join(" · ", adapter.Issues.Take(3));
                Fail(taskId, runId, msg, request.CorrelationId);
                PersistSummaryArtifact(request, runId, validation, "adapter invalid", sw.Elapsed, adapter);
                return new LoraTrainingRunResult(false, false, msg, runId, validation.RunDirectory, adapter);
            }

            Publish(new LoraTrainingCompletedEvent(runId, adapter.SizeBytes) { CorrelationId = request.CorrelationId });
            if (taskId is { } okId) Try(() => _tasks!.Complete(okId, $"Adapter validated ({adapter.SizeBytes / 1024} KB) — reload is a separate explicit action"));
            PersistSummaryArtifact(request, runId, validation, "completed", sw.Elapsed, adapter);
            return new LoraTrainingRunResult(true, false,
                "Training succeeded — adapter VALIDATED. Use 'Reload adapter' to apply it (checkpointed).",
                runId, validation.RunDirectory, adapter);
        }
        catch (Exception ex)
        {
            var msg = SecretRedactor.Redact(ex.Message) ?? "error";
            Fail(taskId, runId, msg, request.CorrelationId);
            return new LoraTrainingRunResult(false, false, msg, runId, null, null);
        }
        finally
        {
            Try(() => _process?.Dispose());
            _process = null;
            Try(() => _cts?.Dispose());
            _cts = null;
            lock (_gate) { _running = false; }
            RaiseChanged();
        }
    }

    public async Task<(bool Ok, string Message)> ReloadValidatedAdapterAsync(string personaId, CancellationToken cancellationToken = default)
    {
        var adapter = LastAdapter;
        if (adapter is null || adapter.State != LoraAdapterValidationState.Validated || adapter.AdapterPath is null)
            return (false, "No VALIDATED adapter to reload (train first; invalid/unverified adapters are refused).");
        if (!string.Equals(LastAdapterPersonaId, personaId, StringComparison.OrdinalIgnoreCase))
            return (false, "The validated adapter belongs to a different persona.");
        if (_lora is null || _factory is null)
            return (false, "LoRA wrapper/engine factory unavailable.");

        var previous = _lastReloadedAdapter;
        _checkpoints?.Create(new CheckpointRequest
        {
            Scope = CheckpointScope.Other,
            Kind = CheckpointKind.Other,
            Target = CheckpointTarget.For("lora", $"adapter for {personaId}", adapter.Sha256 ?? "adapter"),
            Source = "LoraSandbox",
            Description = $"Before reloading LoRA adapter ({adapter.SizeBytes / 1024} KB, sha {adapter.Sha256})",
            Rollback = async _ =>
            {
                if (previous is null) return RollbackResult.Ok("No earlier sandbox adapter was recorded — re-map manually if needed.");
                try
                {
                    _lora.Map(personaId, previous, 1.0f);
                    await _lora.ApplyAsync(_factory, personaId, CancellationToken.None).ConfigureAwait(false);
                    return RollbackResult.Ok("Previous adapter re-applied.");
                }
                catch (Exception ex) { return RollbackResult.Fail(SecretRedactor.Redact(ex.Message) ?? "rollback failed"); }
            }
        });

        try
        {
            _lora.Map(personaId, adapter.AdapterPath, 1.0f);
            var reloaded = await _lora.ApplyAsync(_factory, personaId, cancellationToken).ConfigureAwait(false);
            _lastReloadedAdapter = adapter.AdapterPath;
            RaiseChanged();
            return (true, reloaded
                ? "Adapter reloaded — the local engine now runs the tuned weights."
                : "Adapter mapped — it will load when the local engine is active.");
        }
        catch (Exception ex)
        {
            return (false, "Reload failed: " + (SecretRedactor.Redact(ex.Message) ?? "error"));
        }
    }

    private LoraAdapterValidationResult ValidateAdapter(string runId, string runDirectory, LoraTrainingRunRequest request)
    {
        var issues = new List<string>();
        try
        {
            var adapterDir = Path.Combine(runDirectory, "adapter");
            var candidate = Directory.Exists(adapterDir)
                ? new DirectoryInfo(adapterDir).EnumerateFiles("*", SearchOption.AllDirectories)
                    .Where(f => Policy.Paths.AllowedAdapterExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault()
                : null;

            if (candidate is null)
            {
                issues.Add($"No adapter file ({string.Join("/", Policy.Paths.AllowedAdapterExtensions)}) found inside the isolated run directory.");
                return new LoraAdapterValidationResult(LoraAdapterValidationState.Invalid, null, 0, null, issues, null);
            }
            if (!PathStartsWith(candidate.FullName, runDirectory)) issues.Add("Adapter resolved outside the run directory.");
            if (IsSymlink(candidate.FullName)) issues.Add("Adapter is a symlink/junction.");
            if (candidate.Length < Policy.Resources.MinAdapterBytes) issues.Add($"Adapter too small ({candidate.Length} bytes).");
            if (candidate.Length > Policy.Resources.MaxAdapterBytes) issues.Add($"Adapter too large ({candidate.Length / (1024 * 1024)} MB).");

            string? sha = null;
            try
            {
                using var stream = File.OpenRead(candidate.FullName);
                sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            catch (Exception ex) { issues.Add("Hashing failed: " + (SecretRedactor.Redact(ex.Message) ?? "error")); }

            var state = issues.Count == 0 ? LoraAdapterValidationState.Validated : LoraAdapterValidationState.Invalid;

            string? manifestId = null;
            try
            {
                var manifest =
                    $"{{\n  \"runId\": \"{runId}\",\n  \"personaId\": \"{request.PersonaId}\",\n  \"adapter\": \"{PermissionText.ShortenPath(candidate.FullName)}\",\n"
                    + $"  \"sizeBytes\": {candidate.Length},\n  \"sha256\": \"{sha}\",\n  \"baseModel\": \"{PermissionText.ShortenPath(request.BaseModelPath ?? "(unspecified)")}\",\n"
                    + $"  \"state\": \"{state}\",\n  \"issues\": {issues.Count}\n}}";
                File.WriteAllText(Path.Combine(runDirectory, "manifest.json"), manifest, new UTF8Encoding(false));
                manifestId = _artifacts?.CreateText(ArtifactKind.Report, $"LoRA adapter manifest ({runId})", manifest,
                    new ArtifactSource(ArtifactSourceType.Diagnostic, "lora-sandbox"),
                    description: "Adapter validation manifest (hash/size/state).",
                    tags: new[] { "lora", "adapter", request.PersonaId })?.Id;
            }
            catch { }

            return new LoraAdapterValidationResult(state, candidate.FullName, candidate.Length, sha, issues, manifestId);
        }
        catch (Exception ex)
        {
            issues.Add(SecretRedactor.Redact(ex.Message) ?? "validation error");
            return new LoraAdapterValidationResult(LoraAdapterValidationState.Invalid, null, 0, null, issues, null);
        }
    }

    private void TerminateProcess(Process? p)
    {
        if (p is null) return;
        try
        {
            if (p.HasExited) return;
            try { p.CloseMainWindow(); } catch { }
            if (!p.WaitForExit(Math.Max(1, Policy.Resources.GraceKillSeconds) * 1000))
                p.Kill(entireProcessTree: true);
        }
        catch {                    }
    }

    private string SummarizeDataset(string path, List<string> warnings, List<string> errors)
    {
        try
        {
            long bytes = 0; var files = 0; var scannedSecretFlag = false;
            IEnumerable<FileInfo> Enumerate()
            {
                if (File.Exists(path)) { yield return new FileInfo(path); yield break; }
                foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories)) yield return f;
            }
            foreach (var f in Enumerate())
            {
                files++; bytes += f.Length;
                if (files > Policy.Resources.MaxDatasetFiles) { errors.Add($"Dataset exceeds {Policy.Resources.MaxDatasetFiles} files."); break; }
                if (bytes > Policy.Resources.MaxDatasetBytes) { errors.Add("Dataset exceeds the size bound."); break; }
                if (!scannedSecretFlag && files <= 50 && f.Length < 512 * 1024 &&
                    (f.Extension is ".json" or ".jsonl" or ".txt" or ".csv" or ".md"))
                {
                    try
                    {
                        using var r = new StreamReader(f.FullName);
                        var buf = new char[8192];
                        var n = r.Read(buf, 0, buf.Length);
                        if (SecretRedactor.ContainsRejectGradeContent(new string(buf, 0, n)))
                        { warnings.Add("Dataset sample contains secret-like content — review before training."); scannedSecretFlag = true; }
                    }
                    catch { }
                }
            }
            return $"{files} file(s), {bytes / (1024.0 * 1024.0):0.0} MB";
        }
        catch (Exception ex)
        {
            warnings.Add("Dataset summary failed: " + (SecretRedactor.Redact(ex.Message) ?? "error"));
            return "(summary unavailable)";
        }
    }

    private string BuildEnvironmentPreview()
    {
        var sb = new StringBuilder();
        sb.Append("allowlisted from host: ");
        sb.Append(string.Join(", ", Policy.Environment.AllowedVariables.Where(n => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n)))));
        sb.Append(" · set: ");
        sb.Append(string.Join(", ", Policy.Environment.SetVariables.Select(kv => kv.Key + "=" + kv.Value)));
        sb.Append(" · everything else (API keys, tokens, connector secrets) is NOT passed");
        return sb.ToString();
    }

    private void WriteLogFile(string runDirectory)
    {
        try
        {
            string[] tail;
            lock (_gate) tail = _logTail.ToArray();
            File.WriteAllLines(Path.Combine(runDirectory, "logs", "training.log"), tail, new UTF8Encoding(false));
        }
        catch { }
    }

    private void PersistSummaryArtifact(LoraTrainingRunRequest request, string runId, LoraTrainingValidationResult v,
        string outcome, TimeSpan elapsed, LoraAdapterValidationResult? adapter = null)
    {
        if (_artifacts is null) return;
        try
        {
            string[] tail;
            lock (_gate) tail = _logTail.Skip(Math.Max(0, _logTail.Count - 80)).ToArray();
            var body = $"# LoRA training {outcome} ({runId})\npersona: {request.PersonaId} · elapsed: {elapsed.TotalMinutes:0.0} min\n"
                     + $"command: {v.Command?.PreviewRedacted}\nrun dir: {PermissionText.ShortenPath(v.RunDirectory ?? "")}\n"
                     + $"dataset: {v.DatasetSummary}\nenvironment: {v.EnvironmentPreview}\nnetwork: {v.NetworkPolicyNote}\n"
                     + (adapter is null ? "" : $"adapter: {adapter.State} · {adapter.SizeBytes / 1024} KB · sha {adapter.Sha256}\n")
                     + "\n## Log tail (redacted)\n" + string.Join("\n", tail);
            _artifacts.CreateText(ArtifactKind.Report, $"LoRA training {outcome}: {request.PersonaId} ({runId})",
                SecretRedactor.Redact(body) ?? body,
                new ArtifactSource(ArtifactSourceType.Diagnostic, "lora-sandbox"),
                description: "Sandboxed LoRA training summary (bounded; redacted).",
                tags: new[] { "lora", "training", request.PersonaId });
        }
        catch { }
    }

    private void Emit(string line)
    {
        var redacted = SecretRedactor.Redact(line) ?? "";
        if (redacted.Length > Policy.Resources.MaxLogLineChars) redacted = redacted[..Policy.Resources.MaxLogLineChars] + "…";
        lock (_gate)
        {
            _logTail.Add(redacted);
            while (_logTail.Count > Policy.Resources.MaxLogLines) _logTail.RemoveAt(0);
        }
        try { OutputLine?.Invoke(redacted); } catch { }
    }

    private static bool TryParseProgress(string line, out double fraction)
    {
        fraction = 0;
        var pct = Regex.Match(line, @"(\d{1,3}(?:\.\d+)?)\s*%");
        if (pct.Success && double.TryParse(pct.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var p))
        { fraction = Math.Clamp(p / 100.0, 0, 1); return true; }
        var ratio = Regex.Match(line, @"\b(\d+)\s*/\s*(\d+)\b");
        if (ratio.Success && double.TryParse(ratio.Groups[1].Value, out var num) && double.TryParse(ratio.Groups[2].Value, out var den) && den > 0)
        { fraction = Math.Clamp(num / den, 0, 1); return true; }
        return false;
    }

    private static string? SafeFullPath(string path, List<string> errors, string label)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch { errors.Add($"{label} path is invalid."); return null; }
    }

    private static bool PathStartsWith(string path, string root)
    {
        var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, r, StringComparison.OrdinalIgnoreCase);
    }

    private static bool InsideRoots(string fullPath, IReadOnlyList<string> roots, bool fallbackOwnDirectory)
    {
        if (roots.Count == 0) return fallbackOwnDirectory;
        foreach (var root in roots)
        {
            try { if (PathStartsWith(fullPath, root)) return true; }
            catch { }
        }
        return false;
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            FileSystemInfo info = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path);
            return info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    private static double? FreeDiskGb(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
        }
        catch { return null; }
    }

    private void Phase(AgentTaskId? taskId, string phase)
    {
        if (taskId is { } t) Try(() => _tasks!.SetPhase(t, phase));
    }

    private void Fail(AgentTaskId? taskId, string runId, string message, string? correlationId)
    {
        Publish(new LoraTrainingFailedEvent(runId, message) { Severity = DomainEventSeverity.Warning, CorrelationId = correlationId });
        if (taskId is { } t) Try(() => _tasks!.Fail(t, new InvalidOperationException(message)));
    }

    private static void Try(Action a) { try { a(); } catch { } }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "LoraSandbox" }); } catch { }
    }

    private void RaiseChanged() { try { Changed?.Invoke(); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Try(() => _cts?.Cancel());
        TerminateProcess(_process);
        Try(() => _process?.Dispose());
    }
}
