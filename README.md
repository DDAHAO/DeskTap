# DeskTap · 桌面轻控

用安卓手机在局域网里控制 Windows 电脑。手机点一下，电脑那边执行一次，再把结果告诉你。

能做的就这几样：显示桌面、把收起来的窗口恢复回去、调屏幕亮度、改系统音量、进入隐私模式。亮度调的是显示器自己的亮度——内置屏走 WMI，外接屏走 DDC/CI，不是往上盖一层黑纱。

没有云端，没有账号，不上传使用数据。它也不是远程桌面：没有屏幕串流，不能远程动鼠标键盘。手机能发过去的只有上面这几条指令，编译期就写死在白名单里，别的入口不存在。

> **English** — DeskTap lets an Android phone control a Windows PC over your own LAN. One tap shows the desktop, brings hidden windows back, sets a monitor's real brightness (WMI for built-in panels, DDC/CI for external ones), changes the system volume, or turns on privacy mode. The action runs on the PC and reports back. No cloud, no account, no telemetry, no screen streaming, no remote keyboard. Pairing is a one-time QR code, and every request is HMAC-signed over HTTPS with certificate pinning. The UI is Chinese only.

<p align="center">
  <img src="docs/images/android-home.png" width="300" alt="安卓端主页">
  &nbsp;&nbsp;&nbsp;
  <img src="docs/images/windows-overview.png" width="620" alt="Windows 控制台">
</p>

| | |
|---|---|
| 版本 | v1.2.0（Android `versionCode 8` / Windows `1.2.0`） |
| 平台 | Android 8.0+（`minSdk 26`）· Windows 10 19045+ / Windows 11 |
| 技术栈 | Kotlin + Compose + Glance ／ C# + .NET 10 + WPF |
| 网络 | 只在局域网内，不依赖公网 |
| 许可 | [MIT](LICENSE) |

## 功能

### 显示桌面 / 恢复窗口

三条独立的指令：最小化全部窗口、恢复被隐藏的窗口、恢复全部现场。不杀进程，不关程序，尽量保住你原来的窗口布局。

### 显示器亮度

- 内置屏走 WMI，外接屏走 DDC/CI，都是真实硬件亮度。
- 多屏可以单独调，也可以一起调。动手之前先把原始亮度读出来存好，恢复的时候按记录回填。
- 软件调暗（盖一层覆盖层）和硬件亮度是两回事，协议字段和界面上都分开，不会互相冒充。

<p align="center"><img src="docs/images/windows-displays.png" width="620" alt="显示器页"></p>

### 系统音量

走 Windows Core Audio，控制的是当前默认的多媒体输出设备。静音和音量数值分开存，互不覆盖；「最低音量」和隐私模式联动静音都会先记下原始值再动手，之后能精确恢复。

<p align="center"><img src="docs/images/android-audio.png" width="300" alt="音量控制"></p>

### 隐私模式

一次操作做完：显示桌面、所有屏幕降到最低亮度，可以顺手一起静音。退出时按记录把窗口、亮度、音量都恢复回去。

它不是锁屏。它的作用是让屏幕上暂时没有内容，不构成任何访问控制。

### 磁贴与桌面小组件

不打开 APP 也能发指令，下拉快捷磁贴和桌面小组件都支持。小组件可以选「快捷控制」或「音量控制」两种模式，每个实例指向的电脑互相独立。

### 配对

- 电脑端生成一个 5 分钟有效的一次性令牌，窗口里显示二维码（含主机、端口、证书指纹）。
- 手机扫码之后，两边逐字核对证书指纹，再输入 6 位配对码，电脑端确认后才下发 256-bit API Key。
- 一次配对只授权一台电脑。多台电脑的凭据和证书指纹各存各的，撤销一台不影响其他。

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

- 发现：电脑端用 mDNS 在局域网里广播服务和证书指纹，手机端会自动列出可用电脑，也可以手动填 IP。
- 通信：HTTPS，自签证书加指纹 pinning。端点路径是编译期白名单，没有任意命令执行入口。
- 鉴权：每个请求带 `deviceId + 时间戳 + nonce + HMAC-SHA256(apiKey, ...)`，服务端校验防重放。
- 状态：窗口所有权、亮度快照、音量快照分别落盘（DPAPI 加密）。先把账记清楚再动手，恢复成功之后才清记录。

