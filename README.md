# DeskTap · 桌面轻控

**DeskTap 用安卓手机在局域网内控制 Windows**：显示桌面、恢复窗口、调真实屏幕亮度（内置屏走 WMI，外接屏走 DDC/CI）、改系统音量，或者进入隐私模式。手机点一下，电脑本地执行一次并返回结果。全程无云服务、无账号、无遥测；它只认这几条白名单动作，不做屏幕串流，也不接管键盘鼠标。

> **English** — DeskTap lets an Android phone control Windows over your own LAN. One tap shows the desktop, brings hidden windows back, sets a monitor's real brightness (WMI for built-in panels, DDC/CI for external ones), changes system volume, or switches on a privacy mode. The action runs locally on the PC and returns its result. No cloud, no account, no telemetry. No screen streaming and no remote keyboard either: just HTTPS and mDNS on your local network, one-time QR pairing, HMAC-signed requests and certificate pinning. The UI is in Chinese.

<p align="center">
  <img src="docs/images/android-home.png" width="300" alt="安卓端主页">
  &nbsp;&nbsp;&nbsp;
  <img src="docs/images/windows-overview.png" width="620" alt="Windows 控制台">
</p>

| 项 | 说明 |
|---|---|
| 版本 | v1.2.0（Android `versionCode 8` / Windows `1.2.0`） |
| 平台 | Android 8.0+（`minSdk 26`）· Windows 10 19045+ / Windows 11 |
| 技术栈 | Kotlin + Compose + Glance ／ C# + .NET 10 + WPF |
| 协议 | MIT |
| 网络 | 仅局域网，无公网依赖 |

## 这不是远程桌面

DeskTap 不做屏幕串流，不做远程鼠标键盘，不接管你的电脑。它只把**一组白名单动作**暴露给已配对的手机：按下之后在电脑本地执行一次，然后返回结果。没有「把整个桌面搬到手机上」的能力，也就没有对应的攻击面。

## 功能

### 1. 显示桌面 / 恢复窗口

三条独立指令：最小化全部窗口、恢复被隐藏的窗口、恢复全部现场。不杀进程、不关闭程序，尽量保留原有窗口布局。

### 2. 显示器亮度

- 内置屏走 WMI，外接屏走 DDC/CI，都是**真实硬件亮度**，不是覆盖一层黑纱。
- 多屏可单独调，也可批量调；调之前先读取并持久化原始亮度，恢复时按记录回填。
- 软件调暗（覆盖层）与硬件亮度在协议字段和界面上是明确区分的两种操作，不会互相冒充。

<p align="center"><img src="docs/images/windows-displays.png" width="620" alt="显示器页"></p>

### 3. 系统音量

通过 Windows Core Audio 控制当前的默认多媒体输出设备。静音与音量数值分离，互不覆盖；「最低音量」与隐私联动静音都会先记录原始值再动手，可精确恢复。

<p align="center"><img src="docs/images/android-audio.png" width="300" alt="音量控制"></p>

### 4. 隐私模式

一次操作完成：显示桌面 + 全部屏幕降到最低亮度（可选同时静音）。退出时按记录恢复窗口、亮度与音量。**隐私模式不是锁屏**，它是「让屏幕上没有内容」的一键动作，不构成任何访问控制机制。

### 5. 磁贴与桌面小组件

不打开 APP 也能发指令：下拉快捷磁贴、桌面小组件都支持，组件可选择「快捷控制」或「音量控制」模式，每个实例的目标电脑互相隔离。

### 6. 配对与安全

- 电脑端生成 5 分钟有效的一次性配对令牌 → 二维码（含主机、端口、证书指纹）。
- 手机扫码后，两端**逐字核对证书指纹**并输入 6 位配对码，电脑端确认后才下发 256-bit API Key。
- 一次配对只授权一台电脑；多台电脑的凭据与证书指纹各自独立存储，撤销一台不影响其他。

<p align="center"><img src="docs/images/android-devices.png" width="300" alt="设备页"></p>

## 工作原理

```mermaid
flowchart LR
  A[Android APP<br/>Compose / Glance / Tile] -->|mDNS 发现 + HTTPS| B[Windows 托盘程序<br/>.NET 10 / Kestrel]
  B --> C[桌面与窗口控制<br/>Win32]
  B --> D[亮度<br/>WMI / DDC-CI]
  B --> E[音量<br/>Core Audio]
  B --> F[状态落盘<br/>DPAPI 加密]
```

- **发现**：电脑端通过 mDNS 在局域网广播服务与证书指纹，手机端自动列出可用电脑；也可手动输入 IP。
- **通信**：HTTPS（自签证书 + 指纹 pinning），端点路径为编译期白名单，不存在任意命令执行入口。
- **鉴权**：每个请求携带 `deviceId + 时间戳 + nonce + HMAC-SHA256(apiKey, ...)`，服务端校验防重放。
- **状态**：窗口所有权、亮度快照、音量快照分别落盘（DPAPI 加密），先把账记清楚再动手；恢复成功后才清除记录。

细节见 [ARCHITECTURE.md](ARCHITECTURE.md) 与 [protocol/PROTOCOL.md](protocol/PROTOCOL.md)。

## 快速开始

