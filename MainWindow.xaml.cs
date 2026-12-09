using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GlassMonitor.Metrics;
using GlassMonitor.Services;

namespace GlassMonitor;

public partial class MainWindow : Window
{
    private readonly MonitorService _service = new();
    private readonly DispatcherTimer _timer = new();
    private readonly DispatcherTimer _clockTimer = new();
    private readonly DispatcherTimer _brightnessDebounce = new() { Interval = TimeSpan.FromMilliseconds(120) };

    private readonly HistoryBuffer _diskHistory = new(60);
    private readonly HistoryBuffer _netHistory = new(60);

    /// <summary>采样互斥：定时采样与手动刷新不会同时进入硬件接口。</summary>
    private readonly SemaphoreSlim _sampleLock = new(1, 1);

    /// <summary>手动刷新的重入闸门（0=空闲，1=进行中）。</summary>
    private int _refreshGate;

    private SystemStaticInfo _staticInfo;
    private IntPtr _hwnd = IntPtr.Zero;
    private BackdropMode _backdropMode = BackdropMode.Failed;
    private DisplayBrightness? _displayBrightness;

    private double _transparency = 85;   // 100 = 完全透明，0 = 最不透明
    private double _brightness = 50;     // 屏幕背光亮度
    private bool _uiReady;
    private bool _brightnessReady;

    private int _tick;
    private int _intervalMs = 1000;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
        SourceInitialized += OnSourceInitialized;

