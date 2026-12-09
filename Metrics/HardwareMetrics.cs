using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using GlassMonitor.Interop;

namespace GlassMonitor.Metrics;

// ---------------- 数据模型 ----------------

public readonly record struct MemoryInfo(
    double TotalGb, double UsedGb, double Percent,
    double VirtualTotalGb, double VirtualUsedGb);

public readonly record struct NetworkInfo(double DownBytesPerSec, double UpBytesPerSec);

public readonly record struct DiskIoInfo(double ReadBytesPerSec, double WriteBytesPerSec);

public readonly record struct DiskSpaceInfo(double TotalGb, double FreeGb, double UsedGb, double Percent);

public readonly record struct GpuInfo(
    string Name, string Driver,
    double Utilization, double TemperatureC, double PowerW,
    double ClockMhz, double MemoryUsedMb, double MemoryTotalMb, double FanPercent);

public readonly record struct BatteryInfo(bool Present, int Percent, bool Charging, bool OnAc);

public readonly record struct SystemStaticInfo(
    string CpuName, string WindowsVersion, int BuildMajor, int BuildRevision,
    double InstalledRamGb, string PowerPlan);

// ---------------- CPU ----------------

/// <summary>CPU 总占用率（GetSystemTimes 两次差值）。</summary>
public sealed class CpuSampler
{
    private ulong _prevIdle, _prevTotal;
    private bool _primed;

    public double Sample()
    {
        if (!Native.GetSystemTimes(out var idle, out var kernel, out var user))
            return 0;

        ulong idleNow = idle.Value;
        ulong totalNow = kernel.Value + user.Value;   // kernel 已含 idle

        if (!_primed)
        {
            _prevIdle = idleNow; _prevTotal = totalNow; _primed = true;
            return 0;
        }

        ulong dIdle = idleNow - _prevIdle;
        ulong dTotal = totalNow - _prevTotal;
        _prevIdle = idleNow; _prevTotal = totalNow;

        if (dTotal == 0) return 0;
        return Math.Clamp((1.0 - (double)dIdle / dTotal) * 100.0, 0, 100);
    }

    /// <summary>注册表里的基准主频（不是实时频率，仅作参考展示）。</summary>
    public static double BaseClockGhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0)
                return mhz / 1000.0;
        }
        catch { }
        return 0;
    }
}

// ---------------- 内存 ----------------

public sealed class MemorySampler
{
    private readonly Native.MEMORYSTATUSEX _buffer = new();

    public MemoryInfo Sample()
    {
        if (!Native.GlobalMemoryStatusEx(_buffer))
            return default;

        double totalGb = _buffer.ullTotalPhys / 1024.0 / 1024 / 1024;
        double usedGb = (_buffer.ullTotalPhys - _buffer.ullAvailPhys) / 1024.0 / 1024 / 1024;
        double virtTotal = _buffer.ullTotalPageFile / 1024.0 / 1024 / 1024;
        double virtUsed = (_buffer.ullTotalPageFile - _buffer.ullAvailPageFile) / 1024.0 / 1024 / 1024;

        return new MemoryInfo(totalGb, usedGb, _buffer.dwMemoryLoad, virtTotal, virtUsed);
    }
}

// ---------------- 网络 ----------------

public sealed class NetworkSampler
{
    private long _prevRecv = -1, _prevSent = -1;
    private DateTime _prevAt;

    public NetworkInfo Sample()
    {
        long recv = 0, sent = 0;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var stats = nic.GetIPStatistics();
                recv += stats.BytesReceived;
                sent += stats.BytesSent;
            }
        }
        catch { return default; }

        var now = DateTime.UtcNow;
        if (_prevRecv < 0)
        {
            _prevRecv = recv; _prevSent = sent; _prevAt = now;
            return default;
        }

        double sec = (now - _prevAt).TotalSeconds;
        long dRecv = recv - _prevRecv;
        long dSent = sent - _prevSent;
        _prevRecv = recv; _prevSent = sent; _prevAt = now;

        if (sec <= 0) return default;
        return new NetworkInfo(Math.Max(0, dRecv / sec), Math.Max(0, dSent / sec));
    }
}

