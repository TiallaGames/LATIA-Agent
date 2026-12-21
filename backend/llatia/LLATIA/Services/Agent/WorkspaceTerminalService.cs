using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Execution.Backends;
using LLATIA.Agent.Events;
using LLATIA.Agent.Remote;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Tools;

namespace LLATIA.Services.Agent;

public sealed class WorkspaceTerminalService : IAsyncDisposable
{
    private readonly TerminalProcessManager _processes;
    private readonly RemoteEnvironmentManager? _remoteEnvironments;
    private readonly IReadOnlyList<TerminalShellCapability> _localShellOptions;
    private TerminalShell _localShell;

    public WorkspaceTerminalService(
        IAgentEventBus events,
        IExecutionBroker? executionBroker = null,
        RemoteEnvironmentManager? remoteEnvironments = null)
    {
        _remoteEnvironments = remoteEnvironments;
        _localShellOptions = TerminalBackendProbe.ProbeLocalShells()
            .Where(capability => capability.IsReady)
            .ToArray();
        _localShell = _localShellOptions.Any(
                capability => capability.Shell == TerminalBackendProbe.DefaultLocalShell)
            ? TerminalBackendProbe.DefaultLocalShell
            : _localShellOptions.FirstOrDefault()?.Shell ?? TerminalBackendProbe.DefaultLocalShell;
        if (_remoteEnvironments is not null)
        {
            _remoteEnvironments.Changed += OnRemoteEnvironmentsChanged;
        }
        _processes = new TerminalProcessManager(
            events,
            executionBroker: executionBroker,
            options: new TerminalProcessOptions
            {
                DefaultTimeoutSeconds = TerminalProcessManager.DefaultTimeoutSeconds,
                ForegroundOutputCharacters = TerminalProcessManager.ForegroundOutputCharacters,
                BackgroundOutputCharacters = TerminalProcessManager.BackgroundOutputCharacters,
                PersistentShell = true,
            });
    }

    public event EventHandler? ExecutionLocationChanged;

    public bool IsRemote => _remoteEnvironments?.IsRemoteActive == true;

    public bool IsRemoteReady => _remoteEnvironments?.IsRemoteReady == true;

    public IReadOnlyList<TerminalShellCapability> LocalShellOptions => _localShellOptions;

    public TerminalShellCapability? SelectedLocalShell => _localShellOptions.FirstOrDefault(
        capability => capability.Shell == _localShell);

    public bool HasAlternativeLocalShell => _localShellOptions.Count > 1;

    public string LocalShellLabel => SelectedLocalShell?.Label
                                     ?? (_localShell == TerminalShell.Bash ? "Git Bash" : "PowerShell");

    public string ExecutionLocationLabel => _remoteEnvironments?.ActiveSnapshot is { } snapshot
        ? snapshot.Definition.Kind == WorkspaceExecutionBackendKind.LocalSandbox
            ? $"LOCAL · {LocalShellLabel}"
            : $"REMOTE · {snapshot.Definition.DisplayName} · {snapshot.State}"
        : $"LOCAL · {LocalShellLabel}";

    public string PromptIdentityText => _remoteEnvironments?.ActiveSnapshot is { } snapshot
                                          && snapshot.Definition.Kind != WorkspaceExecutionBackendKind.LocalSandbox
        ? snapshot.Definition.Kind == WorkspaceExecutionBackendKind.Ssh
            ? $"{(string.IsNullOrWhiteSpace(snapshot.Definition.User) ? "ssh" : snapshot.Definition.User)}@{snapshot.Definition.Endpoint}"
            : snapshot.Definition.DisplayName
        : $"{Environment.UserName}@{Environment.MachineName}";

    public string PromptShellText => _remoteEnvironments?.ActiveSnapshot.Definition.Kind switch
    {
        WorkspaceExecutionBackendKind.Ssh => "SSH",
        WorkspaceExecutionBackendKind.Wsl2 => "WSL2",
        WorkspaceExecutionBackendKind.Docker => "DOCKER",
        _ => _localShell == TerminalShell.Bash ? "BASH" : "PWSH",
    };

