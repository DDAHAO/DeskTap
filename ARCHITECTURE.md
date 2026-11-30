# ARCHITECTURE.md — DeskTap 系统架构与技术决策

> 协议细节见 `protocol/PROTOCOL.md`（唯一权威来源），本文记录系统结构与关键技术决策。

## 1. 系统总览

```
┌─────────────────┐        HTTPS(自签证书+指纹校验，逐台独立凭据)        ┌──────────────────────┐
│  Android APP    │ ───────────────────── 局域网 ────────────────────▶ │  Windows 后台程序     │
│  Kotlin/Compose │      mDNS 发现 (_desktap._tcp)                     │  .NET 10 / WPF 托盘  │
│  Glance/Tile    │ ◀────── 指令响应即最新结果（无长连接/无轮询） ──────  │  ASP.NET Core Kestrel│
└────────┬────────┘                                                  └──────────┬───────────┘
         │ 每台电脑一份 apiKey                                                   │ DPAPI 加密存储配对数据
         │ (AndroidKeyStore)  + 每台一个证书 pin                                ▼
         ▼                                            本地状态文件（%LOCALAPPDATA%\DeskTap\）
   多电脑仓库 DataStore                                privacy-state.json / brightness-snapshot.json
   （devices_json 为 1..N 台）                          window-ownership.json / monitor-ids.json / machine-id.txt
```

> 说明（对齐 `protocol/PROTOCOL.md` §2.10 与代码现状）：v1.0.1 起**没有 WebSocket 推送**，
> 服务端 `StatusBroadcaster` 已删除；状态同步的唯一机制是「每条指令的响应携带真实结果」
> + 前台按需一次 `/status` 探测。手机端无常驻服务、无轮询。

## 2. Windows 端架构

```
windows/
├── src/
│   ├── DeskTap.Core/        核心能力库（无 UI 依赖，可单测）
│   │   ├── Desktop/         显示桌面/恢复窗口/切换 + **窗口所有权持久化**（WindowOwnership.cs）
│   │   ├── Monitors/        显示器枚举 + 热插拔 + **稳定身份登记表**（MonitorIdentity.cs）
│   │   ├── Brightness/      WMI(内置屏) + DDC/CI via Monitor Configuration API(dxva2, 外接屏)
│   │   │                    └── SoftwareDimOverlay 可选降级（独立覆盖层窗口，协议中明确标记 method=software）
│   │   ├── Audio/           Core Audio 真实音量（默认多媒体端点 / 回调 / 设备通知 / 恢复事务）
│   │   ├── Privacy/         隐私模式状态机 + 持久化快照
│   │   └── State/           JsonFile（原子写 + .bak 回退 + 删除结果可判定）、StateMigration（显示器 ID 迁移）
│   ├── DeskTap.Server/      局域网服务（无 UI 依赖，可单测）
│   │   ├── HttpApi/         Kestrel + 最小 API 白名单路由
│   │   ├── Auth/            HMAC 请求签名校验 + nonce 防重放
│   │   ├── Pairing/         一次性配对令牌 + 设备授权存储
│   │   ├── Discovery/       最小 mDNS 响应器（UDP 组播 5353，无第三方依赖）
│   │   └── Certs/           自签证书生成 + 指纹计算
│   └── DeskTap.App/         WPF 托盘程序（Shell_NotifyIcon 原生互操作，无第三方 UI 库）
└── tests/DeskTap.Tests/     xUnit 单元测试
```

### 关键决策

