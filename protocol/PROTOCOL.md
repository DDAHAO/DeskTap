# DeskTap 通信协议 v1

> 本文件是两端通信的**唯一权威定义**。变更必须先改这里，再同步两端实现。

> **v1.0.2 修订记录（2026-11-28，全部为向后兼容的增量字段/语义修正）**：
> 1. `/pair/cert-fp` 方法更正为 GET（实现一贯如此，文档笔误）。
> 2. 新增统一操作结果字段 `outcome`（`success`/`partial_success`/`failed`/`no_op`）。
> 3. `partialFailure` 语义收紧为「存在任一失败项」（此前全部失败时为 false，构成虚假成功）。
> 4. `/privacy enter` 未达到 active 时返回失败信封（HTTP 500 + `PRIVACY_ENTER_FAILED`）。
> 5. `/status` 新增 `pendingRestore`（待恢复窗口数/亮度可恢复），支撑独立恢复入口。
> 6. `DEVICE_REVOKED` 错误码真实实现（撤销后该 deviceId 请求返回 401 + `DEVICE_REVOKED`）。
> 7. 错误码表补齐 `PAIRING_RATE_LIMITED`；新增 `NETWORK_BOUNDARY`（服务端拒绝非私有网段来源）。
> 8. §5 版本检查真实实现：客户端校验 `protocol` 字段，不一致时提示。
> 兼容规则：旧客户端忽略新增字段不受影响；`partialFailure` 语义变化与 enter 失败信封要求客户端同步更新。

> **v1.2.0 修订记录（系统音量控制，全部为向后兼容的增量字段；协议版本仍为 `1`）**：
> 1. `/status` 响应新增可选 `audio`：当前默认多媒体输出端点 ID、名称、音量、静音、可用性、读回确认与待恢复标记。
> 2. `/status.pendingRestore` 新增可选 `audio`：是否存在待恢复的系统音量记录。
> 3. 新增 §2.11 `POST /audio`：查询 / 设置 / 静音 / 取消静音 / 最低音量 / 恢复原始音量。
> 4. 音频结果沿用 `outcome` 四态；`verified=false` 表示已下发但未能读回确认，不得呈现为已确认成功。
> 5. 音频恢复记录以**端点稳定 ID** 为归属键；默认设备切换后不得把旧设备的原始值应用到新设备（记录保留可重试）。
> 6. 隐私模式可配置「同时静音系统音频」；`/privacy` 响应新增可选 `audio`，音频失败不得掩盖窗口/亮度结果。
>
> 兼容规则：旧客户端忽略 `audio` 字段，功能不变；新客户端连接旧 Agent 时 `audio` 缺失，
> 必须显示「电脑端版本不支持音量控制」，**不得**把该电脑标记为离线。
>
> **v1.2.0-rc.2 修订记录（音频专项缺陷修复，全部为向后兼容的增量字段/语义收紧；协议版本仍为 `1`）**：
> 1. `/status.audio` 与 `/audio` 响应新增可选 `store_fault`（string）：恢复记录存储异常说明
>    （文件损坏 / 无法读取 / 版本不兼容 / 备份不可信）。非 null 时 `minimum`、隐私联动静音与 `restore`
>    会被电脑端拒绝（`success=false`、`outcome="failed"`），客户端必须向用户提示异常并引导电脑端人工处置；
>    **不得**把存储异常解释为「无记录」后继续执行可逆操作。普通 `set`/`mute`/`unmute` 不受影响，也不触碰恢复记录。
> 2. `restore` 语义收紧：无论写入是否完全成功，响应 `volume`/`muted` 必须反映**操作结束时真实读回**的系统值；
>    读回失败或默认端点已变化时返回 null（未知），不得沿用操作前缓存或请求目标值。
> 3. `restore` 写入顺序安全约束（服务端实现要求，客户端无需感知）：目标为静音时先确认静音再恢复音量；
>    目标为未静音且需要改变音量时，先以静音作为过渡保护，设置并确认音量后再取消静音；
>    中间步骤失败立即中止，不得产生「未静音 + 高音量」的瞬态输出窗口。
> 4. 能力识别语义明确化：`audio` 字段缺失 = **不支持**（旧 Agent）；`audio.available=false` = 支持但设备当前不可用；
>    `/status` 尚未取得 = 能力暂时未知。三者必须分别呈现，批量控制对不支持的电脑明确标记并跳过，不发送音频请求。
>
> 兼容规则：`store_fault` 为可选增量字段，旧客户端忽略不受影响；新客户端连接旧 Agent 时该字段必然缺失（按正常处理）。
>
> **v1.1.0 修订记录（多电脑支持，全部为向后兼容的增量字段；协议版本仍为 `1`）**：
> 1. `/pair/cert-fp` 响应新增可选 `hostname`、`agent_version`。
> 2. `/pair/complete` 响应新增可选 `hostname`、`protocol`。
> 3. `/status` 响应新增可选 `hostname`、`agent_id`、`agent_version`。
> 4. `/desktop` 响应新增可选 `pending`；**部分成功不再返回 HTTP 500**，改为 200 + `outcome="partial_success"` + `pending`（见 §2.7）。
> 5. `/desktop` 硬失败新增错误码 `DESKTOP_ACTION_FAILED`（HTTP 500，见 §3）。
> 6. `/brightness` 的 `results[]` 新增 `verified`：**读回未确认 ≠ 已确认成功**（见 §2.8.2）。
> 7. `/privacy enter` 响应新增 `desktop_fully_hidden`；`/privacy exit` 响应新增 `windows_pending`（见 §2.9）。
> 8. 新增 §6「多电脑」：设备身份 = `machineId`、地址可变、凭据逐台独立、批量为客户端并行扇出（服务端无批量协调接口）。
>
> 兼容规则：以上均为增量字段。旧客户端（v1.0.x）解析时忽略未知字段，行为不变，
> 但看不到「未确认 / 未完全遮蔽 / 待恢复数量」这些更精确的语义，仍按 v1.0.2 的 `outcome`/`partialFailure` 判定；
> 新客户端连接旧服务端时，缺失的可选字段一律按默认值处理（`verified=true`、`pending`/`windows_pending` 缺失时不臆测数量、
> `desktop_fully_hidden` 缺失时不参与判定）。服务端行为不因客户端版本而改变。

