# CoreFan · 轻量硬件监控、游戏录屏与风扇调速中心

替代华硕奥创中心（Armoury Crate）与臃肿游戏覆盖层的极简原生桌面工具（`.NET 8 WPF`，总大小仅约 `6.6 MB`，无常驻垃圾服务、零游戏内 DLL 注入）。

## 核心功能

- **无边框一体化双主题界面**
  - 原生 `WindowChrome` 无边框设计，内置清淡低饱和的 **🌙 夜间模式 / ☀ 白天模式** 一键毫秒级切换。
- **全维度实时硬件监控**
  - **CPU 卡**：CPU 温度、频率、功耗、占用率与 60 秒实时趋势图，下方集成**主板温度**与 **NVMe / SATA 硬盘 SMART 温度**（低开销缓存轮询，悬停可看各盘明细）。
  - **GPU 卡**：GPU 核心温度、核心频率、功耗、热点温度（Hot Spot）、占用率与趋势图，下方按**先显存（VRAM）、后内存（RAM）**展示实时频率与容量进度。
  - **零注入实时帧率（FPS）**：基于 Windows 内核 `ETW (Event Tracing for Windows)` 统计前台屏幕帧率与 `1% Low` 帧，不向游戏进程注入任何 DLL，零封号风险、零掉帧。
- **迷你桌面悬浮条（HUD）**
  - 打开主界面时可自由拖拽摆放位置；收起主界面到托盘后自动变为**鼠标穿透模式**。
  - 背景板支持 `0%（全透明）~ 95%` 独立不透明度调节，文字采用独立单层原生矢量渲染（100% 实色、无阴影重影），支持按需开关 `FPS / CPU / GPU / RAM` 指标。
- **NVENC 硬件游戏录屏 + 三音轨封装 + 内置播放器**
  - 支持全局热键 `Alt + F9` 一键开停录屏，可选 `2K (2560×1440)` / `1080p` / `原生 4K` 与 `60 / 30 FPS`，直接调用显卡独立 NVENC 编码芯片。
  - **三音轨实时写入**：同时勾选「系统/游戏声音」与「麦克风」时，单次实时封装标准 `.mp4`（无临时文件、停止即秒存）：
    - `音轨 1`：系统 + 麦克风合音（默认播放音轨，任何播放器直接点开即有完整声音）
    - `音轨 2`：纯电脑 / 游戏声音
    - `音轨 3`：纯麦克风人声（拖入剪映 / PR / 达芬奇可独立拆轨调音或降噪）
  - **自适应剪影画廊与内置播放器**：主界面自动按 `16:9` 比例动态缩放展示最近录像缩略图、时长与体积；点击剪影即可在**内置硬件加速播放器**中直接回放（支持进度拖拽、`空格` 暂停、`←/→` 快进快退、`0.5x~2.0x` 倍速、`F11`/双击全屏）。
- **可折叠风扇调速面板**
  - 底部独立收纳「风扇调速」栏，预设（`默认自动 | 静音 | 平衡 | 性能 | 全速 | 自定义`）支持一键切换，曲线面板平时可折叠隐藏。
  - 同时支持主板 PWM 风扇（基于 `PawnIO`）与 NVIDIA 显卡风扇（基于官方 `NVAPI`，支持单独取消勾选「允许软件调速」以保留显卡原厂 `VBIOS 自动` 低温 0 转停转）。
  - **退出安全保护**：程序退出或系统关机时自动将所有接管风扇恢复为硬件默认自动控制。

## 目录结构

- **根目录（`./`）**：已编译好的 Windows x64 可直接运行程序（双击 `CoreFan.exe` 即可运行，需 Windows 10/11 x64 与 `.NET 8 Desktop Runtime`）。
- **`src/`**：完整的 C# `.NET 8 WPF` 源代码项目（`src/CoreFan.csproj`）。
- **`scripts/`**：华硕奥创中心（Armoury Crate）卸载残余深度清理脚本。

## 运行与构建

### 1. 直接运行
1. **安装 PawnIO 官方微软签名驱动**（用于安全读取底层传感器与控制主板风扇，无 Windows Defender 报毒）：
   ```powershell
   winget install -e --id namazso.PawnIO --accept-package-agreements --accept-source-agreements
   ```
2. 双击根目录下的 **`CoreFan.exe`** 启动（首次管理员启动会自动开启免 UAC 弹窗的开机静默自启，点击右上角 `×` 默认收起到系统托盘，右键托盘图标可彻底退出）。

### 2. 从源码编译
在仓库根目录使用 `.NET 8 SDK` 执行：
```powershell
dotnet publish src/CoreFan.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -o ./dist
```

## 附：彻底清理华硕奥创中心（Armoury Crate）残余
1. 运行华硕官网的 **Armoury Crate Uninstall Tool** 并重启电脑。
2. 以管理员身份运行本仓库附带的清理脚本：
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\cleanup-armoury-crate-leftovers.ps1
   ```
3. 开机按 `Del` 进入主板 BIOS：`Tool` → `ASUS Armoury Crate` → 将 **Download & Install ARMOURY CRATE app** 设为 **Disabled**。