| 决策 | 选择 | 理由 |
|---|---|---|
| 显示桌面实现 | `Shell.Application` COM：`MinimizeAll` / `UndoMinimizeALL` / `IShellDispatch4.ToggleDesktop` | 三个指令语义精确分离；`UndoMinimizeALL` 恢复 z-order，尽量保持布局；不杀进程 |
| 外接屏亮度 | Monitor Configuration API（`dxva2.dll`：`GetPhysicalMonitorsFromHMONITOR`→`Get/SetMonitorBrightness`） | Windows 官方 DDC/CI 封装，比裸 I²C 可靠；单显示器失败不阻塞其他显示器 |
| 内置屏亮度 | WMI `WmiMonitorBrightnessMethods`（root/wmi） | 笔记本内置屏标准途径 |
| 显示器身份 | **硬件签名 → 稳定 ID 登记表**（`MonitorSignatures` + `MonitorAliasRegistry`，`Monitors/MonitorIdentity.cs`） | 见 §2.1；GDI 设备名（`\\.\DISPLAY1`）会随热插拔重新分配，绝不能再作为 ID 输入 |
| 亮度写入确认 | 可选能力接口 `IMonitorWriteVerification` 返回 `WriteVerdict{Confirmed/Unverified/Rejected}` | 驱动接受写入 ≠ 真实生效；读回失败必须是「未确认」而不是成功（B-02） |
| 窗口恢复所有权 | 记录落盘 `window-ownership.json`，只存身份不存句柄（`Desktop/WindowOwnership.cs`） | 见 §2.2；Agent 重启后生产恢复入口仍需可用（B-01） |
| 系统音量（V1.2.0） | Core Audio：默认多媒体端点 + `IAudioEndpointVolume` + 音量/设备回调；身份 = `IMMDevice.GetId()` | 不引入第三方音频框架；不模拟按键/外部程序；静音与音量分离；端点切换拒绝跨设备恢复 |
| 音频恢复 | `audio-recovery.json` 单一文件、按端点 ID 归属、写后读回确认 | 与亮度快照完全独立，避免多份快照争用；隐私静音记录 `source=privacy` |
| mDNS | 自研最小响应器（~300 行 UDP 组播） | 避免 Bonjour/Zeroconf 第三方依赖；只支持 `_desktap._tcp` 查询应答 + 主动通告 |
| HTTPS 证书 | 首次运行生成自签证书（RSA 2048），存 `%LOCALAPPDATA%\DeskTap`（DPAPI 保护） | 局域网离线场景；指纹进 mDNS TXT + 二维码，手机端 pin |
| 托盘 | 原生 `Shell_NotifyIcon` P/Invoke | 零第三方依赖 |
| 自动启动 | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | 用户会话内启动，无需管理员，天然避开 Session 0 |
| 状态持久化 | JSON 文件（DPAPI 加密密钥部分） | 轻量；崩溃/重启后可恢复隐私模式快照 |

### 2.1 显示器身份登记表（`DeskTap.Core/Monitors/MonitorIdentity.cs`）

V1.0.2 及以前的显示器 ID 由 `\\.\DISPLAYn|描述|序号` 哈希而来。GDI 设备名在热插拔/桌面重排后会被系统
重新分配（拔掉主屏，第二块屏可能变成 DISPLAY1）→ 同一块物理屏换 ID → 亮度/隐私的原始值快照归属错位
→ 恢复时把 A 屏的原始亮度写给 B 屏（audit-round3 B-02 根因之一）。

V1.1.0 的取值链（`MonitorSignatures`，从最稳定到最弱逐级兜底，`MonitorIdentity.cs:15-19,24-61`）：

1. EDID 序列号 + 厂商码 + 产品码（`edid:…S…`，唯一标识一块物理面板，`MonitorIdentity.cs:64-83`）；
2. EDID 厂商码 + 产品码 + 生产周/年（面板未写序列号时的常见情况，`MonitorIdentity.cs:82-83`）；
3. PnP 设备实例路径归一化（`pnpgdi:…`，`MonitorIdentity.cs:48-50,117-122`）；
4. WMI 实例路径（内置屏，`wmi:…`，`MonitorIdentity.cs:60-61`）；
5. 全部读不到 → 旧的「描述+分辨率」兜底键，并在 `identitySource` 如实标为 `legacy`（诊断可见）。

`MonitorAliasRegistry`（`MonitorIdentity.cs:144-238`）把「硬件签名 → 已签发 ID」持久化到
`monitor-ids.json`：一旦签发即复用；某次枚举读不到 EDID 时按兜底键找回历史 ID（`:187-193`）；
落盘失败只留痕不中断（`:219-237`）。快照同时保存签名，恢复前做归属校验，
签名不符**拒绝回写并保留记录**（`BrightnessService.OwnershipMatches`，
`Brightness/BrightnessService.cs:471-485`；隐私通道同样处理，`Privacy/PrivacyStateMachine.cs:340-355`）。
升级期由 `State/StateMigration.cs` 把旧 ID 记录的待恢复条目改写为新的稳定 ID
（`Server/DeskTapHost.cs:107-115` 启动时执行，旧 ID 解析 `Monitors/MonitorService.cs:73-89`）。

### 2.2 窗口所有权持久化（`DeskTap.Core/Desktop/WindowOwnership.cs` + `ShellDesktopService.cs`）

- `ShellDesktopService` 是「被 DeskTap 改变的窗口」的**唯一所有权人**；记录持久化为
  `window-ownership.json`（`WindowOwnership.cs:26-40`，生产入口必须传数据目录，否则重启即失去恢复能力，
  `ShellDesktopService.cs:59-83`；宿主接线 `DeskTap.Server/DeskTapHost.cs:83-84`）。