## 0. 术语

- **PC**：DeskTap Windows 后台程序（服务端）。
- **Phone**：DeskTap Android APP（客户端）。
- **一次指令**：Phone → PC 的单个 HTTPS 请求。

## 1. 传输与发现

### 1.1 端口与传输

- PC 监听 HTTPS，默认端口 `48317`（可在托盘设置中修改）。
- 仅绑定本机所有网卡 IPv4，Windows 防火墙规则 `remoteip=localsubnet`。
- TLS 1.2+，自签证书（RSA 2048，首次运行生成，存 `%LOCALAPPDATA%\DeskTap\`）。
- Phone 通过**证书指纹 pin** 建立信任：仅信任与指纹匹配的证书，不校验系统 CA 链。

### 1.2 mDNS 发现

- 服务类型：`_desktap._tcp.local.`
- TXT 记录：

| 键 | 说明 |
|---|---|
| `v` | 协议版本，`1` |
| `id` | PC 稳定标识（GUID，首次运行生成） |
| `name` | 电脑显示名（计算机名） |
| `fp` | TLS 证书 SHA-256 指纹，64 位小写 hex |
| `os` | 固定 `windows` |

### 1.3 二维码配对串

```
desktap://pair?v=1&id=<machineId>&name=<machineName>&host=<ip>&port=<port>&fp=<certFingerprintHex>&token=<oneTimeToken>&exp=<unix秒>
```

- `token`：一次性配对令牌，32 字节随机数 hex；**有效期 300 秒，单次使用**。
- Phone 扫码后凭 token 调 `/api/v1/pair/complete`；PC 端弹出确认窗，用户点击「允许」后才完成配对（60 秒未确认自动失败）。

## 2. HTTP API

### 2.1 通用约定

- 基址：`https://<host>:<port>/api/v1`
- 请求体与响应体均为 UTF-8 JSON。
- 成功响应：

```json
{ "ok": true, "data": { } }
```

- 失败响应：

```json
{ "ok": false, "error": { "code": "UNAUTHORIZED", "message": "设备未授权", "detail": null } }
```

### 2.2 认证头（除配对接口外必须携带）

```
Authorization: DeskTap <deviceId>:<timestampMs>:<nonceHex>:<signatureHex>
```

- `deviceId`：Phone 首次配对时自生成的 UUID（存本地）。
- `timestampMs`：Unix 毫秒；PC 校验 ±120 秒时钟窗。
- `nonceHex`：16 字节随机数 hex；PC 缓存 300 秒内见过的 nonce，重复即拒绝。
- `signatureHex`：`HMAC-SHA256(apiKey, deviceId + "\n" + timestampMs + "\n" + nonceHex + "\n" + SHA256Hex(body))`；body 为空时对空字符串取哈希。GET 请求 body 视为空。
- `apiKey`：256-bit 随机数 hex，配对成功后下发，**仅存两端本地安全存储**。

### 2.3 路由一览

| 方法 | 路径 | 认证 | 说明 |
|---|---|---|---|
| GET | `/pair/cert-fp` | 无 | 返回证书指纹与 PC 信息（配对前核对用） |
| POST | `/pair/complete` | 无（凭 oneTimeToken） | 完成配对，换长期 apiKey |
| GET | `/status` | ✅ | PC 概览：显示器列表、亮度、隐私模式状态、音频状态 |
| POST | `/desktop` | ✅ | 显示桌面 / 恢复窗口 / 切换 |
| POST | `/brightness` | ✅ | 亮度查询/设置/最低/恢复 |
| POST | `/audio` | ✅ | 系统音量查询/设置/静音/最低/恢复（v1.2.0） |
| POST | `/privacy` | ✅ | 隐私模式进入/退出 |
白名单以上路由，服务器不存在其他任何入口。

### 2.4 GET `/pair/cert-fp`

请求：无 body（匿名）。

响应：

```json
{ "ok": true, "data": { "v": 1, "id": "3f9a…", "name": "STUDIO-PC", "fp": "a1b2c3…64位hex", "os": "windows", "paired": false, "hostname": "STUDIO-PC", "agent_version": "1.1.0+<commit>" } }
```

- `hostname`（v1.1.0 新增，可选）：电脑**主机名**。`name` 是用户可自定义的设备名，多台电脑取同一个名字时
  手机侧靠 `hostname` + 地址区分（`Dtos.cs` `CertFpResponse`）。