        _brightnessDebounce.Tick += (_, _) =>
        {
            _brightnessDebounce.Stop();
            ApplySystemBrightness();
        };
    }

    // ==================== 无边框缩放（WPF 层实现，避开 WS_THICKFRAME）====================

    private const int WM_NCHITTEST = 0x0084;
    private const int WM_SIZE = 0x0005;
    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const int WM_DPICHANGED = 0x02E0;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [Flags]
    private enum ResizeEdge
    {
        None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8,
    }

    private ResizeEdge _resizeEdge = ResizeEdge.None;
    private POINT _resizeStartCursor;
    private Rect _resizeStartRect;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_SIZE:
            case WM_WINDOWPOSCHANGED:
            case WM_DPICHANGED:
                // 尺寸变化后必须重新把客户区标记为玻璃，否则透明区域会退回黑底
                WindowBackdrop.Apply(this, hwnd);
                break;
        }

        return IntPtr.Zero;
    }

    private ResizeEdge HitEdge(Point p)
    {
        const double edge = 6;
        var result = ResizeEdge.None;

        if (p.X <= edge) result |= ResizeEdge.Left;
        else if (p.X >= ActualWidth - edge) result |= ResizeEdge.Right;

        if (p.Y <= edge) result |= ResizeEdge.Top;
        else if (p.Y >= ActualHeight - edge) result |= ResizeEdge.Bottom;

        return result;
    }

    private Cursor CursorFor(ResizeEdge edge) => edge switch
    {
        ResizeEdge.Left or ResizeEdge.Right => Cursors.SizeWE,
        ResizeEdge.Top or ResizeEdge.Bottom => Cursors.SizeNS,
        ResizeEdge.Left | ResizeEdge.Top => Cursors.SizeNWSE,
        ResizeEdge.Right | ResizeEdge.Top => Cursors.SizeNESW,
        ResizeEdge.Left | ResizeEdge.Bottom => Cursors.SizeNESW,
        ResizeEdge.Right | ResizeEdge.Bottom => Cursors.SizeNWSE,
        _ => Cursors.Arrow,
    };

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        Point p = e.GetPosition(this);

        if (_resizeEdge != ResizeEdge.None && e.LeftButton == MouseButtonState.Pressed)
        {
            ApplyResize(p);
            e.Handled = true;
            return;
        }

        if (WindowState == WindowState.Normal)
            Root.Cursor = CursorFor(HitEdge(p));
    }

    private void OnRootMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (WindowState != WindowState.Normal) return;

        ResizeEdge edge = HitEdge(e.GetPosition(this));
        if (edge == ResizeEdge.None) return;

        _resizeEdge = edge;
        GetCursorPos(out _resizeStartCursor);
        _resizeStartRect = new Rect(Left, Top, ActualWidth, ActualHeight);

        Root.CaptureMouse();
        e.Handled = true;
    }

    private void ApplyResize(Point _)
    {
        if (_resizeEdge == ResizeEdge.None) return;
        if (!GetCursorPos(out POINT now)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double dx = (now.X - _resizeStartCursor.X) / dpi.DpiScaleX;
        double dy = (now.Y - _resizeStartCursor.Y) / dpi.DpiScaleY;

        Rect r = _resizeStartRect;
        double left = r.Left, top = r.Top, width = r.Width, height = r.Height;

        if (_resizeEdge.HasFlag(ResizeEdge.Left)) width = r.Width - dx;
        if (_resizeEdge.HasFlag(ResizeEdge.Right)) width = r.Width + dx;
        if (_resizeEdge.HasFlag(ResizeEdge.Top)) height = r.Height - dy;
        if (_resizeEdge.HasFlag(ResizeEdge.Bottom)) height = r.Height + dy;

        width = Math.Max(MinWidth, width);
        height = Math.Max(MinHeight, height);

        if (_resizeEdge.HasFlag(ResizeEdge.Left)) left = r.Right - width;
        if (_resizeEdge.HasFlag(ResizeEdge.Top)) top = r.Bottom - height;

        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    private void OnRootMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_resizeEdge == ResizeEdge.None) return;

        _resizeEdge = ResizeEdge.None;
        Root.ReleaseMouseCapture();
        e.Handled = true;
    }

    // ==================== 生命周期 ====================

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hwnd = WindowBackdrop.HandleOf(this);

        // 让 DWM 建立系统材质（Acrylic / Mica）
        _backdropMode = WindowBackdrop.Apply(this, _hwnd);

        FallbackBackdrop.Visibility = _backdropMode == BackdropMode.Failed
            ? Visibility.Visible
            : Visibility.Collapsed;

        InitBrightness();

        _staticInfo = SystemInfoProvider.Query();

        TxtCpuModel.Text = string.IsNullOrWhiteSpace(_staticInfo.CpuName) ? "—" : _staticInfo.CpuName;
        TxtWindows.Text = _staticInfo.BuildMajor >= 22000 ? "Windows 11" : "Windows 10";
        TxtBuild.Text = string.IsNullOrWhiteSpace(_staticInfo.WindowsVersion)
            ? $"{_staticInfo.BuildMajor}.{_staticInfo.BuildRevision}"
            : $"{_staticInfo.WindowsVersion} · {_staticInfo.BuildMajor}.{_staticInfo.BuildRevision}";
        TxtSysVer.Text = TxtBuild.Text;
        TxtPowerPlan.Text = string.IsNullOrWhiteSpace(_staticInfo.PowerPlan) ? "未知" : _staticInfo.PowerPlan;

        if (_service.GpuAvailable)
        {
            TxtGpuModel.Text = _service.Gpu.Name;
            TxtDriver.Text = _service.Gpu.Driver;
        }
        else
        {
            TxtGpuModel.Text = "未检测到 NVIDIA 显卡";
            TxtDriver.Text = "—";
        }

        UpdateClock();

        _clockTimer.Interval = TimeSpan.FromMilliseconds(500);
        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        RestoreSettings();

        _uiReady = true;
        ApplyTransparency();

        // 系统完全建立不了透明客户区时，透明度滑杆失去意义，明确禁用
        if (_backdropMode == BackdropMode.Failed)
        {
            SliderTransparency.IsEnabled = false;
            TxtTransparency.Text = "不可用";
            TxtRefreshState.Text = "当前系统不支持窗口透明";
        }

        // 预热一次，建立 CPU / 磁盘 / 网络的差值基准
        try { _ = _service.Take(); } catch { }

        _timer.Interval = TimeSpan.FromMilliseconds(_intervalMs);
        _timer.Tick += (_, _) => _ = OnTickAsync();
        _timer.Start();

        _ = OnTickAsync();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings();
        _timer.Stop();
        _clockTimer.Stop();
        _brightnessDebounce.Stop();
        _displayBrightness?.Dispose();
        _service.Dispose();
        _sampleLock.Dispose();
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        TxtClock.Text = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        TxtDate.Text = now.ToString("M月d日 dddd", CultureInfo.GetCultureInfo("zh-CN"));
    }

    // ==================== 一、透明度：控制窗口背景的薄层 alpha ====================

    /// <summary>背景薄层的最大 alpha。0% 端明显磨砂，100% 端完全透明。</summary>
    private const byte MaxVeilAlpha = 200;

    private static byte VeilAlpha(double transparencyPercent)
    {
        // 100% = 完全透明（薄层 alpha 0），0% = 最不透明（薄层 alpha 118）
        double t = Math.Clamp(transparencyPercent, 0, 100);
        return (byte)Math.Round((1.0 - t / 100.0) * MaxVeilAlpha);
    }

    /// <summary>
    /// 100% = 只剩真正透明的窗口背景，桌面完全清晰可见
    /// 0%  = 在其上叠一层淡蓝灰薄层，卡片也更实一点
    /// 只动背景层和卡片填充的画刷，文字、图标、曲线不受影响。
    /// </summary>
    private void ApplyTransparency()
    {
        double t = Math.Clamp(_transparency, 0, 100);

        if (MaterialVeil?.Fill is SolidColorBrush brush)
            brush.Color = Color.FromArgb(VeilAlpha(t), 0x1A, 0x2A, 0x40);

        // 卡片玻璃浓度跟随滑杆：100% 时最轻薄，0% 时略实一点但仍保持半透明
        try
        {
            if (Application.Current.Resources["GlassFill"] is LinearGradientBrush cardFill)
                cardFill.Opacity = 0.55 + 0.45 * (t / 100.0);
        }
        catch
        {
            // 资源被冻结时忽略
        }

        if (TxtTransparency is not null)
            TxtTransparency.Text = $"{t:0}%";
    }

    private void OnTransparencyChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _transparency = e.NewValue;

        if (!_uiReady) return;

        ApplyTransparency();
    }

    // ==================== 二、亮度：调笔记本屏幕背光 ====================

    private void InitBrightness()
    {
        try
        {
            _displayBrightness = new DisplayBrightness();

            if (_displayBrightness.IsSupported)
            {
                SliderBrightness.Minimum = _displayBrightness.Min;
                SliderBrightness.Maximum = _displayBrightness.Max;

                int? current = _displayBrightness.Get();
                if (current is int value)
                {
                    _brightness = value;
                    SliderBrightness.Value = value;
                    TxtBrightness.Text = $"{value}%";
                }

                _brightnessReady = true;
                TxtBrightness.ToolTip = _displayBrightness.Detail;
            }
            else
            {
                // 不支持就明确禁用，不做假调节
                SliderBrightness.IsEnabled = false;
                TxtBrightness.Text = "不支持";
                TxtBrightness.ToolTip = _displayBrightness.LastError;
                TxtRefreshState.Text = "此屏幕不支持亮度调节（见亮度提示）";
            }
        }
        catch (Exception ex)
        {
            SliderBrightness.IsEnabled = false;
            TxtBrightness.Text = "不支持";
            TxtBrightness.ToolTip = ex.Message;
        }
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _brightness = e.NewValue;
        if (TxtBrightness is not null && _brightnessReady)
            TxtBrightness.Text = $"{(int)Math.Round(_brightness)}%";

        if (!_brightnessReady) return;

        // 拖动时合并请求，避免每个像素都打一次系统调用
        _brightnessDebounce.Stop();
        _brightnessDebounce.Start();
    }

    private void ApplySystemBrightness()
    {
        if (_displayBrightness is null || !_displayBrightness.IsSupported) return;

        try
        {
            int target = (int)Math.Round(_brightness);
            if (!_displayBrightness.Set(target))
            {
                TxtBrightness.Text = "失败";
                TxtBrightness.ToolTip = _displayBrightness.LastError;
                TxtRefreshState.Text = "亮度设置失败：" + _displayBrightness.LastError;
            }
        }
        catch (Exception ex)
        {
            TxtRefreshState.Text = "亮度设置异常：" + ex.Message;
        }
    }

    /// <summary>亮度预设循环：暗 → 标准 → 亮。</summary>
    private void OnCycleBrightness(object sender, RoutedEventArgs e)
    {
        if (!_brightnessReady || _displayBrightness is null) return;

        int min = _displayBrightness.Min;
        int max = _displayBrightness.Max;
        int range = Math.Max(1, max - min);

        double currentRatio = (_brightness - min) / range;
        double nextRatio = currentRatio switch
        {
            >= 0.7 => 0.2,
            >= 0.4 => 0.85,
            _ => 0.5,
        };

        SliderBrightness.Value = min + range * nextRatio;
    }

    // ==================== 采样 ====================

    private async Task OnTickAsync()
    {
        try
        {
            if (!await TrySampleAsync()) return;

            _tick++;
            if (_tick % 3 == 0)
                await UpdateLatencyAsync();
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _refreshGate) == 0)
                TxtRefreshState.Text = "采样异常：" + ex.Message;
        }
    }

    private async Task<bool> TrySampleAsync()
    {
        if (!_sampleLock.Wait(0)) return false;

        try
        {
            var snapshot = await Task.Run(_service.Take);
            UpdateUi(snapshot);
            return true;
        }
        finally
        {
            _sampleLock.Release();
        }
    }

    private async Task<MetricsSnapshot> SampleAwaitingLockAsync()
    {
        await _sampleLock.WaitAsync();
        try
        {
            return await Task.Run(_service.Take);
        }
        finally
        {
            _sampleLock.Release();
        }
    }

    private async Task UpdateLatencyAsync()
    {
        try
        {
            int? ms = await _service.ProbeLatencyAsync();
            TxtLatency.Text = ms is null ? "延迟 超时" : $"延迟 {ms} ms";
        }
        catch
        {
            TxtLatency.Text = "延迟 不可用";
        }
    }

    // ==================== 手动刷新 ====================

    private async void OnRefreshNow(object sender, RoutedEventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshGate, 1) == 1) return;

        try
        {
            BeginRefreshVisual();

            var snapshot = await SampleAwaitingLockAsync();
            UpdateUi(snapshot);
            await UpdateLatencyAsync();

            TxtRefreshState.Text = $"已手动刷新 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            TxtRefreshState.Text = "刷新失败";
            MessageBox.Show(this,
                "硬件数据刷新失败：\n\n" + ex.Message,
                "刷新失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndRefreshVisual();
            Interlocked.Exchange(ref _refreshGate, 0);
        }
    }

    private void BeginRefreshVisual()
    {
        BtnRefresh.IsEnabled = false;
        TxtRefreshState.Text = "正在采集硬件数据…";

        var blink = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(450))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        IcoRefresh.BeginAnimation(OpacityProperty, blink);
    }

    private void EndRefreshVisual()
    {
        BtnRefresh.IsEnabled = true;
        IcoRefresh.BeginAnimation(OpacityProperty, null);
        IcoRefresh.Opacity = 1.0;
    }

    // ==================== UI 更新 ====================

    private void UpdateUi(MetricsSnapshot s)
    {
        // ---- CPU ----
        GaugeCpu.Value = s.CpuPercent;
        SparkCpu.Values = s.CpuHistory;
        TxtCpuFooter.Text = $"{s.CpuPercent:0.0}% 占用   ·   基准 {CpuSampler.BaseClockGhz():0.00} GHz   ·   温度 需驱动";

        // ---- GPU ----
        if (s.Gpu is { } gpu)
        {
            GaugeGpu.Value = gpu.Utilization;
            SparkGpu.Values = s.GpuHistory;
            TxtGpuFooter.Text = $"{gpu.ClockMhz:0} MHz   ·   {gpu.TemperatureC:0}°C   ·   {gpu.PowerW:0} W   ·   {gpu.MemoryUsedMb / 1024:0.0}/{gpu.MemoryTotalMb / 1024:0.0} GB";
            TxtGpuTempTop.Text = $"{gpu.TemperatureC:0}°C";
        }
        else
        {
            TxtGpuFooter.Text = "未检测到 NVIDIA 显卡（NVML 不可用）";
            TxtGpuTempTop.Text = "—";
        }

        // ---- 内存 ----
        GaugeMem.Value = s.Memory.Percent;
        TxtMemUsed.Text = $"{s.Memory.UsedGb:0.0} / {s.Memory.TotalGb:0.0} GB";
        BarMem.Value = s.Memory.Percent;
        TxtMemVirtual.Text = $"虚拟内存 {s.Memory.VirtualUsedGb:0.0} / {s.Memory.VirtualTotalGb:0.0} GB";
        TxtMemFooter.Text = $"占用 {s.Memory.Percent:0}%   ·   可用 {s.Memory.TotalGb - s.Memory.UsedGb:0.0} GB";

        // ---- 磁盘 ----
        _diskHistory.Add(s.DiskIo.ReadBytesPerSec + s.DiskIo.WriteBytesPerSec);
        var diskValues = _diskHistory.ToArray();
        SparkDisk.Values = diskValues;
        SparkDisk.MaxValue = Math.Max(1024 * 1024, diskValues.Length > 0 ? diskValues.Max() * 1.2 : 1024 * 1024);
        TxtDiskRead.Text = FormatRate(s.DiskIo.ReadBytesPerSec);
        TxtDiskWrite.Text = FormatRate(s.DiskIo.WriteBytesPerSec);
        TxtDiskFooter.Text = s.DiskSpace.TotalGb <= 0
            ? "容量信息不可用"
            : $"{s.DiskSpace.TotalGb:0} GB 总   ·   {s.DiskSpace.FreeGb:0} GB 可用   ·   已用 {s.DiskSpace.Percent:0}%";

        // ---- 网络 ----
        _netHistory.Add(s.Network.DownBytesPerSec + s.Network.UpBytesPerSec);
        var netValues = _netHistory.ToArray();
        SparkNet.Values = netValues;
        SparkNet.MaxValue = Math.Max(64 * 1024, netValues.Length > 0 ? netValues.Max() * 1.2 : 64 * 1024);
        TxtNetDown.Text = FormatRate(s.Network.DownBytesPerSec);
        TxtNetUp.Text = FormatRate(s.Network.UpBytesPerSec);

        // ---- 历史曲线 ----
        SparkCpuHist.Values = s.CpuHistory;
        SparkGpuHist.Values = s.GpuHistory;
        SparkMemHist.Values = s.MemoryHistory;

        // ---- 电池 ----
        var battery = s.Battery;
        if (battery.Present && battery.Percent >= 0)
        {
            IcoBattery.Visibility = Visibility.Visible;
            TxtBattery.Visibility = Visibility.Visible;
            TxtBattery.Text = $"{battery.Percent}%{(battery.Charging ? " 充电中" : "")}";
            IcoBattery.Text = battery.Charging ? "\uE83F" : "\uE850";
        }
        else
        {
            IcoBattery.Visibility = Visibility.Collapsed;
            TxtBattery.Visibility = Visibility.Collapsed;
        }

        // ---- 运行时间 ----
        TxtUptime.Text = FormatUptime(s.Uptime);

        // ---- FPS（未接入）----
        TxtFps.Text = "—";
        TxtFpsLow.Text = "1% Low —";
        TxtFrametime.Text = "帧时间 —";
    }

    // ==================== 格式化 ====================

    private static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec:0} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{bytesPerSec / 1024:0.0} KB/s";
        if (bytesPerSec < 1024L * 1024 * 1024) return $"{bytesPerSec / 1024 / 1024:0.0} MB/s";
        return $"{bytesPerSec / 1024 / 1024 / 1024:0.0} GB/s";
    }

    private static string FormatUptime(TimeSpan up)
    {
        if (up <= TimeSpan.Zero) return "—";
        int days = (int)up.TotalDays;
        if (days > 0) return $"{days} 天 {up.Hours} 小时 {up.Minutes} 分钟";
        if (up.Hours > 0) return $"{up.Hours} 小时 {up.Minutes} 分钟";
        return $"{up.Minutes} 分钟";
    }

    // ==================== 窗口交互 ====================

    private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try { DragMove(); } catch { }
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnToggleTopmost(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        BtnTopmost.Opacity = Topmost ? 1.0 : 0.6;
    }

    private void OnToggleSettings(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = !SettingsPopup.IsOpen;
    }

    private void OnIntervalChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_timer is null || CmbInterval is null) return;

        _intervalMs = CmbInterval.SelectedIndex switch
        {
            1 => 2000,
            2 => 5000,
            _ => 1000,
        };

        _timer.Interval = TimeSpan.FromMilliseconds(_intervalMs);
    }

    // ==================== 开机自启 ====================

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GlassMonitor";

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return;

            if (ChkAutoStart.IsChecked == true)
            {
                string exe = Environment.ProcessPath ?? "";
                if (!string.IsNullOrEmpty(exe))
                    key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"设置开机启动失败：{ex.Message}", "提示",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            ChkAutoStart.IsChecked = false;
        }
    }

    private bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) is not null;
        }
        catch
        {
            return false;
        }
    }

    // ==================== 设置持久化 ====================

    private sealed class Settings
    {
        public double Left { get; set; } = double.NaN;
        public double Top { get; set; } = double.NaN;
        public double Width { get; set; } = 1320;
        public double Height { get; set; } = 780;
        public double Transparency { get; set; } = 85;
        public double Brightness { get; set; } = 50;
        public int IntervalMs { get; set; } = 1000;
        public bool Topmost { get; set; }
        public bool Maximized { get; set; }
    }

    private static string SettingsPath
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GlassMonitor");
            return Path.Combine(dir, "settings.json");
        }
    }

    private void RestoreSettings()
    {
        try { ChkAutoStart.IsChecked = IsAutoStartEnabled(); } catch { }

        try
        {
            if (!File.Exists(SettingsPath)) return;

            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (settings is null) return;

            if (!double.IsNaN(settings.Width) && settings.Width > MinWidth) Width = settings.Width;
            if (!double.IsNaN(settings.Height) && settings.Height > MinHeight) Height = settings.Height;

            if (!double.IsNaN(settings.Left) && !double.IsNaN(settings.Top))
            {
                var area = SystemParameters.WorkArea;
                if (settings.Left > area.Left - Width && settings.Left < area.Right - 100 &&
                    settings.Top > area.Top - 50 && settings.Top < area.Bottom - 100)
                {
                    Left = settings.Left;
                    Top = settings.Top;
                    WindowStartupLocation = WindowStartupLocation.Manual;
                }
            }

            _transparency = Math.Clamp(settings.Transparency, 0, 100);
            SliderTransparency.Value = _transparency;

            if (_brightnessReady)
            {
                _brightness = Math.Clamp(settings.Brightness,
                    SliderBrightness.Minimum, SliderBrightness.Maximum);
                SliderBrightness.Value = _brightness;
            }

            Topmost = settings.Topmost;
            BtnTopmost.Opacity = Topmost ? 1.0 : 0.6;

            _intervalMs = settings.IntervalMs is 1000 or 2000 or 5000 ? settings.IntervalMs : 1000;
            CmbInterval.SelectedIndex = _intervalMs switch { 2000 => 1, 5000 => 2, _ => 0 };

            if (settings.Maximized) WindowState = WindowState.Maximized;
        }
        catch
        {
            // 设置文件损坏时忽略，使用默认值
        }
    }

    private void SaveSettings()
    {
        try
        {
            string path = SettingsPath;
            string? dir = Path.GetDirectoryName(path);
            if (dir is not null) Directory.CreateDirectory(dir);

            var settings = new Settings
            {
                Left = WindowState == WindowState.Normal ? Left : double.NaN,
                Top = WindowState == WindowState.Normal ? Top : double.NaN,
                Width = ActualWidth,
                Height = ActualHeight,
                Transparency = _transparency,
                Brightness = _brightness,
                IntervalMs = _intervalMs,
                Topmost = Topmost,
                Maximized = WindowState == WindowState.Maximized,
            };

            File.WriteAllText(path, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写入失败（权限/沙箱）不影响程序运行
        }
    }
}
