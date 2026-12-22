using System.Globalization;
using System.Runtime.InteropServices;

namespace LLATIA.Core.Ai;

internal static class StrataMtp
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtended;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    internal static bool CanUseArena()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) && status.TotalPhysical >= 48UL * 1024 * 1024 * 1024
            && status.AvailablePhysical >= 24UL * 1024 * 1024 * 1024;
    }

    internal static bool ValidPack(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return false;
        try
        {
            var names = new[] { "dense.bin", "dense.txt", "experts.bin", "experts.txt" };
            var files = names.Select(name => new FileInfo(Path.Combine(directory, name))).ToArray();
            if (files.Any(file => !file.Exists || file.Length == 0) || files[1].Length > 65536 || files[3].Length > 65536) return false;
            var rows = File.ReadAllLines(files[1].FullName).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            if (rows.Length == 0) return false;
            foreach (var row in rows)
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 6 || !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
                    || !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                    || length <= 0 || length > files[0].Length || offset > files[0].Length - length) return false;
            }
            var experts = new Dictionary<string, string>();
            foreach (var row in File.ReadAllLines(files[3].FullName).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || !experts.TryAdd(fields[0], fields[1])) return false;
            }
            return experts.GetValueOrDefault("format") == "native"
                && experts.GetValueOrDefault("gu_type") is "2" or "8" && experts.GetValueOrDefault("d_type") is "2" or "8"
                && experts.GetValueOrDefault("n_expert") == "256" && experts.GetValueOrDefault("n_embd") == "2048"
                && experts.GetValueOrDefault("n_ff") == "512"
                && long.TryParse(experts.GetValueOrDefault("blob_bytes"), NumberStyles.None, CultureInfo.InvariantCulture, out var blob)
                && blob > 0 && blob <= long.MaxValue / 256 && blob * 256 == files[2].Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static bool Configure(List<string> args, StrataModelRuntime runtime, string? arch, bool disabled)
    {
        var at = args.IndexOf("--mtp");
        var directory = runtime.MtpPath ?? (at >= 0 && at + 1 < args.Count ? args[at + 1] : null);
        if (directory is null && at < 0) return false;
        void Remove(string flag)
        {
            for (var pos = args.IndexOf(flag); pos >= 0; pos = args.IndexOf(flag))
                args.RemoveRange(pos, pos + 1 < args.Count && !args[pos + 1].StartsWith("--", StringComparison.Ordinal) ? 2 : 1);
        }
        void Set(string flag, string value) { Remove(flag); args.Add(flag); args.Add(value); }
        var ready = !disabled && runtime.MtpEnabled && arch == "qwen4exp_q4_lite" && directory is not null && ValidPack(directory);
        Remove("--mtp"); Remove("--mtp-hnorm");
        if (ready)
        {
            Set("--mtp", directory!); Set("--spec", "2"); Set("--suffix-draft", "0"); Set("--lookup-max-t", "0");
        }
        else if (at >= 0) { Remove("--suffix-draft"); Remove("--lookup-max-t"); Set("--spec", "2"); }
        return ready;
    }
}