- `agent_version`（v1.1.0 新增，可选）：Agent 版本（含构建提交号），配对前即可提示版本不兼容。

用途：手动输入 IP 连接时，Phone 拉取指纹供用户与 PC 托盘界面显示的指纹核对（或直接信任）。

### 2.5 POST `/pair/complete`

请求（`Content-Type: application/json`）：

```json
{ "token": "<oneTimeToken>", "deviceId": "uuid-v4", "deviceName": "Pixel 8" }
```

- 凭证二选一：`token`（扫码获得）或 `code`（PC 配对窗口显示的 6 位数字配对码，用于无法扫码的手动场景）。
- `code` 由令牌经 HMAC-SHA256 派生（非令牌本身），与令牌同生命周期、同样一次性使用。
- 请求示例（手动配对）：`{ "code": "304592", "deviceId": "…", "deviceName": "…" }`

流程：token 校验（存在/未过期/未使用）→ PC 端弹确认窗 → 通过后：

```json
{ "ok": true, "data": { "apiKey": "<64位hex>", "pcName": "STUDIO-PC", "pcId": "3f9a…", "hostname": "STUDIO-PC", "protocol": 1 } }
```

- `pcId`（即 §1.2 TXT 中的 `id`）是这台电脑的**稳定身份**：首次运行生成的 GUID，落盘持久化。
  手机侧的多电脑记录一律以它为键，**绝不**用 IP 或主机名充当身份（见 §6）。
- `hostname` / `protocol`（v1.1.0 新增，可选）：电脑主机名与协议版本，供手机侧展示与兼容性提示。

失败：`PAIRING_TOKEN_INVALID` / `PAIRING_TOKEN_EXPIRED` / `PAIRING_TOKEN_USED` / `PAIRING_RATE_LIMITED` / `PAIRING_DENIED`（用户拒绝或超时）。

### 2.6 GET `/status`

响应：

```json
{
  "ok": true,
  "data": {
    "pcName": "STUDIO-PC",
    "pcId": "3f9a…",
    "protocol": 1,
    "privacy": { "state": "idle", "enteredAt": null },
    "pendingRestore": { "windows": 2, "brightness": true, "audio": false },
    "audio": {
      "endpoint_id": "{0.0.0.00000000}.{a1b2…}",
      "endpoint_name": "扬声器 (Realtek(R) Audio)",
      "volume": 65,
      "muted": false,
      "available": true,
      "verified": true,
      "pending_restore": false
    },
    "monitors": [
      {
        "id": "MON\\DELA0D9…",
        "name": "DELL U2723QE",
        "internal": false,
        "primary": true,
        "brightness": { "current": 45, "min": 0, "max": 100, "supported": true, "method": "ddc" }
      },
      {
        "id": "MON\\INTC10B2…",
        "name": "内置显示器",
        "internal": true,
        "primary": false,
        "brightness": { "current": 70, "min": 0, "max": 100, "supported": true, "method": "wmi" }
      }
    ],
    "hostname": "STUDIO-PC",
    "agent_id": "3f9a…",
    "agent_version": "1.1.0+<commit>"
  }
}
```

- `brightness.method` 取值：`ddc`（外接 DDC/CI）、`wmi`（内置 WMI）、`software`（仅软件调暗降级）、`none`（不支持）。`supported=false` 时 UI 必须明确提示「此显示器不支持硬件亮度调节」。
- `pendingRestore`（v1.0.2 新增）：`windows` = 仍待恢复的窗口数（DeskTap 最小化且尚未恢复）；`brightness` = 是否存在可执行的原始亮度恢复记录。二者任一非零/为 true 时，客户端必须持续展示恢复提示与恢复入口，直到恢复成功或用户明确处理。
  `audio`（v1.2.0 新增，可选，缺省 false）：是否存在待恢复的系统音量记录。为 true 时同样必须提供恢复入口。
- `audio`（v1.2.0 新增，可选）：**当前默认多媒体（eMultimedia）输出端点**的状态，控制通信角色（eCommunications）以外的设备。
  - `endpoint_id`：Windows Core Audio 端点稳定 ID（`IMMDevice.GetId`），是音频身份与恢复记录归属的唯一键；
    **不得**用设备名称作为身份（同名设备可同时存在）。
  - `endpoint_name`：端点友好名称（仅展示）。`volume` 为 0–100 的整数主音量；`muted` 为独立静音位。
    `volume=0` 与 `muted=true` 是两种不同状态，客户端必须分别呈现。
  - `available`：端点当前是否可用（插拔/蓝牙断开/音频服务不可用时为 false）。
  - `verified`：本次读取是否成功（`false` 时 `volume` 必须为 null，不得沿用旧值）。
  - `store_fault`（v1.2.0-rc.2 新增，可选）：恢复记录存储异常说明。非 null 表示 `audio-recovery.json`
    损坏/无法读取/版本不兼容/备份不可信，此时最低音量与隐私静音被拒绝；客户端必须提示用户并引导电脑端人工处置。
    缺失或 null = 存储正常。
  - 字段整体缺失 = 该 Agent 版本不支持音量控制；客户端显示「不支持」而非离线。
