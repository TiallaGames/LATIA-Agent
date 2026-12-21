
using System.Diagnostics;
using System.Text;
using LLATIA.Core.Text;
using LLATIA.Agent.Engine;
using LLATIA.Agent.Events;
using LLATIA.Agent.Providers;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Security;
using LLATIA.Agent.State;
using LLATIA.Agent.SystemPrompt;
using LLATIA.Agent.Tools;

namespace LLATIA.Agent.Cron;

public sealed class AgentCronJobExecutor : ICronJobExecutor
{
    private readonly SessionDb _sessionDb;
    private readonly IAgentEventBus _events;
    private readonly ToolRegistry _rootTools;
    private readonly Func<CronJob, string, CancellationToken, ValueTask<IModelProvider>> _providerFactory;
    private readonly string _defaultModel;
    private readonly string _defaultWorkspaceRoot;
    private readonly ISystemPromptComposer? _systemPromptComposer;
    private readonly IExecutionBroker _executionBroker;

    public AgentCronJobExecutor(
        SessionDb sessionDb,
        IAgentEventBus events,
        ToolRegistry rootTools,
        Func<CronJob, string, IModelProvider> providerFactory,
        string defaultModel,
        string defaultWorkingDirectory,
        ISystemPromptComposer? systemPromptComposer = null,
        IExecutionBroker? executionBroker = null)
        : this(
            sessionDb,
            events,
            rootTools,
            AdaptProviderFactory(providerFactory),
            defaultModel,
            defaultWorkingDirectory,
            systemPromptComposer,
            executionBroker)
    {
    }

