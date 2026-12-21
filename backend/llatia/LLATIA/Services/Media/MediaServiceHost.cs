using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services.Media
{
    public enum MediaServiceState
    {
        Disabled,
        Stopped,
        Probing,
        Starting,
        Ready,
        Stopping,
        Failed
    }

    public enum MediaServiceOwnership
    {
        None,
        Attached,
        Owned
    }

    public sealed record MediaServiceSnapshot(
        string ServiceId,
        string DisplayName,
        MediaServiceState State,
        MediaServiceOwnership Ownership,
        string Message,
        int Port,
        Uri? HealthProbeUri,
        int? ProcessId,
        string LogPath,
        DateTimeOffset UpdatedAtUtc);

    public sealed class MediaServiceStateChangedEventArgs(MediaServiceSnapshot snapshot) : EventArgs
    {
        public MediaServiceSnapshot Snapshot { get; } = snapshot;
    }

    public sealed class MediaServiceHostOptions
    {
        public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMinutes(5);
        public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
        public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(15);
        public int LogTailCharacters { get; init; } = 4_096;
    }

    public interface IMediaServiceHost
    {
        event EventHandler<MediaServiceStateChangedEventArgs>? StateChanged;

        IReadOnlyList<MediaServiceSnapshot> GetSnapshots();
        MediaServiceSnapshot GetSnapshot(string serviceId);
        bool TryGetDefinition(string serviceId, out MediaServiceDefinition? definition);
        Task<MediaServiceSnapshot> RefreshStatusAsync(string serviceId, CancellationToken cancellationToken = default);
        Task<MediaServiceSnapshot> StartAsync(string serviceId, CancellationToken cancellationToken = default);
        Task<MediaServiceSnapshot> StopAsync(string serviceId, CancellationToken cancellationToken = default);
    }

    public interface IMediaHealthProbe
    {
        Task<bool> IsHealthyAsync(Uri healthProbeUri, CancellationToken cancellationToken);
    }

    public sealed class HttpMediaHealthProbe : IMediaHealthProbe, IDisposable
    {
        private readonly HttpClient _client;

        public HttpMediaHealthProbe(TimeSpan? requestTimeout = null)
        {
            _client = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
            })
            {
                Timeout = requestTimeout ?? TimeSpan.FromSeconds(2)
            };
        }

        public async Task<bool> IsHealthyAsync(Uri healthProbeUri, CancellationToken cancellationToken)
        {
            if (!healthProbeUri.IsAbsoluteUri
                || healthProbeUri.Scheme != Uri.UriSchemeHttp
                || healthProbeUri.Host != "127.0.0.1"
                || healthProbeUri.UserInfo.Length != 0)
            {
                return false;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, healthProbeUri);
            using var response = await _client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }

        public void Dispose() => _client.Dispose();
    }

    public sealed record MediaProcessLaunchRequest(
        string ServiceId,
        string WorkingDirectory,
        string StartCommand,
        IReadOnlyList<string> Arguments);

    public interface IMediaProcessHandle : IDisposable
    {
        int Id { get; }
        bool HasExited { get; }
        void KillTree();
        Task WaitForExitAsync(CancellationToken cancellationToken);
    }

    public interface IMediaProcessLauncher
    {
        IMediaProcessHandle Start(
            MediaProcessLaunchRequest request,
            Action<string, bool> onOutputLine);
    }

    public sealed class SystemMediaProcessLauncher : IMediaProcessLauncher
    {
        public IMediaProcessHandle Start(
            MediaProcessLaunchRequest request,
            Action<string, bool> onOutputLine)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(onOutputLine);

            var startInfo = CreateStartInfo(request);
            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null) onOutputLine(e.Data, false);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) onOutputLine(e.Data, true);
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException($"Failed to start media service '{request.ServiceId}'.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new SystemMediaProcessHandle(process);
        }

        private static ProcessStartInfo CreateStartInfo(MediaProcessLaunchRequest request)
        {
            var extension = Path.GetExtension(request.StartCommand).ToLowerInvariant();
            ProcessStartInfo startInfo;
            if (extension == ".ps1")
            {
                startInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh");
                startInfo.ArgumentList.Add("-NoLogo");
                startInfo.ArgumentList.Add("-NoProfile");
                startInfo.ArgumentList.Add("-NonInteractive");
                startInfo.ArgumentList.Add("-File");
                startInfo.ArgumentList.Add(request.StartCommand);
            }
            else if (OperatingSystem.IsWindows() && extension is ".cmd" or ".bat")
            {
                startInfo = new ProcessStartInfo("cmd.exe");
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(request.StartCommand);
            }
            else
            {
                startInfo = new ProcessStartInfo(request.StartCommand);
            }

            foreach (var argument in request.Arguments)
                startInfo.ArgumentList.Add(argument);

            startInfo.WorkingDirectory = request.WorkingDirectory;
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding = Encoding.UTF8;
            return startInfo;
        }

        private sealed class SystemMediaProcessHandle(Process process) : IMediaProcessHandle
        {
            public int Id => process.Id;

            public bool HasExited
            {
                get
                {
                    try { return process.HasExited; }
                    catch (InvalidOperationException) { return true; }
                }
            }

            public void KillTree()
            {
                if (!HasExited)
                    process.Kill(entireProcessTree: true);
            }

            public Task WaitForExitAsync(CancellationToken cancellationToken)
                => process.WaitForExitAsync(cancellationToken);

            public void Dispose() => process.Dispose();
        }
    }

    public sealed class MediaServiceHost : IMediaServiceHost, IDisposable, IAsyncDisposable
    {
        private readonly Dictionary<string, RuntimeEntry> _entries;
        private readonly IMediaHealthProbe _healthProbe;
        private readonly IMediaProcessLauncher _processLauncher;
        private readonly MediaServiceHostOptions _options;
        private readonly bool _ownsHealthProbe;
        private int _disposed;

        public MediaServiceHost(AppSettings settings)
            : this(
                settings?.MediaServices ?? throw new ArgumentNullException(nameof(settings)),
                new HttpMediaHealthProbe(),
                new SystemMediaProcessLauncher(),
                options: null,
                logDirectory: null,
                ownsHealthProbe: true)
        {
        }

        public MediaServiceHost(
            IEnumerable<MediaServiceDefinition> definitions,
            IMediaHealthProbe healthProbe,
            IMediaProcessLauncher processLauncher,
            MediaServiceHostOptions? options = null,
            string? logDirectory = null)
            : this(definitions, healthProbe, processLauncher, options, logDirectory, ownsHealthProbe: false)
        {
        }

        private MediaServiceHost(
            IEnumerable<MediaServiceDefinition> definitions,
            IMediaHealthProbe healthProbe,
            IMediaProcessLauncher processLauncher,
            MediaServiceHostOptions? options,
            string? logDirectory,
            bool ownsHealthProbe)
        {
            ArgumentNullException.ThrowIfNull(definitions);
            _healthProbe = healthProbe ?? throw new ArgumentNullException(nameof(healthProbe));
            _processLauncher = processLauncher ?? throw new ArgumentNullException(nameof(processLauncher));
            _options = options ?? new MediaServiceHostOptions();
            ValidateOptions(_options);
            _ownsHealthProbe = ownsHealthProbe;

            var logs = string.IsNullOrWhiteSpace(logDirectory)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "LLATIA",
                    "Logs")
                : Path.GetFullPath(logDirectory);

            _entries = new Dictionary<string, RuntimeEntry>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var source in definitions)
            {
                index++;
                var definition = source?.Clone() ?? new MediaServiceDefinition();
                var configuredId = definition.Id?.Trim() ?? string.Empty;
                var key = configuredId.Length == 0 ? $"invalid-{index}" : configuredId;
                var validation = MediaServiceConfigurationValidator.Validate(definition, requireLauncher: false);
                if (_entries.ContainsKey(key))
                {
                    key = $"{key}-duplicate-{index}";
                    validation = new MediaServiceValidationResult(
                        false,
                        $"Duplicate media service id '{configuredId}' is disabled.");
                }

                var displayName = string.IsNullOrWhiteSpace(definition.DisplayName)
                    ? key
                    : definition.DisplayName.Trim();
                _entries.Add(
                    key,
                    new RuntimeEntry(
                        key,
                        displayName,
                        definition,
                        validation,
                        Path.Combine(logs, $"media-{SanitizeFileName(key)}.log")));
            }
        }

        public event EventHandler<MediaServiceStateChangedEventArgs>? StateChanged;

        public IReadOnlyList<MediaServiceSnapshot> GetSnapshots()
            => _entries.Values
                .OrderBy(entry => entry.ServiceId, StringComparer.OrdinalIgnoreCase)
                .Select(GetCurrentSnapshot)
                .ToArray();

        public MediaServiceSnapshot GetSnapshot(string serviceId)
            => GetCurrentSnapshot(GetEntry(serviceId));

        public bool TryGetDefinition(string serviceId, out MediaServiceDefinition? definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(serviceId)
                || !_entries.TryGetValue(serviceId.Trim(), out var entry))
                return false;

            definition = entry.Definition.Clone();
            return true;
        }

        public async Task<MediaServiceSnapshot> RefreshStatusAsync(
            string serviceId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var entry = GetEntry(serviceId);
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!entry.Validation.IsValid)
                    return Publish(entry, MediaServiceState.Disabled, MediaServiceOwnership.None, entry.Validation.Message);

                Publish(entry, MediaServiceState.Probing, entry.Ownership, "Checking local service health...");
                if (await IsHealthyAsync(entry, cancellationToken).ConfigureAwait(false))
                {
                    var ownership = entry.OwnedProcess is { HasExited: false }
                        ? MediaServiceOwnership.Owned
                        : MediaServiceOwnership.Attached;
                    if (ownership == MediaServiceOwnership.Attached)
                        ClearExitedOwnedProcess(entry);
                    return Publish(
                        entry,
                        MediaServiceState.Ready,
                        ownership,
                        ownership == MediaServiceOwnership.Owned
                            ? "LLATIA-owned service is healthy."
                            : "Healthy external service detected; attached without launching a duplicate.");
                }

                if (entry.OwnedProcess is { HasExited: false })
                {
                    return Publish(
                        entry,
                        MediaServiceState.Failed,
                        MediaServiceOwnership.Owned,
                        WithLogTail(entry, "LLATIA-owned process is running, but its health probe failed."));
                }

                ClearExitedOwnedProcess(entry);
                return Publish(
                    entry,
                    MediaServiceState.Stopped,
                    MediaServiceOwnership.None,
                    "Local service is not running.");
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        public async Task<MediaServiceSnapshot> StartAsync(
            string serviceId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var entry = GetEntry(serviceId);
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!entry.Validation.IsValid)
                    return Publish(entry, MediaServiceState.Disabled, MediaServiceOwnership.None, entry.Validation.Message);

                Publish(entry, MediaServiceState.Probing, entry.Ownership, "Checking for an existing local service...");
                if (await IsHealthyAsync(entry, cancellationToken).ConfigureAwait(false))
                {
                    var ownership = entry.OwnedProcess is { HasExited: false }
                        ? MediaServiceOwnership.Owned
                        : MediaServiceOwnership.Attached;
                    if (ownership == MediaServiceOwnership.Attached)
                        ClearExitedOwnedProcess(entry);
                    return Publish(
                        entry,
                        MediaServiceState.Ready,
                        ownership,
                        ownership == MediaServiceOwnership.Owned
                            ? "LLATIA-owned service is already healthy."
                            : "Healthy external service detected; attached without launching a duplicate.");
                }

                if (entry.OwnedProcess is { HasExited: false })
                    await TerminateOwnedProcessAsync(entry, CancellationToken.None).ConfigureAwait(false);
                else
                    ClearExitedOwnedProcess(entry);

                var launcher = MediaServiceConfigurationValidator.Validate(entry.Definition);
                if (!launcher.IsValid)
                    return Publish(entry, MediaServiceState.Stopped, MediaServiceOwnership.None, launcher.Message);

                Directory.CreateDirectory(Path.GetDirectoryName(entry.LogPath)!);
                AppendLog(entry, $"--- Starting {entry.DisplayName} ---", isError: false);
                entry.ReadyPatternMatched = false;

                var request = new MediaProcessLaunchRequest(
                    entry.ServiceId,
                    launcher.ResolvedWorkingDirectory!,
                    launcher.ResolvedStartCommand!,
                    entry.Definition.Arguments?.ToArray() ?? Array.Empty<string>());
                try
                {
                    entry.OwnedProcess = _processLauncher.Start(
                        request,
                        (line, isError) => OnProcessOutput(entry, line, isError));
                }
                catch (Exception ex)
                {
                    return Publish(
                        entry,
                        MediaServiceState.Failed,
                        MediaServiceOwnership.None,
                        WithLogTail(entry, $"Could not start {entry.DisplayName}: {ex.Message}"));
                }

                Publish(
                    entry,
                    MediaServiceState.Starting,
                    MediaServiceOwnership.Owned,
                    $"Started process {entry.OwnedProcess.Id}; waiting for health probe...");

                var startedAt = Stopwatch.GetTimestamp();
                var reportedReady = false;
                while (Stopwatch.GetElapsedTime(startedAt) < _options.StartupTimeout)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.OwnedProcess is null || entry.OwnedProcess.HasExited)
                    {
                        ClearExitedOwnedProcess(entry);
                        return Publish(
                            entry,
                            MediaServiceState.Failed,
                            MediaServiceOwnership.None,
                            WithLogTail(entry, $"{entry.DisplayName} exited before becoming healthy."));
                    }

                    if (await IsHealthyAsync(entry, cancellationToken).ConfigureAwait(false))
                    {
                        return Publish(
                            entry,
                            MediaServiceState.Ready,
                            MediaServiceOwnership.Owned,
                            "Health probe is green; LLATIA owns this process.");
                    }

                    if (!reportedReady && entry.ReadyPatternMatched)
                    {
                        reportedReady = true;
                        Publish(
                            entry,
                            MediaServiceState.Starting,
                            MediaServiceOwnership.Owned,
                            "Startup output reported ready; waiting for the HTTP health probe...");
                    }

                    await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
                }

                await TerminateOwnedProcessAsync(entry, CancellationToken.None).ConfigureAwait(false);
                return Publish(
                    entry,
                    MediaServiceState.Failed,
                    MediaServiceOwnership.None,
                    WithLogTail(
                        entry,
                        $"{entry.DisplayName} did not become healthy within {_options.StartupTimeout.TotalSeconds:0} seconds."));
            }
            catch (OperationCanceledException)
            {
                if (entry.OwnedProcess is not null)
                    await TerminateOwnedProcessAsync(entry, CancellationToken.None).ConfigureAwait(false);
                Publish(entry, MediaServiceState.Stopped, MediaServiceOwnership.None, "Startup was cancelled.");
                throw;
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        public async Task<MediaServiceSnapshot> StopAsync(
            string serviceId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var entry = GetEntry(serviceId);
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (entry.Ownership == MediaServiceOwnership.Attached)
                {
                    return Publish(
                        entry,
                        MediaServiceState.Stopped,
                        MediaServiceOwnership.None,
                        "Detached from the externally started service; its process was left running.");
                }

                if (entry.OwnedProcess is not null)
                {
                    Publish(
                        entry,
                        MediaServiceState.Stopping,
                        MediaServiceOwnership.Owned,
                        "Stopping the LLATIA-owned process tree...");
                    await TerminateOwnedProcessAsync(entry, cancellationToken).ConfigureAwait(false);
                    return Publish(
                        entry,
                        MediaServiceState.Stopped,
                        MediaServiceOwnership.None,
                        "LLATIA-owned process tree stopped.");
                }

                return Publish(
                    entry,
                    entry.Validation.IsValid ? MediaServiceState.Stopped : MediaServiceState.Disabled,
                    MediaServiceOwnership.None,
                    entry.Validation.IsValid ? "Local service is stopped." : entry.Validation.Message);
            }
            finally
            {
                entry.Gate.Release();
            }
        }

        private RuntimeEntry GetEntry(string serviceId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(serviceId);
            if (_entries.TryGetValue(serviceId.Trim(), out var entry))
                return entry;
            throw new KeyNotFoundException($"Unknown media service '{serviceId}'.");
        }

        private async Task<bool> IsHealthyAsync(RuntimeEntry entry, CancellationToken cancellationToken)
        {
            try
            {
                return await _healthProbe.IsHealthyAsync(
                    entry.Validation.HealthProbeUri!,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (HttpRequestException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private async Task TerminateOwnedProcessAsync(RuntimeEntry entry, CancellationToken cancellationToken)
        {
            var process = entry.OwnedProcess;
            entry.OwnedProcess = null;
            if (process is null)
                return;

            try
            {
                process.KillTree();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_options.StopTimeout);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                AppendLog(entry, "Timed out waiting for the owned process tree to exit.", isError: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                AppendLog(entry, $"Failed to stop owned process tree: {ex.Message}", isError: true);
            }
            finally
            {
                process.Dispose();
            }
        }

        private void ClearExitedOwnedProcess(RuntimeEntry entry)
        {
            if (entry.OwnedProcess is not { } process)
                return;
            if (!process.HasExited)
                return;
            entry.OwnedProcess = null;
            process.Dispose();
        }

        private void OnProcessOutput(RuntimeEntry entry, string line, bool isError)
        {
            AppendLog(entry, line, isError);
            if (entry.Validation.ReadyPattern is null || entry.ReadyPatternMatched)
                return;
            try
            {
                if (entry.Validation.ReadyPattern.IsMatch(line))
                    entry.ReadyPatternMatched = true;
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
            }
        }

        private static void AppendLog(RuntimeEntry entry, string line, bool isError)
        {
            try
            {
                lock (entry.LogSync)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.LogPath)!);
                    File.AppendAllText(
                        entry.LogPath,
                        $"{DateTimeOffset.UtcNow:O} [{(isError ? "stderr" : "stdout")}] {line}{Environment.NewLine}",
                        Encoding.UTF8);
                }
            }
            catch
            {
            }
        }

        private string WithLogTail(RuntimeEntry entry, string message)
        {
            var tail = ReadLogTail(entry.LogPath, _options.LogTailCharacters);
            return tail.Length == 0 ? message : $"{message}{Environment.NewLine}Log tail:{Environment.NewLine}{tail}";
        }

        private static string ReadLogTail(string path, int maxCharacters)
        {
            try
            {
                if (maxCharacters == 0 || !File.Exists(path)) return string.Empty;
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var byteBudget = Math.Min(stream.Length, Math.Max(256L, (long)maxCharacters * 4));
                stream.Seek(-byteBudget, SeekOrigin.End);
                var buffer = new byte[checked((int)byteBudget)];
                var read = stream.Read(buffer, 0, buffer.Length);
                var text = Encoding.UTF8.GetString(buffer, 0, read);
                return text.Length <= maxCharacters ? text.TrimEnd() : text[^maxCharacters..].TrimEnd();
            }
            catch
            {
                return string.Empty;
            }
        }

        private MediaServiceSnapshot GetCurrentSnapshot(RuntimeEntry entry)
        {
            if (entry.Ownership == MediaServiceOwnership.Owned
                && entry.OwnedProcess is { HasExited: true })
            {
                ClearExitedOwnedProcess(entry);
                return Publish(
                    entry,
                    MediaServiceState.Failed,
                    MediaServiceOwnership.None,
                    WithLogTail(entry, $"{entry.DisplayName} exited unexpectedly."));
            }

            lock (entry.StateSync)
                return CreateSnapshot(entry);
        }

        private MediaServiceSnapshot Publish(
            RuntimeEntry entry,
            MediaServiceState state,
            MediaServiceOwnership ownership,
            string message)
        {
            MediaServiceSnapshot snapshot;
            lock (entry.StateSync)
            {
                entry.State = state;
                entry.Ownership = ownership;
                entry.Message = message;
                entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
                snapshot = CreateSnapshot(entry);
            }
            StateChanged?.Invoke(this, new MediaServiceStateChangedEventArgs(snapshot));
            return snapshot;
        }

        private static MediaServiceSnapshot CreateSnapshot(RuntimeEntry entry)
        {
            int? processId = null;
            try
            {
                if (entry.OwnedProcess is { HasExited: false } process)
                    processId = process.Id;
            }
            catch (InvalidOperationException)
            {
                processId = null;
            }

            return new MediaServiceSnapshot(
                entry.ServiceId,
                entry.DisplayName,
                entry.State,
                entry.Ownership,
                entry.Message,
                entry.Definition.Port,
                entry.Validation.HealthProbeUri,
                processId,
                entry.LogPath,
                entry.UpdatedAtUtc);
        }

        private static string SanitizeFileName(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
            return new string(chars);
        }

        private static void ValidateOptions(MediaServiceHostOptions options)
        {
            if (options.StartupTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "Startup timeout must be positive.");
            if (options.PollInterval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "Poll interval must be positive.");
            if (options.StopTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options), "Stop timeout must be positive.");
            if (options.LogTailCharacters < 0)
                throw new ArgumentOutOfRangeException(nameof(options), "Log tail size cannot be negative.");
        }

        private void ThrowIfDisposed()
            => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        public void Dispose()
            => DisposeCoreAsync().AsTask().GetAwaiter().GetResult();

        public ValueTask DisposeAsync() => DisposeCoreAsync();

        private async ValueTask DisposeCoreAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            foreach (var entry in _entries.Values)
            {
                await entry.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (entry.OwnedProcess is not null)
                        await TerminateOwnedProcessAsync(entry, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    entry.Gate.Release();
                    entry.Gate.Dispose();
                }
            }

            if (_ownsHealthProbe && _healthProbe is IDisposable disposable)
                disposable.Dispose();
        }

        private sealed class RuntimeEntry
        {
            public RuntimeEntry(
                string serviceId,
                string displayName,
                MediaServiceDefinition definition,
                MediaServiceValidationResult validation,
                string logPath)
            {
                ServiceId = serviceId;
                DisplayName = displayName;
                Definition = definition;
                Validation = validation;
                LogPath = logPath;
                State = validation.IsValid ? MediaServiceState.Stopped : MediaServiceState.Disabled;
                Message = validation.IsValid ? "Local service is stopped." : validation.Message;
                UpdatedAtUtc = DateTimeOffset.UtcNow;
            }

            public string ServiceId { get; }
            public string DisplayName { get; }
            public MediaServiceDefinition Definition { get; }
            public MediaServiceValidationResult Validation { get; }
            public string LogPath { get; }
            public SemaphoreSlim Gate { get; } = new(1, 1);
            public object StateSync { get; } = new();
            public object LogSync { get; } = new();
            public MediaServiceState State { get; set; }
            public MediaServiceOwnership Ownership { get; set; }
            public string Message { get; set; }
            public DateTimeOffset UpdatedAtUtc { get; set; }
            public IMediaProcessHandle? OwnedProcess { get; set; }
            public volatile bool ReadyPatternMatched;
        }
    }
}