- `hostname` / `agent_id` / `agent_version`（v1.1.0 新增，可选）：
  `hostname` = 电脑主机名（与用户自定义 `pcName` 区分，多台同名时用于辨识）；
  `agent_id` = Agent 稳定实例身份，**取值等于 `pcId`**（显式字段，便于展示与排障，不引入第二身份）；
  `agent_version` = Agent 版本（含构建提交号），用于兼容性提示与发布溯源。
- `monitors[].id` 由**显示器硬件签名**（EDID 序列号 / PnP 实例 / WMI 实例）签发，跨热插拔、跨重启稳定；
  同一台电脑的两块屏 ID 互不相同且与其他电脑的 ID 无对应关系（不得跨电脑推断「第 N 块屏」）。

### 2.7 POST `/desktop`

请求：

```json
{ "action": "show" | "restore" | "toggle" }
```

- `show`：显示桌面。仅最小化**当时真实可见**的应用窗口并记录为「由 DeskTap 改变」；若桌面已处于显示状态（无可见应用窗口），为 `no_op`，不重复执行、不破坏已有待恢复记录。
- `restore`：恢复 DeskTap 管理的待恢复窗口记录（逐窗口校验身份后还原）。恢复失败的窗口保留在待恢复记录中可重试；用户已手动还原/已关闭的窗口记录自动协调移除；无待恢复记录时为 `no_op`。
- `toggle`：切换桌面状态（等价任务栏 Show Desktop 按钮）。

响应（v1.0.2 新增 `outcome`，v1.1.0 新增 `pending`）：

```json
{ "ok": true, "data": { "action": "show", "success": true, "desktopVisible": true, "outcome": "success", "pending": 0 } }
```

> 值为 null 的可选字段不会出现在响应中（序列化按 `WhenWritingNull` 省略），客户端必须按可缺省字段处理。

```json
{ "ok": true, "data": { "action": "restore", "success": false, "desktopVisible": false, "outcome": "partial_success", "pending": 2, "message": "2 个窗口未能恢复（无响应或还原未生效），记录已保留可重试：记事本、浏览器" } }
```

- `outcome` 语义见 §2.8.1。`restore` 恢复不完整时 `success=false`、`outcome="failed"` 或 `"partial_success"`，失败窗口保留可重试。
- **`pending`（v1.1.0）**：本次操作结束后**仍待恢复的窗口数**。客户端据此判定「记录已保留、可再次执行」，
  不再依赖错误文本匹配。
- **部分成功必须走 200（v1.1.0 规则变更）**：
  `outcome="partial_success"` 时返回 **HTTP 200 + `ok=true`**（即使 `success=false`），
  携带 `pending` 与可读 `message`；**只有硬失败**（`success=false` 且 `outcome != "partial_success"`）
  才返回 HTTP 500 + `DESKTOP_ACTION_FAILED`。
  理由：部分完成是「有成果 + 仍有事要做」，用 500 会把可重试的部分成功抹平成彻底失败，
  并让客户端无法区分两者。
- `message` 的可得性按动作有差别：`show` 部分成功时 `success=true` 且 `message` 可为 null（客户端按 `pending` 生成文案）；
  `restore` 部分成功时 `success=false` 且 `message` 携带电脑端真实原因。
- `success` 布尔按动作语义区分（跨端一致）：`show`/`toggle` 表示「目标已尽力达成且无硬失败」；
  `restore*` 仅在全部记录核对完成时为 true（部分未恢复即 false）。

### 2.8 POST `/brightness`

请求（按 `action` 分派）：

```json
// 查询（响应同 /status.monitors）
{ "action": "get" }

// 设置：target 为 "all" 或单个 monitor id；value 取 0-100
{ "action": "set", "target": "all", "value": 30 }
{ "action": "set", "target": "MON\\DELA0D9…", "value": 80 }

// 最低亮度：全部支持控制的显示器降至硬件允许最低值
{ "action": "minimum" }

// 恢复到 minimum 执行前的原始亮度
{ "action": "restore" }
```

响应：

```json
{
  "ok": true,
  "data": {
    "results": [
      { "id": "MON\\DELA0D9…", "name": "DELL U2723QE", "success": true, "verified": true, "current": 5, "method": "ddc", "previous": 45 },
      { "id": "MON\\INTC10B2…", "name": "内置显示器", "success": true, "verified": false, "current": null, "method": "wmi", "previous": 70, "message": "已下发但未能读回确认（不报告为已确认成功）" },
      { "id": "MON\\HDMI0", "name": "老显示器", "success": false, "method": "none", "message": "显示器不支持硬件亮度调节" }
    ],
    "partialFailure": true,
    "originalSaved": true,
    "restoreAvailable": true,
    "outcome": "partial_success"
  }
}
```

#### 2.8.1 统一操作结果 `outcome`（v1.0.2）

| 取值 | 语义 |
|---|---|
| `success` | 全部目标操作成功**且全部读回确认**（v1.1.0 收紧，见 §2.8.2） |
| `partial_success` | 部分目标操作成功，或存在「已下发但未能读回确认」的项（`results` 逐项可查） |
| `failed` | 目标操作失败（无成功项，或关键步骤失败） |
| `no_op` | 目标状态已满足，无需执行（幂等命中） |