细节在 [ARCHITECTURE.md](ARCHITECTURE.md) 和 [protocol/PROTOCOL.md](protocol/PROTOCOL.md)。

## 快速开始

1. 到 [v1.2.0-rc.8 发布页](https://github.com/DDAHAO/DeskTap/releases/tag/v1.2.0-rc.8) 下载。Windows 压缩包和 APK 都在这一页，不用翻旧版本。同目录的 `SHA256SUMS.txt` 可以拿来校验完整性。

   > APK 这一轮没有重新构建，还是 rc.7 那个包（文件名里也还是 rc.7），只是挪到这一页，方便和 Windows 端一起下载。
2. 解压后运行 `DeskTap.exe`，托盘会出现图标。右键选「配对新设备」，窗口里会显示二维码。
3. 手机装上 APK，打开 APP → 设备页 → 扫码添加电脑 → 核对指纹和配对码 → 配对完成。
4. 回到主页就能一键控制。

详细步骤见 [docs/安装教程.md](docs/安装教程.md)，兼容性和常见问题见 [docs/FAQ.md](docs/FAQ.md)、[docs/兼容性说明.md](docs/兼容性说明.md)。

> 安装包用的是个人自签证书。Windows SmartScreen 可能提示「未知发布者」，安卓第一次安装要允许「安装未知来源应用」。

## 从源码构建

Windows 端（.NET 10 SDK）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-windows.ps1
```

Android 端（JDK 21 + Android SDK，`ANDROID_HOME` 指向 SDK 目录）：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-android.ps1
```

Release 签名要用本地自建密钥，凭据从 `android/keystore/desktap.properties` 读（已经在 `.gitignore` 里，不会进仓库）。没有这个文件时构建出来的 APK 不签名，只能用来开发调试。

构建会在 `bin/obj/build` 里留下几百 MB 缓存，清理脚本见 [docs/DISK_MAINTENANCE.md](docs/DISK_MAINTENANCE.md)。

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

- 这是我自己用的项目，按自己的需求改，别人提的功能不一定接。
- 线上最新是 `v1.2.0-rc.8`，预发布候选，不是完整实机验收过的正式版。Windows 产物由提交 `b35b5a1` 在干净工作树构建，溯源清单标注 **CLEAN**，2026-12-14 上架；Android 端沿用 `v1.2.0-rc.7` 的 APK。
- v1.2.0 的功能在自建环境上跑通了，也过了单元测试和跨端 E2E，但外接屏 DDC/CI 的跨机型差异、USB 声卡热插拔、UAC 提权、多台物理电脑这些实机场景还缺验证。rc.8 的 DDC 写入/读回和亮度滑块修复 2026-12-11 在真机上验过，零句柄、多外接屏和 26 项 GUI 用例还没验。
- 外接屏的 DDC/CI 在 rc.8 之前其实一直没生效。`dxva2.dll` 的 `GetNumberOfPhysicalMonitorsFromHMONITOR` / `GetPhysicalMonitorsFromHMONITOR` 两个入口名大小写写错了（`...FromHMonitor`），P/Invoke 必然抛 `EntryPointNotFoundException`，又被静默吞掉，外接屏恒为 `method=none`。rc.8 修正之后是第一次真正生效。`SetMonitorBrightness` 的写入与读回校验 2026-12-11 在真机外接屏上通过了，零句柄行为和多外接屏仍然待验。
- 只有 Android 客户端，没有 iOS 版，也没有 Web 控制台。
- 界面是中文，暂未国际化。
- 隐私模式只能降低屏幕可见内容，不能替代锁屏或访问控制。

## 参与与反馈

Issues 和 PR 都欢迎。不过这个项目的定位是局域网内、单用户、白名单指令，所以把它改成远程桌面或者公网服务的改动，我不会接。

## 许可

[MIT License](LICENSE)。随便用、随便改、随便再分发，保留版权声明就行。
