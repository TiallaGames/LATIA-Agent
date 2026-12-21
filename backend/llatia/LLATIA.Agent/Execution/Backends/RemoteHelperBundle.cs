using System.Security.Cryptography;

namespace LLATIA.Agent.Execution.Backends;

public sealed class RemoteHelperRuntimeRequiredException : RemoteBackendUnavailableException
{
    public RemoteHelperRuntimeRequiredException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed record RemoteHelperBundle(
    string Directory,
    string DllPath,
    string DependenciesPath,
    string RuntimeConfigPath,
    string Version,
    string Sha256)
{
    public const string RemoteDirectoryName = ".local/share/llatia/remote-helper/1.0.0";
    public const string RemoteDllName = "llatia-remote-helper.dll";
    public const string RemoteDependenciesName = "llatia-remote-helper.deps.json";
    public const string RemoteRuntimeConfigName = "llatia-remote-helper.runtimeconfig.json";

    public IReadOnlyList<(string Source, string Name)> Files =>
    [
        (DllPath, RemoteDllName),
        (DependenciesPath, RemoteDependenciesName),
        (RuntimeConfigPath, RemoteRuntimeConfigName),
    ];

    public static RemoteHelperBundle LoadAndStage(string stateRoot)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "remote-helper");
        var sourceDll = Path.Combine(source, RemoteDllName);
        var sourceDependencies = Path.Combine(source, RemoteDependenciesName);
        var sourceRuntime = Path.Combine(source, RemoteRuntimeConfigName);
        var versionFile = Path.Combine(source, "llatia-remote-helper.version");
        var hashFile = Path.Combine(source, "llatia-remote-helper.sha256");
        if (!File.Exists(sourceDll)
            || !File.Exists(sourceDependencies)
            || !File.Exists(sourceRuntime)
            || !File.Exists(versionFile)
            || !File.Exists(hashFile))
        {
            throw new RemoteHelperRuntimeRequiredException(
                "Desktop's portable remote-helper bundle is missing. Repair or reinstall LLATIA before connecting.");
        }

        var version = File.ReadAllText(versionFile).Trim();
        if (!string.Equals(version, RemoteHelperProtocol.CurrentHelperVersion, StringComparison.Ordinal)
            || !string.Equals(version, RemoteHelperTrustAnchor.Version, StringComparison.Ordinal))
        {
            throw new RemoteHelperVersionException(
                $"Desktop helper bundle {version} does not match required {RemoteHelperProtocol.CurrentHelperVersion}.");
        }
        var sidecarHash = File.ReadAllText(hashFile)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim().ToLowerInvariant() ?? string.Empty;
        var expectedHash = RemoteHelperTrustAnchor.Sha256.ToLowerInvariant();
        var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(sourceDll))).ToLowerInvariant();
        if (expectedHash.Length != 64
            || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(expectedHash),
                Convert.FromHexString(actualHash)))
        {
            throw new RemoteHelperRuntimeRequiredException(
                "Desktop's remote-helper bundle failed SHA-256 verification. Repair or reinstall LLATIA.");
        }
        if (!string.Equals(sidecarHash, expectedHash, StringComparison.Ordinal))
        {
            throw new RemoteHelperRuntimeRequiredException(
                "Desktop's remote-helper metadata does not match the signed-in assembly trust anchor.");
        }

        var stage = Path.Combine(Path.GetFullPath(stateRoot), "helper-bundle", actualHash);
        System.IO.Directory.CreateDirectory(stage);
        var stagedDll = Stage(sourceDll, Path.Combine(stage, RemoteDllName));
        var stagedDependencies = Stage(sourceDependencies, Path.Combine(stage, RemoteDependenciesName));
        var stagedRuntime = Stage(sourceRuntime, Path.Combine(stage, RemoteRuntimeConfigName));
        var stagedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(stagedDll))).ToLowerInvariant();
        if (!string.Equals(stagedHash, actualHash, StringComparison.Ordinal))
        {
            throw new RemoteHelperRuntimeRequiredException("The staged remote-helper bundle failed SHA-256 verification.");
        }
        return new RemoteHelperBundle(
            stage,
            stagedDll,
            stagedDependencies,
            stagedRuntime,
            version,
            actualHash);
    }

    private static string Stage(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        return destination;
    }
}