- **`partialFailure` 语义（v1.0.2 收紧）**：`results` 中存在**任一**失败项即为 `true`（此前「全部失败」时错误地为 false，构成虚假成功）。
- 单台显示器失败不阻塞其他显示器；失败项 `success=false` 并带 `message`。
- **先记录后修改**：`minimum` 对读取不到原始亮度的显示器**拒绝硬件调暗**（该项 `success=false`，`message="无法读取原始亮度，已拒绝调暗以保护恢复能力"`）；快照持久化失败时中止全部硬件写入。
- `minimum` 幂等规则：已有有效原始亮度记录时**不覆盖**（`originalSaved=false` 表示本次无需保存）。
- 不支持硬件亮度的显示器：`success=false`，`message="显示器不支持硬件亮度调节"`。仅在用户于 PC 端显式开启「软件调暗降级」时，才可能返回 `method="software"` 且 `message` 注明为软件效果。
- 客户端（Android UI / 磁贴 / 小组件）必须逐项检查 `outcome`/`results`，不得仅凭 HTTP 200 判定操作成功。

#### 2.8.2 `verified` —— 写入确认（v1.1.0 新增）

- `results[].verified`（布尔，缺省视为 `true` 以兼容旧服务端）表示**写入后是否经真实读回核对一致**。
- 四种真实情形：
  | 情形 | `success` | `verified` | `current` | `outcome` |
  |---|---|---|---|---|
  | 驱动接受且读回一致 | `true` | `true` | 目标值 | `success` |
  | 驱动接受但读回失败/无法判定 | `true` | **`false`** | **null**（不得谎报生效值） | `partial_success` |
  | 写入被拒绝（含读回明确不符） | `false` | `false` | null | 有成功项则 `partial_success`，全失败 `failed` |
  | 硬件不支持调节（**未发生写入**） | `false` | 缺省 `true`（该字段不适用） | null | 同上 |
- 因此客户端判定顺序必须是**先看 `success`，再看 `verified`**：
  `success=false` 无论 `verified` 为何都是失败；`success=true && verified=false` 是「已下发未确认」，
  只能按部分完成呈现。
- 计算规则：结果为空 → `no_op`；全部失败 → `failed`；全部「成功且已确认」→ `success`；
  其余（含未确认项）→ `partial_success`。
- 客户端**不得**把 `verified=false` 的项呈现为「已确认成功」；必须与失败项一起进入「部分完成」语义并提示可重试。
- 恢复原始亮度时同样适用：未确认的恢复**保留记录**，显示器重新上线后可再次 `restore` 重试。

### 2.9 POST `/privacy`

请求：

```json
{ "action": "enter" | "exit" }
```

`enter`：PC 端组合执行 —— 1) 检查并吸收残留的原始亮度记录（含离线显示器）→ 2) 逐台读取并持久化原始亮度快照 → 3) 显示桌面 → 4) 全部显示器降至最低亮度 → 5) 返回结果。
v1.2.0 起，若电脑端设置「隐私模式同时静音」已开启，还会在**持久化原始音量/静音状态之后**把系统静音；
该设置逐台电脑独立、默认关闭，旧版行为保持不变。

响应（成功进入 active）：

```json
{
  "ok": true,
  "data": {
    "state": "active",
    "brightnessSaved": true,
    "desktopShown": true,
    "desktopFullyHidden": true,
    "results": [ { "id": "…", "success": true, "verified": true, "current": 5, "method": "ddc" } ],
    "partialFailure": false,
    "outcome": "success",
    "audio": {
      "endpoint_id": "{0.0.0.00000000}.{a1b2…}",
      "endpoint_name": "扬声器 (Realtek(R) Audio)",
      "available": true, "success": true, "verified": true,
      "volume": 65, "muted": true, "original_saved": true,
      "restore_available": true, "outcome": "success"
    }
  }
}
```

- `audio`（v1.2.0 新增，可选）：仅当该电脑启用「隐私模式同时静音」且尝试执行时出现。
  音频失败**不得**掩盖窗口/亮度的真实结果：`state` 仍按真实窗口与亮度判定，
  `outcome` 在有音频失败/未确认时降级为 `partial_success`，并在 `audio.message` 给出原因。

- `desktopShown` = 「显示桌面指令已执行」；`desktopFullyHidden`（v1.1.0 新增）= 「执行后**确实**看不到应用窗口」
  （来自真实窗口枚举）。两者必须分开，避免把部分成功当成完整的隐私效果。
  `desktopFullyHidden=false` 时客户端必须提示「仍有窗口未被隐藏（桌面未完全遮蔽）」，并按部分完成呈现。

**失败响应（v1.0.2）**：`enter` 未达到 `active`（如显示桌面失败回滚）时，返回失败信封：

```json
{ "ok": false, "error": { "code": "PRIVACY_ENTER_FAILED", "message": "隐私模式未能开启（显示桌面失败，已回滚）" } }
```

HTTP 状态 500。客户端不得把 HTTP 200 直接解释为「隐私模式已开启」——必须检查 `state` 与 `outcome`。

`exit`：恢复现场 = 恢复亮度 + 恢复 DeskTap 管理的窗口（v1.0.2 明确语义：**退出隐私模式即恢复 DeskTap 管理的有效窗口与亮度**，而非仅撤销最后一次 enter 操作）。

```json
{ "ok": true, "data": { "state": "idle", "brightnessRestored": true, "windowsRestored": true, "windowsPending": 0, "results": [ … ], "outcome": "success", "audio": { "…": "结构同 /audio 响应" } } }
```

