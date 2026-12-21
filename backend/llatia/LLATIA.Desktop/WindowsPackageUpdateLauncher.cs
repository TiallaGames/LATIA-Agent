using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Management.Deployment;

namespace LLATIA.Desktop;

internal static class WindowsPackageUpdateLauncher
{
    public static async Task InstallAsync(Uri packageUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(packageUri);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows package deployment is available only on Windows.");
        if (!packageUri.IsFile
            || !Path.IsPathFullyQualified(packageUri.LocalPath)
            || !string.Equals(Path.GetExtension(packageUri.LocalPath), ".msix", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The verified Windows package must be a local MSIX file.");
        if (!File.Exists(packageUri.LocalPath))
            throw new FileNotFoundException("The verified Windows package is missing.", packageUri.LocalPath);

        var restartResult = RegisterApplicationRestart(null, 0);
        if (restartResult != 0)
            throw new InvalidOperationException(
                $"Windows could not register Desktop restart recovery (0x{restartResult:X8}).");

        var manager = new PackageManager();
        var operation = manager.RequestAddPackageAsync(
            packageUri,
            Array.Empty<Uri>(),
            DeploymentOptions.ForceTargetApplicationShutdown,
            null,
            Array.Empty<string>(),
            Array.Empty<Uri>());
        var result = await operation.AsTask(cancellationToken).ConfigureAwait(false);
        if (result.ExtendedErrorCode is { } error && error.HResult != 0)
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(result.ErrorText)
                    ? "Windows package deployment failed."
                    : result.ErrorText,
                error);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegisterApplicationRestart(string? commandLine, uint flags);
}
