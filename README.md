# CoreFan · 轻量硬件监控与风扇调速

替代华硕奥创中心（Armoury Crate）的极简原生桌面小工具（.NET 8 WPF，仅约 5 MB，无多余后台服务）。

## 功能特点
- **实时硬件监控**：CPU 温度/占用/功耗/频率、GPU 温度/热点/占用/显存/功耗、物理内存占用、主板多路温度与 60 秒实时趋势图。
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
   或者直接运行 `dist\CoreFan.exe`，点击顶部黄色提示条里的「安装 PawnIO 驱动」。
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
