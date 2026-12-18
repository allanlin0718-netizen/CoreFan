# CoreFan · 轻量硬件监控与风扇调速

## AXIS 界面版

新版入口是 **dist/CoreFan.exe**。请完整解压发布包，保留同目录的 DLL 和 JSON。需要 Windows x64 和 .NET 8 桌面运行时。程序沿用原版的管理员权限请求、单实例限制和本地配置。切换版本前请先从托盘退出。

- 「硬件监控」在 CPU、GPU、内存和帧率之间切换，显示最近 60 个采样点及统计值。底部显示温度、内存占用与所选通道转速。传感器缺失时显示空值。
- 「风扇控制」保留六种散热模式与恢复 BIOS 操作。选择「自定义」会直接进入通道编辑页。仅可监控的通道无法启用软件调速。
- 「屏幕录制」集中显示录制选项、保存目录和最近录像，仍支持 Alt + F9。悬浮条、开机启动和最小化到托盘位于「软件设置」。
- 原版独立播放器和悬浮条保留原有外观。新版主界面参考 AXIS 的侧栏、分段选择、浅灰配色和实时图表。

### 构建和检查

上游提交 `5d2a8eb` 发布的是编译后的 Windows 应用。Studio 目录包含从该版本整理的窗口事件代码、新的 WPF 布局、主题和图表。主程序引用根目录的 `CoreFan.dll` 和配套库，继续使用原版监控、风扇、录屏和配置服务。请保留这些构建输入，根目录的 `CoreFan.exe` 仍可启动原版。

在项目根目录使用 .NET 8 SDK 执行以下命令。

```sh
dotnet publish Studio/CoreFan.Studio.csproj -c Release
dotnet run --project Checks
```

发布目录为 `dist`。检查覆盖采样窗口、缺失值、模式及选项映射、恢复 BIOS 入口。可在 macOS 交叉编译，窗口呈现、传感器、风扇、托盘和录屏仍需 Windows 实机验证。

## 功能特点
- **实时硬件监控**：CPU 温度/占用/功耗/频率、GPU 温度/热点/占用/显存/功耗、物理内存占用、主板多路温度与 最近 60 个采样点的趋势图。
- **风扇模式与自定义曲线**：
  - 顶部一键切换：`BIOS 自动` / `静音` / `平衡` / `性能` / `全速` / `自定义`。
  - 支持多风扇通道独立控制、自定义重命名、选择温控来源（`CPU 温度` / `GPU 温度` / `CPU 与 GPU 最高温`）。
  - 交互式曲线编辑器：直接拖拽调节点、双击空白处加点、右键删点；支持固定 PWM 滑块、防抖滞后与平滑变速。
  - **退出安全保护**：退出或关机时自动调用 `SetDefault()` 将所有风扇归还给 BIOS / 显卡默认自动控制。
- **后台与自启**：支持最小化到系统托盘（右键托盘快速切换模式）、支持通过任务计划程序设置开机静默自启（免 UAC 弹窗）。

## 运行前准备
1. **安装 PawnIO 官方签名驱动**（替代老旧 WinRing0，避免 Windows Defender 报毒）：
   以管理员身份打开 PowerShell 运行：
   ```powershell
   winget install -e --id namazso.PawnIO --accept-package-agreements --accept-source-agreements
   ```
   或者直接运行 `dist\CoreFan.exe`，点击顶部提示条中的「安装 PawnIO 驱动」。
2. **启动程序**：直接双击运行 `dist\CoreFan.exe`（会自动请求管理员权限以读取底层传感器并控制主板 PWM）。

## 彻底删除奥创中心（Armoury Crate）
1. 下载并运行华硕官方 [Armoury Crate Uninstall Tool](https://www.asus.com/supportonly/armoury%20crate/helpdesk_download/)（展开全部工具即可看到），运行后重启电脑。
2. 重启后以**管理员身份**打开 PowerShell 运行本项目的深度残余清理脚本：
   ```powershell
   # 默认连同双向 AI 降噪一并清理，保留 DTS 音效
   powershell -ExecutionPolicy Bypass -File "C:\Users\Allan\.gemini\antigravity\scratch\CoreFan\scripts\cleanup-armoury-crate-leftovers.ps1"

   # 若连 DTS 音效也要一起删除，加上 -RemoveDts：
   powershell -ExecutionPolicy Bypass -File "C:\Users\Allan\.gemini\antigravity\scratch\CoreFan\scripts\cleanup-armoury-crate-leftovers.ps1" -RemoveDts
   ```
3. 下次开机按 `Del` 进入华硕主板 BIOS：`Tool` → `ASUS Armoury Crate` → 将 **Download & Install ARMOURY CRATE app** 设为 **Disabled** 并 `F10` 保存，防止 Windows 以后自动重新下载安装奥创。