- `audio`（v1.2.0 新增，可选）：仅当本次隐私会话曾由 DeskTap 静音时出现。
  恢复规则：原始 `volume=65, muted=true` 时退出后必须仍是 65% 且静音；
  `muted=false` 时恢复为未静音。恢复未读回确认时保留记录，客户端提供独立重试入口。

- `windowsPending`（v1.1.0 新增，整数，缺省视为 0）：退出隐私模式后**仍待恢复的窗口数**。
  大于 0 时窗口记录已持久化，用户可通过「恢复窗口」/「恢复现场」单独重试；
  客户端必须写明数量并保留重试入口，**不得**虚报「已恢复现场」。

- 幂等：`enter` 时若已 `active`，直接返回当前状态，**不覆盖快照**（`brightnessSaved=false`）。
- `enter` 前置检查：存在残留持久化状态（上次异常退出遗留 active/pending 记录）时，必须吸收其原始亮度值为真值，**不得把当前（已调暗）亮度当作新的原始值**。
- `exit` 时若非 `active` 且无待恢复记录：`outcome="no_op"`（幂等）。
- `exit` 恢复不完整（部分显示器写入失败/窗口未恢复）：`windowsRestored=false` 或对应 `results` 项 `success=false`，待恢复记录保留可重试，`outcome="failed"` 或 `"partial_success"`。
- `exit` 过程异常时保留持久化 active 状态（可重试），**不得**虚报已恢复。
- PC 进程崩溃或重启后启动时发现快照处于 `active` → 自动恢复亮度与窗口（状态机自愈；窗口恢复不依赖亮度快照数量）。
- 隐私模式**不是锁屏**，不提供安全访问控制；UI 文案须注明。

### 2.10 状态同步（v1.0.1 起无 WebSocket）

> **协议变更记录（2026-11-28，第二轮审计修复）**：移除原 §2.10 WebSocket 推送章节。
> 该功能两端均从未实现（服务端返回 400、客户端无 WS 代码），属于"文档先行却未兑现"的
> 一致性缺陷（审计 P2-03）。协议不再声称实时推送。

状态同步的实际机制：
- 每条指令的响应即携带最新结果；客户端在收到响应后刷新界面。
- APP 前台可见（进入主页/回到前台）时发起一次轻量 `/status` 探测；无常驻轮询、无长连接。
- 撤销授权立即生效：后续任何认证请求返回 401，客户端据提示引导重新配对。

### 2.11 POST `/audio`（v1.2.0）

控制 **Windows 当前默认多媒体输出端点**的系统主音量与静音。服务端通过 Core Audio
（`IMMDeviceEnumerator` / `IMMDevice` / `IAudioEndpointVolume`）执行真实系统调用；
不使用模拟按键、PowerShell 或外部程序。

请求（按 `action` 分派）：

```json
{ "action": "get" }
{ "action": "set", "volume": 65 }
{ "action": "mute" }
{ "action": "unmute" }
{ "action": "minimum" }
{ "action": "restore" }
```

- `get`：读取当前默认端点真实状态（响应与 `/status.audio` 同构，额外带 `action`）。
- `set`：直接设置主音量（0–100）。**不产生长期恢复事务**（普通调节）。
- `mute` / `unmute`：显式设置目标静音状态，**不修改音量数值**；重复执行同一目标为 `no_op`，
  绝不因为重复调用而反转状态（不使用 toggle 语义）。
- `minimum`：先读取并持久化原始音量/静音状态，再把音量设为 0（**不是静音**）。
  已有该端点的 `minimum` 原始记录时不覆盖（幂等）；读取失败或恢复记录写入失败时拒绝修改硬件。
  **恢复记录存储异常（`store_fault` 非 null）时同样拒绝**——不得把损坏/不可读的记录文件解释为「无记录」。
- `restore`：恢复当前默认端点仍然待恢复的原始音量与静音状态。只恢复**同一 `endpoint_id`** 的记录；
  默认设备已切换时拒绝把旧设备记录应用到新设备并保留记录。只有写入成功且读回一致才清除对应记录。
  写入按安全顺序执行（目标静音 → 先静音后音量；目标未静音且需改音量 → 过渡静音保护），
  中间步骤失败立即中止并保留记录；响应携带操作结束时真实读回值（读回失败/端点变化 → null）。

响应：

```json
{
  "ok": true,
  "data": {
    "action": "set",
    "endpoint_id": "{0.0.0.00000000}.{a1b2…}",
    "endpoint_name": "扬声器 (Realtek(R) Audio)",
    "available": true,
    "success": true,
    "verified": true,
    "volume": 65,
    "muted": false,
    "previous_volume": 40,
    "previous_muted": false,
    "original_saved": false,
    "restore_available": false,
    "outcome": "success"
  }
}
```

- `volume` 为操作后**真实读回值**；`success=true && verified=false` 时 `volume` 必须为 null
  （已下发但未能确认），`outcome="partial_success"`。
- `muted` 为操作后读回的静音状态；静音时 `volume` 仍须返回真实保存的音量（不得报 0）。
- `available=false`（无输出设备/音频服务不可用）时 `success=false`、`outcome="failed"`，
  并带可读 `message`；HTTP 仍为 200（业务失败，不是协议错误），便于客户端逐台展示原因。