- **只存身份不存句柄**：`DurableWindow = pid + 进程启动时刻 + 类名 + 标题 + 来源`
  （`WindowOwnership.cs:8-23`）。句柄跨进程必然失效，恢复时按身份重新解析
  （`ShellDesktopService.cs:341-363`），并用「进程启动时刻」防 pid 复用误操作他人窗口（`:343-344,437-442`）。
- 写入纪律（I-03/I-04）：`show` **先落盘再承认成果**，落盘失败即把结果降级为 `partial_success`
  （`ShellDesktopService.cs:143,152-157`）；重复 `show` 只做合并去重、不清空旧记录（`:374-386`）；
  `restore` 只有「确认不再最小化 / 进程已退出 / 窗口已消失 / 用户已手动还原」才移除记录，
  `Blocked` 一律保留并同步落盘（`:325-334`）；记录清空时**必须真正删除文件**，
  删除失败视为未清除（`:392-398`；`WindowOwnership.cs:74-81`；`State/JsonFile.cs:72-106`）。
- 启动自愈：Agent 重启后若仍有落盘记录，直接走生产恢复入口 `Desktop.Restore()`
  （`DeskTapHost.cs:128-141`），不再依赖「重启后必然为 0 的内存记录」；
  `RestoreAllIconic()` 仅作崩溃兜底，部分失败时不清空仍待恢复的记录（`ShellDesktopService.cs:201-244`）。

## 3. Android 端架构

```
android/app/src/main/java/com/desktap/app/
├── core/
│   ├── protocol/    协议模型 + HMAC 签名器（kotlinx.serialization）
│   ├── net/         OkHttp + 指纹 pin TrustManager（逐请求按设备凭据签名）
│   ├── discovery/   NsdManager mDNS 发现 + 手动 IP
│   ├── security/    AndroidKeyStore AES/GCM 包裹 apiKey 存 DataStore
│   └── store/       **多电脑仓库**（PairedPc 列表 / 默认电脑 / 磁贴与小组件目标 / schema 迁移）
├── control/         控制中心：按 pcId 隔离的运行时状态 + 批量调度 + 结果解释
│                    （v1.2.0 增加 AudioSummary：多目标音量/静音真实聚合）
├── ui/              Compose 界面（Material 3 + 动态配色 + 深浅主题，全中文）
├── widget/          Glance 小组件（每个实例可独立绑定控制目标）
└── tiles/           TileService 快捷磁贴 ×5（显示桌面/恢复窗口/最低亮度/隐私模式/恢复现场，共用一组目标）
```

### 关键决策

| 决策 | 选择 | 理由 |
|---|---|---|
| HTTP 客户端 | OkHttp 4.x（**不使用 WebSocket**，v1.0.1 起无推送通道） | 标准库级依赖；自带连接池，按证书指纹复用客户端实例 |
| JSON | kotlinx.serialization | 无反射、体积小、Kotlin 原生 |
| 二维码扫码 | CameraX + ZXing core（本地解码） | 无 Google Play Services 依赖，纯离线 |
| mDNS | NsdManager（平台 API） | 无第三方依赖；Android 8+ 可用 |
| 密钥存储 | AndroidKeyStore AES-GCM 包裹 apiKey → DataStore | 系统级硬件保护 |
| DI | 手工构造 | 项目规模小，避免框架负担 |
| minSdk | 26 | TileService 稳定可用；覆盖主流设备 |

### 3.1 多电脑层（V1.1.0）

三层结构，全部状态**以 `pcId`（= PC 端 machineId）为唯一键**，不存在「当前唯一电脑」这类全局可变量：

```
core/store/DeviceRepository.kt   身份与凭据：PairedPc(pcId, host, port, fingerprint, apiKeyEncrypted, …)
                                 + 默认电脑 + 磁贴/小组件目标 + schema_version（LegacyMigration.kt 幂等迁移）
core/net/                        传输：HttpCore（按指纹缓存 OkHttpClient；Authorization 逐请求用该设备凭据现算）
                                 PcClient（强类型 DeviceId/ApiKey，端点路径为编译期白名单）
control/ControlCenter.kt         运行时：pcId → DeviceRuntime(link/status/…)；pcId → PcClient 缓存
                                 缓存代次键 = host:port:指纹:apiKey 密文，任一变化即重建（重新配对只影响该台）
control/BatchDispatch.kt         调度：跨电脑并行（上限 4）+ 同电脑 Mutex 串行 + 逐台超时
                                 + 已知离线跳过 + 同指令同目标防连点 + 目标快照固定
control/OperationOutcome.kt      解释：HTTP 200 ≠ 成功；逐端点产出 SUCCESS/PARTIAL/FAILED/NO_OP
```

设计要点（详见 `docs/MULTI_DEVICE_DESIGN.md`）：

