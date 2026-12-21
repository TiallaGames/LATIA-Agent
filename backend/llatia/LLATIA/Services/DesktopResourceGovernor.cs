using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Routing;
using LLATIA.Agent.Subagents;

namespace LLATIA.Services;

public enum DesktopAgentResourceProfile
{
    Performance,
    Balanced,
    Eco,
    Quiet,
}

public sealed record DesktopResourceGovernorSnapshot(
    DesktopAgentResourceProfile RequestedProfile,
    bool? IsAcPowered,
    int? BatteryPercent,
    bool BatterySaverEnabled,
    double? CpuPercent,
    double? GpuPercent,
    double? GpuTemperatureC,
    double? GpuPowerWatts,
    long? VramUsedBytes,
    long? VramTotalBytes,
    TimeSpan UserIdleTime,
    bool ForegroundActivity,
    bool RemotePaused,
    bool BackgroundWorkAllowed,
    int MaxConcurrentLocalRequests,
    int MaxWarmModels,
    int ContextLimitTokens,
    int GpuOffloadPercent,
    double AdditionalVramReserveGb,
    double VramRoutingPenaltyPerGb,
    string Reason,
    DateTimeOffset SampledAt);

public sealed class DesktopResourceGovernor : ISubagentResourceWindowGate, IDisposable
{
    private static readonly TimeSpan IdleBackgroundWindow = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly AppSettings _settings;
    private readonly HardwareMonitorService _hardware;
    private HardwareSample _lastHardware = new(null, 0, null, null, null);
    private DesktopResourceGovernorSnapshot _snapshot;
    private TaskCompletionSource _resourceWindow = NewSignal();
    private bool _remotePaused;
    private bool _disposed;