1. 到 [Releases](https://github.com/DDAHAO/DeskTap/releases/latest) 下载最新的 Windows 压缩包（线上最新为 `DeskTap-v1.2.0-rc.8-win-x64.zip`）。Android 端本轮未重新构建，APK 仍用 [v1.2.0-rc.7](https://github.com/DDAHAO/DeskTap/releases/tag/v1.2.0-rc.7) 的 `DeskTap-v1.2.0-rc.7.apk`。下载后可对照同目录的 `SHA256SUMS.txt` 校验完整性。

   > **v1.2.0-rc.8** 为预发布候选（tag `v1.2.0-rc.8`），Windows 产物由提交 `b35b5a1` 在干净工作树构建、溯源清单标注 **CLEAN**，含亮度滑块回显失同步修复，以及 `dxva2.dll` DDC/CI 入口名大小写修正——外接屏 DDC/CI 通道此前从未真正生效、本次为首次生效；DDC 写入与读回确认、亮度滑块修复已于 2026-12-11 实机验证通过。零句柄/多外接屏与 26 项 GUI 用例仍未验证。
2. 解压并运行 `DeskTap.exe`，托盘出现图标后，右键选择「配对新设备」，窗口会显示二维码。
3. 手机安装 APK，打开 APP → 设备页 → 扫码添加电脑 → 核对指纹与配对码 → 完成配对。
4. 回到主页即可一键控制。

详细步骤见 [docs/安装教程.md](docs/安装教程.md)，兼容性与常见问题见 [docs/FAQ.md](docs/FAQ.md) 与 [docs/兼容性说明.md](docs/兼容性说明.md)。

> 安装包为个人自签证书，Windows SmartScreen 可能提示「未知发布者」，Android 侧首次安装需允许「安装未知来源应用」。

## 从源码构建

Windows 端（.NET 10 SDK）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-windows.ps1
```

Android 端（JDK 21 + Android SDK，`ANDROID_HOME` 指向 SDK 目录）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-android.ps1
```

Release 签名需要本地自建密钥，凭据从 `android/keystore/desktap.properties` 读取（已在 `.gitignore` 中排除，**不会**进入仓库）。没有该文件时构建出的 APK 不签名，只能用于开发调试。

构建过程会在 `bin/obj/build` 里留下数百 MB 缓存，清理脚本见 [docs/DISK_MAINTENANCE.md](docs/DISK_MAINTENANCE.md)。

## 目录结构

```
android/     Android APP（Kotlin · Compose · Glance · TileService）
windows/     Windows 托盘程序（C# · .NET 10 · WPF · Kestrel）
protocol/    通信协议定义（PROTOCOL.md 为唯一权威来源）
docs/        中文用户文档与界面截图
scripts/     构建与清理脚本
tests/       跨端 E2E 脚本与测试记录
```

## 文档

- [安装教程](docs/安装教程.md)
- [常见问题](docs/FAQ.md)
- [兼容性说明](docs/兼容性说明.md)
- [通信协议](protocol/PROTOCOL.md)
- [系统架构](ARCHITECTURE.md)
- [核心不变量](docs/CORE_INVARIANTS.md)
- [多电脑设计](docs/MULTI_DEVICE_DESIGN.md)
- [批量指令语义](docs/BATCH_COMMAND_SEMANTICS.md)
- [音频控制设计](docs/AUDIO_CONTROL_DESIGN.md)
- [更新日志](CHANGELOG.md)
- [开发规范](AGENTS.md)

## 已知限制

- 这是**个人自用项目**，按需维护。线上最新 Release 是 `v1.2.0-rc.8` 预发布候选（Windows 产物由提交 `b35b5a1` 在干净工作树构建，溯源清单标注 **CLEAN**，2026-12-14 上架；Android 端沿用 `v1.2.0-rc.7` 的 APK），不是经过完整实机验收的正式版。v1.2.0 的功能在自建环境上跑通并通过单元测试与跨端 E2E，但外接屏 DDC/CI 跨机型差异、USB 声卡热插拔、UAC 提权、多台物理电脑等实机场景仍需要更多验证；rc.8 的 DDC 写入/读回与亮度滑块修复已于 2026-12-11 实机验证通过，零句柄/多外接屏与 26 项 GUI 用例仍未验证。
- **外接屏 DDC/CI 通道在 rc.8 之前从未真正生效**：`dxva2.dll` 的 `GetNumberOfPhysicalMonitorsFromHMONITOR` / `GetPhysicalMonitorsFromHMONITOR` 两个入口名此前大小写写错（`...FromHMonitor`），P/Invoke 必然抛 `EntryPointNotFoundException` 并被静默吞掉，外接屏恒为 `method=none`。rc.8 修正后为**首次生效**；`SetMonitorBrightness` 写入与读回校验已于 2026-12-11 在真机外接屏上验证通过，零句柄行为与多外接屏场景仍待验证。
- 只有 Android 客户端，没有 iOS 版，也没有 Web 控制台。
- 界面为中文，暂未国际化。
- 隐私模式只能降低屏幕可见内容，**不能替代锁屏或访问控制**。

## 参与与反馈

Issues / PR 都欢迎，但请注意这个项目的定位是「局域网内、单用户、白名单指令」，不会接受把它扩展成远程桌面或公网服务的改动。

## 许可

[MIT License](LICENSE)。欢迎自由使用、修改与再分发，请保留版权声明。