/// <summary>网络延迟：优先 ICMP，失败时用 TCP 握手往返时间兜底。</summary>
public sealed class LatencyProbe
{
    private readonly string _icmpHost;
    private readonly string _tcpHost;
    private readonly int _tcpPort;

    public LatencyProbe(string icmpHost = "223.5.5.5", string tcpHost = "www.baidu.com", int tcpPort = 443)
    {
        _icmpHost = icmpHost;
        _tcpHost = tcpHost;
        _tcpPort = tcpPort;
    }

    public async Task<int?> ProbeAsync(int timeoutMs = 1200)
    {
        int? icmp = await TryIcmpAsync(timeoutMs).ConfigureAwait(false);
        if (icmp is not null) return icmp;

        return await TryTcpAsync(timeoutMs).ConfigureAwait(false);
    }

    private async Task<int?> TryIcmpAsync(int timeoutMs)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(_icmpHost, timeoutMs).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? (int)reply.RoundtripTime : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<int?> TryTcpAsync(int timeoutMs)
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var connectTask = socket.ConnectAsync(_tcpHost, _tcpPort);

            var completed = await Task.WhenAny(connectTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (completed != connectTask)
                return null;

            await connectTask.ConfigureAwait(false);
            stopwatch.Stop();
            return (int)stopwatch.ElapsedMilliseconds;
        }
        catch
        {
            return null;
        }
    }
}

// ---------------- 磁盘 ----------------

/// <summary>磁盘读写速率，走 PDH 性能计数器（系统级，无需管理员）。</summary>
public sealed class DiskSampler : IDisposable
{
    private IntPtr _query;
    private IntPtr _readCounter;
    private IntPtr _writeCounter;
    private bool _ready;