    public AgentCronJobExecutor(
        SessionDb sessionDb,
        IAgentEventBus events,
        ToolRegistry rootTools,
        Func<CronJob, string, CancellationToken, ValueTask<IModelProvider>> providerFactory,
        string defaultModel,
        string defaultWorkingDirectory,
        ISystemPromptComposer? systemPromptComposer = null,
        IExecutionBroker? executionBroker = null)
    {
        _sessionDb = sessionDb ?? throw new ArgumentNullException(nameof(sessionDb));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _rootTools = rootTools ?? throw new ArgumentNullException(nameof(rootTools));
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultWorkingDirectory);
        _defaultModel = defaultModel;
        _defaultWorkspaceRoot = ValidateWorkingDirectory(
            Path.GetFullPath(defaultWorkingDirectory),
            Path.GetFullPath(defaultWorkingDirectory));
        _systemPromptComposer = systemPromptComposer;
        _executionBroker = executionBroker ?? new DefaultExecutionBroker();
    }

    public ToolRegistry CreateRunRegistry(CronJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var registry = new ToolRegistry(
            operationLedger: _rootTools.OperationLedger,
            operationLink: _rootTools.OperationLink);
        var enabledToolsets = job.EnabledToolsets.Count == 0
            ? null
            : job.EnabledToolsets.ToHashSet(StringComparer.Ordinal);
        var desktop=job.Origin?["workspace_ui"] as System.Text.Json.Nodes.JsonObject;
        var allowed=desktop?["toolMode"]?.GetValue<string>()=="allow-list"
            ? (desktop["allowedToolIds"] as System.Text.Json.Nodes.JsonArray ?? []).Select(value=>value?.GetValue<string>()??"").ToHashSet(StringComparer.Ordinal):null;
        foreach (var name in _rootTools.Names)
        {
            if (string.Equals(name, "cronjob", StringComparison.Ordinal))
            {
                continue;
            }

            var entry = _rootTools.GetEntry(name);
            if (entry is null
                || (allowed is not null && !allowed.Contains(name))
                || (enabledToolsets is not null
                    && !enabledToolsets.Contains("all")
                    && !enabledToolsets.Contains("*")
                    && !enabledToolsets.Contains(entry.Toolset)))
            {
                continue;
            }

            registry.Register(entry);
        }

        return registry;
    }

    public async Task<CronExecutionResult> ExecuteAsync(
        CronExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var findings = PromptThreatScanner.Scan(request.Job.Prompt, PromptThreatScope.Strict);
        if (findings.Count > 0)
        {
            return new CronExecutionResult(
                false,
                "Cron prompt was blocked by the safety scanner.",
                $"threat:{string.Join(',', findings)}");
        }

        if (request.Job.NoAgent)
        {
            return await ExecuteScriptAsync(request.Job, cancellationToken).ConfigureAwait(false);
        }

        var model = string.IsNullOrWhiteSpace(request.Job.Model)
            ? _defaultModel
            : request.Job.Model;
        var workspaceRoot = ResolveJobWorkspaceRoot(request.Job);
        var workingDirectory = ResolveJobWorkingDirectory(request.Job.Workdir, workspaceRoot);
        var tools = CreateRunRegistry(request.Job);
        var provider = await _providerFactory(
            request.Job,
            request.SessionId,
            cancellationToken).ConfigureAwait(false);
        await using var engine = new AgentEngine(
            new AgentEngineOptions
            {
                SessionId = request.SessionId,
                Model = model,
                Provider = request.Job.Provider ?? string.Empty,
                Source = "cron",
                WorkingDirectory = workingDirectory,
                WorkspaceRoot = workspaceRoot,
                EnabledToolsets = request.Job.EnabledToolsets,
                IsCron = true,
                InteractionProfile=()=>new AgentInteractionProfile(Mode:desktopMode(request.Job)),
            },
            provider,
            _sessionDb,
            _events,
            tools,
            _systemPromptComposer,
            executionBroker: _executionBroker,
            operationLedger: _rootTools.OperationLedger,
            operationLink: _rootTools.OperationLink);
        var turn = await engine.SubmitPromptAsync(
            BuildPrompt(request.Job),
            cancellationToken).ConfigureAwait(false);
        var succeeded = turn.Completed && !turn.Interrupted && turn.Error is null;
        var persistedFinalAssistant = succeeded
            ? await HasPersistedFinalAssistantAsync(request.SessionId, cancellationToken)
                .ConfigureAwait(false)
            : null;
        if (persistedFinalAssistant == false)
        {
            succeeded = false;
        }

        return new CronExecutionResult(
            succeeded,
            string.IsNullOrWhiteSpace(turn.Response) ? "[SILENT]" : turn.Response,
            persistedFinalAssistant == false
                ? "cron_incomplete_no_output"
                : turn.Error?.SafeMessage);
    }
    private static string desktopMode(CronJob job) => job.Origin?["workspace_ui"]?["mode"]?.GetValue<string>() == "code" ? "code" : "work";

    private async Task<bool?> HasPersistedFinalAssistantAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            var page = await _sessionDb.GetMessagesBeforeAsync(
                    sessionId,
                    limit: 1,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var message = page.Messages.Count == 1 ? page.Messages[0] : null;
            return message is not null
                   && message.Active == 1
                   && !message.IsInternal
                   && string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                   && !string.IsNullOrWhiteSpace(message.Content)
                   && !IsPathologicalFinishReason(message.FinishReason);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsPathologicalFinishReason(string? finishReason)
        => finishReason is not null
           && (finishReason.Equals("interrupted", StringComparison.OrdinalIgnoreCase)
               || finishReason.Equals("error", StringComparison.OrdinalIgnoreCase)
               || finishReason.Equals("failed", StringComparison.OrdinalIgnoreCase)
               || finishReason.Equals("superseded", StringComparison.OrdinalIgnoreCase));

    private static string BuildPrompt(CronJob job)
    {
        var skills = job.Skills.Count == 0
            ? string.Empty
            : $"\nRequested skills: {string.Join(", ", job.Skills)}";
        return $"""
            [CRON JOB — {job.Name}]
            Complete this scheduled task independently. Return a self-contained result.
            Do not call send_message; CronScheduler owns delivery. If nothing should be
            surfaced, answer exactly [SILENT].{skills}

            {job.Prompt}
            """;
    }

    private static Func<CronJob, string, CancellationToken, ValueTask<IModelProvider>>
        AdaptProviderFactory(Func<CronJob, string, IModelProvider> providerFactory)
    {
        ArgumentNullException.ThrowIfNull(providerFactory);
        return (job, sessionId, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(providerFactory(job, sessionId));
        };
    }

    private async Task<CronExecutionResult> ExecuteScriptAsync(
        CronJob job,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.Script))
        {
            return new CronExecutionResult(false, "No script configured.", "missing_script");
        }

        try
        {
            var workspaceRoot = ResolveJobWorkspaceRoot(job);
            var workingDirectory = ResolveJobWorkingDirectory(job.Workdir, workspaceRoot);
            await using var lease = _executionBroker.AcquireLease(
                workspaceRoot,
                ExecutionProfile.WorkspaceWriteProfileId);
            var startInfo = CreateShellStartInfo(job.Script, workingDirectory);
            await using var brokered = await _executionBroker.StartProcessAsync(
                startInfo,
                lease,
                new ExecutionProcessOptions
                {
                    RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                },
                cancellationToken).ConfigureAwait(false);
            var stdout = ReadBrokeredOutputAsync(
                brokered.StandardOutput,
                brokered,
                cancellationToken);
            var stderr = ReadBrokeredOutputAsync(
                brokered.StandardError,
                brokered,
                cancellationToken);
            var receiptTask = brokered.CompleteAsync().AsTask();
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            var receipt = await receiptTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var combined = new StringBuilder(output.TrimEnd());
            if (!string.IsNullOrWhiteSpace(error))
            {
                if (combined.Length > 0)
                {
                    combined.AppendLine().AppendLine();
                }

                combined.Append(error.TrimEnd());
            }

            return new CronExecutionResult(
                receipt.Succeeded,
                combined.Length == 0 ? "[SILENT]" : combined.ToString(),
                receipt.Succeeded
                    ? null
                    : $"execution:{receipt.Reason};exit_code:{receipt.ExitCode?.ToString() ?? "unknown"}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is System.ComponentModel.Win32Exception
                or InvalidOperationException
                or UnauthorizedAccessException
                or IOException
                or ArgumentException)
        {
            return new CronExecutionResult(false, "Script execution failed.", exception.GetType().Name);
        }
    }

    private static async Task<string> ReadBrokeredOutputAsync(
        StreamReader reader,
        BrokeredProcess process,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var buffer = new char[4_096];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToString();
            }

            var chunk = new string(buffer, 0, read);
            output.Append(chunk);
            if (!process.AccountOutput(chunk, reader.CurrentEncoding))
            {
                return output.ToString();
            }
        }
    }

    private static ProcessStartInfo CreateShellStartInfo(string script, string? workdir)
    {
        ProcessStartInfo startInfo;
        if (OperatingSystem.IsWindows())
        {
            startInfo = new ProcessStartInfo("powershell.exe");
            startInfo.ArgumentList.Add("-NoLogo");
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(WrapPowerShellUtf8Script(script));
        }
        else
        {
            startInfo = new ProcessStartInfo("/bin/sh");
            startInfo.ArgumentList.Add("-lc");
            startInfo.ArgumentList.Add(script);
        }

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;
        Utf8Text.ConfigureRedirectedStandardStreams(startInfo);
        if (!string.IsNullOrWhiteSpace(workdir))
        {
            startInfo.WorkingDirectory = workdir;
        }

        return startInfo;
    }

    private static string WrapPowerShellUtf8Script(string script) =>
        """
        $__llatiaUtf8 = [Text.UTF8Encoding]::new($false)
        [Console]::InputEncoding = $__llatiaUtf8
        [Console]::OutputEncoding = $__llatiaUtf8
        $OutputEncoding = $__llatiaUtf8
        """ + Environment.NewLine + script;

    private string ResolveJobWorkspaceRoot(CronJob job)
    {
        var recorded = job.Origin?["workspace_root"]?.GetValue<string>();
        var candidate = string.IsNullOrWhiteSpace(recorded)
            ? _defaultWorkspaceRoot
            : Path.GetFullPath(recorded);
        return ValidateWorkingDirectory(candidate, candidate);
    }

    private static string ResolveJobWorkingDirectory(string? requested, string workspaceRoot)
    {
        var candidate = string.IsNullOrWhiteSpace(requested)
            ? workspaceRoot
            : Path.IsPathFullyQualified(requested)
                ? Path.GetFullPath(requested)
                : Path.GetFullPath(requested, workspaceRoot);
        return ValidateWorkingDirectory(candidate, workspaceRoot);
    }

    private static string ValidateWorkingDirectory(string candidate, string workspaceRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        if (!IsWithin(resolved, root))
        {
            throw new UnauthorizedAccessException(
                "Cron workdir must remain inside the configured workspace root.");
        }
        if (!Directory.Exists(resolved))
        {
            throw new DirectoryNotFoundException(
                $"Cron workdir does not exist: {resolved}");
        }

        for (var current = new DirectoryInfo(resolved); current is not null; current = current.Parent)
        {
            if (current.Exists
                && current.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(
                    $"Cron workdir cannot traverse a reparse point: {current.FullName}");
            }
        }

        return resolved;
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}
