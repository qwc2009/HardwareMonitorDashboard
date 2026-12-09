# HardwareMonitorDashboard — Windows 11 玻璃质感硬件监控仪表盘

[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-blue.svg)](https://www.gnu.org/licenses/gpl-3.0.html)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)

一个使用 **C# + WPF + .NET 10** 编写的 Windows 桌面硬件监控面板。界面为高透明度玻璃风格，
**零第三方 NuGet 依赖**，所有监控数据均通过 Windows 系统 API 直接读取，不使用任何模拟数据。

## 界面截图

透明度 100%（桌面内容清晰透出）：

![透明状态](docs/screenshot-transparent.png)

透明度 0%（磨砂端）：

![磨砂状态](docs/screenshot-frosted.png)

## 功能

- **CPU**：使用率、基准频率、60 秒历史曲线
- **GPU**：使用率、温度、功耗、核心频率、显存占用（NVIDIA NVML 直读）
- **内存**：已用 / 总量 / 占比、虚拟内存
- **磁盘**：容量与剩余空间、实时读写速率（PDH 性能计数器）
- **网络**：上下行速率、ICMP/TCP 延迟
- **系统信息**：CPU 型号、GPU 型号与驱动版本、Windows 版本、运行时间、电源方案
- **历史曲线**：最近 60 秒 CPU / GPU / 内存三条曲线实时刷新
- **窗口交互**：无边框、可拖动、可缩放、置顶、透明度调节、手动刷新、设置记忆

## 技术栈

| 项目 | 版本 |
|---|---|
| 语言 | C#（随 .NET 10 SDK 默认版本） |
| UI 框架 | WPF（Windows Presentation Foundation） |
| 运行时 | .NET 10，目标框架 `net10.0-windows` |
| 依赖 | 无第三方 NuGet 包，全部 P/Invoke |

## 运行环境

- Windows 11（22H2 / 22621 及以上；更早系统会退回非透明背景）
- .NET 10 桌面运行时（Desktop Runtime）
- NVIDIA 显卡可获得完整 GPU 数据；无 NVIDIA 显卡时 GPU 卡片显示提示，不影响其他功能

## 编译与运行

```bash
git clone https://github.com/<你的用户名>/HardwareMonitorDashboard.git
cd HardwareMonitorDashboard

# 编译
dotnet build -c Release

# 运行
dotnet run -c Release
```

编译产物位于 `bin\Release\net10.0-windows\HardwareMonitorDashboard.exe`，可直接双击运行。

## 数据来源（真实传感器，非模拟）

| 指标 | 接口 | 状态 |
|---|---|---|
| CPU 使用率 | `kernel32!GetSystemTimes` 两次差值 | 真实 |
| CPU 基准频率 | 注册表 `HARDWARE\DESCRIPTION\System\CentralProcessor\0\~MHz` | 真实（静态值，非实时） |
| GPU 使用率 / 温度 / 功耗 / 核心频率 / 显存 | `nvml.dll`（NVIDIA 驱动自带，`C:\Windows\System32\nvml.dll`） | 真实 |
| GPU 风扇转速 | `nvmlDeviceGetFanSpeed` | 真实（0% 表示零转速风扇停转） |
| 内存 / 虚拟内存 | `kernel32!GlobalMemoryStatusEx` | 真实 |
| 磁盘读写速率 | PDH 计数器 `\PhysicalDisk(_Total)\Disk Read/Write Bytes/sec` | 真实 |
| 磁盘容量 | `DriveInfo` | 真实 |
| 网络上下行 | `NetworkInterface.GetIPStatistics` 差值 | 真实 |
| 网络延迟 | ICMP Ping，失败时回退 TCP 443 握手耗时 | 真实 |
| 电池 | `kernel32!GetSystemPowerStatus` | 真实（无电池时自动隐藏） |
| 电源模式 | `powrprof!PowerGetActiveScheme` + `PowerReadFriendlyName` | 真实（本地化名称） |
| Windows 版本 | 注册表 `CurrentVersion` | 真实 |
| 运行时间 | `kernel32!GetTickCount64` | 真实 |

## 无法获取的数据（不做假数据，界面显示 "—"）

| 指标 | 原因 |
|---|---|
| **CPU 温度** | 需要内核态驱动（LibreHardwareMonitor 的 WinRing0 这类）才能读 MSR / SMBus。用户态 API 拿不到，WMI 的 `MSAcpi_ThermalZoneTemperature` 在台式机和多数 AMD 平台上不返回有效值。 |
| **CPU 功耗 / 实时频率** | 同属 MSR 读数，需驱动 + 管理员权限。注册表只能拿到基准频率。 |
| **磁盘温度** | 需要 SMART 直通（`IOCTL_STORAGE_QUERY_PROPERTY` 的 SMART 扩展），通常需要管理员权限，且 NVMe/SATA 实现不一致。 |
| **FPS / 1% Low / 帧时间** | 需要 PresentMon（ETW 图层）或游戏内注入式覆盖层才能获取。不经注入无法知道任意游戏的呈现帧率。本版未接入，卡片显示占位。 |

如果后续要接入这些，需要接受：装驱动、提权、或引入 PresentMon 依赖。

## 技术实现

- **UI**：WPF (.NET 10)，无边框窗口 + `WindowChrome` 自定义缩放；`DwmSetWindowAttribute` 应用 **Mica** 系统背景 + 圆角 + 深色模式。
- **毛玻璃**：`DwmExtendFrameIntoClientArea(-1)` 让 DWM 桌面背景透出，卡片叠加半透明白色渐变 + 1px 高光描边 + 柔和阴影。Mica 不可用时自动回退到内置蓝色渐变背景。
- **自绘控件**（`Controls/`）：
  - `DonutGauge` — 环形仪表，`StreamGeometry.ArcTo` 绘制进度弧
  - `Sparkline` — 实时折线 + 渐变填充，末端高亮点
- **采样**：`DispatcherTimer` 1 秒（可调 2/5 秒），采样在 `Task.Run` 线程池执行，UI 不卡顿。
- **历史**：`HistoryBuffer` 环形缓冲，60 点 = 最近 60 秒。

## 目录结构

```
GlassMonitor/
├─ App.xaml                 全局样式、配色、玻璃卡片模板
├─ MainWindow.xaml          界面布局
├─ MainWindow.xaml.cs       采样循环、UI 更新、窗口交互、设置持久化
├─ Controls/
│  ├─ DonutGauge.cs         环形仪表（自绘）
│  └─ Sparkline.cs          实时曲线（自绘）
├─ Interop/
│  └─ Native.cs             kernel32 / dwmapi / powrprof / pdh / nvml 的 P/Invoke
├─ Metrics/
│  └─ HardwareMetrics.cs    各硬件采样器
└─ Services/
   ├─ MonitorService.cs     采样聚合 + 历史缓冲
   └─ WindowBackdrop.cs     Mica / 圆角 / 深色模式
```

## 已实现的交互

- 无边框，标题栏拖动移动，双击最大化
- 四角自由缩放（最小 1080×620）
- 最小化 / 最大化 / 关闭
- 窗口置顶开关
- **透明度调节**（滑杆 0–100%）：只改背景层的 alpha，能透出后面的壁纸/窗口；卡片文字、图标、曲线不受影响
- **亮度调节**（滑杆 0–100%）：只改背景层的 RGB 明暗，与透明度完全独立；另有按钮循环切换 暗 / 标准 / 亮 三档预设
- **手动刷新按钮**：立即完整采集一次，期间按钮禁用并显示"正在采集硬件数据…"，完成后回显时间戳；连点会被闸门拦住；失败弹窗提示，不静默
- 刷新间隔（1/2/5 秒）
- 开机自启（写 `HKCU\...\Run`）
- 记住窗口位置、大小、透明度、亮度、置顶状态、刷新间隔
- 后台持续监控，最小化不中断

## 透明度与亮度的实现方式

### 透明度：分层窗口 + 真实 alpha 合成

**踩过的坑（都有实测数据，写下来避免以后重犯）：**

| 方案 | 结果 | 原因 |
|---|---|---|
| `SetWindowCompositionAttribute` 亚克力 | 窗口变不透明黑块 | 该接口在本机渲染失败 |
| `DWMSBT_TRANSIENTWINDOW` / Mica | 能透但永远是厚磨砂 | 材质不透明度由系统固定，无法调 |
| `DwmExtendFrameIntoClientArea` + 非分层窗口 | 能透，但**加法混合** | WPF 表面按预乘 alpha 被 DWM 加法合成：叠加 46% 深色薄层后背景反而更亮（52→64，209→229，78→107，正好是颜色值相加） |
| `WindowChrome` + `ResizeMode=CanResize` | 透明区变黑 | WindowChrome 在可缩放窗口上接管非客户区，覆盖玻璃区域 |
| **`AllowsTransparency=True` + `WindowStyle=None`** | **正确的 alpha 混合** ✅ | 分层窗口走标准 per-pixel alpha |

实测（窗口空白区采样，叠在黄→绿→紫渐变背景上）：

| 透明度滑杆 | 薄层 alpha | 空白区 RGB | 亮度 |
|---|---|---|---|
| 100% | 0 | (51,205,76) | 163.5（桌面原样可见） |
| 50% | 100 | (41,140,71) | 114.9 |
| 0% | 200 | (31,77,66) | 66.9 |

单调变化，说明滑杆控制的是**真实的 alpha**，不是颜色或模糊程度。

**实现要点：**
- 不启用任何 DWM 背景材质（Mica/Acrylic）——正是它们造成"厚重磨砂"和"不透明"。
- 窗口是分层窗口，客户区之外（卡片之外的空白）是**真正透明**的，桌面与其他窗口清晰可见，无黑底、无模糊。
- 滑杆同时调两个东西：背景薄层 alpha（`MaterialVeil`）与卡片玻璃浓度（`GlassFill` 的 Opacity 0.55–1.0），两端差异明显。
- 文字不依赖底色，而是靠 `DropShadowEffect` 保证可读性（`TextShadow` / `TextShadowStrong`）。

### 窗口缩放

因为 `WindowChrome` 会破坏透明，改用 WPF 层自绘缩放：
`ResizeMode="NoResize"` + `WM_NCHITTEST` 计算边缘（6px）+ `PreviewMouseMove` 调整 `Left/Top/Width/Height`，
并在 `WM_SIZE` / `WM_WINDOWPOSCHANGED` / `WM_DPICHANGED` 时重新应用透明属性。

### 屏幕亮度：真实背光控制

亮度滑杆控制的是**笔记本屏幕背光**，与 UI 无关：

1. 优先 `dxva2.dll` 的 Monitor Configuration API（`GetMonitorBrightness` / `SetMonitorBrightness`）
2. 失败退回 WMI `root\WMI` 的 `WmiMonitorBrightnessMethods.WmiSetBrightness`
3. 都不支持 → **滑杆禁用并显示"不支持"**，绝不假装调节成功

## 已知限制

1. **GPU 仅支持 NVIDIA**。AMD/Intel 需要另外接 `ADL` / `IGCL`，当前未实现，界面会显示"未检测到 NVIDIA 显卡"。
2. **屏幕亮度在本机实测不受支持**：`dxva2` 返回 err=31（无支持亮度控制的显示器），
   WMI 在受限环境下被拒绝访问。真实会话中 WMI 可能可用 —— 程序会自动探测，
   不支持时滑杆禁用并显示原因，不会假装成功。
3. **卡片是半透明磨砂面板**，背景变化时其观感仍会有轻微变化（实测 7/255 亮度）。
   这是玻璃材质的物理特性；若需要绝对稳定，可把卡片改为完全不透明。
4. `DWMSBT_TRANSIENTWINDOW` 需要 Windows 11 22H2 (22621) 以上；更早系统会自动退回 Mica。
5. 进程列表、驱动级传感器、FPS 属于后续阶段。

## 第三方依赖与许可证兼容性

本项目**不包含任何第三方源代码或二进制库**，因此与 GPL-3.0 完全兼容：

| 类别 | 情况 | 许可证影响 |
|---|---|---|
| NuGet 包 | 无（`.csproj` 中无任何 `PackageReference`） | 无 |
| 项目引用 | 无 | 无 |
| vendored 代码 | 无（无 vendor / third_party / lib 目录） | 无 |
| Windows 系统 DLL | `kernel32`、`user32`、`dwmapi`、`powrprof`、`pdh`、`dxva2` | 随 Windows 提供，仅运行时调用，不再分发 |
| `nvml.dll` | NVIDIA 显卡驱动组件 | 由 NVIDIA 驱动安装，本仓库不再分发，仅运行时 P/Invoke 调用；受 NVIDIA 驱动许可约束，与本项目 GPL 授权不冲突 |
| 字体 | Segoe UI / Segoe Fluent Icons | Windows 系统字体，不随仓库分发 |

所有被调用的原生库均通过 P/Invoke 在运行时动态加载，源码中不链接、不打包任何第三方二进制。

## 许可证

本项目采用 **GNU General Public License v3.0（GPL-3.0）** 开源。

- 许可证全文：[LICENSE](LICENSE)
- 官方许可证页面：<https://www.gnu.org/licenses/gpl-3.0.html>

```
HardwareMonitorDashboard — Windows 11 玻璃质感硬件监控仪表盘
Copyright (C) 2026 qwc2009

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
```

GPL-3.0 允许你自由使用、修改和分发本程序，但分发衍生作品时**必须以相同许可证（GPL-3.0）开源**，并保留上述版权声明。若需闭源商业使用，需另行获得版权持有人授权。
