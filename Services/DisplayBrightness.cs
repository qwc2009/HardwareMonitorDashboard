using System.Runtime.InteropServices;

namespace GlassMonitor.Services;

public enum BrightnessBackend
{
    /// <summary>没有任何可用的亮度控制通道。</summary>
    None = 0,
    /// <summary>Monitor Configuration API（dxva2.dll）。</summary>
    MonitorApi = 1,
    /// <summary>WMI root\WMI（WmiMonitorBrightnessMethods）。</summary>
    Wmi = 2,
}

/// <summary>
/// 控制笔记本屏幕的实际背光亮度。
/// 优先 Monitor Configuration API，失败退回 WMI，两者都不行就明确报告"不支持"，
/// 绝不用 gamma / 遮罩等方式伪造亮度。
/// </summary>
public sealed class DisplayBrightness : IDisposable
{
    // ---------- dxva2 ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count,
        [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint newBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    // ---------- 状态 ----------

    private readonly List<IntPtr> _physicalHandles = new();
    private readonly List<uint> _destroyCounts = new();
    private readonly List<PHYSICAL_MONITOR[]> _destroyBuffers = new();
    private readonly List<object> _wmiMethods = new();

    public BrightnessBackend Backend { get; private set; } = BrightnessBackend.None;
    public bool IsSupported => Backend != BrightnessBackend.None;
    public int Min { get; private set; }
    public int Max { get; private set; } = 100;
    public string Detail { get; private set; } = "";
    public string LastError { get; private set; } = "";

    public DisplayBrightness()
    {
        if (!TryInitMonitorApi())
            TryInitWmi();
    }

    // ---------- dxva2 实现 ----------

    private bool TryInitMonitorApi()
    {
        try
        {
            bool found = false;
            int error = 0;

            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                if (found) return true;

                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
                {
                    error = Marshal.GetLastWin32Error();
                    return true; // 继续看下一个显示器
                }

                var monitors = new PHYSICAL_MONITOR[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, monitors))
                {
                    error = Marshal.GetLastWin32Error();
                    return true;
                }

                bool anySupported = false;
                foreach (var m in monitors)
                {
                    if (!GetMonitorBrightness(m.hPhysicalMonitor, out uint min, out uint current, out uint max))
                        continue;

                    if (max <= min) continue;

                    _physicalHandles.Add(m.hPhysicalMonitor);
                    Min = (int)min;
                    Max = (int)max;
                    anySupported = true;
                }

                if (anySupported)
                {
                    // 只保留真正可用的那组的销毁信息
                    _destroyBuffers.Add(monitors);
                    _destroyCounts.Add(count);
                    found = true;
                }
                else
                {
                    DestroyPhysicalMonitors(count, monitors);
                    error = Marshal.GetLastWin32Error();
                }

                return true;
            }, IntPtr.Zero);

            if (found)
            {
                Backend = BrightnessBackend.MonitorApi;
                Detail = $"Monitor Configuration API · 范围 {Min}-{Max}";
                return true;
            }

            LastError = $"dxva2: 无支持亮度控制的显示器 (err={error})";
            return false;
        }
        catch (Exception ex)
        {
            LastError = "dxva2 异常: " + ex.Message;
            return false;
        }
    }

    // ---------- WMI 实现（COM 直连，不依赖 System.Management）----------

    private void TryInitWmi()
    {
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null)
            {
                LastError += " | WMI: SWbemLocator 不可用";
                return;
            }

            dynamic locator = Activator.CreateInstance(locatorType)!;
            dynamic service = locator.ConnectServer(".", @"root\WMI");

            int count = 0;
            foreach (dynamic item in service.ExecQuery("SELECT * FROM WmiMonitorBrightnessMethods"))
            {
                _wmiMethods.Add((object)item);
                count++;
            }

            if (count == 0)
            {
                LastError += " | WMI: WmiMonitorBrightnessMethods 无实例";
                return;
            }

            // 亮度范围默认 0-100，用 WmiMonitorBrightness 的档位校正
            Min = 0;
            Max = 100;
            try
            {
                foreach (dynamic b in service.ExecQuery("SELECT * FROM WmiMonitorBrightness"))
                {
                    var levels = (byte[])b.Level;
                    if (levels.Length > 0)
                    {
                        Min = levels[0];
                        Max = levels[^1];
                    }
                    break;
                }
            }
            catch
            {
                // 读不到档位就用默认 0-100
            }

            Backend = BrightnessBackend.Wmi;
            Detail = $"WMI · {count} 个可控显示设备 · 范围 {Min}-{Max}";
        }
        catch (Exception ex)
        {
            LastError += " | WMI: " + ex.Message;
            Backend = BrightnessBackend.None;
        }
    }

    // ---------- 读写 ----------

    public int? Get()
    {
        if (Backend == BrightnessBackend.MonitorApi)
        {
            foreach (var handle in _physicalHandles)
            {
                if (GetMonitorBrightness(handle, out _, out uint current, out _))
                    return (int)current;
            }
            return null;
        }

        if (Backend == BrightnessBackend.Wmi)
        {
            try
            {
                var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
                if (locatorType is null) return null;

                dynamic locator = Activator.CreateInstance(locatorType)!;
                dynamic service = locator.ConnectServer(".", @"root\WMI");
                foreach (dynamic item in service.ExecQuery("SELECT * FROM WmiMonitorBrightness"))
                    return Convert.ToInt32(item.CurrentBrightness);
            }
            catch (Exception ex)
            {
                LastError = "WMI 读取失败: " + ex.Message;
            }
        }

        return null;
    }

    public bool Set(int value)
    {
        int clamped = Math.Clamp(value, Min, Max);

        if (Backend == BrightnessBackend.MonitorApi)
        {
            bool ok = false;
            foreach (var handle in _physicalHandles)
            {
                if (SetMonitorBrightness(handle, (uint)clamped))
                    ok = true;
            }

            if (!ok)
                LastError = $"SetMonitorBrightness 失败 (err={Marshal.GetLastWin32Error()})";

            return ok;
        }

        if (Backend == BrightnessBackend.Wmi)
        {
            try
            {
                foreach (dynamic item in _wmiMethods)
                {
                    item.WmiSetBrightness(1, clamped);
                }
                return true;
            }
            catch (Exception ex)
            {
                LastError = "WMI 设置失败: " + ex.Message;
                return false;
            }
        }

        return false;
    }

    public void Dispose()
    {
        try
        {
            for (int i = 0; i < _destroyBuffers.Count; i++)
                DestroyPhysicalMonitors(_destroyCounts[i], _destroyBuffers[i]);
        }
        catch { }

        foreach (var obj in _wmiMethods)
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }

        _physicalHandles.Clear();
        _destroyBuffers.Clear();
        _destroyCounts.Clear();
        _wmiMethods.Clear();
    }
}
