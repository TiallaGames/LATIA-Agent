using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LLATIA.Agent.Network;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Secrets;
using LLATIA.Core.Agents;
using LLATIA.Core.Plugins;
using LLATIA.PluginSdk;

namespace LLATIA.Services.Plugins;

public sealed class PluginRuntimeSupervisor : IPluginRuntimeSupervisor
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CircuitDuration = TimeSpan.FromMinutes(2);
    private const int CircuitFailureThreshold = 3;
    private const int QuarantineFailureThreshold = 5;
    private const int MaximumFileBytes = 512 * 1024;
    private const int MaximumPrivateDataFiles = 256;
    private const int MaximumPrivateDataDirectories = 64;
    private const long MaximumPrivateDataBytes = 8L * 1024 * 1024;
    private const int MaximumPrivatePathSegments = 12;
    private const int MaximumPrivatePathSegmentCharacters = 64;
    private const int MaximumPrivateRelativePathCharacters = 512;
    private const int MaximumSecretInputCharacters = 64 * 1024;

    private readonly IExecutionBroker _executionBroker;
    private readonly string _managedPackagesRoot;
    private readonly string _privateDataRoot;
    private readonly string _hostExecutable;
    private readonly Func<INetworkPolicyBroker?> _networkPolicy;
    private readonly Func<ISecretSource?> _secretSource;
    private readonly PluginEnterprisePolicy _enterprisePolicy;
    private readonly IPluginNetworkGrantManager _networkGrants;
    private readonly ConcurrentDictionary<string, RuntimeSlot> _slots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _privateDataGates =
        new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public PluginRuntimeSupervisor(
        IExecutionBroker executionBroker,
        string managedPackagesRoot,
        string privateDataRoot,
        string hostExecutable,
        PluginEnterprisePolicy? enterprisePolicy = null,
        IPluginNetworkGrantManager? networkGrants = null,
        Func<INetworkPolicyBroker?>? networkPolicy = null,
        Func<ISecretSource?>? secretSource = null)
    {
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _managedPackagesRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedPackagesRoot));
        _privateDataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateDataRoot));
        _hostExecutable = Path.GetFullPath(hostExecutable);
        _enterprisePolicy = enterprisePolicy ?? PluginEnterprisePolicy.Default;
        _networkGrants = networkGrants ?? NullPluginNetworkGrantManager.Instance;
        _networkPolicy = networkPolicy ?? (() => null);
        _secretSource = secretSource ?? (() => null);
    }

    public IReadOnlyList<PluginRuntimeHealth> Health => _slots.Values
        .Select(slot => slot.Snapshot())
        .OrderBy(item => item.PluginId, StringComparer.Ordinal)
        .ToArray();

    public async ValueTask<PluginDescriptor> StartAsync(
        AgentPlugin plugin,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(plugin);
        if (plugin.Manifest.Kind != AgentPluginKind.Code || plugin.Manifest.Entrypoint is null)
            throw new InvalidOperationException("Plugin has no signed code entrypoint.");

        var slot = _slots.GetOrAdd(plugin.Id.Value, static id => new RuntimeSlot(id));
        await slot.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = slot.Snapshot();
            if (snapshot.State == PluginRuntimeState.Quarantined)
                throw new InvalidOperationException("Plugin runtime is quarantined.");
            if (snapshot.State == PluginRuntimeState.OpenCircuit
                && snapshot.CircuitOpenUntilUtc is { } openUntil
                && openUntil > DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Plugin runtime circuit is open.");

            var current = slot.Instance;
            if (current is not null && current.IsAlive)
                return current.Descriptor
                       ?? throw new InvalidOperationException("PluginHost has not completed initialization.");
            if (current is not null)
            {
                slot.Instance = null;
                await current.DisposeAsync().ConfigureAwait(false);
            }

            try
            {
                VerifyManagedPackage(plugin);
            }
            catch (Exception exception)
            {
                slot.MarkQuarantined(SafeReason(exception));
                _networkGrants.Remove(plugin.Id);
                throw new InvalidOperationException("Managed plugin package verification failed.");
            }

            slot.MarkStarting();
            PluginHostConnection? connection = null;
            try
            {
                var entrypoint = plugin.Manifest.Entrypoint;
                var assemblyPath = ResolveUnder(plugin.InstallPath, entrypoint.AssemblyPath);
                var privateRoot = Path.Combine(_privateDataRoot, SafeToken(plugin.Id.Value));
                EnsurePrivateDataRoot(privateRoot);
                var binding = new PluginAuthorizationBinding(
                    plugin.Id,
                    plugin.ApprovedPackageDigestSha256,
                    plugin.ApprovedPermissionFingerprint);

                var lease = _executionBroker.AcquireLease(
                    plugin.InstallPath,
                    DefaultExecutionBroker.PluginHostProfileId,
                    TimeSpan.FromHours(8));
                try
                {
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = _hostExecutable,
                        WorkingDirectory = plugin.InstallPath,
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardInputEncoding = new UTF8Encoding(false),
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    startInfo.Environment.Clear();
                    CopyHostRuntimeVariable(startInfo, "SystemRoot");
                    CopyHostRuntimeVariable(startInfo, "WINDIR");
                    var process = await _executionBroker.StartProcessAsync(
                        startInfo,
                        lease,
                        new ExecutionProcessOptions
                        {
                            RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                            Timeout = TimeSpan.FromHours(8),
                            MaxOutputBytes = 2L * 1024 * 1024,
                        },
                        cancellationToken).ConfigureAwait(false);
                    connection = new PluginHostConnection(
                        process,
                        lease,
                        (call, token) => HandleBrokerCallAsync(plugin, binding, privateRoot, call, token));
                }
                catch
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                using var startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startCts.CancelAfter(StartTimeout);
                var descriptor = await connection.CallAsync<PluginDescriptor>(
                    "host.start",
                    new PluginHostStartRequest
                    {
                        PluginId = plugin.Id.Value,
                        PluginVersion = plugin.Manifest.Version.ToString(),
                        AssemblyPath = assemblyPath,
                        EntryType = entrypoint.TypeName,
                        PrivateDataRoot = "plugin-data",
                        GrantedCapabilityIds = GrantedCapabilityIds(plugin.Manifest),
                    },
                    startCts.Token).ConfigureAwait(false);
                connection.Descriptor = descriptor;
                slot.Instance = connection;
                slot.MarkReady(connection.Process.Backend.ToString());
                return descriptor;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                slot.MarkStopped();
                throw;
            }
            catch (Exception exception)
            {
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                slot.RegisterFailure(SafeReason(exception), timeout: exception is TimeoutException or OperationCanceledException);
                throw new InvalidOperationException("PluginHost failed to start.");
            }
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    public async ValueTask StopAsync(
        AgentPluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        if (!_slots.TryGetValue(pluginId.Value, out var slot)) return;
        await slot.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = slot.Instance;
            slot.Instance = null;
            if (connection is not null)
            {
                try
                {
                    using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    stopCts.CancelAfter(StopTimeout);
                    await connection.CallAsync<JsonElement>(
                        "host.stop",
                        new { },
                        stopCts.Token).ConfigureAwait(false);
                }
                catch { }
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            if (slot.Snapshot().State != PluginRuntimeState.Quarantined)
                slot.MarkStopped();
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    public async ValueTask<PluginInvocationResult> InvokeAsync(
        AgentPlugin plugin,
        PluginInvocation invocation,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentNullException.ThrowIfNull(invocation);
        var slot = _slots.GetOrAdd(plugin.Id.Value, static id => new RuntimeSlot(id));
        var health = slot.Snapshot();
        if (health.State == PluginRuntimeState.Quarantined)
            throw new InvalidOperationException("Plugin runtime is quarantined.");
        if (health.CircuitOpenUntilUtc is { } openUntil && openUntil > DateTimeOffset.UtcNow)
            return PluginInvocationResult.Failure("circuit_open", "Plugin runtime circuit is temporarily open.");

        var connection = slot.Instance;
        if (connection is null || !connection.IsAlive)
        {
            await StartAsync(plugin, cancellationToken).ConfigureAwait(false);
            connection = slot.Instance ?? throw new InvalidOperationException("PluginHost did not start.");
        }

        var timeout = ResolveInvocationTimeout(plugin.Manifest, invocation);
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        callCts.CancelAfter(timeout);
        try
        {
            var effective = invocation with
            {
                DeadlineUtc = DateTimeOffset.UtcNow + timeout,
            };
            var result = await connection.CallAsync<PluginInvocationResult>(
                "plugin.invoke",
                effective,
                callCts.Token).ConfigureAwait(false);
            slot.RegisterInvocationSuccess();
            return BoundInvocationResult(plugin.Manifest, invocation, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PluginInvocationResult.Failure("plugin_cancelled", "Plugin invocation was cancelled.");
        }
        catch (PluginRpcException exception) when (exception.Code is "plugin_busy" or "host_busy")
        {
            return PluginInvocationResult.Failure(exception.Code, "Plugin invocation capacity is temporarily exhausted.");
        }
        catch (Exception exception)
        {
            var quarantined = slot.RegisterFailure(
                SafeReason(exception),
                timeout: exception is TimeoutException or OperationCanceledException);
            if (quarantined)
            {
                _networkGrants.Remove(plugin.Id);
                throw new InvalidOperationException("Plugin runtime was quarantined after repeated failures.");
            }
            return PluginInvocationResult.Failure(
                exception is TimeoutException or OperationCanceledException ? "plugin_timeout" : "plugin_rpc_failure",
                "Plugin invocation failed inside the isolated runtime.");
        }
    }

    public async ValueTask QuarantineAsync(
        AgentPluginId pluginId,
        string redactedReason,
        CancellationToken cancellationToken = default)
    {
        var slot = _slots.GetOrAdd(pluginId.Value, static id => new RuntimeSlot(id));
        await slot.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var instance = slot.Instance;
            slot.Instance = null;
            slot.MarkQuarantined(Clip(SecretRedactor.Redact(redactedReason), 160));
            _networkGrants.Remove(pluginId);
            if (instance is not null) await instance.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    public async ValueTask<bool> ClearQuarantineAsync(
        AgentPluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        if (!_slots.TryGetValue(pluginId.Value, out var slot)) return false;
        await slot.Lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slot.Snapshot().State != PluginRuntimeState.Quarantined) return false;
            slot.ClearQuarantine();
            return true;
        }
        finally
        {
            slot.Lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var slot in _slots.Values)
        {
            await slot.Lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (slot.Instance is { } instance)
                {
                    slot.Instance = null;
                    await instance.DisposeAsync().ConfigureAwait(false);
                }
                slot.MarkStopped();
            }
            finally
            {
                slot.Lifecycle.Release();
                slot.Lifecycle.Dispose();
            }
        }
        _slots.Clear();
        foreach (var gate in _privateDataGates.Values) gate.Dispose();
        _privateDataGates.Clear();
    }

    private void VerifyManagedPackage(AgentPlugin plugin)
    {
        if (!File.Exists(_hostExecutable))
            throw new FileNotFoundException("PluginHost executable is unavailable.");
        VerifyTrustedHostBinary();
        var install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plugin.InstallPath));
        if (!IsUnder(_managedPackagesRoot, install))
            throw new UnauthorizedAccessException("PluginHost can only launch an installed managed package.");
        var relative = Path.GetRelativePath(_managedPackagesRoot, install).Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        if (relative.Length != 2)
            throw new UnauthorizedAccessException("Managed package path is not digest-addressed.");

        var approvedDigest = plugin.ApprovedPackageDigestSha256;
        var permissionFingerprint = PluginPermissionSet.Fingerprint(plugin.Manifest);
        if (approvedDigest.Length != 64 || approvedDigest.Any(character => !Uri.IsHexDigit(character))
            || !string.Equals(permissionFingerprint, plugin.ApprovedPermissionFingerprint, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Plugin package permissions are not authorized.");
        if (!relative[1].EndsWith("-" + approvedDigest[..16].ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Managed package directory does not match its approved digest.");

        var validation = PluginValidator.Validate(install, enterprisePolicy: _enterprisePolicy);
        if (!validation.Result.Valid
            || validation.Result.Signature != AgentPluginSignatureStatus.SignatureValid
            || validation.Manifest is null
            || validation.Manifest.Kind != AgentPluginKind.Code
            || !validation.Manifest.Id.Equals(plugin.Id)
            || !string.Equals(validation.Manifest.Version.ToString(), plugin.Manifest.Version.ToString(), StringComparison.Ordinal)
            || !string.Equals(validation.Result.PublisherId, plugin.Manifest.Publisher?.Id, StringComparison.Ordinal)
            || !string.Equals(
                validation.Result.PublisherCertificateSha256,
                PluginEnterprisePolicy.NormalizeSha256(plugin.Manifest.Publisher?.CertificateSha256),
                StringComparison.Ordinal)
            || !string.Equals(validation.Result.PackageDigestSha256, approvedDigest, StringComparison.Ordinal)
            || !string.Equals(plugin.Checksum, approvedDigest, StringComparison.Ordinal)
            || !string.Equals(
                PluginPermissionSet.Fingerprint(validation.Manifest),
                permissionFingerprint,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Managed package digest changed after authorization.");
    }

    private async ValueTask<PluginBrokerResult> HandleBrokerCallAsync(
        AgentPlugin plugin,
        PluginAuthorizationBinding binding,
        string privateRoot,
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!_networkGrants.IsAuthorizationActive(
                    binding.PluginId,
                    binding.PackageDigest,
                    binding.PermissionFingerprint)
                || !plugin.Id.Equals(binding.PluginId)
                || !string.Equals(plugin.ApprovedPackageDigestSha256, binding.PackageDigest, StringComparison.Ordinal)
                || !string.Equals(plugin.Checksum, binding.PackageDigest, StringComparison.Ordinal)
                || !string.Equals(plugin.ApprovedPermissionFingerprint, binding.PermissionFingerprint, StringComparison.Ordinal)
                || !string.Equals(
                    binding.PermissionFingerprint,
                    PluginPermissionSet.Fingerprint(plugin.Manifest),
                    StringComparison.Ordinal))
                return PluginBrokerResult.Denied("authorization_changed", "Plugin authorization no longer matches its signed manifest.");

            return call.Operation switch
            {
                "filesystem.read" => await ReadFileAsync(plugin.Manifest, privateRoot, call, cancellationToken).ConfigureAwait(false),
                "filesystem.write" => await WriteFileAsync(plugin.Manifest, privateRoot, call, cancellationToken).ConfigureAwait(false),
                "network.send" => await SendNetworkAsync(plugin, call, cancellationToken).ConfigureAwait(false),
                _ when call.Operation.StartsWith("secret.", StringComparison.Ordinal) =>
                    await UseSecretAsync(plugin, call, cancellationToken).ConfigureAwait(false),
                _ => PluginBrokerResult.Denied("operation_not_declared", "Broker operation is not supported."),
            };
        }
        catch (Exception exception)
        {
            return PluginBrokerResult.Denied("broker_failure", SafeReason(exception));
        }
    }

    private async ValueTask<PluginBrokerResult> ReadFileAsync(
        AgentPluginManifest manifest,
        string privateRoot,
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        var capability = manifest.FileSystemCapabilities.FirstOrDefault(item =>
            string.Equals(item.Id, call.CapabilityId, StringComparison.Ordinal));
        if (capability is null || !capability.Read || !string.Equals(capability.Root, "plugin-data", StringComparison.Ordinal))
            return PluginBrokerResult.Denied("filesystem_denied", "Signed filesystem read capability does not allow this request.");
        if (!TryResolvePrivatePath(privateRoot, call.Path, out var path))
            return PluginBrokerResult.Denied("path_denied", "Filesystem path is outside plugin private data.");
        await using var lease = _executionBroker.AcquireLease(
            privateRoot,
            DefaultExecutionBroker.ReadOnlyProfileId,
            TimeSpan.FromSeconds(30));
        try
        {
            await using var secured = SafePathOperationGuard.OpenExistingFile(lease, path, FileAccess.Read);
            if (secured.Length > MaximumFileBytes)
                return PluginBrokerResult.Denied("file_denied", "Requested plugin data file is too large.");
            var content = new byte[checked((int)secured.Length)];
            var offset = 0;
            while (offset < content.Length)
            {
                var read = await secured.Stream.ReadAsync(content.AsMemory(offset), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Plugin data file changed while being read.");
                offset += read;
            }
            return new PluginBrokerResult { Success = true, Content = content, ContentType = "application/octet-stream" };
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return PluginBrokerResult.Denied("file_missing", "Requested plugin data file does not exist.");
        }
    }

    private async ValueTask<PluginBrokerResult> WriteFileAsync(
        AgentPluginManifest manifest,
        string privateRoot,
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        var capability = manifest.FileSystemCapabilities.FirstOrDefault(item =>
            string.Equals(item.Id, call.CapabilityId, StringComparison.Ordinal));
        if (capability is null || !capability.Write || !string.Equals(capability.Root, "plugin-data", StringComparison.Ordinal))
            return PluginBrokerResult.Denied("filesystem_denied", "Signed filesystem write capability does not allow this request.");
        if (call.Content is null || call.Content.Length > MaximumFileBytes
            || !TryResolvePrivatePath(privateRoot, call.Path, out var path))
            return PluginBrokerResult.Denied("write_denied", "Plugin data write is outside its quota or private root.");
        var gate = _privateDataGates.GetOrAdd(privateRoot, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var lease = _executionBroker.AcquireLease(
                privateRoot,
                ExecutionProfile.WorkspaceWriteProfileId,
                TimeSpan.FromSeconds(30));
            var parent = Path.GetDirectoryName(path)!;
            await using var rootGuard = SafePathOperationGuard.OpenDirectory(
                lease, privateRoot, write: true, create: true);
            var usage = MeasurePrivateData(lease, privateRoot, path);
            var projectedFiles = usage.FileCount + (usage.TargetExists ? 0 : 1);
            var projectedBytes = checked(usage.TotalBytes - usage.TargetBytes + call.Content.LongLength);
            var projectedDirectories = usage.DirectoryCount + CountMissingDirectories(privateRoot, parent);
            if (projectedFiles > MaximumPrivateDataFiles
                || projectedDirectories > MaximumPrivateDataDirectories
                || projectedBytes > MaximumPrivateDataBytes)
                return PluginBrokerResult.Denied("write_quota", "Plugin private data exceeds its file, directory, or byte quota.");

            await using var parentGuard = SafePathOperationGuard.OpenDirectory(
                lease, parent, write: true, create: true);

            var temporaryPath = Path.Combine(parent, $".llatia-write-{Guid.NewGuid():N}.tmp");
            await using var temporary = SafePathOperationGuard.CreateNewFileForUpdate(lease, temporaryPath);
            try
            {
                await temporary.Stream.WriteAsync(call.Content, cancellationToken).ConfigureAwait(false);
                await temporary.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                temporary.Stream.Flush(flushToDisk: true);
                if (usage.TargetExists) temporary.ReplaceFileTo(path);
                else temporary.MoveFileTo(path);
            }
            catch
            {
                try { temporary.DeleteFile(); } catch { }
                throw;
            }
            return new PluginBrokerResult { Success = true, StatusCode = 204 };
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<PluginBrokerResult> SendNetworkAsync(
        AgentPlugin plugin,
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        var capability = plugin.Manifest.NetworkCapabilities.FirstOrDefault(item =>
            string.Equals(item.Id, call.CapabilityId, StringComparison.Ordinal));
        if (capability is null
            || !Uri.TryCreate(call.Uri, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || (!uri.IsDefaultPort && uri.Port != 443))
            return PluginBrokerResult.Denied("network_denied", "Signed network capability does not allow this request.");
        var method = (call.Method ?? string.Empty).Trim().ToUpperInvariant();
        if (!capability.Methods.Contains(method, StringComparer.Ordinal)
            || !capability.Domains.Any(domain => DomainMatches(domain, uri.IdnHost))
            || (call.Content?.LongLength ?? 0) > capability.MaximumRequestBytes)
            return PluginBrokerResult.Denied("network_scope_denied", "HTTP method, domain, or request size is outside the signed capability.");
        var policy = _networkPolicy();
        if (policy is null)
            return PluginBrokerResult.Denied("network_broker_unavailable", "Desktop network policy broker is unavailable.");

        var scopedPolicy = new PluginScopedNetworkPolicyBroker(
            policy,
            _networkGrants,
            plugin.Id,
            plugin.ApprovedPackageDigestSha256,
            plugin.ApprovedPermissionFingerprint,
            capability);
        using var factory = new BrokeredHttpClientFactory(scopedPolicy);
        using var client = factory.CreateClient(new NetworkClientDescriptor
        {
            Purpose = NetworkPurpose.ToolConnector,
            ToolName = $"plugin:{plugin.Id.Value}:{capability.Id}",
            ExecutionProfileId = $"plugin:{plugin.Id.Value}",
            DataClassification = NetworkDataClassification.Internal,
            MaximumRedirectHops = 0,
            MaximumUploadBytes = capability.MaximumRequestBytes,
            MaximumDownloadBytes = capability.MaximumResponseBytes,
        });
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (call.Content is { Length: > 0 }) request.Content = new ByteArrayContent(call.Content);
        foreach (var header in call.Headers)
        {
            if (string.Equals(header.Key, "Accept", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Accept.ParseAdd(header.Value);
            }
            else if (string.Equals(header.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)
                     && request.Content is not null
                     && MediaTypeHeaderValue.TryParse(header.Value, out var contentType))
            {
                request.Content.Headers.ContentType = contentType;
            }
            else
            {
                return PluginBrokerResult.Denied("header_denied", "Only Accept and Content-Type headers are brokerable without a secret operation.");
            }
        }
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.LongLength > capability.MaximumResponseBytes)
            return PluginBrokerResult.Denied("response_too_large", "Network response exceeded the signed capability quota.");
        return new PluginBrokerResult
        {
            Success = true,
            Content = bytes,
            ContentType = response.Content.Headers.ContentType?.MediaType,
            StatusCode = (int)response.StatusCode,
        };
    }

    private async ValueTask<PluginBrokerResult> UseSecretAsync(
        AgentPlugin plugin,
        PluginBrokerCall call,
        CancellationToken cancellationToken)
    {
        var capability = plugin.Manifest.SecretCapabilities.FirstOrDefault(item =>
            string.Equals(item.Id, call.CapabilityId, StringComparison.Ordinal));
        if (capability is null)
            return PluginBrokerResult.Denied("secret_denied", "Secret scope is not declared by the signed manifest.");
        var source = _secretSource();
        if (source is null)
            return PluginBrokerResult.Denied("secret_broker_unavailable", "Desktop secret broker is unavailable.");
        var handle = await source.ResolveAsync(new SecretRequest
        {
            Scope = capability.Scope,
            CandidateNames = [capability.Scope],
            AllowPersistentStore = true,
        }, cancellationToken).ConfigureAwait(false);
        if (handle is null)
            return capability.Optional
                ? PluginBrokerResult.Denied("secret_missing_optional", "Optional secret is not configured.")
                : PluginBrokerResult.Denied("secret_missing", "Required secret is not configured.");

        var operation = call.Operation["secret.".Length..];
        if (operation == "present")
            return new PluginBrokerResult { Success = true, StatusCode = 204 };
        if (operation != "hmac-sha256"
            || call.Input.ValueKind != JsonValueKind.Object
            || !call.Input.TryGetProperty("message", out var messageElement)
            || messageElement.ValueKind != JsonValueKind.String
            || (messageElement.GetString()?.Length ?? 0) > MaximumSecretInputCharacters)
            return PluginBrokerResult.Denied("secret_operation_denied", "Secret operation is unsupported or invalid.");

        var message = Encoding.UTF8.GetBytes(messageElement.GetString() ?? string.Empty);
        await using var lease = await source.LeaseAsync(handle, cancellationToken).ConfigureAwait(false);
        var digest = await lease.UseAsync((material, _) =>
        {
            var byteCount = Encoding.UTF8.GetByteCount(material.Span);
            var key = new byte[byteCount];
            Encoding.UTF8.GetBytes(material.Span, key);
            try
            {
                using var hmac = new HMACSHA256(key);
                return ValueTask.FromResult(hmac.ComputeHash(message));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }, cancellationToken).ConfigureAwait(false);
        return new PluginBrokerResult { Success = true, Content = digest, ContentType = "application/octet-stream" };
    }

    private static PluginInvocationResult BoundInvocationResult(
        AgentPluginManifest manifest,
        PluginInvocation invocation,
        PluginInvocationResult result)
    {
        var maximum = invocation.Kind == PluginInvocationKind.Tool
            ? manifest.Tools.FirstOrDefault(item =>
                string.Equals(item.Id, invocation.Target, StringComparison.Ordinal)
                || string.Equals(item.Name, invocation.Target, StringComparison.Ordinal))?.MaximumResultCharacters ?? 64_000
            : 64_000;
        var json = result.Output.ValueKind == JsonValueKind.Undefined ? string.Empty : result.Output.GetRawText();
        if (json.Length > maximum)
            return PluginInvocationResult.Failure("result_too_large", "Plugin result exceeded its signed contribution quota.");
        return result with { RedactedError = result.RedactedError is null ? null : Clip(SecretRedactor.Redact(result.RedactedError), 320) };
    }

    private static TimeSpan ResolveInvocationTimeout(AgentPluginManifest manifest, PluginInvocation invocation)
    {
        var milliseconds = invocation.Kind switch
        {
            PluginInvocationKind.Tool => manifest.Tools.FirstOrDefault(item =>
                string.Equals(item.Id, invocation.Target, StringComparison.Ordinal)
                || string.Equals(item.Name, invocation.Target, StringComparison.Ordinal))?.TimeoutMilliseconds ?? 30_000,
            PluginInvocationKind.Background => (manifest.BackgroundCapabilities.FirstOrDefault(item =>
                string.Equals(item.Id, invocation.Target, StringComparison.Ordinal))?.MaximumRunSeconds ?? 60) * 1_000,
            _ => 30_000,
        };
        milliseconds = Math.Clamp(milliseconds, 250, 60_000);
        var declaredDeadline = invocation.DeadlineUtc - DateTimeOffset.UtcNow;
        return declaredDeadline > TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(Math.Min(milliseconds, declaredDeadline.TotalMilliseconds))
            : TimeSpan.FromMilliseconds(milliseconds);
    }

    private static IReadOnlyList<string> GrantedCapabilityIds(AgentPluginManifest manifest) =>
        manifest.FileSystemCapabilities.Select(item => item.Id)
            .Concat(manifest.NetworkCapabilities.Select(item => item.Id))
            .Concat(manifest.SecretCapabilities.Select(item => item.Id))
            .Concat(manifest.BackgroundCapabilities.Select(item => item.Id))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool DomainMatches(string declared, string host)
    {
        if (declared.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = declared[1..];
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                   && host.Length > suffix.Length;
        }
        return string.Equals(declared, host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolvePrivatePath(string root, string? relative, out string full)
    {
        full = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(relative)
                || relative.Length > MaximumPrivateRelativePathCharacters
                || Path.IsPathFullyQualified(relative)
                || relative.Contains(':', StringComparison.Ordinal)) return false;
            var segments = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length is 0 or > MaximumPrivatePathSegments
                || segments.Any(segment => !IsSafePrivatePathSegment(segment))) return false;
            full = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
            return IsUnder(root, full) && AncestorsHaveNoReparse(root, Path.GetDirectoryName(full)!);
        }
        catch { return false; }
    }

    private static PrivateDataUsage MeasurePrivateData(
        SandboxLease lease,
        string root,
        string targetPath)
    {
        long totalBytes = 0;
        long targetBytes = 0;
        var fileCount = 0;
        var directoryCount = 0;
        var targetExists = false;

        void Visit(string directory)
        {
            using var directoryGuard = SafePathOperationGuard.OpenDirectory(lease, directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                         directory, "*", SearchOption.TopDirectoryOnly))
            {
                if (Directory.Exists(entry))
                {
                    directoryCount = checked(directoryCount + 1);
                    if (directoryCount > MaximumPrivateDataDirectories)
                        throw new IOException("Plugin private-data directory quota is already exceeded.");
                    Visit(entry);
                    continue;
                }

                using var fileGuard = SafePathOperationGuard.OpenExistingFile(lease, entry, FileAccess.Read);
                fileCount = checked(fileCount + 1);
                totalBytes = checked(totalBytes + fileGuard.Length);
                if (string.Equals(
                        Path.GetFullPath(entry),
                        Path.GetFullPath(targetPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    targetExists = true;
                    targetBytes = fileGuard.Length;
                }
                if (fileCount > MaximumPrivateDataFiles || totalBytes > MaximumPrivateDataBytes)
                    throw new IOException("Plugin private-data quota is already exceeded.");
            }
        }

        Visit(root);
        return new PrivateDataUsage(totalBytes, fileCount, directoryCount, targetExists, targetBytes);
    }

    private static int CountMissingDirectories(string root, string parent)
    {
        var count = 0;
        var current = root;
        var relative = Path.GetRelativePath(root, parent);
        if (relative == ".") return 0;
        foreach (var segment in relative.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current)) count++;
        }
        return count;
    }

    private static bool IsSafePrivatePathSegment(string segment)
    {
        if (segment is "." or ".."
            || segment.Length is 0 or > MaximumPrivatePathSegmentCharacters
            || segment.EndsWith(' ') || segment.EndsWith('.')
            || segment.Any(character => char.IsControl(character)
                                        || character is '<' or '>' or '"' or '|' or '?' or '*' or ':'))
            return false;
        var device = segment.Split('.')[0];
        return device.ToUpperInvariant() is not ("CON" or "PRN" or "AUX" or "NUL"
            or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
            or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9");
    }

    private static void EnsurePrivateDataRoot(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!AncestorsHaveNoReparse(Path.GetPathRoot(directory)!, directory))
            throw new UnauthorizedAccessException("Plugin private-data root traverses a reparse point.");
    }

    private static bool AncestorsHaveNoReparse(string root, string path)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var current = rootFull;
        if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        var relative = Path.GetRelativePath(rootFull, Path.GetFullPath(path));
        if (relative == ".") return true;
        foreach (var segment in relative.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal)) return false;
            current = Path.Combine(current, segment);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
        }
        return true;
    }

    private static string ResolveUnder(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative)
            || relative.Contains(':', StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Plugin path is not package-relative.");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsUnder(root, full)) throw new UnauthorizedAccessException("Plugin path escapes its package.");
        return full;
    }

    private void VerifyTrustedHostBinary()
    {
        var info = new FileInfo(_hostExecutable);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null
            || !AncestorsHaveNoReparse(Path.GetPathRoot(_hostExecutable)!, Path.GetDirectoryName(_hostExecutable)!))
            throw new UnauthorizedAccessException("PluginHost binary path is linked or unsafe.");
        const string prefix = "LLATIA.PluginHost.BundleHash.";
        var expected = (Assembly.GetEntryAssembly()
                        ?? throw new InvalidOperationException("Desktop entry assembly is unavailable."))
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(attribute => attribute.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(
                attribute => attribute.Key[prefix.Length..],
                attribute => attribute.Value ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
        if (expected.Count == 0
            || expected.Values.Any(value => value.Length != 64
                                            || value.Any(character => !Uri.IsHexDigit(character))))
            throw new InvalidDataException("Desktop has no valid embedded PluginHost trust manifest.");

        var directory = Path.GetDirectoryName(_hostExecutable)!;
        var executableFiles = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(IsExecutableBundleFile)
            .ToArray();
        if (executableFiles.Length != expected.Keys.Count(IsExecutableBundleFile))
            throw new UnauthorizedAccessException("PluginHost bundle contains an unexpected executable or runtime file.");
        foreach (var pair in expected)
        {
            var path = Path.Combine(directory, pair.Key);
            if (!File.Exists(path)) throw new FileNotFoundException("PluginHost bundle is incomplete.");
            var file = new FileInfo(path);
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LinkTarget is not null)
                throw new UnauthorizedAccessException("PluginHost bundle contains a linked file.");
            using var stream = File.OpenRead(path);
            var actual = SHA256.HashData(stream);
            if (!CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(pair.Value)))
                throw new UnauthorizedAccessException("PluginHost bundle does not match the Desktop trust manifest.");
        }
    }

    private static bool IsExecutableBundleFile(string path)
    {
        var extension = Path.GetExtension(path);
        return Path.GetFileName(path).Equals("LLATIA.PluginHost", StringComparison.Ordinal)
               || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static void CopyHostRuntimeVariable(ProcessStartInfo startInfo, string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(value)) startInfo.Environment[name] = value;
    }

    private static bool IsUnder(string root, string candidate)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var full = Path.GetFullPath(candidate);
        return string.Equals(rootFull, full, StringComparison.OrdinalIgnoreCase)
               || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || full.StartsWith(rootFull + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeToken(string value) => string.Concat(value.Select(character =>
        char.IsLetterOrDigit(character) || character is '.' or '-' or '_' ? character : '-'));

    private static string SafeReason(Exception exception) =>
        Clip(SecretRedactor.Redact(exception.GetType().Name), 160);

    private static string Clip(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum] + "…";

    private sealed record PrivateDataUsage(
        long TotalBytes,
        int FileCount,
        int DirectoryCount,
        bool TargetExists,
        long TargetBytes);

    private sealed record PluginAuthorizationBinding(
        AgentPluginId PluginId,
        string PackageDigest,
        string PermissionFingerprint);

    private sealed class RuntimeSlot
    {
        private readonly object _gate = new();
        private PluginRuntimeState _state = PluginRuntimeState.Stopped;
        private int _failures;
        private DateTimeOffset? _circuitOpenUntil;
        private string? _reason;
        private string _backend = "not-started";
        private long _invocations;
        private long _timeouts;

        public RuntimeSlot(string pluginId) => PluginId = pluginId;
        public string PluginId { get; }
        public SemaphoreSlim Lifecycle { get; } = new(1, 1);
        public PluginHostConnection? Instance { get; set; }

        public PluginRuntimeHealth Snapshot()
        {
            lock (_gate)
            {
                return new PluginRuntimeHealth
                {
                    PluginId = PluginId,
                    State = _state,
                    ConsecutiveFailures = _failures,
                    CircuitOpenUntilUtc = _circuitOpenUntil,
                    RedactedReason = _reason,
                    IsolationBackend = _backend,
                    Invocations = _invocations,
                    Timeouts = _timeouts,
                };
            }
        }

        public void MarkStarting() { lock (_gate) { _state = PluginRuntimeState.Starting; _reason = null; } }
        public void MarkReady(string backend) { lock (_gate) { _state = PluginRuntimeState.Ready; _backend = backend; _failures = 0; _circuitOpenUntil = null; _reason = null; } }
        public void MarkStopped() { lock (_gate) { _state = PluginRuntimeState.Stopped; _backend = "not-started"; _circuitOpenUntil = null; } }
        public void MarkQuarantined(string reason) { lock (_gate) { _state = PluginRuntimeState.Quarantined; _reason = reason; _circuitOpenUntil = null; } }
        public void ClearQuarantine() { lock (_gate) { _state = PluginRuntimeState.Stopped; _failures = 0; _reason = null; _circuitOpenUntil = null; } }
        public void RegisterInvocationSuccess() { lock (_gate) { _state = PluginRuntimeState.Ready; _failures = 0; _circuitOpenUntil = null; _reason = null; _invocations++; } }

        public bool RegisterFailure(string reason, bool timeout)
        {
            lock (_gate)
            {
                _failures++;
                _reason = reason;
                if (timeout) _timeouts++;
                if (_failures >= QuarantineFailureThreshold)
                {
                    _state = PluginRuntimeState.Quarantined;
                    _circuitOpenUntil = null;
                    return true;
                }
                if (_failures >= CircuitFailureThreshold)
                {
                    _state = PluginRuntimeState.OpenCircuit;
                    _circuitOpenUntil = DateTimeOffset.UtcNow + CircuitDuration;
                }
                else
                {
                    _state = PluginRuntimeState.Failed;
                }
                return false;
            }
        }
    }

    private sealed class PluginHostConnection : IAsyncDisposable
    {
        private static readonly TimeSpan BrokerCallTimeout = TimeSpan.FromSeconds(15);
        private const int MaximumQueuedBrokerCalls = 16;
        private const int MaximumConcurrentBrokerCalls = 4;
        private const int MaximumPendingDesktopCalls = 8;
        private readonly SandboxLease _lease;
        private readonly Func<PluginBrokerCall, CancellationToken, ValueTask<PluginBrokerResult>> _broker;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginRpcEnvelope>> _pending =
            new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _writer = new(1, 1);
        private readonly SemaphoreSlim _callSlots = new(MaximumPendingDesktopCalls, MaximumPendingDesktopCalls);
        private readonly CancellationTokenSource _stopping = new();
        private readonly Channel<PluginRpcEnvelope> _brokerRequests;
        private readonly Task[] _brokerWorkers;
        private readonly Task _reader;
        private readonly Task _stderr;
        private int _disposed;

        public PluginHostConnection(
            BrokeredProcess process,
            SandboxLease lease,
            Func<PluginBrokerCall, CancellationToken, ValueTask<PluginBrokerResult>> broker)
        {
            Process = process;
            _lease = lease;
            _broker = broker;
            _brokerRequests = Channel.CreateBounded<PluginRpcEnvelope>(
                new BoundedChannelOptions(MaximumQueuedBrokerCalls)
                {
                    SingleReader = false,
                    SingleWriter = true,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                });
            _brokerWorkers = Enumerable.Range(0, MaximumConcurrentBrokerCalls)
                .Select(_ => BrokerWorkerAsync())
                .ToArray();
            _reader = ReadLoopAsync();
            _stderr = DrainErrorAsync();
        }

        public BrokeredProcess Process { get; }
        public PluginDescriptor? Descriptor { get; set; }
        public bool IsAlive => !_stopping.IsCancellationRequested && !Process.HasExited;

        public async ValueTask<T> CallAsync<T>(string method, object payload, CancellationToken cancellationToken)
        {
            if (!await _callSlots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                throw new PluginRpcException("plugin_busy", "PluginHost reached its pending invocation limit.");
            var id = "desktop_" + Guid.NewGuid().ToString("N");
            var completion = new TaskCompletionSource<PluginRpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_pending.TryAdd(id, completion))
            {
                _callSlots.Release();
                throw new InvalidOperationException("Plugin RPC id collision.");
            }
            try
            {
                await SendAsync(new PluginRpcEnvelope
                {
                    Kind = PluginRpcMessageKind.Request,
                    Id = id,
                    Method = method,
                    Payload = JsonSerializer.SerializeToElement(payload, payload.GetType(), PluginRpcJson.Options),
                }, cancellationToken).ConfigureAwait(false);
                var response = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!response.Success)
                    throw new PluginRpcException(response.ErrorCode ?? "plugin_rpc", response.RedactedError ?? "Plugin RPC failed.");
                return response.Payload.Deserialize<T>(PluginRpcJson.Options)
                       ?? throw new InvalidDataException("Plugin RPC response has no payload.");
            }
            finally
            {
                _pending.TryRemove(id, out _);
                _callSlots.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _brokerRequests.Writer.TryComplete();
            _stopping.Cancel();
            foreach (var pending in _pending.Values)
                pending.TrySetException(new InvalidOperationException("PluginHost is stopping."));
            _pending.Clear();
            try { Process.Kill(); } catch { }
            try
            {
                await Task.WhenAll(_brokerWorkers.Append(_reader).Append(_stderr))
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch { }
            await Process.DisposeAsync().ConfigureAwait(false);
            await _lease.DisposeAsync().ConfigureAwait(false);
            _writer.Dispose();
            _stopping.Dispose();
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_stopping.IsCancellationRequested)
                {
                    var line = await Process.StandardOutput.ReadLineAsync(_stopping.Token).ConfigureAwait(false);
                    if (line is null) break;
                    if (!Process.AccountOutput(line + "\n")
                        || Encoding.UTF8.GetByteCount(line) > PluginProtocol.MaximumMessageBytes)
                        throw new InvalidDataException("PluginHost exceeded its output or message quota.");
                    var envelope = JsonSerializer.Deserialize<PluginRpcEnvelope>(line, PluginRpcJson.Options)
                                   ?? throw new InvalidDataException("PluginHost returned an empty message.");
                    if (envelope.ProtocolVersion != PluginProtocol.CurrentVersion)
                        throw new InvalidDataException("PluginHost protocol version changed.");
                    if (envelope.Kind == PluginRpcMessageKind.Response)
                    {
                        if (_pending.TryRemove(envelope.Id, out var completion)) completion.TrySetResult(envelope);
                    }
                    else if (envelope.Kind == PluginRpcMessageKind.BrokerRequest)
                    {
                        if (!_brokerRequests.Writer.TryWrite(envelope))
                            throw new InvalidDataException("PluginHost exceeded its pending broker-call quota.");
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
            catch (Exception exception)
            {
                foreach (var pending in _pending.Values) pending.TrySetException(exception);
            }
            finally
            {
                _brokerRequests.Writer.TryComplete();
                foreach (var pending in _pending.Values)
                    pending.TrySetException(new InvalidOperationException("PluginHost connection closed."));
                _stopping.Cancel();
                try { Process.Kill(); } catch { }
            }
        }

        private async Task DrainErrorAsync()
        {
            try
            {
                while (!_stopping.IsCancellationRequested)
                {
                    var line = await Process.StandardError.ReadLineAsync(_stopping.Token).ConfigureAwait(false);
                    if (line is null) break;
                    if (!Process.AccountOutput(line + "\n")) break;
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
            catch { }
        }

        private async Task BrokerWorkerAsync()
        {
            try
            {
                await foreach (var envelope in _brokerRequests.Reader.ReadAllAsync(_stopping.Token)
                                   .ConfigureAwait(false))
                {
                    await ReplyToBrokerRequestAsync(envelope).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        }

        private async Task ReplyToBrokerRequestAsync(PluginRpcEnvelope envelope)
        {
            PluginBrokerResult result;
            try
            {
                var call = envelope.Payload.Deserialize<PluginBrokerCall>(PluginRpcJson.Options)
                           ?? throw new InvalidDataException("Plugin broker request is missing.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                timeout.CancelAfter(BrokerCallTimeout);
                result = await _broker(call, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
            {
                result = PluginBrokerResult.Denied("broker_timeout", "Broker request exceeded its execution time limit.");
            }
            catch (Exception exception)
            {
                result = PluginBrokerResult.Denied("broker_contract", SafeReason(exception));
            }
            try
            {
                await SendAsync(new PluginRpcEnvelope
                {
                    Kind = PluginRpcMessageKind.BrokerResponse,
                    Id = envelope.Id,
                    Payload = PluginRpcJson.ToElement(result),
                    Success = true,
                }, _stopping.Token).ConfigureAwait(false);
            }
            catch { }
        }

        private async ValueTask SendAsync(PluginRpcEnvelope envelope, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.Serialize(envelope, PluginRpcJson.Options);
            if (Encoding.UTF8.GetByteCount(json) > PluginProtocol.MaximumMessageBytes)
                throw new InvalidDataException("Plugin RPC request exceeds its message quota.");
            await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                await Process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writer.Release();
            }
        }
    }

    private sealed class PluginRpcException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
