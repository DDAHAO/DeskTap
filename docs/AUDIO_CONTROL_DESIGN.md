# AUDIO_CONTROL_DESIGN.md — 系统音量控制设计（V1.2.0）

> 适用范围：Windows Agent（真实 Core Audio）与 Android 控制端。
> 协议字段以 `protocol/PROTOCOL.md` §2.11 为唯一权威来源；恢复语义见 `docs/AUDIO_RECOVERY_SEMANTICS.md`。

## 1. 目标与非目标

**目标**

- 通过 Windows Core Audio API 控制**当前默认多媒体输出端点**的主音量与静音。
- 音量、静音、最低音量（音量归 0）是三个可区分状态；静音保留音量数值。
- 与亮度一致的交互：松手下发、读回真实值、失败不显示成功、可恢复事务。
- 多电脑逐台独立：每台电脑各自的默认端点、恢复记录与凭据完全隔离。
- 隐私模式可选联动静音，默认关闭；退出精确恢复进入前的音量与静音状态。

**非目标（本轮明确未实现）**

- 不修改 Windows 默认输出设备；只控制“当前默认”。
- 不控制通信设备（eCommunications）、麦克风或单通道音量。
- 不实现应用级音量混音器（IAudioSessionManager2 / ISimpleAudioVolume）。
- 不做音频串流、音效处理或蓝牙配对。
- 不使用模拟音量按键、PowerShell 或外部程序作为核心实现。

## 2. Windows 实现

### 2.1 调用链

```
IMMDeviceEnumerator (CLSID_MMDeviceEnumerator)
  → GetDefaultAudioEndpoint(eRender, eMultimedia)
  → IMMDevice.GetId()                 // 端点稳定身份
  → IMMDevice.OpenPropertyStore()     // PKEY_Device_FriendlyName（仅展示）
  → IMMDevice.Activate(IID_IAudioEndpointVolume)
      → GetMasterVolumeLevelScalar / SetMasterVolumeLevelScalar
      → GetMute / SetMute
      → RegisterControlChangeNotify(IAudioEndpointVolumeCallback)
  → RegisterEndpointNotificationCallback(IMMNotificationClient)
```

代码位置：

| 文件 | 职责 |
|---|---|
| `windows/src/DeskTap.Core/Audio/CoreAudioInterop.cs` | COM 接口与 vtable 顺序（IMMDeviceEnumerator / IMMDevice / IPropertyStore / IAudioEndpointVolume / 两个回调接口） |
| `windows/src/DeskTap.Core/Audio/CoreAudioBackend.cs` | 默认端点解析、读写、回调注册、设备切换/插拔感知、COM 释放 |
| `windows/src/DeskTap.Core/Audio/MtaWorker.cs` | 专用 MTA 线程：COM 对象创建/释放与全部调用集中于此 |
| `windows/src/DeskTap.Core/Audio/AudioService.cs` | 业务事务：读回确认、最低音量、恢复、隐私静音、幂等 |
| `windows/src/DeskTap.Core/Audio/AudioRecoveryStore.cs` | `audio-recovery.json`（单一文件、原子写、可判定删除） |

### 2.2 身份与设备选择

- **默认多媒体角色**：`EDataFlow.eRender + ERole.eMultimedia`。通信角色不参与控制，避免误动通话专用设备。
- **身份 = 端点 ID**：`IMMDevice.GetId()`（如 `{0.0.0.00000000}.{GUID}`）。恢复记录的归属键是端点 ID，不是设备名称。
  - 同名设备（两个“扬声器”）各自拥有不同端点 ID，互不覆盖。
  - 恢复前比较记录的 `endpoint_id` 与当前默认端点；不一致时拒绝回写并保留记录。
- `endpoint_name` 仅用于展示；读取失败时回退为“默认音频设备”，不影响身份。
- `available` 来自 `IMMDevice.GetState()` 的 `DEVICE_STATE_ACTIVE`；插拔/蓝牙断开时由通知回调刷新。

### 2.3 线程与 COM 生命周期

- 所有 COM 对象在专用 MTA 线程创建、使用、释放；避免 STA 无消息泵导致回调无法投递。
- 音量变化回调（`IAudioEndpointVolumeCallback.OnNotify`）只解析“发生了变化”，真实值由服务层重新读回；
  回调内绝不执行重活，也不向 COM 抛异常。
- `IMMNotificationClient` 处理：
  - `OnDefaultDeviceChanged(eRender, eMultimedia)` → 重新解析默认端点并重新注册音量回调；
  - `OnDeviceRemoved` / `OnDeviceStateChanged`（当前端点）→ 刷新或清空端点。
- 释放顺序：撤销音量回调 → 释放 `IAudioEndpointVolume` → 释放 `IMMDevice` → 注销设备通知 → 释放枚举器 → 退出 MTA 线程。
- 所有设置调用按 COM 约定判断 `HRESULT < 0` 才是失败；`S_FALSE(1)` 表示“值未变化”，是成功。
  （真实探测中发现 `SetMute` 在目标状态已满足时返回 `S_FALSE`，已据此修正。）

