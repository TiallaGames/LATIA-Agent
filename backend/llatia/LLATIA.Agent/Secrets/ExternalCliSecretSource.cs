using System.Diagnostics;
using System.Text;
using LLATIA.Agent.Sandbox;

namespace LLATIA.Agent.Secrets;

public sealed class ExternalCliSecretSource : ISecretSource
{
    private readonly IExecutionBroker _executionBroker;
    private readonly string _workingDirectory;
    private readonly Dictionary<string, ExternalLocator> _locators = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ExternalCliSecretSource(IExecutionBroker executionBroker, string workingDirectory)
    {
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _workingDirectory = Path.GetFullPath(workingDirectory);
    }

    public string Id => "external-cli";

    public string DisplayName => "1Password / Bitwarden CLI";

    public ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParse(request.ExternalReference, out var locator))
        {
            return ValueTask.FromResult<SecretHandle?>(null);
        }
        var id = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            _locators[id] = locator;
        }
        return ValueTask.FromResult<SecretHandle?>(new SecretHandle(
            id,
            Id,
            request.Scope,
            locator.Kind == ExternalKind.OnePassword ? "1Password reference" : "Bitwarden reference",
            DateTimeOffset.UtcNow));
    }

    public async ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ExternalLocator locator;
        lock (_gate)
        {
            if (!_locators.TryGetValue(handle.Id, out locator!))
            {
                throw new InvalidOperationException("The external secret handle is unknown.");
            }
        }
        var executable = FindExecutable(locator.Kind == ExternalKind.OnePassword ? "op" : "bw")
            ?? throw new InvalidOperationException("The configured secret CLI is unavailable.");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (locator.Kind == ExternalKind.OnePassword)
        {
            startInfo.ArgumentList.Add("read");
            startInfo.ArgumentList.Add(locator.Reference);
            startInfo.ArgumentList.Add("--no-newline");
        }
        else
        {
            startInfo.ArgumentList.Add("get");
            startInfo.ArgumentList.Add("password");
            startInfo.ArgumentList.Add(locator.Reference);
        }

        await using var lease = _executionBroker.AcquireLease(
            _workingDirectory,
            ExecutionProfile.WorkspaceWriteProfileId,
            TimeSpan.FromSeconds(20));
        await using var process = await _executionBroker.StartProcessAsync(
            startInfo,
            lease,
            new ExecutionProcessOptions
            {
                RequiredCapabilities = ExecutionCapability.ExecuteProcess,
                Timeout = TimeSpan.FromSeconds(15),
                MaxOutputBytes = 64 * 1024,
            },
            cancellationToken).ConfigureAwait(false);
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        process.AccountOutput(output);
        process.AccountOutput(error);
        if (!receipt.Succeeded || process.OutputQuotaExceeded)
        {
            throw new InvalidOperationException("The secret CLI could not resolve the reference.");
        }
        var value = output.TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("The secret CLI returned an empty value.");
        }
        return new MemorySecretLease(handle, value);
    }

    public ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var onePassword = FindExecutable("op") is not null;
        var bitwarden = FindExecutable("bw") is not null;
        var available = onePassword || bitwarden;
        return ValueTask.FromResult(new SecretSourceHealth(
            Id,
            DisplayName,
            available ? SecretSourceHealthStatus.Healthy : SecretSourceHealthStatus.Unavailable,
            available
                ? $"CLI available: 1Password={(onePassword ? "yes" : "no")}, Bitwarden={(bitwarden ? "yes" : "no")}; authentication is not probed."
                : "Neither 1Password nor Bitwarden CLI is available.",
            DateTimeOffset.UtcNow));
    }

    private static bool TryParse(string? reference, out ExternalLocator locator)
    {
        locator = default!;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return false;
        }
        if (reference.StartsWith("op://", StringComparison.OrdinalIgnoreCase))
        {
            locator = new ExternalLocator(ExternalKind.OnePassword, reference.Trim());
            return true;
        }
        if (reference.StartsWith("bw://", StringComparison.OrdinalIgnoreCase))
        {
            var item = reference[5..].Trim('/');
            if (item.Length > 0)
            {
                locator = new ExternalLocator(ExternalKind.Bitwarden, item);
                return true;
            }
        }
        return false;
    }

    private static string? FindExecutable(string name)
    {
        var executable = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, executable);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch (Exception exception) when (
                exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }
        return null;
    }

    private enum ExternalKind
    {
        OnePassword,
        Bitwarden,
    }

    private sealed record ExternalLocator(ExternalKind Kind, string Reference);
}