    public bool TrySelectLocalShell(TerminalShell shell)
    {
        if (IsRemote || !_localShellOptions.Any(capability => capability.Shell == shell))
        {
            return false;
        }

        if (_localShell == shell)
        {
            return true;
        }

        _localShell = shell;
        ExecutionLocationChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public string? SuggestedRemoteWorkingDirectory => _remoteEnvironments?.IsRemoteActive == true
        ? _remoteEnvironments.ActiveSnapshot.Definition.WorkspaceRoot
        : null;

    public async ValueTask<ForegroundProcessResult> RunAsync(
        string terminalId,
        string command,
        string workingDirectory,
        Action<string> outputReceived,
        CancellationToken cancellationToken = default)
    {
        if (_remoteEnvironments?.IsRemoteActive == true)
        {
            if (!_remoteEnvironments.IsRemoteReady)
            {
                throw new RemoteBackendUnavailableException(
                    $"The selected remote environment is {_remoteEnvironments.ActiveSnapshot.State}.");
            }
            var tokens = RemoteCommandTokenizer.Parse(command);
            if (tokens.Count == 0)
            {
                throw new ArgumentException("Enter an executable followed by argument tokens.", nameof(command));
            }
            var snapshot = _remoteEnvironments.ActiveSnapshot;
            var remoteWorkingDirectory = string.IsNullOrWhiteSpace(snapshot.Definition.WorkspaceRoot)
                ? "."
                : snapshot.Definition.WorkspaceRoot;
            var result = await _remoteEnvironments.ExecuteAsync(
                    new BackendCommandRequest
                    {
                        Executable = tokens[0],
                        Arguments = tokens.Skip(1).ToArray(),
                        WorkingDirectory = remoteWorkingDirectory,
                        Timeout = TimeSpan.FromMinutes(10),
                        MaximumOutputBytes = 4L * 1024 * 1024,
                        SideEffect = BackendSideEffectKind.ExternalSideEffect,
                        IdempotencyKey = $"terminal:{terminalId}:{Guid.NewGuid():N}",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var combined = result.StandardOutput
                           + (string.IsNullOrEmpty(result.StandardError)
                               ? string.Empty
                               : (result.StandardOutput.EndsWith('\n') || result.StandardOutput.Length == 0
                                   ? string.Empty
                                   : Environment.NewLine) + result.StandardError);
            if (combined.Length > 0)
            {
                outputReceived(combined);
            }
            return new ForegroundProcessResult(
                result.RequestId,
                result.ExitCode,
                combined,
                result.TimedOut,
                result.Truncated,
                combined.Length,
                result.WorkingDirectory);
        }

        return await _processes.RunForegroundAsync(
            terminalId,
            command,
            workingDirectory,
            requestedWorkingDirectory: null,
            timeoutSeconds: TerminalProcessManager.MaxForegroundTimeoutSeconds,
            cancellationToken: cancellationToken,
            outputReceived: outputReceived,
            shell: _localShell).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_remoteEnvironments is not null)
        {
            _remoteEnvironments.Changed -= OnRemoteEnvironmentsChanged;
        }
        await _processes.DisposeAsync().ConfigureAwait(false);
    }

    private void OnRemoteEnvironmentsChanged(object? sender, RemoteEnvironmentsChangedEventArgs args) =>
        ExecutionLocationChanged?.Invoke(this, EventArgs.Empty);

    private static class RemoteCommandTokenizer
    {
        public static IReadOnlyList<string> Parse(string command)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            var result = new List<string>();
            var current = new StringBuilder();
            char quote = '\0';
            var escaped = false;
            foreach (var character in command.Trim())
            {
                if (escaped)
                {
                    current.Append(character);
                    escaped = false;
                    continue;
                }
                if (character == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (quote != '\0')
                {
                    if (character == quote)
                    {
                        quote = '\0';
                    }
                    else
                    {
                        current.Append(character);
                    }
                    continue;
                }
                if (character is '\'' or '"')
                {
                    quote = character;
                    continue;
                }
                if (char.IsWhiteSpace(character))
                {
                    Flush(result, current);
                    continue;
                }
                if (character is '|' or '&' or ';' or '<' or '>' or '\r' or '\n')
                {
                    throw new ArgumentException(
                        "Remote Terminal accepts an executable and arguments, not shell operators.",
                        nameof(command));
                }
                current.Append(character);
            }
            if (escaped || quote != '\0')
            {
                throw new ArgumentException("Remote Terminal command contains an incomplete escape or quote.", nameof(command));
            }
            Flush(result, current);
            return result;
        }

        private static void Flush(ICollection<string> target, StringBuilder value)
        {
            if (value.Length == 0)
            {
                return;
            }
            target.Add(value.ToString());
            value.Clear();
        }
    }
}
