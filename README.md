# SonicCube Panel

Sonicake **Sonic Cube II** 声卡的 Windows 控制软件，用于替代官方 Sonic Mix 面板。

本项目完全基于逆向分析所得的私有 SysEx 协议独立实现，**不依赖官方 Sonic Mix.exe 或 HTUSBTools.dll，也不引入任何第三方 MIDI 库**(直接封装 WinMM)。

## 项目简介

- 双进程架构:**Tray** 常驻托盘独占 MIDI 设备，**Panel** 按需启动的完整控制面板。
- 两种 MIDI 工作模式(低占用 / 快速连接)，托盘菜单动态切换。
- 完整控制面板：输入通道、回放通道、效果区、总线、电平表、设置页。
- 真实设备协议验证控制台(DeviceConsole)，以及协议、IPC 与 WPF 电平动画回归测试。
- 中英文双语本地化(`zh-CN` / `en-US`)。

## 架构

```
SonicCube.Panel (WPF + 内置 Fluent 主题, 按需启动)
      │  Named Pipe IPC
      ▼
SonicCube.Tray (NativeAOT 原生进程, 长期驻留)
      │  WinMM SysEx
      ▼
Sonic Cube II 设备
```

- **Tray 独占 MIDI**:Panel 不直接持有 MIDI 端口，一切设备操作(读写参数、切效果、开关 48V 等)经 Named Pipe IPC 转交 Tray 执行。
- **Panel 关闭即退出**:不影响 Tray 驻留与设备状态。
- **单实例**:Tray 通过 Win32 Mutex 保证单实例运行。

## 项目结构与功能

| 项目 | 说明 |
|---|---|
| `SonicCube.Protocol/` | 纯协议库：SysEx 帧编解码、命令地址表(`Commands/`)、183 字节分片重组(`Frames/`)、预设/全局状态模型(`Models/PresetState.cs`、`GlobalState.cs`)、数值换算(`ValueMapping.cs`)、15 算法 70 参数效果表(`Models/FxCatalog.cs`)。 |
| `SonicCube.Shared/` | NativeAOT 兼容的 WinMM MIDI 封装(`Midi/WinMM.cs`、`MidiDevice.cs`)、高层会话(`Midi/DeviceSession.cs`，含握手重试、float 参数读回验证)、IPC 消息模型与管道封装(`Ipc/`)。 |
| `SonicCube.Tray/` | NativeAOT 原生托盘进程:Win32 托盘、单实例 Mutex、异步命令协调器 `DeviceCoordinator`、双工作模式 `WorkModeManager`、启动/重连自动动作、Named Pipe IPC 服务端、滚动日志(`Logging/Logger.cs`)、Windows 自启(`Startup/StartupManager.cs`)。 |
| `SonicCube.Panel/` | WPF 完整控制面板(官方内置 Fluent 主题):输入通道 MIC1 / LINE-INST2，回放 USB / OTG，效果区 COMP / GlobalEQ / INST / EQ / HPF / RVB，总线，电平表，设置页。 |
| `SonicCube.Protocol.Tests/` | 协议与 IPC 单元测试(MSTest)。 |
| `SonicCube.Panel.Tests/` | WPF 电平表动画回归测试，覆盖极短帧间隔、平滑速度与峰值保持。 |
| `SonicCube.DeviceConsole/` | 真实设备协议验证控制台(子命令 `enum` / `status` / `efx` / `p48` / `raw`)。 |

托盘菜单提供六个快速开关:**48V / EFX / MONITOR / ONAIR / 总静音 / MONO**。点击后设为与菜单所示相反的状态；未连接时菜单显示的是最后已知状态。

托盘图标是一个旋钮，显示所选通道的发送量或音量(每 10% 一格，准确数值见鼠标悬停提示)。默认显示 MIC 1 发送量，可在设置页的"托盘图标显示"中更换，或改为固定图标。红叉表示该通道已静音；灰色表示设备未连接(低占用模式空闲断开后，仍正常显示最后已知状态)。设备不会上报机身旋钮的转动，因此图标不反映它们。

## MIDI 工作模式

Tray 支持两种工作模式，可在托盘菜单中动态切换:

| | 低占用模式 | 快速连接模式(默认) |
|---|---|---|
| MIDI 连接 | 按需连接 | 保持连接 |
| 空闲释放 | 60s 无操作自动断开(可用 `settings.json` 中的 `idleDisconnectSeconds` 调整，范围 5 秒～1 天) | 不释放 |
| 物理拔插重连 | 不监听；连接失效后，下次操作时重新连接；面板打开但未连接时，约每 2 秒查找一次设备 | 自动重连(含约 2 秒内恢复的短暂掉线) |
| 重连自动动作 | 不可用(设置项置灰) | 可用 |

### 自动动作

- **启动自动动作**:仅 **48V** 与 **EFX** 两项，可独立开关。其中 48V(幻象电源)涉及麦克风硬件安全，需用户在设置中显式授权(`phantomPowerConsent`)才会在启动时自动开启。
- **设备重连自动动作**:独立总开关 `reapplyOnReconnect`(默认开),**仅快速连接模式有效**;低占用模式下设置项置灰但配置保留。无论由谁重新建立连接(后台重连、打开面板或托盘开关)都会执行，但不会改动重连后已被手动操作过的开关；从休眠唤醒或短暂掉线后恢复时，只恢复此前已开启的开关。
- 设备未接受自动动作时最多重试 3 次；期间手动操作该开关、切换工作模式或设备重新连接都会停止重试。

## 协议要点(供维护者参考)

