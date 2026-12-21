using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services;

public sealed partial class LlatiaDesktopMaintenanceService
{
    private static readonly HttpClient ReleaseHttpClient = CreateReleaseHttpClient();
    private static readonly JsonSerializerOptions ReleaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly JsonSerializerOptions ReleaseReceiptJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };
    private readonly object _releaseGate = new();
    private static Func<Uri, CancellationToken, Task>? _packagedReleaseInstaller;
    private VerifiedLlatiaRelease? _pendingRelease;

    public static void RegisterPackagedReleaseInstaller(
        Func<Uri, CancellationToken, Task> installer)
    {
        ArgumentNullException.ThrowIfNull(installer);
        if (Interlocked.CompareExchange(ref _packagedReleaseInstaller, installer, null) is not null)
            throw new InvalidOperationException("The packaged release installer is already registered.");
    }

    private async Task<LlatiaUpdateStatus> CheckSignedReleaseUpdatesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var selectedChannel = "stable";
        try
        {
            if (!OperatingSystem.IsWindows())
                return UnsupportedUpdate("Signed Desktop release updates are currently available only on Windows.", now, selectedChannel);
            var endpoint = ReadReleaseEndpoint(out selectedChannel);
            if (endpoint is null)
                return UnsupportedUpdate("This build has no signed release channel endpoint.", now, selectedChannel);
            selectedChannel = endpoint.Channel;
            if (IsWindowsPackagedProcess() && selectedChannel != "stable")
                return UnsupportedUpdate(
                    "Packaged Desktop installations receive updates only through the signed stable channel.",
                    now,
                    selectedChannel);
            var verified = await FetchAndVerifyReleaseAsync(
                    endpoint.Manifest,
                    endpoint.Signature,
                    selectedChannel,
                    now,
                    cancellationToken)
                .ConfigureAwait(false);
            var currentText = GetVersion().Version;
            if (!LlatiaSemanticVersion.TryParse(currentText, out var current))
                throw new InvalidDataException("The running Desktop version cannot be compared with the signed release.");
            _ = LlatiaSemanticVersion.TryParse(verified.Manifest.Version, out var target);
            _ = LlatiaSemanticVersion.TryParse(verified.Manifest.MinimumUpdaterVersion, out var minimumUpdater);
            if (current.CompareTo(minimumUpdater) < 0)
                return UnsupportedUpdate("This release requires a newer signed updater bootstrap.", now, verified.Manifest.Channel);
            if (target.CompareTo(current) < 0)
                throw new InvalidDataException("The signed release channel attempted a Desktop version downgrade.");
            var newer = target.CompareTo(current) > 0;
            var packaged = IsWindowsPackagedProcess();
            var eligible = packaged
                ? verified.Manifest.Rollout.Percentage >= 100
                : IsEligibleForRollout(verified.Manifest);
            lock (_releaseGate)
            {
                _pendingRelease = newer && eligible ? verified : null;
            }
            var message = !newer
                ? "This signed Desktop installation is up to date."
                : eligible
                    ? packaged
                        ? $"Signed Desktop package {verified.Manifest.Version} is ready."
                        : $"Signed Desktop release {verified.Manifest.Version} is ready."
                    : $"Release {verified.Manifest.Version} is staged but not yet assigned to this installation.";
            return new LlatiaUpdateStatus(
                true,
                newer && eligible,
                verified.Manifest.Channel,
                currentText,
                verified.Manifest.Version,
                newer ? 1 : 0,
                true,
                message,
                string.Empty,
                now,
                [])
            {
                Kind = LlatiaUpdateKind.SignedRelease,
                ReleaseId = verified.Manifest.ReleaseId,
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            lock (_releaseGate) _pendingRelease = null;
            return FailedUpdate(selectedChannel, "Could not verify the signed release channel.", SafeMaintenanceError(exception), now) with
            {
                Kind = LlatiaUpdateKind.SignedRelease,
            };
        }
    }

    private async Task<string> StageSignedReleaseUpdateAsync(
        LlatiaUpdateStatus status,
        CancellationToken cancellationToken)
    {
        if (!status.Supported || !status.UpdateAvailable || status.Kind != LlatiaUpdateKind.SignedRelease)
            throw new InvalidOperationException("No applicable signed Desktop release is available.");
        VerifiedLlatiaRelease release;
        lock (_releaseGate)
        {
            release = _pendingRelease
                      ?? throw new InvalidOperationException("The signed release must be checked again before staging.");
        }
        if (!string.Equals(release.Manifest.ReleaseId, status.ReleaseId, StringComparison.Ordinal)
            || !string.Equals(release.Manifest.Version, status.TargetSha, StringComparison.Ordinal))
            throw new InvalidOperationException("The checked release no longer matches the requested update.");
        var processPath = Environment.ProcessPath
                          ?? throw new InvalidOperationException("The running Desktop executable path is unavailable.");
        var installDirectory = Path.GetDirectoryName(processPath)
                               ?? throw new InvalidOperationException("The Desktop install directory is unavailable.");
        if (IsWindowsPackagedProcess())
            return await LaunchPackagedReleaseUpdateAsync(release, cancellationToken).ConfigureAwait(false);
        if (FindRepositoryRoot() is not null || !IsSafePortableInstallDirectory(installDirectory))
            throw new InvalidOperationException("Signed release switching is allowed only for a recognized installed Desktop build.");
        var updateRoot = GetReleaseUpdateRoot(release.Manifest.ReleaseId);
        var artifactPath = await DownloadAndVerifyArtifactAsync(
                release,
                updateRoot,
                cancellationToken)
            .ConfigureAwait(false);
        var manifestPath = Path.Combine(updateRoot, "manifest.json");
        var signaturePath = Path.Combine(updateRoot, "manifest.json.sig");
        await WriteFileAtomicallyAsync(manifestPath, release.ManifestBytes, cancellationToken).ConfigureAwait(false);
        await WriteFileAtomicallyAsync(signaturePath, release.SignatureBytes, cancellationToken).ConfigureAwait(false);
        var helper = await CreateMaintenanceHelperAsync("release", cancellationToken).ConfigureAwait(false);
        LaunchMaintenanceHelper(
            helper,
            "--llatia-apply-release-update",
            "--parent-pid", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            "--install-dir", installDirectory,
            "--archive", artifactPath,
            "--manifest", manifestPath,
            "--manifest-signature", signaturePath,
            "--release-id", release.Manifest.ReleaseId);
        return $"Signed release {release.Manifest.Version} was verified and staged. LLATIA will restart after an atomic switch.";
    }

    private async Task<string> LaunchPackagedReleaseUpdateAsync(
        VerifiedLlatiaRelease release,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()
            || !IsWindowsPackagedProcess()
            || !string.Equals(release.Manifest.Channel, "stable", StringComparison.Ordinal)
            || release.Manifest.Rollout.Percentage != 100)
            throw new InvalidOperationException(
                "Packaged Desktop updates require the fully released signed stable channel.");
        var updateRoot = GetReleaseUpdateRoot(release.Manifest.ReleaseId);
        var packagePath = await DownloadAndVerifyPackagedArtifactAsync(
                release,
                updateRoot,
                cancellationToken)
            .ConfigureAwait(false);
        var installer = Volatile.Read(ref _packagedReleaseInstaller)
                        ?? throw new InvalidOperationException(
                            "The Windows package deployment service is unavailable.");
        var localPackageUri = new UriBuilder(Uri.UriSchemeFile, string.Empty)
        {
            Path = Path.GetFullPath(packagePath),
        }.Uri;
        await installer(localPackageUri, cancellationToken).ConfigureAwait(false);
        return $"Windows package deployment accepted locally verified Desktop package {release.Manifest.Version}.";
    }

    private static bool IsWindowsPackagedProcess()
    {
        if (!OperatingSystem.IsWindows()) return false;
        uint length = 0;
        var result = GetCurrentPackageFullName(ref length, null);
        return result == 122;
    }

    private async Task<VerifiedLlatiaRelease> FetchAndVerifyReleaseAsync(
        Uri manifestUri,
        Uri signatureUri,
        string expectedChannel,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var manifestBytes = await DownloadSmallFileAsync(manifestUri, cancellationToken).ConfigureAwait(false);
        var signatureBytes = await DownloadSmallFileAsync(signatureUri, cancellationToken).ConfigureAwait(false);
        var signature = JsonSerializer.Deserialize<LlatiaReleaseManifestSignature>(
                            signatureBytes,
                            ReleaseJsonOptions)
                        ?? throw new InvalidDataException("The release manifest signature document is empty.");
        var manifest = JsonSerializer.Deserialize<LlatiaReleaseManifest>(manifestBytes, ReleaseJsonOptions)
                       ?? throw new InvalidDataException("The release manifest is empty.");
        LlatiaReleaseContract.Validate(manifest, signature, now);
        if (!string.Equals(manifest.Channel, expectedChannel, StringComparison.Ordinal))
            throw new InvalidDataException("The signed release channel does not match the configured channel.");
        if (!LlatiaReleaseTrustStore.TryResolve(
                signature.KeyId,
                out var publicKey,
                out var publisherCertificate))
            throw new CryptographicException("This build has no pinned trust anchor for the signed release key.");
        LlatiaReleaseUpdateSecurity.VerifyManifestSignature(manifestBytes, signature, publicKey);
        if (!string.Equals(
                LlatiaReleaseContract.NormalizeSha256(manifest.Artifact.AuthenticodePublisherSha256),
                publisherCertificate,
                StringComparison.Ordinal))
            throw new CryptographicException("The signed release publisher differs from the client publisher pin.");
        if (!string.Equals(
                LlatiaReleaseContract.NormalizeSha256(
                    manifest.PackagedArtifact.AuthenticodePublisherSha256),
                publisherCertificate,
                StringComparison.Ordinal))
            throw new CryptographicException(
                "The signed packaged release publisher differs from the client publisher pin.");
        return new VerifiedLlatiaRelease(
            manifest,
            signature,
            manifestBytes,
            signatureBytes,
            manifestUri,
            signatureUri,
            publicKey,
            publisherCertificate);
    }

    private async Task<string> DownloadAndVerifyArtifactAsync(
        VerifiedLlatiaRelease release,
        string updateRoot,
        CancellationToken cancellationToken) => await DownloadAndVerifyArtifactAsync(
        release,
        release.Manifest.Artifact,
        updateRoot,
        cancellationToken).ConfigureAwait(false);

    private async Task<string> DownloadAndVerifyPackagedArtifactAsync(
        VerifiedLlatiaRelease release,
        string updateRoot,
        CancellationToken cancellationToken) => await DownloadAndVerifyArtifactAsync(
        release,
        release.Manifest.PackagedArtifact,
        updateRoot,
        cancellationToken).ConfigureAwait(false);

    private async Task<string> DownloadAndVerifyArtifactAsync(
        VerifiedLlatiaRelease release,
        ILlatiaReleaseDownloadArtifact artifact,
        string updateRoot,
        CancellationToken cancellationToken)
    {
        var finalPath = Path.Combine(updateRoot, artifact.FileName);
        if (File.Exists(finalPath))
        {
            try
            {
                await VerifyDownloadedArtifactAsync(
                    finalPath,
                    artifact,
                    release,
                    cancellationToken).ConfigureAwait(false);
                return finalPath;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or CryptographicException)
            {
                File.Delete(finalPath);
            }
        }
        var partialPath = finalPath + ".partial";
        var resumePath = partialPath + ".resume.json";
        var artifactUri = LlatiaReleaseContract.RequireHttps(artifact.Uri, "artifact.uri");
        var existing = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        var resume = existing > 0
            ? ReadArtifactResumeMetadata(resumePath, artifactUri, artifact.Length)
            : null;
        if (existing < 0 || existing > artifact.Length || (existing > 0 && resume is null))
        {
            File.Delete(partialPath);
            File.Delete(resumePath);
            existing = 0;
        }
        if (existing == artifact.Length)
        {
            try
            {
                await VerifyDownloadedArtifactAsync(
                    partialPath,
                    artifact,
                    release,
                    cancellationToken).ConfigureAwait(false);
                File.Move(partialPath, finalPath, overwrite: true);
                File.Delete(resumePath);
                return finalPath;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or CryptographicException)
            {
                File.Delete(partialPath);
                File.Delete(resumePath);
                existing = 0;
                resume = null;
            }
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, artifactUri);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            if (existing > 0 && resume is not null)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
                request.Headers.IfRange = resume.StrongETag is not null
                    ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(resume.StrongETag))
                    : new RangeConditionHeaderValue(
                        resume.LastModifiedUtc
                        ?? throw new InvalidDataException("The release resume validator is missing."));
            }

            using var response = await ReleaseHttpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            EnsureHttpsResponse(response);
            var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
            if (append)
            {
                if (!ResponseMatchesResumeValidator(response, resume!))
                {
                    File.Delete(partialPath);
                    File.Delete(resumePath);
                    existing = 0;
                    resume = null;
                    continue;
                }
                var range = response.Content.Headers.ContentRange;
                var expectedRemaining = artifact.Length - existing;
                if (range?.From != existing
                    || range.To != artifact.Length - 1
                    || range.Length != artifact.Length
                    || response.Content.Headers.ContentLength is { } partialLength && partialLength != expectedRemaining)
                    throw new InvalidDataException("The release server returned an invalid resume range.");
            }
            else
            {
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException("The release server returned an unexpected artifact response.");
                if (response.Content.Headers.ContentLength is { } fullLength && fullLength != artifact.Length)
                    throw new InvalidDataException("The release server returned an artifact with the wrong length.");
                File.Delete(partialPath);
                File.Delete(resumePath);
                existing = 0;
                resume = CreateArtifactResumeMetadata(response, artifactUri, artifact.Length);
                if (resume is not null)
                {
                    await WriteFileAtomicallyAsync(
                        resumePath,
                        JsonSerializer.SerializeToUtf8Bytes(resume, ReleaseJsonOptions),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(
                             partialPath,
                             append ? FileMode.Append : FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             1024 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                var buffer = new byte[1024 * 1024];
                long total = existing;
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    total = checked(total + read);
                    if (total > artifact.Length)
                    {
                        File.Delete(resumePath);
                        throw new InvalidDataException("The release artifact exceeded its signed length.");
                    }
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (total != artifact.Length)
                    throw new IOException("The release artifact download is incomplete and can be resumed later.");
            }

            try
            {
                await VerifyDownloadedArtifactAsync(
                    partialPath,
                    artifact,
                    release,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or CryptographicException)
            {
                File.Delete(partialPath);
                File.Delete(resumePath);
                throw;
            }
            File.Move(partialPath, finalPath, overwrite: true);
            File.Delete(resumePath);
            return finalPath;
        }

        throw new InvalidDataException("The release artifact changed while a resumed download was in progress.");
    }

    private static Task VerifyDownloadedArtifactAsync(
        string path,
        ILlatiaReleaseDownloadArtifact artifact,
        VerifiedLlatiaRelease release,
        CancellationToken cancellationToken) => artifact switch
    {
        LlatiaReleasePackagedArtifact packaged =>
            LlatiaReleaseUpdateSecurity.VerifyPackagedArtifactAsync(
                path,
                packaged,
                release.PublicKeySpkiBase64,
                release.PublisherCertificateSha256,
                cancellationToken),
        _ => LlatiaReleaseUpdateSecurity.VerifyArtifactAsync(
            path,
            artifact,
            release.PublicKeySpkiBase64,
            cancellationToken),
    };

    private static ArtifactResumeMetadata? ReadArtifactResumeMetadata(
        string path,
        Uri artifactUri,
        long artifactLength)
    {
        try
        {
            var metadata = JsonSerializer.Deserialize<ArtifactResumeMetadata>(
                File.ReadAllBytes(path),
                ReleaseJsonOptions);
            return metadata is not null
                   && metadata.SchemaVersion == 1
                   && metadata.Length == artifactLength
                   && string.Equals(metadata.Uri, artifactUri.AbsoluteUri, StringComparison.Ordinal)
                   && (metadata.StrongETag is not null
                       ? IsStrongEntityTag(metadata.StrongETag)
                       : metadata.LastModifiedUtc is not null)
                ? metadata
                : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ArtifactResumeMetadata? CreateArtifactResumeMetadata(
        HttpResponseMessage response,
        Uri artifactUri,
        long artifactLength)
    {
        var strongETag = response.Headers.ETag is { IsWeak: false } etag
            ? etag.ToString()
            : null;
        var lastModified = response.Content.Headers.LastModified;
        return strongETag is null && lastModified is null
            ? null
            : new ArtifactResumeMetadata(1, artifactUri.AbsoluteUri, artifactLength, strongETag, lastModified);
    }

    private static bool ResponseMatchesResumeValidator(
        HttpResponseMessage response,
        ArtifactResumeMetadata metadata)
    {
        if (metadata.StrongETag is not null)
            return response.Headers.ETag is { IsWeak: false } etag
                   && string.Equals(etag.ToString(), metadata.StrongETag, StringComparison.Ordinal);
        return response.Content.Headers.LastModified == metadata.LastModifiedUtc;
    }

    private static bool IsStrongEntityTag(string? value)
        => value is not null
           && EntityTagHeaderValue.TryParse(value, out var parsed)
           && !parsed.IsWeak;

    private async Task ValidateSourceTargetAsync(
        string root,
        LlatiaUpdateStatus status,
        CancellationToken cancellationToken)
    {
        if (!IsSafeGitBranchName(status.Branch))
            throw new InvalidOperationException("The configured source update branch is invalid.");
        if (!Regex.IsMatch(status.CurrentSha, "^[a-fA-F0-9]{40}$", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(status.TargetSha, "^[a-fA-F0-9]{40}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The checked source update commit identity is invalid.");
        var current = await GitTextAsync(root, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
        var target = await GitTextAsync(root, cancellationToken, "rev-parse", $"origin/{status.Branch}").ConfigureAwait(false);
        if (!string.Equals(current, status.CurrentSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target, status.TargetSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The source checkout changed after the update check; check again.");
        var ancestor = await RunProcessAsync(
            "git",
            ["-C", root, "merge-base", "--is-ancestor", current, target],
            cancellationToken).ConfigureAwait(false);
        if (ancestor.ExitCode != 0)
            throw new InvalidOperationException("The source update is not a verified fast-forward descendant.");
    }

    private async Task<MaintenanceHelper> CreateMaintenanceHelperAsync(
        string purpose,
        CancellationToken cancellationToken)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var root = CreateValidatedLocalDataDirectory(
            "LLATIA",
            "Updater",
            $"{purpose}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        await CopyDirectoryAsync(source, root, cancellationToken).ConfigureAwait(false);
        var entryAssembly = Assembly.GetEntryAssembly()?.Location
                            ?? throw new InvalidOperationException("The Desktop entry assembly is unavailable.");
        var copiedAssembly = Path.Combine(root, Path.GetFileName(entryAssembly));
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath)
            && IsUnder(processPath, source)
            && !string.Equals(Path.GetFileName(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Path.GetFileName(processPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return new MaintenanceHelper(Path.Combine(root, Path.GetFileName(processPath)), null, root);
        return new MaintenanceHelper("dotnet", copiedAssembly, root);
    }

    private static void LaunchMaintenanceHelper(MaintenanceHelper helper, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = helper.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = helper.Directory,
        };
        if (helper.ManagedEntryPoint is not null) start.ArgumentList.Add(helper.ManagedEntryPoint);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        _ = Process.Start(start) ?? throw new InvalidOperationException("The local maintenance helper could not be started.");
    }

    public static bool TryRunMaintenanceMode(IReadOnlyList<string> arguments, out int exitCode)
    {
        if (LlatiaReleaseCrashRecovery.TryRunMode(arguments, out exitCode)) return true;
        exitCode = 0;
        if (arguments.Count == 0) return false;
        try
        {
            if (arguments.Contains("--llatia-apply-source-update", StringComparer.Ordinal))
            {
                exitCode = RunSourceMaintenanceAsync(ParseMaintenanceArguments(arguments)).GetAwaiter().GetResult();
                return true;
            }
            if (arguments.Contains("--llatia-apply-release-update", StringComparer.Ordinal))
            {
                exitCode = RunReleaseMaintenanceAsync(ParseMaintenanceArguments(arguments)).GetAwaiter().GetResult();
                return true;
            }
            return false;
        }
        catch
        {
            exitCode = 1;
            return true;
        }
    }

    private static async Task<int> RunSourceMaintenanceAsync(IReadOnlyDictionary<string, string> options)
    {
        var parentPid = RequiredInt(options, "--parent-pid");
        var root = RequiredPath(options, "--repository-root");
        var project = RequiredPath(options, "--project");
        var original = RequiredSha(options, "--original-sha");
        var target = RequiredSha(options, "--target-sha");
        var policy = Required(options, "--local-changes");
        var log = RequiredPath(options, "--log");
        await WaitForParentExitAsync(parentPid).ConfigureAwait(false);
        var stashCreated = false;
        var updateBuilt = false;
        try
        {
            if (policy == "stash")
            {
                await RunLoggedAsync(log, "git", ["-C", root, "stash", "push", "--include-untracked", "-m", "LLATIA verified automatic update"]).ConfigureAwait(false);
                stashCreated = true;
            }
            else if (policy == "discard")
            {
                await RunLoggedAsync(log, "git", ["-C", root, "reset", "--hard", original]).ConfigureAwait(false);
                await RunLoggedAsync(log, "git", ["-C", root, "clean", "-fd"]).ConfigureAwait(false);
            }
            else if (policy != "none")
            {
                throw new InvalidOperationException("The local source change policy is invalid.");
            }
            await RunLoggedAsync(log, "git", ["-C", root, "merge", "--ff-only", target]).ConfigureAwait(false);
            await RunLoggedAsync(
                log,
                "dotnet",
                ["build", project, "-c", "Release"],
                TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            updateBuilt = true;
            if (stashCreated)
            {
                var restore = await RunProcessAsync(
                    "git",
                    ["-C", root, "stash", "pop"],
                    CancellationToken.None).ConfigureAwait(false);
                await File.AppendAllTextAsync(log, restore.StdOut + restore.StdErr).ConfigureAwait(false);
                stashCreated = false;
            }
            StartHidden("dotnet", ["run", "--project", project, "-c", "Release", "--no-build"], root);
            return 0;
        }
        catch (Exception exception)
        {
            await File.AppendAllTextAsync(log, SafeMaintenanceError(exception) + Environment.NewLine).ConfigureAwait(false);
            if (!updateBuilt)
            {
                _ = await RunProcessAsync("git", ["-C", root, "reset", "--hard", original], CancellationToken.None).ConfigureAwait(false);
                if (stashCreated)
                    _ = await RunProcessAsync("git", ["-C", root, "stash", "pop"], CancellationToken.None).ConfigureAwait(false);
            }
            return 1;
        }
    }

    private static async Task<int> RunReleaseMaintenanceAsync(IReadOnlyDictionary<string, string> options)
    {
        var parentPid = RequiredInt(options, "--parent-pid");
        var install = Path.TrimEndingDirectorySeparator(RequiredPath(options, "--install-dir"));
        var archive = RequiredPath(options, "--archive");
        var manifestPath = RequiredPath(options, "--manifest");
        var signaturePath = RequiredPath(options, "--manifest-signature");
        var releaseId = Required(options, "--release-id");
        var fromVersion = "unknown";
        var transactionId = Guid.NewGuid().ToString("N");
        var receiptPath = GetReleaseTransactionReceiptPath(transactionId);
        await WaitForParentExitAsync(parentPid).ConfigureAwait(false);
        var startedAt = DateTimeOffset.UtcNow;
        var receipt = new ReleaseUpdateTransactionReceipt(
            1,
            transactionId,
            "started",
            SanitizeReceiptIdentity(releaseId),
            "unknown",
            fromVersion,
            startedAt,
            startedAt,
            null,
            null,
            null,
            string.Empty,
            false,
            false);
        await TryWriteReleaseTransactionReceiptAsync(receiptPath, receipt).ConfigureAwait(false);

        string? stage = null;
        string? backup = null;
        string? failed = null;
        FileStream? updateLock = null;
        LlatiaReleaseCrashRecoveryLease? recoveryLease = null;
        var movedOld = false;
        Process? launched = null;
        try
        {
            updateLock = await AcquireReleaseUpdateLockAsync().ConfigureAwait(false);
            var manifestBytes = await File.ReadAllBytesAsync(manifestPath).ConfigureAwait(false);
            var signatureBytes = await File.ReadAllBytesAsync(signaturePath).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<LlatiaReleaseManifest>(manifestBytes, ReleaseJsonOptions)
                           ?? throw new InvalidDataException("The staged manifest is empty.");
            receipt = receipt with
            {
                Version = SanitizeReceiptIdentity(manifest.Version),
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            await TryWriteReleaseTransactionReceiptAsync(receiptPath, receipt).ConfigureAwait(false);
            var signature = JsonSerializer.Deserialize<LlatiaReleaseManifestSignature>(signatureBytes, ReleaseJsonOptions)
                            ?? throw new InvalidDataException("The staged manifest signature is empty.");
            LlatiaReleaseContract.Validate(manifest, signature, DateTimeOffset.UtcNow);
            if (!string.Equals(manifest.ReleaseId, releaseId, StringComparison.Ordinal)
                || !LlatiaReleaseTrustStore.TryResolve(signature.KeyId, out var publicKey, out var publisher))
                throw new CryptographicException("The staged release trust identity is invalid.");
            LlatiaReleaseUpdateSecurity.VerifyManifestSignature(manifestBytes, signature, publicKey);
            if (!OperatingSystem.IsWindows() || !IsSafePortableInstallDirectory(install))
                throw new InvalidOperationException("The staged release install target is not recognized.");
            var installedEntryPoint = Path.Combine(install, LlatiaReleaseContract.DesktopEntryPoint);
            var installedPublisher = LlatiaReleaseTrustStore.VerifyInstalledPublisher(installedEntryPoint);
            fromVersion = ReadInstalledDesktopVersion(install);
            receipt = receipt with
            {
                FromVersion = SanitizeReceiptIdentity(fromVersion),
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            await TryWriteReleaseTransactionReceiptAsync(receiptPath, receipt).ConfigureAwait(false);
            if (!LlatiaSemanticVersion.TryParse(fromVersion, out var installedVersion)
                || !LlatiaSemanticVersion.TryParse(manifest.Version, out var releaseVersion)
                || !LlatiaSemanticVersion.TryParse(manifest.MinimumUpdaterVersion, out var minimumUpdaterVersion)
                || installedVersion.CompareTo(minimumUpdaterVersion) < 0
                || releaseVersion.CompareTo(installedVersion) <= 0)
                throw new InvalidDataException(
                    "The staged release is not applicable to the installed Desktop version.");
            await LlatiaReleaseUpdateSecurity.VerifyArtifactAsync(
                archive,
                manifest.Artifact,
                publicKey,
                CancellationToken.None).ConfigureAwait(false);
            var parent = Directory.GetParent(install)?.FullName
                         ?? throw new InvalidOperationException("The install target has no parent directory.");
            var leaf = Path.GetFileName(install);
            var nonce = Guid.NewGuid().ToString("N");
            stage = Path.Combine(parent, $".{leaf}.stage-{releaseId}-{nonce}");
            backup = Path.Combine(parent, $".{leaf}.backup-{releaseId}-{nonce}");
            failed = Path.Combine(parent, $".{leaf}.failed-{releaseId}-{nonce}");
            await LlatiaReleaseUpdateSecurity.ExtractVerifiedArchiveAsync(
                archive,
                stage,
                manifest,
                publisher,
                CancellationToken.None).ConfigureAwait(false);
            recoveryLease = await LlatiaReleaseCrashRecovery.ArmAsync(
                    install,
                    stage,
                    backup,
                    failed,
                    releaseId,
                    transactionId,
                    installedPublisher,
                    CancellationToken.None)
                .ConfigureAwait(false);
            Directory.Move(install, backup);
            movedOld = true;
            Directory.Move(stage, install);
            var newEntry = Path.Combine(install, LlatiaReleaseContract.DesktopEntryPoint);
            launched = Process.Start(new ProcessStartInfo
            {
                FileName = newEntry,
                UseShellExecute = false,
                WorkingDirectory = install,
            }) ?? throw new InvalidOperationException("The updated Desktop executable did not start.");
            var exitedEarly = await WaitForEarlyExitAsync(launched, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (exitedEarly)
                throw new InvalidOperationException("The updated Desktop exited during its startup health window.");
            await LlatiaReleaseCrashRecovery.CompleteAsync(
                    recoveryLease,
                    LlatiaReleaseRecoveryResolution.Committed,
                    CancellationToken.None)
                .ConfigureAwait(false);
            LlatiaReleaseUpdateSecurity.TryDeleteDirectory(backup);
            var committedAt = DateTimeOffset.UtcNow;
            receipt = receipt with
            {
                State = "committed",
                UpdatedAtUtc = committedAt,
                CommittedAtUtc = committedAt,
                Error = string.Empty,
            };
            await TryWriteReleaseTransactionReceiptAsync(receiptPath, receipt).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception)
        {
            var updatedProcessStopped = TryStopUpdatedProcess(launched);
            var rollbackRestored = false;
            if (movedOld && updatedProcessStopped)
                rollbackRestored = TryRestorePreviousRelease(install, backup, failed);
            var mayRelaunchOld = (!movedOld || rollbackRestored) && updatedProcessStopped;
            var oldAlreadyRunning = mayRelaunchOld && IsInstalledDesktopRunning(install);
            var oldRelaunched = mayRelaunchOld
                                && !oldAlreadyRunning
                                && TryRelaunchInstalledDesktop(install);
            var recoverySettled = mayRelaunchOld && (oldAlreadyRunning || oldRelaunched);
            if (recoveryLease is not null && recoverySettled)
            {
                try
                {
                    await LlatiaReleaseCrashRecovery.CompleteAsync(
                            recoveryLease,
                            rollbackRestored
                                ? LlatiaReleaseRecoveryResolution.RolledBack
                                : LlatiaReleaseRecoveryResolution.FailedBeforeSwitch,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }
            TryCleanupReleaseDirectory(failed);
            TryCleanupReleaseDirectory(stage);
            var failedAt = DateTimeOffset.UtcNow;
            receipt = receipt with
            {
                State = movedOld && rollbackRestored ? "rolled_back" : "failed",
                UpdatedAtUtc = failedAt,
                RolledBackAtUtc = movedOld && rollbackRestored ? failedAt : null,
                FailedAtUtc = movedOld && rollbackRestored ? null : failedAt,
                Error = SanitizeReleaseReceiptError(exception),
                RollbackRestored = rollbackRestored,
                OldVersionRelaunched = oldRelaunched,
            };
            await TryWriteReleaseTransactionReceiptAsync(receiptPath, receipt).ConfigureAwait(false);
            return 1;
        }
        finally
        {
            launched?.Dispose();
            if (updateLock is not null)
                await updateLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private ReleaseEndpoint? ReadReleaseEndpoint(out string selectedChannel)
    {
        selectedChannel = "stable";
        string? manifest = null;
        string? signature = null;
        if (File.Exists(_updateConfigPath))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_updateConfigPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The Desktop update configuration must be a JSON object.");
            var configuredChannel = ReadOptionalUpdateConfigString(document.RootElement, "channel");
            selectedChannel = configuredChannel switch
            {
                null or "stable" => "stable",
                "canary" => "canary",
                _ => throw new InvalidDataException("The Desktop update channel must be stable or canary."),
            };
            manifest = ReadOptionalUpdateConfigString(document.RootElement, "channelUrl");
            signature = ReadOptionalUpdateConfigString(document.RootElement, "signatureUrl");
        }

        if (selectedChannel == "canary")
        {
            if (manifest is null || signature is null)
                throw new InvalidDataException("The canary channel requires explicit channelUrl and signatureUrl values.");
        }
        else if (manifest is null && signature is null)
        {
            manifest = LlatiaReleaseTrustStore.ReadMetadata("LLATIA.UpdateChannelUrl.stable");
            signature = LlatiaReleaseTrustStore.ReadMetadata("LLATIA.UpdateChannelSignatureUrl.stable");
        }
        else if (manifest is null || signature is null)
        {
            throw new InvalidDataException("A configured stable endpoint requires both channelUrl and signatureUrl.");
        }

        if (manifest is null && signature is null) return null;
        if (manifest is null || signature is null)
            throw new InvalidDataException("The signed stable channel metadata is incomplete.");
        return new ReleaseEndpoint(
            selectedChannel,
            LlatiaReleaseContract.RequireHttps(manifest, "channelUrl"),
            LlatiaReleaseContract.RequireHttps(signature, "signatureUrl"));
    }

    private static string? ReadOptionalUpdateConfigString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var node)) return null;
        if (node.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(node.GetString()))
            throw new InvalidDataException($"Desktop update configuration value {name} must be a non-empty string.");
        return node.GetString()!.Trim();
    }

    private bool IsEligibleForRollout(LlatiaReleaseManifest manifest)
    {
        if (manifest.Rollout.Percentage >= 100) return true;
        if (manifest.Rollout.Percentage <= 0) return false;
        var installationId = ReadOrCreateInstallationId();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{manifest.Rollout.Seed}:{installationId:N}"));
        var bucket = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(digest.AsSpan(0, 8));
        var normalized = bucket / ((decimal)ulong.MaxValue + 1m) * 100m;
        return normalized < manifest.Rollout.Percentage;
    }

    private Guid ReadOrCreateInstallationId()
    {
        JsonObject root;
        try
        {
            root = File.Exists(_updateConfigPath)
                ? JsonNode.Parse(File.ReadAllText(_updateConfigPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
            if (Guid.TryParse(root["installationId"]?.GetValue<string>(), out var existing)) return existing;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            root = new JsonObject();
        }
        var created = Guid.NewGuid();
        root["installationId"] = created.ToString("D");
        Directory.CreateDirectory(Path.GetDirectoryName(_updateConfigPath)!);
        var temporary = _updateConfigPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, _updateConfigPath, overwrite: true);
        return created;
    }

    private static async Task<byte[]> DownloadSmallFileAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await ReleaseHttpClient.GetAsync(
            uri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        EnsureHttpsResponse(response);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > LlatiaReleaseContract.MaximumManifestBytes)
            throw new InvalidDataException("The release channel document is too large.");
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (destination.Length + read > LlatiaReleaseContract.MaximumManifestBytes)
                throw new InvalidDataException("The release channel document is too large.");
            destination.Write(buffer, 0, read);
        }
        return destination.ToArray();
    }

    private static void EnsureHttpsResponse(HttpResponseMessage response)
    {
        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null || finalUri.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("The release server redirected outside HTTPS.");
    }

    private static HttpClient CreateReleaseHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            CheckCertificateRevocationList = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
    }

    private static string GetReleaseUpdateRoot(string releaseId) =>
        CreateValidatedLocalDataDirectory("LLATIA", "Updates", releaseId);

    private static async Task WriteFileAtomicallyAsync(
        string path,
        byte[] content,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(temporary, content, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    private static string ReadInstalledDesktopVersion(string installDirectory)
    {
        var entryPoint = Path.Combine(installDirectory, LlatiaReleaseContract.DesktopEntryPoint);
        if (!File.Exists(entryPoint))
            throw new InvalidDataException("The installed Desktop executable is missing.");
        var productVersion = FileVersionInfo.GetVersionInfo(entryPoint).ProductVersion?.Trim();
        if (!LlatiaSemanticVersion.TryParse(productVersion, out _))
            throw new InvalidDataException("The installed Desktop version metadata is invalid.");
        return productVersion!;
    }

    private static async Task<FileStream> AcquireReleaseUpdateLockAsync()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("The per-user Desktop updater directory is unavailable.");
        var updaterDirectory = CreateValidatedLocalDataDirectory("LLATIA", "Updater");
        var lockPath = Path.Combine(updaterDirectory, "release-update.lock");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(5);
        while (true)
        {
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    4096,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
        }
    }

    private static string? GetReleaseTransactionReceiptPath(string transactionId)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localData)
            ? null
            : Path.Combine(
                localData,
                "LLATIA",
                "Updater",
                "Transactions",
                $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{transactionId}.json");
    }

    private static async Task TryWriteReleaseTransactionReceiptAsync(
        string? path,
        ReleaseUpdateTransactionReceipt receipt)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string? temporary = null;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            temporary = path + $".{Guid.NewGuid():N}.tmp";
            var content = JsonSerializer.SerializeToUtf8Bytes(receipt, ReleaseReceiptJsonOptions);
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            temporary = null;
        }
        catch
        {
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                }
            }
        }
    }

    private static bool TryStopUpdatedProcess(Process? process)
    {
        if (process is null) return true;
        try
        {
            if (process.HasExited) return true;
            process.Kill(entireProcessTree: true);
            return process.WaitForExit(5000);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryRestorePreviousRelease(
        string install,
        string? backup,
        string? failed)
    {
        if (backup is null || failed is null) return false;
        try
        {
            if (!Directory.Exists(backup)) return false;
            if (Directory.Exists(install)) Directory.Move(install, failed);
            Directory.Move(backup, install);
            return Directory.Exists(install)
                   && File.Exists(Path.Combine(install, LlatiaReleaseContract.DesktopEntryPoint));
        }
        catch
        {
            return false;
        }
    }

    private static bool TryRelaunchInstalledDesktop(string install)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !IsSafePortableInstallDirectory(install)) return false;
            var entryPoint = Path.Combine(install, LlatiaReleaseContract.DesktopEntryPoint);
            if (!File.Exists(entryPoint)) return false;
            StartHidden(entryPoint, [], install);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsInstalledDesktopRunning(string install)
    {
        try
        {
            var entryPoint = Path.GetFullPath(
                Path.Combine(install, LlatiaReleaseContract.DesktopEntryPoint));
            var processName = Path.GetFileNameWithoutExtension(entryPoint);
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited
                            && process.MainModule?.FileName is { } runningPath
                            && string.Equals(
                                Path.GetFullPath(runningPath),
                                entryPoint,
                                StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch (Exception exception) when (
                        exception is InvalidOperationException
                            or System.ComponentModel.Win32Exception
                            or NotSupportedException)
                    {
                    }
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool IsSafePortableInstallDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows() || !IsSafeInstalledDirectory(directory)) return false;
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData) || !IsUnder(directory, localData)) return false;
        try
        {
            var root = Path.GetFullPath(localData).TrimEnd(Path.DirectorySeparatorChar);
            var current = new DirectoryInfo(Path.GetFullPath(directory));
            while (current is not null
                   && !string.Equals(
                       current.FullName.TrimEnd(Path.DirectorySeparatorChar),
                       root,
                       StringComparison.OrdinalIgnoreCase))
            {
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                current = current.Parent;
            }
            return current is not null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static string CreateValidatedLocalDataDirectory(params string[] segments)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidOperationException("The per-user Desktop data directory is unavailable.");
        var current = Path.GetFullPath(localData);
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment)
                || segment != Path.GetFileName(segment)
                || segment is "." or "..")
                throw new InvalidDataException("A Desktop updater data path segment is invalid.");
            current = Path.Combine(current, segment);
            Directory.CreateDirectory(current);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A Desktop updater data directory is a reparse point.");
        }
        return current;
    }

    private static void TryCleanupReleaseDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            LlatiaReleaseUpdateSecurity.TryDeleteDirectory(path);
        }
        catch
        {
        }
    }

    private static string SanitizeReceiptIdentity(string? value)
    {
        var candidate = value?.Trim();
        return candidate is not null
               && candidate.Length is > 0 and <= 121
               && Regex.IsMatch(
                   candidate,
                   "^[A-Za-z0-9][A-Za-z0-9._+@-]*$",
                   RegexOptions.CultureInvariant)
            ? candidate
            : "unknown";
    }

    private static string SanitizeReleaseReceiptError(Exception exception) => exception switch
    {
        CryptographicException => "The staged release failed cryptographic verification.",
        JsonException or InvalidDataException => "The staged release data was invalid.",
        UnauthorizedAccessException => "The updater could not access its validated install location.",
        IOException => "The updater could not complete a required filesystem operation.",
        PlatformNotSupportedException => "The signed release updater is unavailable on this platform.",
        _ => "The signed release update failed unexpectedly.",
    };

    private static async Task CopyDirectoryAsync(
        string source,
        string destination,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        var pending = new Stack<(string Source, string Destination)>();
        pending.Push((source, destination));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(
                         current.Source,
                         "*",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The maintenance helper source contains a reparse point.");
                var output = Path.Combine(current.Destination, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(output);
                    pending.Push((entry, output));
                    continue;
                }
                await using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, true);
                await using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
                await input.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static IReadOnlyDictionary<string, string> ParseMaintenanceArguments(IReadOnlyList<string> arguments)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] is "--llatia-apply-source-update" or "--llatia-apply-release-update") continue;
            if (!arguments[index].StartsWith("--", StringComparison.Ordinal) || index + 1 >= arguments.Count)
                throw new ArgumentException("The maintenance command line is invalid.");
            result.Add(arguments[index], arguments[++index]);
        }
        return result;
    }

    private static string Required(IReadOnlyDictionary<string, string> options, string name)
        => options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"Missing maintenance argument {name}.");

    private static string RequiredPath(IReadOnlyDictionary<string, string> options, string name)
        => Path.GetFullPath(Required(options, name));

    private static string RequiredSha(IReadOnlyDictionary<string, string> options, string name)
    {
        var value = Required(options, name);
        return Regex.IsMatch(value, "^[a-fA-F0-9]{40}$", RegexOptions.CultureInvariant)
            ? value
            : throw new ArgumentException($"Maintenance argument {name} is not a commit SHA.");
    }

    private static int RequiredInt(IReadOnlyDictionary<string, string> options, string name)
        => int.TryParse(Required(options, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new ArgumentException($"Maintenance argument {name} is invalid.");

    private static async Task WaitForParentExitAsync(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5)).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
        }
    }

    private static async Task RunLoggedAsync(
        string log,
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null)
    {
        var result = await RunProcessAsync(fileName, arguments, CancellationToken.None, timeout).ConfigureAwait(false);
        await File.AppendAllTextAsync(log, result.StdOut + result.StdErr).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(fileName)} failed with exit code {result.ExitCode}.");
    }

    private static void StartHidden(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var start = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        _ = Process.Start(start) ?? throw new InvalidOperationException("The maintained Desktop process could not be started.");
    }

    private static async Task<bool> WaitForEarlyExitAsync(Process process, TimeSpan healthWindow)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(healthWindow).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static string SafeMaintenanceError(Exception exception) => exception switch
    {
        CryptographicException => "The signed update failed cryptographic verification.",
        HttpRequestException => "The signed release channel could not be reached securely.",
        UnauthorizedAccessException => "The update does not have permission to access its validated install location.",
        IOException => "The update could not complete a required filesystem operation.",
        _ => exception.Message.Length <= 300 ? exception.Message : exception.Message[..300],
    };

    private sealed record MaintenanceHelper(string FileName, string? ManagedEntryPoint, string Directory);
    private sealed record ReleaseEndpoint(string Channel, Uri Manifest, Uri Signature);
    private sealed record ReleaseUpdateTransactionReceipt(
        int SchemaVersion,
        string TransactionId,
        string State,
        string ReleaseId,
        string Version,
        string FromVersion,
        DateTimeOffset StartedAtUtc,
        DateTimeOffset UpdatedAtUtc,
        DateTimeOffset? CommittedAtUtc,
        DateTimeOffset? RolledBackAtUtc,
        DateTimeOffset? FailedAtUtc,
        string Error,
        bool RollbackRestored,
        bool OldVersionRelaunched);
    private sealed record ArtifactResumeMetadata(
        int SchemaVersion,
        string Uri,
        long Length,
        string? StrongETag,
        DateTimeOffset? LastModifiedUtc);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(
        ref uint packageFullNameLength,
        StringBuilder? packageFullName);
}