- **身份永远是 machineId**：IP 变化只更新 `host/port`（`updateAddress`），不新建重复设备；
  主机名/自定义名可重复，仅作展示（`hostname` 字段用于同名辨识）。
- **凭据不可能串台**：`deviceId` 与 `apiKey` 为不同 value class，唯一入口构造认证头；
  两台电脑即使 `host:port:指纹` 全同，请求头也各自现算（回归 `DeviceIsolationTest.kt:60-85`）。
- **故障隔离**：某台证书校验失败 → 只写它自己的 `DeviceLink.CERT_ERROR`，批量时该台被跳过，
  其余电脑照常执行；被撤销 → `UNAUTHORIZED`（与 `OFFLINE` 语义分开，用户据此知道该重试还是该重新配对）。
- **批量是客户端扇出**：服务端零协调、无批量端点、不知道其他电脑存在；
  离线设备直接跳过，**不排队等上线后自动执行**（隐私/亮度绝不延后生效）。
- **单台精确操作只在详情页**：显示器 ID 是每机本地登记的，跨机不存在「第 N 块屏」的对应关系。

## 4. 安全模型

1. **配对**：电脑端生成 5 分钟一次性令牌 → 二维码（含 `host/port/证书指纹/令牌`）→ 手机扫码调用 `/pair/complete` → 电脑端弹窗确认 → 下发 256-bit apiKey。
2. **请求认证**：每条指令 `Authorization: DeskTap <deviceId>:<ts>:<nonce>:<hmac>`，
   `hmac = HMAC-SHA256(apiKey, deviceId \n timestampMs \n nonceHex \n SHA256Hex(body))`
   （以 `protocol/PROTOCOL.md` §2.2 为准；两端实现见 `android/.../core/protocol/Signer.kt:23-34`
   与 `windows/.../Auth/AuthService.cs:65-69`，跨端逐字节一致由 `ProtocolTest.kt:18` 的共享向量断言）。
   时间窗 ±120s，nonce 缓存去重（≥ 时间窗），防重放。
3. **传输**：TLS 1.2+，手机端仅信任 pin 的证书指纹（来自二维码/mDNS TXT），忽略系统 CA 对该证书的判断。
4. **白名单**：服务端仅注册协议中列出的路由；无任何动态执行入口。
5. **撤销**：电脑端可随时撤销设备；被撤销设备的请求一律 401，并按 `DEVICE_REVOKED` 与
   `UNAUTHORIZED` 区分返回（v1.0.2 起真实实现，`AuthService.cs:94-100`）。
6. **多电脑**：`apiKey` 与证书指纹**逐台独立**（一次配对只授权一台电脑），
   手机对每台各自现算认证头；手机侧 `deviceId` 全局唯一并被各台电脑独立授权。
   身份 = PC 端 `machineId`，与 IP/主机名无关（协议 §6）。

## 5. 状态机

### 隐私模式（Windows 端）

```
Idle ──enter──▶ Entering ──全部成功/部分成功──▶ Active
  ▲                  │失败(可重试)                 │ exit
  │                  ▼                            ▼
  └──────────────── Idle ◀────Exiting──────┘
崩溃恢复：启动时若 privacy-state.json 处于 Active → 自动执行恢复（还原亮度+窗口）
幂等规则：Active 状态下重复 enter/min-brightness 不覆盖原始亮度快照
```

### 显示桌面（Windows 端）

`show_desktop` / `restore_windows` / `toggle_desktop` 三指令独立，`show_desktop` 不使用 toggle 语义，避免「重复点击意外恢复窗口」。

## 6. 性能设计

- 手机端**无常驻服务**：不轮询；小组件/磁贴点击→按需发起 HTTPS 请求（连接复用由 OkHttp 连接池承担，按证书指纹缓存客户端实例，`core/net/HttpCore.kt:30-43`）。
- **状态同步无常驻通道**（v1.0.1 起移除 WebSocket）：每条指令的响应即携带最新真实结果；
  进入主页/设备数变化时做一次受限并行探测（`ControlCenter.refreshAll`，并发 3、单台 2.5s 超时），
  回到前台刷新默认电脑；批量结束后只刷新本批涉及的设备，不做全量轮询（`control/ControlCenter.kt:207-247,339-347`）。
- 多电脑批量：跨电脑并行上限 4 + 同电脑 Mutex 串行 + 逐台 12s 超时；设备数增长不会线性增加线程
  （`control/BatchDispatch.kt:176-236,278-281`）。
- Windows 端空闲 CPU ≈ 0（事件驱动）；内存目标 < 80MB（WPF 基线）。
- 指令响应目标 < 300ms（局域网，不含 DDC/CI 硬件响应）。