- 传输:WinMM SysEx;帧头 magic 为 `"!%~JUSH"`;负载采用 nibble 编码 + 7bit 长度;大包按 183 字节分片重组。
- 握手流程:`SOFTWARE_STATE` → 整包预设 → 全局状态。

### 已实测的设备行为(重要)

1. **float 参数写入不回确认包**:PHASE / SEND / VOLPOT / FX 参数等写入后设备不回复，必须**发送后主动读回验证**(由 `DeviceCoordinator` 负责)。连续排队的参数(如切换算法)一起写入、只读回一次；拖动途中已被新值取代的值不再读回。
2. **写入与当前值相同可能不回包**:重发相同值不能作为确认手段。未收到确认时先读回，只有值不符才重发。
3. **电平包高频推送**:电平消息(`0x000B0011`)约每 87ms 推送一次，接收端需限频处理，避免 UI/IPC 洪泛。

## 下载与校验

[Releases](https://github.com/cnZary/OpenSonicMix/releases) 提供两种压缩包:`static`(无需安装运行时)与 `net10`(体积小，需 .NET 10 Desktop Runtime)。两种都附带本项目的许可证(`LICENSE.txt`)与所含 .NET 部分的许可证(`THIRD-PARTY-NOTICES.txt`)。

**版本号**:v0.9.0 之后的发布版，程序文件属性中的版本号与发布标签一致；自行构建的程序显示 `0.0.0-local`。

**Windows 的安全提示**:程序没有代码签名证书，首次运行时 Windows 可能显示"Windows 已保护你的电脑"或"未知发布者"。这说明 Windows 无法确认文件来自谁，并不表示发现了问题。请只从上面的页面下载，校验后再点"更多信息 → 仍要运行"。

**校验来源**:v0.8.1 之后的版本附带 GitHub 构建证明，可确认压缩包由本仓库的发布流程构建，且之后未被改动。安装 [GitHub CLI](https://cli.github.com)(2.49 或更高版本)并用 `gh auth login` 登录后，在下载目录运行(换成实际文件名):

```powershell
gh attestation verify OpenSonicMix-v0.9-win-x64-static.zip -R cnZary/OpenSonicMix
```

显示 `Verification succeeded!` 即为通过；若提示 `no attestations found`，请不要运行该文件(v0.8.1 及更早的版本没有构建证明，也会这样提示)。

## 构建与运行

需要 **.NET 10 SDK**。Tray 的 NativeAOT 发布另需 **MSVC 工具链 + Windows SDK**(Visual Studio C++ 工作负载)。

```powershell
# 全部构建 (build all)
dotnet build SonicCubePanel.slnx

# 协议、IPC 与 WPF 电平动画回归测试
dotnet test SonicCubePanel.slnx

# Tray NativeAOT 发布 (native exe, no runtime dependency)
dotnet publish SonicCube.Tray/SonicCube.Tray.csproj -c Release -r win-x64

# Panel 单文件发布 (framework-dependent single file)
dotnet publish SonicCube.Panel/SonicCube.Panel.csproj -c Release -r win-x64
```

### 交互模拟模式

运行 `publish\SonicCube.Panel.exe --simulate` 可预览本地模拟设备；模拟与正式模式各自保持单实例，可以同时打开。
HPF、效果开关、算法参数、推子、静音/独听和重置均会更新模拟状态；设置只在本次预览中保留。
10 路电平使用不同的变化节奏，每 8 秒错峰短暂达到 0 dB，便于观察顶部红色填充和峰值警告。
模拟模式不连接 MIDI 设备，窗口最小化或隐藏时暂停电平推送。

### 真实设备验证(DeviceConsole)

```powershell
dotnet run --project SonicCube.DeviceConsole -- enum       # 枚举 MIDI 端口
dotnet run --project SonicCube.DeviceConsole -- status     # 读取设备状态
dotnet run --project SonicCube.DeviceConsole -- efx on|off # 开关效果
dotnet run --project SonicCube.DeviceConsole -- p48 on|off # 开关 48V
dotnet run --project SonicCube.DeviceConsole -- raw        # 原始收发
```

> **注意**:验证前请先关闭官方 Sonic Mix —— 它会独占 MIDI 输入端口。

### 发布目录约定

最终发布产物置于 `publish/`:

```
publish/
├── SonicCube.Tray.exe    # NativeAOT 原生 exe, 无运行时依赖
└── SonicCube.Panel.exe   # 框架依赖单文件(WPF + 内置 Fluent，内含中英文文案), 需 .NET 10 Desktop Runtime
```

### 运行要求

- `SonicCube.Tray.exe`:原生 exe，无依赖。
- `SonicCube.Panel.exe`:需安装 **.NET 10 Desktop Runtime**(框架依赖发布)。

## 配置与日志

- 配置文件:`%AppData%\SonicCubePanel\settings.json`(无法读取时恢复默认值，原文件备份为同目录下的 `settings.damaged-<修改时间>.json`；仅个别设置为 `null` 时，只有这些设置使用默认值)
- 托盘日志:`%AppData%\SonicCubePanel\logs\tray.log`(滚动，10MB × 5 份)
- 面板崩溃日志:`%AppData%\SonicCubePanel\panel_crash.log`(超过 1MB 后轮换为 `panel_crash.old.log`，仅保留一份旧日志)

## 已知限制 / 不在本期范围

- **固件升级**:未实现，不在本期范围。
- **采样率调整**:未实现，不在本期范围。
- 仅支持 Windows(依赖 WinMM 与 Win32 托盘)。
- Panel 与 Tray 必须同机运行(Named Pipe IPC，不支持远程)。
