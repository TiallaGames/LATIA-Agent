using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Hardware;

namespace LLATIA.Services
{
    public sealed record HardwareSample(
        double? CpuPercent,
        long AppWorkingSetBytes,
        double? GpuPercent,
        long? VramUsedBytes,
        long? VramTotalBytes,
        double? GpuTemperatureC = null,
        double? GpuPowerWatts = null);

    public sealed class HardwareMonitorService : IDisposable
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1750);

        private readonly IVramProbe? _vramProbe;
        private readonly long? _vramTotalFallback;
        private readonly Process _self = Process.GetCurrentProcess();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private volatile bool _disposed;

        private ulong _prevIdle, _prevKernel, _prevUser;
        private bool _haveCpuBaseline;

        private bool _nvmlTried;
        private bool _nvmlReady;
        private IntPtr _nvmlDevice;

        public event Action<HardwareSample>? Sampled;

        public HardwareMonitorService(IVramProbe? vramProbe = null)
        {
            _vramProbe = vramProbe;
            try { _vramTotalFallback = _vramProbe?.Detect()?.TotalBytes; }
            catch { _vramTotalFallback = null; }

            _loop = Task.Run(PollLoopAsync);
        }

        private async Task PollLoopAsync()
        {
            using var timer = new PeriodicTimer(PollInterval);

            TryReadCpu(out _);

            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                {
                    if (_disposed) break;

                    var sample = Collect();
                    var handler = Sampled;
                    if (handler is null) continue;
                    try { handler(sample); }
                    catch {                                                }
                }
            }
            catch (OperationCanceledException) {                     }
            catch {                                            }
        }

        private HardwareSample Collect()
        {
            double? cpu = TryReadCpu(out var c) ? c : (double?)null;

            long workingSet;
            try { _self.Refresh(); workingSet = _self.WorkingSet64; }
            catch { workingSet = 0; }

            double? gpu = null;
            long? vramUsed = null;
            long? vramTotal = _vramTotalFallback;
            double? gpuTemperature = null;
            double? gpuPowerWatts = null;
            TryReadNvml(
                ref gpu,
                ref vramUsed,
                ref vramTotal,
                ref gpuTemperature,
                ref gpuPowerWatts);

            return new HardwareSample(
                cpu,
                workingSet,
                gpu,
                vramUsed,
                vramTotal,
                gpuTemperature,
                gpuPowerWatts);
        }

        private bool TryReadCpu(out double percent)
        {
            percent = 0;
            if (!OperatingSystem.IsWindows()) return false;

            try
            {
                if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt)) return false;

                ulong idle = ToUInt64(idleFt), kernel = ToUInt64(kernelFt), user = ToUInt64(userFt);

                if (!_haveCpuBaseline)
                {
                    _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
                    _haveCpuBaseline = true;
                    return false;
                }

                var idleDelta = idle - _prevIdle;
                var kernelDelta = kernel - _prevKernel;
                var userDelta = user - _prevUser;
                _prevIdle = idle; _prevKernel = kernel; _prevUser = user;

                var total = kernelDelta + userDelta;
                if (total == 0) return false;

                var busy = total - idleDelta;
                percent = Math.Clamp(100.0 * busy / total, 0, 100);
                return true;
            }
            catch { return false; }
        }

        private void TryReadNvml(
            ref double? gpu,
            ref long? vramUsed,
            ref long? vramTotal,
            ref double? gpuTemperature,
            ref double? gpuPowerWatts)
        {
            if (!OperatingSystem.IsWindows()) return;

            if (!_nvmlTried) { _nvmlTried = true; _nvmlReady = TryInitNvml(); }
            if (!_nvmlReady) return;

            try
            {
                if (NvmlDeviceGetUtilizationRates(_nvmlDevice, out var util) == 0)
                    gpu = util.Gpu;

                if (NvmlDeviceGetMemoryInfo(_nvmlDevice, out var mem) == 0)
                {
                    vramUsed = (long)mem.Used;
                    vramTotal = (long)mem.Total;
                }

                if (NvmlDeviceGetTemperature(_nvmlDevice, 0, out var temperature) == 0)
                    gpuTemperature = temperature;

                if (NvmlDeviceGetPowerUsage(_nvmlDevice, out var powerMilliwatts) == 0)
                    gpuPowerWatts = powerMilliwatts / 1000d;
            }
            catch {                                                      }
        }

        private bool TryInitNvml()
        {
            try
            {
                if (NvmlInit() != 0) return false;
                if (NvmlDeviceGetHandleByIndex(0, out _nvmlDevice) != 0) { SafeNvmlShutdown(); return false; }
                return true;
            }
            catch { return false; }
        }

        private static void SafeNvmlShutdown()
        {
            try { NvmlShutdown(); } catch {              }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _cts.Cancel(); } catch {              }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch {               }
            if (_nvmlReady) SafeNvmlShutdown();
            try { _self.Dispose(); } catch {              }
            _cts.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime { public uint Low; public uint High; }
        private static ulong ToUInt64(FileTime ft) => ((ulong)ft.High << 32) | ft.Low;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

        [StructLayout(LayoutKind.Sequential)] private struct NvmlUtilization { public uint Gpu; public uint Memory; }
        [StructLayout(LayoutKind.Sequential)] private struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] private static extern int NvmlInit();
        [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")] private static extern int NvmlShutdown();
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] private static extern int NvmlDeviceGetHandleByIndex(uint index, out IntPtr device);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] private static extern int NvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization util);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] private static extern int NvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory mem);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] private static extern int NvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temperature);
        [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")] private static extern int NvmlDeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);
    }
}