- `original_saved`：本次是否新写入原始记录；`restore_available`：当前是否存在**任意**待恢复音频记录
  （可能属于其他端点，`restore` 会如实说明）。
- `store_fault`（v1.2.0-rc.2 新增，可选）：恢复记录存储异常说明（同 `/status.audio.store_fault`）。
  非 null 时本次 `minimum`/`restore` 已被拒绝（`success=false`、`outcome="failed"`、`message` 含原因）；
  客户端必须提示用户，并说明可在电脑端托盘「处理异常恢复记录」人工处置（损坏文件被隔离保留，不自动删除）。
- `outcome` 规则同 §2.8.1：全部完成且读回确认 → `success`；目标状态已满足 → `no_op`；
  已下发未确认/部分记录未恢复 → `partial_success`；无法执行或写入失败 → `failed`。
- 客户端必须逐项检查 `success` / `verified` / `outcome`，不得仅凭 HTTP 200 显示成功。
- 默认输出端点变化（`IMMNotificationClient.OnDefaultDeviceChanged`）后，新的 `/audio get`
  与 `/status.audio` 必须反映新端点；旧端点的恢复记录保留，但不会自动应用到新端点。

## 3. 错误码

HTTP 状态码与 JSON `error.code` 一并返回。

| HTTP | code | 含义 |
|---|---|---|
| 200 | — | 成功（业务成败须检查 `data.outcome`/`results`） |
| 400 | `INVALID_PARAM` | 参数缺失/非法 |
| 400 | `UNKNOWN_ACTION` | action 不在白名单 |
| 401 | `UNAUTHORIZED` | 缺少认证头 / deviceId 未配对 |
| 401 | `DEVICE_REVOKED` | 设备已被撤销（v1.0.2 起真实区分） |
| 401 | `BAD_SIGNATURE` | HMAC 校验失败 |
| 401 | `REPLAY_DETECTED` | nonce 重复 |
| 401 | `BAD_TIMESTAMP` | 时间戳超出时钟窗 |
| 403 | `PAIRING_TOKEN_INVALID` | 配对令牌不存在 |
| 403 | `PAIRING_TOKEN_EXPIRED` | 配对令牌过期 |
| 403 | `PAIRING_TOKEN_USED` | 配对令牌已使用 |
| 403 | `PAIRING_RATE_LIMITED` | 配对错误次数过多，令牌已作废 |
| 403 | `PAIRING_DENIED` | PC 端拒绝/超时未确认 |
| 403 | `NETWORK_BOUNDARY` | 请求来源不在允许的私有网段（v1.0.2 新增） |
| 404 | `MONITOR_NOT_FOUND` | 指定显示器不存在 |
| 409 | `NOT_SUPPORTED` | 指令当前环境不支持（如无显示器） |
| 500 | `PRIVACY_ENTER_FAILED` | 隐私模式未能开启（v1.0.2 新增） |
| 500 | `DESKTOP_ACTION_FAILED` | 桌面指令**硬失败**（v1.1.0 新增）：`success=false` 且 `outcome != "partial_success"`。部分成功不走此码，见 §2.7 |
| 500 | `INTERNAL_ERROR` | 服务器内部错误 |

业务级部分失败（单显示器失败 / 部分窗口未最小化 / 音频写回未确认）不算错误，HTTP 200 且 `ok=true`、
`partialFailure=true`、`outcome="partial_success"`，并按端点携带 `pending` / `windowsPending` / `verified`
供客户端如实呈现；**全部失败**时 `ok=true`、`partialFailure=true`、`outcome="failed"`
（客户端据此显示失败而非成功）。`/audio` 的设备不可用同样使用 200 + `outcome="failed"` + `message`。

## 4. 状态机（PC 端隐私模式）

```
Idle --enter--> Entering --(亮度保存+显示桌面+最低亮度完成)--> Active
Entering --失败--> Idle（快照回滚）
Active --exit--> Exiting --> Idle
```

持久化文件 `%LOCALAPPDATA%\DeskTap\privacy-state.json`：

```json
{ "state": "active", "savedAtUtc": "…", "snapshot": [ { "monitorId": "…", "monitorName": "…", "value": 45, "method": "ddc" } ], "desktopWasVisible": false, "pendingBrightnessOnly": false }
```

- 隐私模式联动静音的原始音量/静音状态保存在 `audio-recovery.json`（`source="privacy"`），
  与「最低音量」记录共用同一存储与锁，先落盘并回读校验、后静音；退出/崩溃自愈只恢复隐私来源记录。
- 音频的**最低音量**恢复记录同样保存在 `audio-recovery.json`：
  以 `endpoint_id` 归属，可同时保存多个端点；`restore` 只对当前默认端点生效。
- `desktopWasVisible=false` 表示进入隐私模式前桌面存在可见窗口（DeskTap 执行过 show/最小化），崩溃自愈时需要恢复窗口。
- `pendingBrightnessOnly=true` 表示隐私会话已结束，仅剩待恢复的亮度记录。
- 待恢复亮度记录的**唯一事实来源**是 `brightness-snapshot.json`（亮度快照通道）：隐私退出/崩溃自愈时未恢复的亮度统一移交该文件，`/brightness restore` 与托盘紧急恢复均可重试。
- 启动自愈：读到未完成状态 → 恢复亮度（逐台确认）→ 恢复窗口（条件独立于快照数量）→ 待恢复项移交亮度快照通道 → 全部成功后才清除。