    public DiskSampler()
    {
        try
        {
            if (Native.PdhOpenQuery(null, IntPtr.Zero, out _query) != 0) return;

            if (Native.PdhAddEnglishCounter(_query,
                    @"\PhysicalDisk(_Total)\Disk Read Bytes/sec", IntPtr.Zero, out _readCounter) != 0) return;

            if (Native.PdhAddEnglishCounter(_query,
                    @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", IntPtr.Zero, out _writeCounter) != 0) return;

            Native.PdhCollectQueryData(_query); // 第一次采集只建立基准
            _ready = true;
        }
        catch
        {
            _ready = false;
        }
    }

    public bool IsReady => _ready;

    public DiskIoInfo Sample()
    {
        if (!_ready) return default;

        if (Native.PdhCollectQueryData(_query) != 0) return default;

        double read = ReadCounter(_readCounter);
        double write = ReadCounter(_writeCounter);
        return new DiskIoInfo(Math.Max(0, read), Math.Max(0, write));
    }

    private static double ReadCounter(IntPtr counter)
    {
        if (Native.PdhGetFormattedCounterValue(counter, 0x00000200 /*PDH_FMT_DOUBLE*/, out _, out var value) != 0)
            return 0;
        return value.DoubleValue;
    }

    /// <summary>C 盘容量。</summary>
    public static DiskSpaceInfo Space()
    {
        try
        {
            var drive = new DriveInfo("C");
            if (!drive.IsReady) return default;

            double total = drive.TotalSize / 1024.0 / 1024 / 1024;
            double free = drive.AvailableFreeSpace / 1024.0 / 1024 / 1024;
            double used = Math.Max(0, total - free);
            return new DiskSpaceInfo(total, free, used, total > 0 ? used / total * 100 : 0);
        }
        catch
        {
            return default;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_query != IntPtr.Zero)
            {
                Native.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
        }
        catch { }
    }
}

// ---------------- 显卡（NVML）----------------

/// <summary>通过 NVML 直读 NVIDIA 显卡，不启动任何外部进程。</summary>
public sealed class GpuSampler : IDisposable
{
    private IntPtr _device;
    private bool _ready;
    private string _name = "";
    private string _driver = "";

    public const uint NVML_TEMPERATURE_GPU = 0;
    public const uint NVML_CLOCK_SM = 1;

    public bool IsAvailable => _ready;
    public string Name => _name;
    public string Driver => _driver;

    public GpuSampler()
    {
        try
        {
            if (Native.NvmlInit() != 0) return;

            if (Native.NvmlGetDeviceCount(out uint count) != 0 || count == 0) return;

            if (Native.NvmlGetHandle(0, out _device) != 0) return;

            var nameBuffer = new System.Text.StringBuilder(96);
            if (Native.NvmlGetName(_device, nameBuffer, (uint)nameBuffer.Capacity) == 0)
                _name = nameBuffer.ToString();

            var driverBuffer = new System.Text.StringBuilder(80);
            if (Native.NvmlGetDriverVersion(driverBuffer, (uint)driverBuffer.Capacity) == 0)
                _driver = driverBuffer.ToString();

            _ready = true;
        }
        catch
        {
            _ready = false;
        }
    }

    public GpuInfo? TrySample()
    {
        if (!_ready) return null;

        try
        {
            double util = 0, temp = 0, power = 0, clock = 0, memUsed = 0, memTotal = 0, fan = -1;

            if (Native.NvmlGetUtilization(_device, out var u) == 0) util = u.Gpu;
            if (Native.NvmlGetTemperature(_device, NVML_TEMPERATURE_GPU, out uint t) == 0) temp = t;
            if (Native.NvmlGetPowerUsage(_device, out uint mw) == 0) power = mw / 1000.0;
            if (Native.NvmlGetClockInfo(_device, NVML_CLOCK_SM, out uint clk) == 0) clock = clk;
            if (Native.NvmlGetFanSpeed(_device, out uint fanPct) == 0) fan = fanPct;
            if (Native.NvmlGetMemoryInfo(_device, out var mem) == 0)
            {
                memUsed = mem.Used / 1024.0 / 1024;
                memTotal = mem.Total / 1024.0 / 1024;
            }

            return new GpuInfo(_name, _driver, util, temp, power, clock, memUsed, memTotal, fan);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        try { if (_ready) Native.NvmlShutdown(); }
        catch { }
        _ready = false;
    }
}

// ---------------- 电源 / 系统 ----------------

public static class PowerSampler
{
    public static BatteryInfo Battery()
    {
        try
        {
            if (!Native.GetSystemPowerStatus(out var status)) return default;

            bool present = status.BatteryFlag != 128 && status.BatteryFlag != 255;
            int percent = status.BatteryLifePercent > 100 ? -1 : status.BatteryLifePercent;
            bool charging = (status.BatteryFlag & 8) != 0;
            bool onAc = status.ACLineStatus == 1;

            return new BatteryInfo(present, percent, charging, onAc);
        }
        catch
        {
            return default;
        }
    }

    public static string ActivePowerPlan()
    {
        try
        {
            if (Native.PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemeGuid) != 0)
                return "";

            try
            {
                uint size = 0;
                Native.PowerReadFriendlyName(IntPtr.Zero, schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
                if (size == 0) return "";

                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (Native.PowerReadFriendlyName(IntPtr.Zero, schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref size) != 0)
                        return "";

                    return Marshal.PtrToStringUni(buffer)?.Trim() ?? "";
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                Native.LocalFree(schemeGuid);
            }
        }
        catch
        {
            return "";
        }
    }
}

public static class SystemInfoProvider
{
    public static SystemStaticInfo Query()
    {
        string cpu = "";
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
        }
        catch { }

        string display = "";
        int build = Environment.OSVersion.Version.Build;
        int ubr = 0;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            display = key?.GetValue("DisplayVersion") as string ?? "";
            if (key?.GetValue("UBR") is int u) ubr = u;
        }
        catch { }

        double ram = 0;
        try
        {
            if (Native.GetPhysicallyInstalledSystemMemory(out ulong kb))
                ram = kb / 1024.0 / 1024;
        }
        catch { }

        return new SystemStaticInfo(cpu, display, build, ubr, ram, PowerSampler.ActivePowerPlan());
    }

    public static TimeSpan Uptime()
    {
        try { return TimeSpan.FromMilliseconds(Native.GetTickCount64()); }
        catch { return TimeSpan.Zero; }
    }
}