    public DesktopResourceGovernor(AppSettings settings, HardwareMonitorService hardware)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));
        _snapshot = ComputeSnapshot();
        _settings.Changed += OnSettingsChanged;
        _hardware.Sampled += OnHardwareSampled;
    }

    public event Action? Changed;

    public DesktopResourceGovernorSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public bool IsBackgroundWorkAllowed => Snapshot.BackgroundWorkAllowed;

    public string Status => Snapshot.Reason;

    public IReadOnlyList<string> ProfileNames { get; } = Enum.GetNames<DesktopAgentResourceProfile>();

    public LocalRuntimeResourcePolicySnapshot LocalPolicySnapshot()
    {
        var snapshot = Snapshot;
        return new LocalRuntimeResourcePolicySnapshot(
            snapshot.RequestedProfile.ToString().ToLowerInvariant(),
            snapshot.MaxConcurrentLocalRequests,
            snapshot.MaxWarmModels,
            snapshot.ContextLimitTokens,
            snapshot.GpuOffloadPercent,
            snapshot.AdditionalVramReserveGb,
            snapshot.VramRoutingPenaltyPerGb,
            snapshot.BackgroundWorkAllowed,
            snapshot.Reason);
    }

    public int ApplyGpuOffloadLimit(int plannedLayers)
    {
        if (plannedLayers <= 0) return 0;
        var percent = Math.Clamp(Snapshot.GpuOffloadPercent, 0, 100);
        return percent >= 100
            ? plannedLayers
            : Math.Clamp((int)Math.Floor(plannedLayers * percent / 100d), 0, plannedLayers);
    }

    public void SetRemotePause(bool paused)
    {
        lock (_gate)
        {
            if (_remotePaused == paused) return;
            _remotePaused = paused;
        }
        Recompute();
    }

    public async ValueTask WaitAsync(
        DateTimeOffset? deadlineUtc,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            lock (_gate)
            {
                if (_snapshot.BackgroundWorkAllowed) return;
                signal = _resourceWindow.Task;
            }

            if (deadlineUtc is not { } deadline)
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new SubagentPlacementException(
                    "resource_window_deadline",
                    "The subagent deadline elapsed while waiting for the configured battery/thermal resource window.");
            }
            try
            {
                await signal.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new SubagentPlacementException(
                    "resource_window_deadline",
                    "The subagent deadline elapsed while waiting for the configured battery/thermal resource window.");
            }
        }
    }

    private void OnHardwareSampled(HardwareSample sample)
    {
        lock (_gate) _lastHardware = sample;
        Recompute();
    }

    private void OnSettingsChanged() => Recompute();

    private void Recompute()
    {
        DesktopResourceGovernorSnapshot next;
        TaskCompletionSource released;
        lock (_gate)
        {
            if (_disposed) return;
            next = ComputeSnapshot();
            _snapshot = next;
            released = _resourceWindow;
            _resourceWindow = NewSignal();
        }
        released.TrySetResult();
        try { Changed?.Invoke(); } catch { }
    }

    private DesktopResourceGovernorSnapshot ComputeSnapshot()
    {
        var hardware = _lastHardware;
        var profile = ParseProfile(_settings.AgentResourceProfile);
        var power = ReadPower();
        var idle = ReadUserIdleTime();
        var foregroundActivity = idle < TimeSpan.FromSeconds(20);
        var temperature = hardware.GpuTemperatureC;
        var hot = temperature >= 82;
        var critical = temperature >= 90;
        var onBattery = power.IsAcPowered == false;
        var lowBattery = power.BatteryPercent is <= 20;

        var (maxConcurrent, maxWarm, contextLimit, offloadPercent, reserveGb, penaltyPerGb) = profile switch
        {
            DesktopAgentResourceProfile.Performance => (8, 4, 4_000_000, 100, 0d, 0d),
            DesktopAgentResourceProfile.Eco => (1, 1, 32_768, 40, 1d, 8d),
            DesktopAgentResourceProfile.Quiet => (1, 1, 24_576, 25, 1.5d, 10d),
            _ => (4, 2, 131_072, 90, 0.25d, 1d),
        };

        var reasons = new List<string>(8)
        {
            $"{profile} profile",
        };
        if (onBattery)
        {
            maxConcurrent = Math.Min(maxConcurrent, profile == DesktopAgentResourceProfile.Performance ? 2 : 1);
            maxWarm = 1;
            contextLimit = Math.Min(contextLimit, lowBattery ? 32_768 : 65_536);
            offloadPercent = Math.Min(offloadPercent, lowBattery ? 40 : 65);
            reserveGb += lowBattery ? 1d : 0.5d;
            penaltyPerGb += lowBattery ? 6d : 3d;
            reasons.Add(lowBattery ? "low battery" : "running on battery");
        }
        if (power.BatterySaverEnabled)
        {
            maxConcurrent = 1;
            offloadPercent = Math.Min(offloadPercent, 35);
            penaltyPerGb += 4d;
            reasons.Add("battery saver");
        }
        if (hot)
        {
            maxConcurrent = 1;
            maxWarm = 1;
            offloadPercent = Math.Min(offloadPercent, critical ? 0 : 45);
            reserveGb += critical ? 2d : 1d;
            penaltyPerGb += critical ? 12d : 6d;
            reasons.Add(critical ? "critical GPU temperature" : "high GPU temperature");
        }
        if (foregroundActivity && profile is not DesktopAgentResourceProfile.Performance)
        {
            maxConcurrent = 1;
            reasons.Add("foreground interaction protected");
        }

        var idleWindow = _settings.ResumeBackgroundAgentWorkWhenIdle && idle >= IdleBackgroundWindow;
        var backgroundAllowed = !_remotePaused
                                && !critical
                                && (!_settings.DeferBackgroundAgentWorkOnBattery
                                    || !onBattery
                                    || idleWindow);
        if (_remotePaused) reasons.Add("background work paused by user/remote control");
        else if (!backgroundAllowed && critical) reasons.Add("background work waits for cooling");
        else if (!backgroundAllowed && onBattery) reasons.Add("background work waits for AC or idle window");
        else if (idleWindow && onBattery) reasons.Add("idle window permits background work");

        return new DesktopResourceGovernorSnapshot(
            profile,
            power.IsAcPowered,
            power.BatteryPercent,
            power.BatterySaverEnabled,
            hardware.CpuPercent,
            hardware.GpuPercent,
            hardware.GpuTemperatureC,
            hardware.GpuPowerWatts,
            hardware.VramUsedBytes,
            hardware.VramTotalBytes,
            idle,
            foregroundActivity,
            _remotePaused,
            backgroundAllowed,
            Math.Clamp(maxConcurrent, 1, 32),
            Math.Clamp(maxWarm, 1, 8),
            Math.Clamp(contextLimit, 1, 4_000_000),
            Math.Clamp(offloadPercent, 0, 100),
            Math.Max(0, reserveGb),
            Math.Max(0, penaltyPerGb),
            string.Join("; ", reasons),
            DateTimeOffset.UtcNow);
    }

    private static DesktopAgentResourceProfile ParseProfile(string? value)
        => Enum.TryParse<DesktopAgentResourceProfile>(value, true, out var parsed)
            ? parsed
            : DesktopAgentResourceProfile.Balanced;

    private static PowerSnapshot ReadPower()
    {
        if (!OperatingSystem.IsWindows()) return new(null, null, false);
        try
        {
            if (!GetSystemPowerStatus(out var status)) return new(null, null, false);
            bool? ac = status.AcLineStatus switch
            {
                0 => false,
                1 => true,
                _ => null,
            };
            int? battery = status.BatteryLifePercent <= 100
                ? status.BatteryLifePercent
                : null;
            return new(ac, battery, status.SystemStatusFlag != 0);
        }
        catch { return new(null, null, false); }
    }

    private static TimeSpan ReadUserIdleTime()
    {
        if (!OperatingSystem.IsWindows()) return TimeSpan.Zero;
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
            var elapsed = unchecked((uint)Environment.TickCount - info.TickCount);
            return TimeSpan.FromMilliseconds(elapsed);
        }
        catch { return TimeSpan.Zero; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _settings.Changed -= OnSettingsChanged;
        _hardware.Sampled -= OnHardwareSampled;
        TaskCompletionSource released;
        lock (_gate)
        {
            released = _resourceWindow;
            _resourceWindow = NewSignal();
        }
        released.TrySetCanceled();
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly record struct PowerSnapshot(
        bool? IsAcPowered,
        int? BatteryPercent,
        bool BatterySaverEnabled);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint TickCount;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
