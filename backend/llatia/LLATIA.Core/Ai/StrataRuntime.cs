using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLATIA.Core.Ai;

public sealed record StrataModelRuntime(
    string ModelPath, string PythonPath, string LauncherPath, string ProfilePath,
    string ComponentsDirectory, string? ProjectorPath, long TotalBytes)
{
    public string? MtpPath { get; init; }
    public bool MtpEnabled { get; init; } = true;
    public bool NodeArena { get; init; }
}

public static class StrataRuntime
{
    public static string RegistryPath => Environment.GetEnvironmentVariable("LLATIA_STRATA_REGISTRY")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TIALLA", "LATIA-Agent", "strata", "models.json");

    private static IReadOnlyList<JsonElement> Entries()
    {
        try
        {
            var registry = RegistryPath;
            if (!File.Exists(registry) || new FileInfo(registry).Length > 1024 * 1024) return [];
            using var document = JsonDocument.Parse(File.ReadAllText(registry));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != 1
                || !root.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return [];
            return models.EnumerateArray()
                .Where(entry => entry.ValueKind == JsonValueKind.Object
                    && (!entry.TryGetProperty("enabled", out var active) || active.ValueKind != JsonValueKind.False))
                .Select(entry => entry.Clone()).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<StrataModelRuntime> Models()
    {
        var result = new List<StrataModelRuntime>();
        foreach (var entry in Entries())
        {
            try { result.Add(Parse(entry)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException) { }
        }
        return result;
    }

    private static StrataModelRuntime Parse(JsonElement entry)
    {
            string RequiredPath(string name, bool directory = false)
            {
                var value = entry.GetProperty(name).GetString();
                if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
                    throw new InvalidDataException("Strata runtime paths must be absolute.");
                var path = Path.GetFullPath(value);
                if (directory ? !Directory.Exists(path) : !File.Exists(path))
                    throw new FileNotFoundException("Strata runtime component is missing: " + name, path);
                return path;
            }
            var model = RequiredPath("modelPath");
            if (!string.Equals(Path.GetExtension(model), ".gguf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The prepared Strata model must be a GGUF view.");
            var python = RequiredPath("pythonPath");
            var launcher = RequiredPath("launcherPath");
            var profile = RequiredPath("profilePath");
            var components = RequiredPath("componentsDirectory", directory: true);
            string? projector = null;
            if (entry.TryGetProperty("projectorPath", out var image) && image.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(image.GetString())) projector = RequiredPath("projectorPath");
            var bytes = entry.TryGetProperty("totalBytes", out var size) ? size.GetInt64() : new FileInfo(model).Length;
            var mtp = entry.TryGetProperty("mtpPath", out var draft) && draft.ValueKind == JsonValueKind.String ? draft.GetString() : null;
            var mtpEnabled = !entry.TryGetProperty("mtpEnabled", out var useMtp) || useMtp.ValueKind != JsonValueKind.False;
            var arena = entry.TryGetProperty("nodeArena", out var useArena) && useArena.ValueKind == JsonValueKind.True;
            return new(model, python, launcher, profile, components, projector, bytes) { MtpPath = mtp, MtpEnabled = mtpEnabled, NodeArena = arena };
    }

    public static StrataModelRuntime? Find(string modelPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = Path.GetFullPath(modelPath);
        foreach (var entry in Entries())
        {
            if (entry.TryGetProperty("modelPath", out var model) && model.ValueKind == JsonValueKind.String && model.GetString() is { } candidate
                && Path.IsPathFullyQualified(candidate))
            {
                string normalized;
                try { normalized = Path.GetFullPath(candidate); }
                catch (ArgumentException) { continue; }
                if (string.Equals(normalized, full, comparison)) return Parse(entry);
            }
        }
        return null;
    }

    public static int? ProfileContext(StrataModelRuntime runtime)
    {
        try
        {
            if (new FileInfo(runtime.ProfilePath).Length > 1024 * 1024) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(runtime.ProfilePath));
            var values = doc.RootElement.GetProperty("args").EnumerateArray().Select(a => a.GetString()).ToArray();
            var pos = Array.IndexOf(values, "--max-context");
            return pos >= 0 && pos + 1 < values.Length && pos == Array.LastIndexOf(values, "--max-context")
                && int.TryParse(values[pos + 1], out var size) && size is >= 32768 and <= 262144 ? size : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    internal static async Task<(ProcessStartInfo Start, string Configuration, bool NeuralMtp, bool Arena)> PrepareAsync(
        StrataModelRuntime runtime, uint context, int port, string apiKey, CancellationToken cancellationToken, bool disableMtp = false)
    {
        if (new FileInfo(runtime.ProfilePath).Length > 1024 * 1024)
            throw new InvalidDataException("Strata model configuration is too large.");
        var config = JsonNode.Parse(await File.ReadAllTextAsync(runtime.ProfilePath, cancellationToken).ConfigureAwait(false))?.AsObject()
            ?? throw new InvalidDataException("Strata model configuration is invalid.");
        if (config["exe"]?.GetValue<string>() is not { } executable || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("Strata native engine is missing.");
        var args = config["args"]?.AsArray() ?? throw new InvalidDataException("Strata engine arguments are missing.");
        var values = args.Select(value => value?.GetValue<string>() ?? "").ToList();
        cancellationToken.ThrowIfCancellationRequested();
        var neuralMtp = StrataMtp.Configure(values, runtime, config["arch"]?.GetValue<string>(), disableMtp);
        var arena = !disableMtp && runtime.NodeArena && config["arch"]?.GetValue<string>() == "qwen4exp_q4_lite"
            && values.Contains("--mmap-experts") && !values.Any(value => value is "--ram-keep-gib" or "--resident-experts" or "--resident-cpu-experts")
            && StrataMtp.CanUseArena();
        if (arena)
        {
            values.Remove("--mmap-experts");
            values.AddRange(["--ram-keep-gib", "2"]);
            if (!values.Contains("--prompt-cache")) values.AddRange(["--prompt-cache", "3"]);
            if (!values.Contains("--adapt-async")) values.AddRange(["--adapt-async", "1"]);
            var environment = config["env"] as JsonObject ?? new JsonObject();
            environment["STRATA_ARENA_RAM_WAIT_S"] = "2";
            if (config["env"] is null) config["env"] = environment;
        }
        if (neuralMtp || arena)
        {
            var reserve = values.IndexOf("--vram-reserve-mib");
            if (reserve < 0) values.AddRange(["--vram-reserve-mib", "6144"]);
            else
            {
                if (reserve != values.LastIndexOf("--vram-reserve-mib") || reserve + 1 >= values.Count
                    || !int.TryParse(values[reserve + 1], out var margin) || margin < 0)
                    throw new InvalidDataException("Strata VRAM reserve is invalid.");
                values[reserve + 1] = Math.Max(6144, margin).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        var index = values.IndexOf("--max-context");
        if (index >= 0)
        {
            if (index + 1 >= values.Count || values.LastIndexOf("--max-context") != index)
                throw new InvalidDataException("Strata context argument is incomplete or ambiguous.");
            values[index + 1] = context.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        else { values.Add("--max-context"); values.Add(context.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        config["args"] = new JsonArray(values.Select(value => JsonValue.Create(value)).ToArray());
        config["parallel"] = 1;
        config["model_name"] = "strata";
        config["host"] = "127.0.0.1";
        config["port"] = port;
        config["lazy_load"] = false;
        config.Remove("api_key");
        config.Remove("api_keys");
        var configuration = Path.Combine(Path.GetTempPath(), "latia-strata-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(configuration, config.ToJsonString(), cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(configuration, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var start = new ProcessStartInfo(runtime.PythonPath)
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(runtime.LauncherPath)!,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            var shared = Path.Combine(AppContext.BaseDirectory, "strata-shared.py");
            if (Path.GetExtension(runtime.LauncherPath).Equals(".py", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(shared)) throw new FileNotFoundException("Shared Strata coordinator is missing.", shared);
                start.ArgumentList.Add(shared);
                start.Environment["LATIA_SHARED_STRATA"] = "1";
            }
            foreach (var arg in new[] { runtime.LauncherPath, "serve", "--config", configuration,
                "--host", "127.0.0.1", "--port", port.ToString(), "--parallel", "1", "--shutdown-timeout", "2" })
                start.ArgumentList.Add(arg);
            start.Environment["STRATA_API_KEY"] = apiKey;
            start.Environment["STRATA_COMPONENTS_DIR"] = runtime.ComponentsDirectory;
            start.Environment["PYTHONUTF8"] = "1";
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            start.Environment.Remove("PYTHONHOME");
            start.Environment.Remove("PYTHONPATH");
            return (start, configuration, neuralMtp, arena);
        }
        catch { File.Delete(configuration); throw; }
    }
}
