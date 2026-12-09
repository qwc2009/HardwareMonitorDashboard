using System.Windows;
using System.Windows.Interop;
using GlassMonitor.Interop;

namespace GlassMonitor.Services;

public enum BackdropMode
{
    /// <summary>无法建立透明客户区，只能用内置渐变兜底。</summary>
    Failed = 0,
    /// <summary>客户区完全交给 DWM，窗口背景真正透明，桌面/其他窗口清晰可见。</summary>
    Transparent = 1,
}

/// <summary>
/// 只做一件事：把客户区变成"真正的透明区域"。
///
/// 实测结论（本机 Win11 26300）：
///   - 扩展 DWM 边框 + WPF 透明背景 → 像素与后方内容完全一致（真透明，无黑底、无模糊）
///   - 再叠加 DWMSBT_TRANSIENTWINDOW(3) → 变成厚磨砂，透明度被材质吃掉
///   - DWMSBT_MAINWINDOW(2) → 只采样壁纸，看不到其他窗口
///   - SetWindowCompositionAttribute(亚克力) → 窗口变不透明黑块
///
/// 为了"高透明度 + 不厚重"，这里刻意不启用任何 DWM 背景材质，
/// 玻璃质感完全由 WPF 图层的浅色薄层与卡片来表达。
/// </summary>
internal static class WindowBackdrop
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    public static BackdropMode Apply(Window window, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return BackdropMode.Failed;

        try
        {
            // 把 DWM 边框扩展到整个客户区：客户区里 WPF 没画东西的地方就是透明的
            var margins = new Native.MARGINS(-1);
            int hr = Native.DwmExtendFrameIntoClientArea(hwnd, ref margins);

            int dark = 1;
            Native.DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int round = 2; // DWMWCP_ROUND
            Native.DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            return hr == 0 ? BackdropMode.Transparent : BackdropMode.Failed;
        }
        catch
        {
            return BackdropMode.Failed;
        }
    }

    public static IntPtr HandleOf(Window window) => new WindowInteropHelper(window).Handle;
}