## 5. 协议版本

- PC 在 `/status`、`/pair/cert-fp` 中返回 `protocol` 字段（当前 `1`）。
- **v1.1.0 多电脑支持不改变协议版本**：全部改动为增量字段与响应码规则（向后兼容），`protocol` 仍为 `1`，
  `/pair/complete` 返回的 `protocol` 亦为 `1`。
- **客户端实现（v1.0.2 起）**：Phone 校验 `protocol`，与自身支持版本不一致时在界面提示「电脑端版本不兼容，请两端升级到相同版本」，并拒绝解释未知语义的字段。
- 增量字段（如 `outcome`、`pendingRestore`、`pending`、`verified`、`desktopFullyHidden`、`windowsPending`、
  `hostname`、`agentId`、`agentVersion`、`audio`、`audioSnapshot`）不改变版本号。
  **旧客户端对新增可选字段的处理**：解析时忽略未知字段（`ignoreUnknownKeys`），请求与判定逻辑完全不变，
  因此仍可正常工作；代价是看不到更细的语义——
  例如旧客户端不会区分「已下发但未读回确认」与「已确认成功」，也不会显示待恢复窗口数量，
  只能依据 v1.0.2 已有的 `outcome` / `partialFailure` / `state` 判定成败。
  新客户端连接旧服务端时，缺失字段按默认值处理（见本文件顶部 v1.1.0 修订记录的兼容规则）。

## 6. 多电脑（v1.1.0）

一台手机可配对**多台** Windows 电脑。协议层面不引入新端点、不引入服务器侧的批量协调接口——
多电脑是**客户端语义**，服务端始终只看见「一台电脑 + 一个 deviceId」的正常请求。

### 6.1 设备身份 = `machineId`

- 每台 PC 的稳定身份是 `/pair/complete` 返回的 `pcId`（= `/status` 的 `agent_id` = mDNS TXT 的 `id`），
  由 PC 首次运行生成并落盘（GUID）。
- **绝不允许**用 IP、主机名、`pcName` 或端口充当身份：`hostname` 与 `pcName` 只是展示信息，
  可重复、可修改；地址可变。
- 手机侧的一切状态（凭据、证书指纹、在线状态、执行结果、待恢复现场、快捷入口目标）一律以 `pcId` 为键。

### 6.2 地址可变

- 同一台电脑换 IP（DHCP 续约、换网络）后，手机更新其 `host`/`port` 即可继续控制，
  **不需要重新配对**，也不会产生重复设备条目。
- 改端口同样只需更新地址；认证签名不绑定主机或端口（§2.2 只签 `deviceId/时间戳/nonce/请求体`）。

### 6.3 凭据逐台独立

- 每台 PC 在 `/pair/complete` 各自下发一份 `apiKey`；手机对**每台**保存独立的
  `apiKey` + 证书指纹 pin。两台电脑即使 `host:port` 与指纹完全相同，
  其 `Authorization` 头也必须各自现算，绝不把 A 的凭据发给 B。
- 撤销与证书重装都是**单台事件**（撤销语义见 §2.10 与 §3 `DEVICE_REVOKED`）：某台返回 401 / 证书校验失败，
  其他电脑的请求与凭据不受影响。
- 一次配对只授权一台电脑；手机对全部电脑共用同一个 `deviceId`（§2.2），
  因此「撤销这台手机」是按电脑各自设备表独立生效的。

### 6.4 批量 = 客户端扇出，服务端零协调

- 一条批量指令 = 手机**并发**向 N 台 PC 各发一条普通的单设备请求（同一指令、同一白名单端点）。
- 服务端之间不通信、不知道彼此存在、不提供批量/聚合端点，也不做分布式协调或全局回滚。
- 因此批量结果的聚合与呈现完全由客户端负责，语义为四态：
  全部成功 → `success`；全部空操作 → `no_op`；全部失败/被跳过 → `failed`；
  **任何混合（含成功 + 离线跳过）→ `partial_success`**，且必须逐台展示明细。
  任一台的成功不得为整体背书。
- 离线设备**跳过而非排队**：现场状态类指令（隐私/亮度/桌面）绝不因电脑稍后上线而自动补执行。
- 客户端并发上限与逐台超时由实现约定（不属于协议强制项）：本实现为并发上限 4、
  单台指令超时 12s、在线探活超时 2.5s；单台失败/超时不影响其他台。

### 6.5 音频状态的多电脑语义（v1.2.0）

- 音量/静音是**每台电脑各自的**默认输出端点状态，不存在跨电脑共享的音频通道；
  批量音量指令同样由客户端并发扇出，服务端之间不通信。
- 每台电脑的 `audio` 状态、`audio-recovery.json`、认证凭据与运行时缓存完全隔离。
  同一手机对不同电脑的「恢复音量」分别读取各自的原始记录，绝不统一恢复成某个默认值。
- 离线电脑的静音/音量指令在**下发时刻**跳过，不排队；电脑稍后上线不会补执行。
- 多台电脑的静音/音量状态不一致时，客户端必须展示混合状态（如「音量不同」「静音状态不同」），
  不得用平均值或任一台的状态冒充全部。
