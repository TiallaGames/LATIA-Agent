using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Services;

internal enum LlatiaReleaseRecoveryResolution
{
    Committed,
    RolledBack,
    FailedBeforeSwitch,
}

internal sealed record LlatiaReleaseCrashRecoveryLease(
    string JournalPath,
    string TransactionId);

internal static class LlatiaReleaseCrashRecovery
{
    internal const string RecoveryModeArgument = "--llatia-recover-release";
    internal const string WatchdogModeArgument = "--llatia-watch-release-recovery";

    private const string JournalArgument = "--journal";
    private const int JournalSchemaVersion = 1;
    private const int MaximumJournalBytes = 64 * 1024;
    private const string DesktopEntryPoint = "LLATIA.Desktop.exe";
    private const string RunOnceKeyPath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private static readonly JsonSerializerOptions JournalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };
    private static readonly Regex TransactionIdRegex = new(
        "^[a-f0-9]{32}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ReleaseIdRegex = new(
        "^[0-9A-Za-z][0-9A-Za-z._+-]{0,79}@[0-9a-f]{40}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex NonceRegex = new(
        "^[a-fA-F0-9]{32}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Sha256Regex = new(
        "^[a-fA-F0-9]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static async Task<LlatiaReleaseCrashRecoveryLease> ArmAsync(
        string installDirectory,
        string stageDirectory,
        string backupDirectory,
        string failedDirectory,
        string releaseId,
        string transactionId,
        string expectedPublisherCertificateSha256,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIdentifier(releaseId, transactionId);
        var publisherPin = NormalizeSha256(expectedPublisherCertificateSha256);
        var paths = NormalizeAndValidatePaths(
            installDirectory,
            stageDirectory,
            backupDirectory,
            failedDirectory,
            releaseId,
            requirePreSwitchLayout: true);
        var helperPath = ValidateCurrentSignedHelper(publisherPin);
        using var updater = Process.GetCurrentProcess();
        var updaterStartedAt = new DateTimeOffset(updater.StartTime.ToUniversalTime(), TimeSpan.Zero);
        var journalPath = GetExpectedJournalPath(transactionId, createRoot: true);
        var now = DateTimeOffset.UtcNow;
        var journal = new RecoveryJournal
        {
            SchemaVersion = JournalSchemaVersion,
            State = "armed",
            TransactionId = transactionId,
            ReleaseId = releaseId,
            InstallDirectory = paths.Install,
            StageDirectory = paths.Stage,
            BackupDirectory = paths.Backup,
            FailedDirectory = paths.Failed,
            HelperExecutable = helperPath,
            PublisherCertificateSha256 = publisherPin,
            UpdaterProcessId = Environment.ProcessId,
            UpdaterStartedAtUtc = updaterStartedAt,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        var runOnceRegistered = false;
        Process? watchdog = null;
        try
        {
            await WriteJournalAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
            RegisterRunOnce(journalPath, journal);
            runOnceRegistered = true;
            watchdog = StartHelper(
                helperPath,
                WatchdogModeArgument,
                journalPath,
                createNoWindow: true);
            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            if (watchdog.HasExited)
                throw new InvalidOperationException("The signed release recovery watchdog exited before the slot switch.");
            return new LlatiaReleaseCrashRecoveryLease(journalPath, transactionId);
        }
        catch
        {
            TryStopProcess(watchdog);
            if (runOnceRegistered) TryClearRunOnce(transactionId);
            TryDeleteJournal(journalPath);
            throw;
        }
        finally
        {
            watchdog?.Dispose();
        }
    }

    internal static async Task CompleteAsync(
        LlatiaReleaseCrashRecoveryLease lease,
        LlatiaReleaseRecoveryResolution resolution,
        CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(lease);
        ValidateTransactionId(lease.TransactionId);
        var journalPath = ValidateJournalPath(lease.JournalPath, lease.TransactionId, mustExist: true);
        using var recoveryLock = AcquireRecoveryLock(lease.TransactionId);
        var journal = await ReadAndValidateJournalAsync(journalPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(journal.TransactionId, lease.TransactionId, StringComparison.Ordinal))
            throw new InvalidDataException("The release recovery lease does not match its journal.");

        var now = DateTimeOffset.UtcNow;
        if (resolution == LlatiaReleaseRecoveryResolution.Committed)
        {
            journal = journal with
            {
                State = "committed",
                Resolution = "committed",
                CommittedAtUtc = now,
                UpdatedAtUtc = now,
                LastError = string.Empty,
            };
            await WriteJournalAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            journal = journal with
            {
                State = "resolved",
                Resolution = resolution == LlatiaReleaseRecoveryResolution.RolledBack
                    ? "rolled_back"
                    : "failed_before_switch",
                ResolvedAtUtc = now,
                UpdatedAtUtc = now,
                LastError = string.Empty,
            };
            await WriteJournalAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
        }

        TryClearRunOnce(lease.TransactionId);
        if (journal.State != "resolved")
        {
            var resolvedAt = DateTimeOffset.UtcNow;
            journal = journal with
            {
                State = "resolved",
                ResolvedAtUtc = resolvedAt,
                UpdatedAtUtc = resolvedAt,
            };
            try
            {
                await WriteJournalAtomicallyAsync(journalPath, journal, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    internal static bool TryRunMode(IReadOnlyList<string> arguments, out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var watchdog = arguments.Contains(WatchdogModeArgument, StringComparer.Ordinal);
        var recovery = arguments.Contains(RecoveryModeArgument, StringComparer.Ordinal);
        if (!watchdog && !recovery)
        {
            exitCode = 0;
            return false;
        }

        try
        {
            EnsureWindows();
            if (watchdog == recovery)
                throw new ArgumentException("Exactly one release recovery mode is required.");
            var journalPath = ParseJournalArgument(arguments, watchdog ? WatchdogModeArgument : RecoveryModeArgument);
            exitCode = RunRecoveryModeAsync(journalPath).GetAwaiter().GetResult();
        }
        catch
        {
            exitCode = 1;
        }
        return true;
    }

    private static async Task<int> RunRecoveryModeAsync(string journalPath)
    {
        RecoveryJournal? journal = null;
        try
        {
            journalPath = ValidateJournalPath(journalPath, expectedTransactionId: null, mustExist: true);
            journal = await ReadAndValidateJournalAsync(journalPath, CancellationToken.None).ConfigureAwait(false);
            ValidateRunningHelper(journal);
            await WaitForUpdaterExitAsync(journal).ConfigureAwait(false);
            using var recoveryLock = AcquireRecoveryLock(journal.TransactionId);
            journal = await ReadAndValidateJournalAsync(journalPath, CancellationToken.None).ConfigureAwait(false);
            ValidateRunningHelper(journal);

            if (journal.State is "committed" or "resolved")
            {
                if (journal.State == "committed")
                {
                    var resolvedAt = DateTimeOffset.UtcNow;
                    journal = journal with
                    {
                        State = "resolved",
                        Resolution = "committed",
                        ResolvedAtUtc = resolvedAt,
                        UpdatedAtUtc = resolvedAt,
                    };
                    await WriteJournalAtomicallyAsync(journalPath, journal, CancellationToken.None).ConfigureAwait(false);
                }
                TryClearRunOnce(journal.TransactionId);
                return 0;
            }

            var resolution = RecoverPreviousSlot(journal);
            var now = DateTimeOffset.UtcNow;
            journal = journal with
            {
                State = "resolved",
                Resolution = resolution,
                ResolvedAtUtc = now,
                UpdatedAtUtc = now,
                LastError = string.Empty,
            };
            await WriteJournalAtomicallyAsync(journalPath, journal, CancellationToken.None).ConfigureAwait(false);
            ClearRunOnce(journal.TransactionId);
            return 0;
        }
        catch (Exception exception)
        {
            if (journal is not null)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    journal = journal with
                    {
                        State = "failed",
                        UpdatedAtUtc = now,
                        LastError = SanitizeRecoveryError(exception),
                    };
                    await WriteJournalAtomicallyAsync(journalPath, journal, CancellationToken.None).ConfigureAwait(false);
                    RegisterRunOnce(journalPath, journal);
                }
                catch
                {
                }
            }
            return 1;
        }
    }

    private static string RecoverPreviousSlot(RecoveryJournal journal)
    {
        var paths = NormalizeAndValidatePaths(
            journal.InstallDirectory,
            journal.StageDirectory,
            journal.BackupDirectory,
            journal.FailedDirectory,
            journal.ReleaseId,
            requirePreSwitchLayout: false);
        var backupExists = Directory.Exists(paths.Backup);
        if (backupExists)
        {
            StopDesktopAtEntryPoint(Path.Combine(paths.Install, DesktopEntryPoint));
            if (Directory.Exists(paths.Failed)) DeleteDirectoryTreeStrict(paths.Failed);
            if (Directory.Exists(paths.Install)) Directory.Move(paths.Install, paths.Failed);
            Directory.Move(paths.Backup, paths.Install);
        }
        else if (!Directory.Exists(paths.Install))
        {
            throw new IOException("Neither the installed slot nor its recovery backup is available.");
        }

        Exception? cleanupError = null;
        try
        {
            if (Directory.Exists(paths.Stage)) DeleteDirectoryTreeStrict(paths.Stage);
            if (Directory.Exists(paths.Failed)) DeleteDirectoryTreeStrict(paths.Failed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            cleanupError = exception;
        }

        var entryPoint = Path.Combine(paths.Install, DesktopEntryPoint);
        if (!File.Exists(entryPoint))
            throw new FileNotFoundException("The recovered Desktop entry point is missing.");
        LlatiaWindowsAuthenticode.Verify(entryPoint, journal.PublisherCertificateSha256);
        if (!IsDesktopRunningAt(entryPoint))
        {
            using var launched = Process.Start(new ProcessStartInfo
            {
                FileName = entryPoint,
                UseShellExecute = false,
                WorkingDirectory = paths.Install,
            }) ?? throw new InvalidOperationException("The recovered Desktop entry point could not be started.");
        }

        if (cleanupError is not null)
            throw new IOException("The previous Desktop slot was restored, but stale staging data could not be cleaned.", cleanupError);
        return backupExists ? "crash_rolled_back" : "intact_relaunched";
    }

    private static async Task WaitForUpdaterExitAsync(RecoveryJournal journal)
    {
        if (journal.UpdaterProcessId == Environment.ProcessId)
            throw new InvalidDataException("A recovery helper cannot wait on itself.");
        try
        {
            using var updater = Process.GetProcessById(journal.UpdaterProcessId);
            DateTimeOffset actualStart;
            try
            {
                actualStart = new DateTimeOffset(updater.StartTime.ToUniversalTime(), TimeSpan.Zero);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            if (Math.Abs((actualStart - journal.UpdaterStartedAtUtc).TotalSeconds) > 1)
                return;
            await updater.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static RecoveryPaths NormalizeAndValidatePaths(
        string installDirectory,
        string stageDirectory,
        string backupDirectory,
        string failedDirectory,
        string releaseId,
        bool requirePreSwitchLayout)
    {
        ValidateReleaseId(releaseId);
        var install = NormalizeDirectory(installDirectory);
        var stage = NormalizeDirectory(stageDirectory);
        var backup = NormalizeDirectory(backupDirectory);
        var failed = NormalizeDirectory(failedDirectory);
        var parent = Directory.GetParent(install)?.FullName
                     ?? throw new InvalidDataException("The installed slot has no controlled parent directory.");
        parent = NormalizeDirectory(parent);
        if (!SamePath(Path.GetDirectoryName(stage), parent)
            || !SamePath(Path.GetDirectoryName(backup), parent)
            || !SamePath(Path.GetDirectoryName(failed), parent))
            throw new InvalidDataException("All release slots must be direct siblings under one controlled parent.");
        if (new[] { install, stage, backup, failed }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4)
            throw new InvalidDataException("Release slot paths must be distinct.");
        ValidateInstallLocation(install);
        EnsureExistingDirectoryWithoutReparse(parent);

        var installLeaf = Path.GetFileName(install);
        ValidateSlotName(stage, $".{installLeaf}.stage-{releaseId}-");
        ValidateSlotName(backup, $".{installLeaf}.backup-{releaseId}-");
        ValidateSlotName(failed, $".{installLeaf}.failed-{releaseId}-");
        ValidateDirectoryIfPresent(install);
        ValidateDirectoryIfPresent(stage);
        ValidateDirectoryIfPresent(backup);
        ValidateDirectoryIfPresent(failed);
        if (requirePreSwitchLayout)
        {
            if (!Directory.Exists(install) || !Directory.Exists(stage))
                throw new InvalidDataException("The installed and verified staging slots must exist before recovery is armed.");
            if (Directory.Exists(backup) || Directory.Exists(failed)
                || File.Exists(backup) || File.Exists(failed))
                throw new InvalidDataException("Recovery backup and failed slots must not exist before the first switch.");
        }
        return new RecoveryPaths(install, stage, backup, failed);
    }

    private static void ValidateInstallLocation(string install)
    {
        if (ContainsWindowsAppsSegment(install))
            throw new InvalidDataException("WindowsApps is not a supported portable update location.");
        var leaf = Path.GetFileName(install);
        if (!leaf.Contains("LLATIA", StringComparison.OrdinalIgnoreCase)
            && !leaf.Contains("Tiara", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The portable install directory is not recognized.");
        var allowedRoots = GetAllowedInstallRoots();
        if (!allowedRoots.Any(root => IsStrictlyUnder(install, root)))
            throw new InvalidDataException("The portable install directory is outside the allowed per-user root.");
        EnsureNoExistingReparsePoint(install);
    }

    private static IReadOnlyList<string> GetAllowedInstallRoots()
    {
        var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) }
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(NormalizeDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => !ContainsWindowsAppsSegment(path))
            .ToArray();
        if (roots.Length == 0)
            throw new InvalidDataException("No supported portable install roots are available.");
        return roots;
    }

    private static void ValidateSlotName(string path, string expectedPrefix)
    {
        var name = Path.GetFileName(path);
        if (!name.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)
            || !NonceRegex.IsMatch(name[expectedPrefix.Length..]))
            throw new InvalidDataException("A portable update slot name is invalid.");
    }

    private static void ValidateDirectoryIfPresent(string path)
    {
        if (File.Exists(path))
            throw new InvalidDataException("A portable update slot is not a directory.");
        if (Directory.Exists(path)) EnsureExistingDirectoryWithoutReparse(path);
    }

    private static string ValidateCurrentSignedHelper(string publisherPin)
    {
        var helper = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(helper))
            throw new InvalidOperationException("The current signed recovery helper path is unavailable.");
        helper = Path.GetFullPath(helper);
        var localData = RequireLocalApplicationData();
        var updaterRoot = NormalizeDirectory(Path.Combine(localData, "LLATIA", "Updater"));
        if (!IsStrictlyUnder(helper, updaterRoot)
            || !string.Equals(Path.GetExtension(helper), ".exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(helper))
            throw new InvalidDataException("Recovery requires the currently copied signed Desktop helper.");
        EnsureNoExistingReparsePoint(helper);
        if ((File.GetAttributes(helper) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The signed recovery helper is not a regular file.");
        LlatiaWindowsAuthenticode.Verify(helper, publisherPin);
        return helper;
    }

    private static void ValidateRunningHelper(RecoveryJournal journal)
    {
        var current = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(current)
            || !SamePath(current, journal.HelperExecutable))
            throw new CryptographicException("Release recovery is not running from the armed helper.");
        ValidateCurrentSignedHelper(journal.PublisherCertificateSha256);
    }

    private static async Task<RecoveryJournal> ReadAndValidateJournalAsync(
        string journalPath,
        CancellationToken cancellationToken)
    {
        journalPath = ValidateJournalPath(journalPath, expectedTransactionId: null, mustExist: true);
        var info = new FileInfo(journalPath);
        if (info.Length is <= 0 or > MaximumJournalBytes)
            throw new InvalidDataException("The release recovery journal size is invalid.");
        var content = await File.ReadAllBytesAsync(journalPath, cancellationToken).ConfigureAwait(false);
        var journal = JsonSerializer.Deserialize<RecoveryJournal>(content, JournalJsonOptions)
                      ?? throw new InvalidDataException("The release recovery journal is empty.");
        ValidateJournal(journal, journalPath);
        return journal;
    }

    private static void ValidateJournal(RecoveryJournal journal, string journalPath)
    {
        if (journal.SchemaVersion != JournalSchemaVersion)
            throw new InvalidDataException("The release recovery journal schema is unsupported.");
        ValidateIdentifier(journal.ReleaseId, journal.TransactionId);
        _ = ValidateJournalPath(journalPath, journal.TransactionId, mustExist: true);
        if (journal.State is not ("armed" or "committed" or "resolved" or "failed"))
            throw new InvalidDataException("The release recovery journal state is invalid.");
        if (journal.Resolution is not null
            && journal.Resolution is not ("committed" or "rolled_back" or "failed_before_switch" or "crash_rolled_back" or "intact_relaunched"))
            throw new InvalidDataException("The release recovery resolution is invalid.");
        if (journal.UpdaterProcessId <= 0
            || journal.UpdaterStartedAtUtc == default
            || journal.CreatedAtUtc == default
            || journal.UpdatedAtUtc < journal.CreatedAtUtc
            || journal.CreatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(10)
            || journal.UpdatedAtUtc > DateTimeOffset.UtcNow.AddMinutes(10)
            || journal.LastError.Length > 256)
            throw new InvalidDataException("The release recovery journal metadata is invalid.");
        if (journal.State == "committed" && journal.CommittedAtUtc is null
            || journal.State == "resolved" && journal.ResolvedAtUtc is null
            || journal.State == "armed" && journal.Resolution is not null)
            throw new InvalidDataException("The release recovery journal state timestamps are inconsistent.");
        var pin = NormalizeSha256(journal.PublisherCertificateSha256);
        if (!string.Equals(pin, journal.PublisherCertificateSha256, StringComparison.Ordinal))
            throw new InvalidDataException("The recovery publisher pin is not canonical.");
        var paths = NormalizeAndValidatePaths(
            journal.InstallDirectory,
            journal.StageDirectory,
            journal.BackupDirectory,
            journal.FailedDirectory,
            journal.ReleaseId,
            requirePreSwitchLayout: false);
        if (!string.Equals(journal.InstallDirectory, paths.Install, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(journal.StageDirectory, paths.Stage, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(journal.BackupDirectory, paths.Backup, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(journal.FailedDirectory, paths.Failed, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The release recovery journal paths are not canonical.");
        var helper = Path.GetFullPath(journal.HelperExecutable);
        var updaterRoot = NormalizeDirectory(Path.Combine(RequireLocalApplicationData(), "LLATIA", "Updater"));
        if (!SamePath(helper, journal.HelperExecutable)
            || !IsStrictlyUnder(helper, updaterRoot)
            || !File.Exists(helper)
            || !string.Equals(Path.GetExtension(helper), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The recovery helper path is invalid.");
        EnsureNoExistingReparsePoint(helper);
    }

    private static async Task WriteJournalAtomicallyAsync(
        string journalPath,
        RecoveryJournal journal,
        CancellationToken cancellationToken)
    {
        journalPath = ValidateJournalPath(journalPath, journal.TransactionId, mustExist: false);
        ValidateJournalForWrite(journal);
        var content = JsonSerializer.SerializeToUtf8Bytes(journal, JournalJsonOptions);
        if (content.Length > MaximumJournalBytes)
            throw new InvalidDataException("The release recovery journal is too large.");
        var temporary = journalPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, journalPath, overwrite: true);
        }
        finally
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

    private static void ValidateJournalForWrite(RecoveryJournal journal)
    {
        if (journal.SchemaVersion != JournalSchemaVersion)
            throw new InvalidDataException("The release recovery journal schema is unsupported.");
        ValidateIdentifier(journal.ReleaseId, journal.TransactionId);
        if (journal.State is not ("armed" or "committed" or "resolved" or "failed"))
            throw new InvalidDataException("The release recovery journal state is invalid.");
        if (journal.LastError.Length > 256)
            throw new InvalidDataException("The release recovery error is too long.");
    }

    private static string GetExpectedJournalPath(string transactionId, bool createRoot)
    {
        ValidateTransactionId(transactionId);
        var root = NormalizeDirectory(Path.Combine(
            RequireLocalApplicationData(),
            "LLATIA",
            "Updater",
            "Recovery"));
        if (createRoot) Directory.CreateDirectory(root);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The release recovery journal root is unavailable.");
        EnsureExistingDirectoryWithoutReparse(root);
        return Path.Combine(root, transactionId + ".json");
    }

    private static string ValidateJournalPath(
        string path,
        string? expectedTransactionId,
        bool mustExist)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("The release recovery journal path is empty.");
        var fullPath = Path.GetFullPath(path);
        var fileName = Path.GetFileName(fullPath);
        if (!fileName.EndsWith(".json", StringComparison.Ordinal)
            || !TransactionIdRegex.IsMatch(fileName[..^5]))
            throw new InvalidDataException("The release recovery journal name is invalid.");
        var transactionId = fileName[..^5];
        if (expectedTransactionId is not null
            && !string.Equals(transactionId, expectedTransactionId, StringComparison.Ordinal))
            throw new InvalidDataException("The release recovery transaction identity does not match its journal path.");
        var expected = GetExpectedJournalPath(transactionId, createRoot: !mustExist);
        if (!SamePath(fullPath, expected))
            throw new InvalidDataException("The release recovery journal is outside its restricted LocalAppData root.");
        if (mustExist && !File.Exists(fullPath))
            throw new FileNotFoundException("The release recovery journal is missing.");
        if (File.Exists(fullPath))
        {
            EnsureNoExistingReparsePoint(fullPath);
            if ((File.GetAttributes(fullPath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("The release recovery journal is not a regular file.");
        }
        return fullPath;
    }

    private static string ParseJournalArgument(IReadOnlyList<string> arguments, string mode)
    {
        if (arguments.Count != 3
            || arguments.Count(value => string.Equals(value, mode, StringComparison.Ordinal)) != 1
            || arguments.Count(value => string.Equals(value, JournalArgument, StringComparison.Ordinal)) != 1)
            throw new ArgumentException("The release recovery command line is invalid.");
        var journalIndex = -1;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (!string.Equals(arguments[index], JournalArgument, StringComparison.Ordinal)) continue;
            journalIndex = index;
            break;
        }
        if (journalIndex < 0 || journalIndex + 1 >= arguments.Count)
            throw new ArgumentException("The release recovery journal argument is missing.");
        return ValidateJournalPath(arguments[journalIndex + 1], expectedTransactionId: null, mustExist: true);
    }

    private static Process StartHelper(
        string helperPath,
        string mode,
        string journalPath,
        bool createNoWindow)
    {
        var start = new ProcessStartInfo
        {
            FileName = helperPath,
            UseShellExecute = false,
            CreateNoWindow = createNoWindow,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(helperPath)!,
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(JournalArgument);
        start.ArgumentList.Add(journalPath);
        return Process.Start(start)
               ?? throw new InvalidOperationException("The signed release recovery helper could not be started.");
    }

    private static void RegisterRunOnce(string journalPath, RecoveryJournal journal)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("HKCU RunOnce is available only on Windows.");
        var command = $"{QuoteWindowsArgument(journal.HelperExecutable)} {RecoveryModeArgument} {JournalArgument} {QuoteWindowsArgument(journalPath)}";
        using var key = Registry.CurrentUser.CreateSubKey(RunOnceKeyPath, writable: true)
                        ?? throw new UnauthorizedAccessException("HKCU RunOnce is unavailable.");
        var valueName = GetRunOnceValueName(journal.TransactionId);
        key.SetValue(valueName, command, RegistryValueKind.String);
        key.Flush();
        var stored = key.GetValue(
            valueName,
            defaultValue: null,
            RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (!string.Equals(stored, command, StringComparison.Ordinal))
            throw new IOException("HKCU RunOnce did not retain the release recovery command.");
    }

    private static void ClearRunOnce(string transactionId)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("HKCU RunOnce is available only on Windows.");
        using var key = Registry.CurrentUser.OpenSubKey(RunOnceKeyPath, writable: true);
        if (key is null) return;
        key.DeleteValue(GetRunOnceValueName(transactionId), throwOnMissingValue: false);
        key.Flush();
    }

    private static void TryClearRunOnce(string transactionId)
    {
        try
        {
            ClearRunOnce(transactionId);
        }
        catch
        {
        }
    }

    private static string GetRunOnceValueName(string transactionId)
        => $"!LLATIA Release Recovery {transactionId}";

    private static string QuoteWindowsArgument(string value)
    {
        if (value.IndexOf('"') >= 0 || value.EndsWith('\\'))
            throw new InvalidDataException("A release recovery command path cannot be quoted safely.");
        return '"' + value + '"';
    }

    private static RecoveryLock AcquireRecoveryLock(string transactionId)
    {
        ValidateTransactionId(transactionId);
        var mutex = new Mutex(initiallyOwned: false, $@"Local\LLATIA.ReleaseRecovery.{transactionId}");
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromSeconds(10));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            if (!acquired)
                throw new TimeoutException("Another release recovery process is already active.");
            return new RecoveryLock(mutex);
        }
        catch
        {
            if (!acquired) mutex.Dispose();
            throw;
        }
    }

    private static bool IsDesktopRunningAt(string entryPoint)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(entryPoint)))
        {
            using (process)
            {
                try
                {
                    if (SamePath(process.MainModule?.FileName, entryPoint) && !process.HasExited)
                        return true;
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }
        return false;
    }

    private static void StopDesktopAtEntryPoint(string entryPoint)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(entryPoint)))
        {
            using (process)
            {
                try
                {
                    if (!SamePath(process.MainModule?.FileName, entryPoint) || process.HasExited) continue;
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(5000))
                        throw new IOException("The interrupted Desktop process did not exit for recovery.");
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    throw new IOException("The interrupted Desktop process could not be inspected or stopped safely.", exception);
                }
            }
        }
    }

    private static void DeleteDirectoryTreeStrict(string root)
    {
        root = NormalizeDirectory(root);
        EnsureExistingDirectoryWithoutReparse(root);
        var pending = new Stack<(string Path, bool Visited)>();
        pending.Push((root, false));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current.Visited)
            {
                Directory.Delete(current.Path, recursive: false);
                continue;
            }
            pending.Push((current.Path, true));
            foreach (var entry in Directory.EnumerateFileSystemEntries(current.Path, "*", SearchOption.TopDirectoryOnly))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Recovery cleanup refused a reparse point.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push((entry, false));
                else
                    File.Delete(entry);
            }
        }
    }

    private static void EnsureExistingDirectoryWithoutReparse(string path)
    {
        if (!Directory.Exists(path) || File.Exists(path))
            throw new DirectoryNotFoundException("A required recovery directory is unavailable.");
        EnsureNoExistingReparsePoint(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Recovery refused a reparse-point directory.");
    }

    private static void EnsureNoExistingReparsePoint(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)
                   ?? throw new InvalidDataException("A recovery path has no filesystem root.");
        var relative = Path.GetRelativePath(root, fullPath);
        var current = root;
        foreach (var segment in relative.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current) && !File.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Recovery refused a path containing a reparse point.");
        }
    }

    private static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidDataException("A release recovery path is empty.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool SamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictlyUnder(string child, string parent)
    {
        var fullChild = Path.GetFullPath(child);
        var fullParent = NormalizeDirectory(parent) + Path.DirectorySeparatorChar;
        return fullChild.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsWindowsAppsSegment(string path)
        => Path.GetFullPath(path)
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase));

    private static string RequireLocalApplicationData()
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
            throw new InvalidDataException("LocalAppData is unavailable for release recovery.");
        return NormalizeDirectory(localData);
    }

    private static void ValidateIdentifier(string releaseId, string transactionId)
    {
        ValidateReleaseId(releaseId);
        ValidateTransactionId(transactionId);
    }

    private static void ValidateReleaseId(string releaseId)
    {
        if (!ReleaseIdRegex.IsMatch(releaseId))
            throw new InvalidDataException("The release recovery release ID is invalid.");
    }

    private static void ValidateTransactionId(string transactionId)
    {
        if (!TransactionIdRegex.IsMatch(transactionId))
            throw new InvalidDataException("The release recovery transaction ID is invalid.");
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value?.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToUpperInvariant()
                         ?? string.Empty;
        if (!Sha256Regex.IsMatch(normalized))
            throw new InvalidDataException("The release recovery publisher pin is invalid.");
        return normalized;
    }

    private static string SanitizeRecoveryError(Exception exception) => exception switch
    {
        CryptographicException => "The recovery helper failed signature verification.",
        UnauthorizedAccessException => "Recovery could not access its validated portable install location.",
        IOException => "Recovery could not complete a required filesystem operation.",
        JsonException or InvalidDataException => "The recovery journal or slot layout was invalid.",
        TimeoutException => "Another recovery process did not release the transaction lock.",
        _ => "Portable release recovery failed unexpectedly.",
    };

    private static void TryStopProcess(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteJournal(string journalPath)
    {
        try
        {
            journalPath = ValidateJournalPath(journalPath, expectedTransactionId: null, mustExist: false);
            File.Delete(journalPath);
        }
        catch
        {
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Portable release crash recovery is supported only on Windows.");
    }

    private sealed record RecoveryJournal
    {
        public int SchemaVersion { get; init; }
        public string State { get; init; } = string.Empty;
        public string? Resolution { get; init; }
        public string TransactionId { get; init; } = string.Empty;
        public string ReleaseId { get; init; } = string.Empty;
        public string InstallDirectory { get; init; } = string.Empty;
        public string StageDirectory { get; init; } = string.Empty;
        public string BackupDirectory { get; init; } = string.Empty;
        public string FailedDirectory { get; init; } = string.Empty;
        public string HelperExecutable { get; init; } = string.Empty;
        public string PublisherCertificateSha256 { get; init; } = string.Empty;
        public int UpdaterProcessId { get; init; }
        public DateTimeOffset UpdaterStartedAtUtc { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset UpdatedAtUtc { get; init; }
        public DateTimeOffset? CommittedAtUtc { get; init; }
        public DateTimeOffset? ResolvedAtUtc { get; init; }
        public string LastError { get; init; } = string.Empty;
    }

    private sealed record RecoveryPaths(
        string Install,
        string Stage,
        string Backup,
        string Failed);

    private sealed class RecoveryLock : IDisposable
    {
        private Mutex? _mutex;

        public RecoveryLock(Mutex mutex)
        {
            _mutex = mutex;
        }

        public void Dispose()
        {
            var mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex is null) return;
            try
            {
                mutex.ReleaseMutex();
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }
}