### 2.4 事件驱动同步

- 用户通过 Windows 音量面板、键盘、耳机按钮或第三方软件改变音量时，
  `IAudioEndpointVolumeCallback` 触发 `AudioService.Changed`，Windows 控制台立即重新读取并刷新；
  Android 端在下一次 `/status` 或指令响应中拿到最新值（无长连接、无高频轮询）。
- 默认设备切换由 `IMMNotificationClient` 感知；下一次 `/status.audio` 返回新端点，旧端点恢复记录保留但不自动应用。

### 2.5 读回确认

每次写操作后重新读取：

- 同端点且音量/静音等于目标 → `success=true, verified=true`，返回真实值；
- 同端点但值不一致或读回失败 → `success=true, verified=false`，
  `volume`/`muted` 为 null，`outcome=partial_success`；客户端必须显示“已下发未确认”，不得显示成功；
- 写调用被拒绝 → `success=false, outcome=failed`；
- 写入后默认端点发生变化 → 不确认成功（`verified=false`），避免把旧端点的结果算到新设备上。

## 3. 数据模型

```
AudioDeviceState  = (endpointId, endpointName, volume 0–100, muted, available)
AudioOperationResult = (action, endpointId, endpointName, available, success, verified,
                        volume?, muted?, previousVolume?, previousMuted?,
                        originalSaved, restoreAvailable, outcome, message?)
```

`volume=0` 且 `muted=false` 与 `muted=true` 是不同状态；界面必须分别表达：

- 静音：扬声器关闭图标 + “已静音”胶囊，音量数值继续显示（例如 65%）；
- 零音量未静音：静音图标（非静音态）+ `0%` + 说明“音量为 0，但未静音”。

## 4. 协议

见 `PROTOCOL.md` §2.11。摘要：

| action | 语义 |
|---|---|
| `get` | 读取当前默认端点 |
| `set` | 直接设置音量（0–100），不产生长期恢复记录 |
| `mute` / `unmute` | 显式目标状态，不修改音量；重复调用为 `no_op` |
| `minimum` | 先保存原始音量+静音，再设音量为 0（不是静音） |
| `restore` | 恢复当前默认端点仍然待恢复的记录 |

`/status` 增加可选 `audio`；字段缺失代表旧 Agent 不支持，Android 显示“不支持”而不是离线。

## 5. Android 实现

| 层 | 变更 |
|---|---|
| `core/protocol/Models.kt` | `AudioInfo` / `AudioData` / `StatusData.audio` / `pending_restore.audio` |
| `core/net/PcClient.kt` | `/api/v1/audio` 的 get/set/mute/unmute/minimum/restore（白名单路径） |
| `control/BatchDispatch.kt` | `SET_VOLUME` / `MUTE` / `UNMUTE` / `MIN_VOLUME` / `RESTORE_VOLUME`；`DeviceRuntime.audio` |
| `control/OperationOutcome.kt` | 音频四态解释；未确认 → PARTIAL；不可用 → FAILED |
| `control/AudioSummary.kt` | 多目标真实音量/静音聚合（纯函数，可单测） |
| `ui/design/AudioControl.kt` | 单机音量卡片、多目标混合状态卡片、分级扬声器图标 |
| `ui/HomeScreen.kt` | 快捷磁贴：智能静音 / 最低音量 / 恢复音量；单机音量卡片；多目标卡片 |
| `ui/DeviceDetailScreen.kt` | 单机音量卡片与待恢复提示 |
| `widget/QuickWidget.kt` | 小组件用途可选“音量控制”，按尺寸适配 2 个/4 个操作 |
| `tiles/DeskTapTiles.kt` | `MuteAudioTile`：真实状态高亮，点击使用明确 MUTE/UNMUTE 目标 |

**滑块**：拖动只更新本地预览；松手下发一次；执行后刷新为电脑端读回值；切换设备时状态按 `pcId + endpointId` 重建，避免旧请求串台。

**多目标**：全部目标真实可用且全部静音才显示“全部静音”；各台音量不同显示“音量不同”，
不使用平均值；统一滑杆下发 `SET_VOLUME`，逐台恢复使用 `RESTORE_VOLUME`（每台读取自己的记录）。

## 6. Windows UI

- 概览页新增“系统音量”卡片：默认设备名、真实音量、静音状态、滑块、静音/取消静音、最低音量、恢复音量、待恢复说明。
- 设置页新增“隐私模式同时静音系统音频”复选框（逐台电脑、默认关闭）。
- 托盘菜单新增：静音 / 取消静音 / 最低音量 / 恢复音量；“恢复全部现场”扩展为窗口 + 亮度 + 音量；
  “查看待恢复状态”与待恢复横幅包含音量。
- 主题、字体、高 DPI、键盘操作沿用现有实现；未新增导航页。

## 7. 明确限制

- 只控制当前默认多媒体端点；切换默认设备后旧记录需等该设备重新成为默认才能恢复。
- 不提供逐应用音量、麦克风、通信设备控制。
- 真实音频设备插拔/蓝牙断开的提示依赖 Windows 通知回调；具体设备组合需实机验收。
