using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Agent.Sandbox;

internal sealed class SandboxStorage
{
    private const string PrivateDirectoryName = "data";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly string _workspaceBucketsRoot;

    public SandboxStorage()
    {
        var localApplicationData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApplicationData))
        {
            throw new InvalidOperationException(
                "The current user's LocalApplicationData directory is unavailable.");
        }

        var localRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(localApplicationData));
        var productRoot = Path.Combine(localRoot, "LLATIA");
        var sandboxRoot = Path.Combine(productRoot, "Sandbox");
        _workspaceBucketsRoot = Path.Combine(sandboxRoot, "workspaces");

        EnsurePlainDirectory(productRoot);
        EnsurePlainDirectory(sandboxRoot);
        EnsurePlainDirectory(_workspaceBucketsRoot);
    }

    public string EnsureWorkspaceLeaseRoot(string workspaceRoot)
    {
        var bucket = ResolveDirectChild(
            _workspaceBucketsRoot,
            ComputeWorkspaceBucket(workspaceRoot));
        EnsurePlainDirectory(bucket);
        var leases = ResolveDirectChild(bucket, "leases");
        EnsurePlainDirectory(leases);
        return leases;
    }

    public string ResolvePrivateRoot(string workspaceRoot, string leaseId)
    {
        ValidateLeaseId(leaseId);
        var leases = GetWorkspaceLeaseRootPath(workspaceRoot);
        var leaseDirectory = ResolveDirectChild(leases, leaseId);
        return ResolveDirectChild(leaseDirectory, PrivateDirectoryName);
    }

    public void EnsurePrivateRoot(
        string workspaceRoot,
        string leaseId,
        string expectedPrivateRoot)
    {
        var resolved = ResolvePrivateRoot(workspaceRoot, leaseId);
        if (!PathsEqual(resolved, expectedPrivateRoot))
        {
            throw new InvalidDataException(
                "The sandbox lease private directory does not match broker storage.");
        }
        EnsurePlainDirectory(resolved);
    }

    private string GetWorkspaceLeaseRootPath(string workspaceRoot)
    {
        var bucket = ResolveDirectChild(
            _workspaceBucketsRoot,
            ComputeWorkspaceBucket(workspaceRoot));
        return ResolveDirectChild(bucket, "leases");
    }

    private static string ComputeWorkspaceBucket(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var canonical = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspaceRoot));
        if (OperatingSystem.IsWindows())
        {
            canonical = canonical.ToUpperInvariant();
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static string ResolveDirectChild(string root, string childName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(childName);
        if (!string.Equals(Path.GetFileName(childName), childName, StringComparison.Ordinal)
            || childName is "." or "..")
        {
            throw new InvalidDataException("A sandbox storage child name is invalid.");
        }

        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(canonicalRoot, childName)));
        var parent = Path.TrimEndingDirectorySeparator(
            Path.GetDirectoryName(candidate)
            ?? throw new InvalidDataException("A sandbox storage path has no parent."));
        if (!string.Equals(parent, canonicalRoot, PathComparison))
        {
            throw new InvalidDataException("A sandbox storage path escaped its parent.");
        }
        return candidate;
    }

    private static void EnsurePlainDirectory(string path)
    {
        if (File.Exists(path))
        {
            throw new IOException("A sandbox storage path is occupied by a file.");
        }
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException("Sandbox storage directories cannot be reparse points.");
        }
    }

    private static void ValidateLeaseId(string leaseId)
    {
        if (leaseId.Length != 38
            || !leaseId.StartsWith("lease_", StringComparison.Ordinal)
            || !leaseId.AsSpan(6).ToString().All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("The sandbox lease id is invalid.");
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            PathComparison);
}
