using System;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Win32;
using LLATIA.Core.Hardware;

namespace LLATIA.Services
{
    public sealed class WindowsVramProbe : IVramProbe
    {
        private const string DisplayClassKey =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        public VramReading? Detect()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try { return DetectWindows(); }
            catch { return null; }
        }

        [SupportedOSPlatform("windows")]
        private static VramReading? DetectWindows()
        {
            using var root = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null) return null;

            VramReading? best = null;
            foreach (var name in root.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsDigit)) continue;
                using var adapter = root.OpenSubKey(name);
                if (adapter is null) continue;

                if (adapter.GetValue("HardwareInformation.qwMemorySize") is not long bytes || bytes <= 0)
                    continue;

                var desc = adapter.GetValue("DriverDesc") as string ?? "GPU";
                if (best is null || bytes > best.TotalBytes)
                    best = new VramReading(bytes, desc);
            }
            return best;
        }
    }
}
