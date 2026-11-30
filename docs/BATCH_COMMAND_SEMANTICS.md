# BATCH_COMMAND_SEMANTICS.md — 批量执行结果语义（四态端到端）

> 本文描述一条指令从 Windows 硬件层 → HTTP 响应 → Android 解释 → 多电脑聚合 → UI 反馈的完整语义链。
> 权威约束：**HTTP 200 只代表请求被正常处理，绝不代表业务成功**
> （`docs/CORE_INVARIANTS.md` I-05；协议 `protocol/PROTOCOL.md` §2.8.1）。

## 1. 四态定义

统一取值：`success` / `partial_success` / `failed` / `no_op`。
唯一定义处是 Windows 侧 `OperationOutcomes`（字符串常量 + 聚合函数），
Android 侧对应枚举 `Verdict { SUCCESS, PARTIAL, FAILED, NO_OP }`。

| 状态 | 含义 | 判定口径 |
|---|---|---|
| `success` | 全部目标**真实完成且已确认** | 逐项 `Success==true && Verified==true` |
| `partial_success` | 部分完成，或**已下发但未能读回确认** | 有成功有失败；或存在 `Verified==false` |
| `failed` | 未完成，需重试或排查 | 全部项失败，或关键步骤失败 |
| `no_op` | 幂等空操作，目标状态本就满足 | 结果集为空 / 状态已达成 |

`OperationOutcomes.Compute()`（`windows/src/DeskTap.Core/Brightness/BrightnessService.cs:46-49`）：

```
results.Count == 0                      → no_op
results.All(r => !r.Success)            → failed
results.All(r => r.Success && r.Verified) → success
其余                                     → partial_success
```

关键收紧（B-02）：**未确认项不得计入成功**——「驱动接受了写入但读不回」不能当成已确认
（`BrightnessService.cs:26-30` 的 `Verified` 文档注释、`:41-45` 的注释）。

## 2. Windows 侧：真实状态如何变成四态

### 2.1 亮度：写入确认 + 快照归属

- `MonitorBrightnessResult.Verified`（`BrightnessService.cs:26-30`，默认 true）。
- `WriteVerdict { Confirmed, Unverified, Rejected }`（`windows/src/DeskTap.Core/Monitors/IMonitorService.cs:87-98`），
  由 `MonitorService.TryWriteBrightness()` 产出（`windows/src/DeskTap.Core/Monitors/MonitorService.cs:553-716`）：
  - DDC：写入成功后**不经缓存直接读回**核对（`MonitorService.cs:586-612`）；
    读回失败 → `Unverified`（不是成功！）；首次不符等 300ms 重读，仍不符 → `Rejected`。
  - WMI：先 `ReturnValue`（可得时），再读回校验（`MonitorService.cs:656-683`）；读不到 → `Unverified`。
  - 容差 ±2（`MonitorService.cs:733`），兼容面板量化/延迟。
  - 非 `Confirmed` 时**作废读缓存**（`MonitorService.cs:693-705`），下次 `/status` 重新向硬件取值，
    绝不把目标值当实际值上报。
  - 兼容签名 `WriteBrightness()` 会把 `Unverified` 当「已下发」返回 true，
    因此**需要区分确认/未确认的调用方必须用 `TryWriteBrightness`**（`MonitorService.cs:718-729`）。
- `BrightnessService.Write()` 是统一入口：`monitors` 实现了 `IMonitorWriteVerification` 才拿真实 verdict，
  否则退化为「返回 true 即已确认」（`BrightnessService.cs:459-469`；该接口是**可选能力接口**，
  为了不破坏既有实现方与审计探针而单独定义，`IMonitorService.cs:100-108`）。
- `SetMinimum()` 事务顺序（I-03）：读原始值 → 快照落盘 → 才允许写硬件。
  落盘失败中止**全部**写入（`BrightnessService.cs:191-217`）；读不到原始值的显示器拒绝调暗（`:232-243`）；
  未确认项 `Current` 报 null 而不是目标值（`:247-258`）；
  不支持硬件调节的显示器如实 `success=false, method="none"`（`:260-270`）；
  软件调暗降级标注 `method="software"` 且文案写明「非硬件亮度」（`:274-291`）。
- `RestoreOriginal()`（I-04）：只有 `ok && verified` 才算恢复完成并从快照移除，
  否则**保留记录可重试**（`BrightnessService.cs:362-377`）；剩余项原子重写（`:389`）；
  仅当 `remaining == 0` 才清除快照文件（`:381-385`）；
  显示器离线保留记录（`:330-340`）；**快照归属校验**：ID 相同但硬件签名已变 → 拒绝回写并保留记录，
  避免把 A 屏的原始亮度写给 B 屏（`:343-358`；`BrightnessService.OwnershipMatches` `:476-481`）。
- 隐私状态机使用同一套写入/归属校验：进入时 `Verified` 逐项落结果
  （`windows/src/DeskTap.Core/Privacy/PrivacyStateMachine.cs:224-233`），
  退出时「写入成功且读回确认」才算恢复完成（`:356-367`），签名不符同样拒绝回写（`:340-355`），
  热插拔路径严格执行「读原值 → 落盘并回读校验 → 才调暗」（`:710-777`，回读校验 `TrySavePersisted` `:787-800`）。

### 2.1b 系统音量（V1.2.0）

- `AudioOperationResult`：`success` 表示系统接受目标操作；`verified` 表示写后读回确认。
  `success=true && verified=false` → `outcome=partial_success`、`volume/muted=null`，不得显示为成功。
- 静音与音量分离：`mute/unmute` 只改静音位，`volume` 保持真实值；`minimum` 才是音量→0。
- `minimum` / 隐私静音遵守「先读取原始值 → 落盘并回读校验 → 才修改」；恢复只按端点 ID 匹配，
  读回确认才清除记录；默认设备切换后拒绝跨端点回写。
- 批量命令：`SET_VOLUME` / `MUTE` / `UNMUTE` / `MIN_VOLUME` / `RESTORE_VOLUME`，沿用既有并行上限、
  同机串行、逐台超时、离线跳过与逐台结果；`RESTORE_VOLUME` 对每台读取自己的原始记录。
- 多目标聚合只在全部目标真实可用且全部静音时显示“全部静音”，否则显示“音量不同/静音状态不同”。

### 2.2 桌面：`Outcome` + `Pending`

`ShellDesktopService` 是窗口恢复记录的**唯一所有权人**，记录跨进程持久化
（`windows/src/DeskTap.Core/Desktop/WindowOwnership.cs:8-30`、`windows/src/DeskTap.Core/Desktop/ShellDesktopService.cs:41,63-83`）：

- `show`：只最小化**当时真实可见**的窗口，逐窗口 `IsIconic` 复核后**合并**进记录（不清空旧记录）
  （`ShellDesktopService.cs:113-162`，合并在 `MergeTracked` `:374-386`）。
  **记录先落盘再承认成果**（`:143` `var persisted = Persist();`）；落盘失败且确有窗口被最小化时，
  结果降级为 `partial_success` 并写明「恢复记录写入失败」（`:152-157`）。
  部分窗口不响应 `MinimizeAll`（桌面小部件/特殊宿主）→ `partial_success`（`:148-150`）。
- `restore`：按身份（pid + 进程启动时刻 + 类名，标题仅用于同类窗口择优）重新解析句柄后
  `ShowWindowAsync` 投递，再共用一轮最长 3s 的复核等待（`:265-322`，常量 `:29-30`）。
  只有「确认不再最小化 / 进程已退出 / 窗口已消失 / 用户已手动还原」才清除记录；
  `Blocked`（仍最小化）**一律保留**并同步落盘（`:325-334`）。
  pid 被复用时直接判定记录失效，绝不操作他人窗口（`:341-344`）。
- `Success` 布尔按动作语义区分，避免「部分完成」在不同动作下含义混淆（`:450-455`）：
  - `show` / `toggle`：`Success = Outcome != failed`；
  - `restore*`：只有 `success` / `no_op` 才算 `Success = true`，部分未恢复即 `false`（仍有事要做）。
- `RestoreAllIconic()`（崩溃自愈兜底）部分失败**不再清空**记录：只对 DeskTap 自有记录按真实状态收敛，
  self-heal 项不落盘（`:201-244`，其中 `:230-231`）。
- `JsonFile.Delete()` 返回布尔，`WindowOwnershipStore.Clear()` 原样返回，删除失败 = 未清除
  （`WindowOwnership.cs:74-81`；`windows/src/DeskTap.Core/State/JsonFile.cs:72-106`）。

### 2.3 隐私：两个新的真实状态字段

- `desktop_fully_hidden`（进入）：**指令已执行**（`desktopShown`）与**桌面内容确实全部隐藏**
  是两个不同的事实，后者来自真实枚举结果 `shown.DesktopVisible`
  （`windows/src/DeskTap.Core/Privacy/PrivacyModels.cs:59-64`；
  赋值 `PrivacyStateMachine.cs:268`，幂等分支 `:101`）。
- `windows_pending`（退出）：退出隐私后仍待恢复的窗口数，来自
  `DesktopActionResult.Pending`（`PrivacyModels.cs:83-84`；
  取值 `PrivacyStateMachine.cs:386-392,428-429`）。
- `PrivacyEnterResult.Outcome`：未达到 `active` 一律 `failed`，否则按逐项 `Compute`
  （`PrivacyModels.cs:70-73`）。
- `PrivacyExitResult.Outcome`：无结果且无恢复动作且已 `idle` → `no_op`；
  窗口未恢复或有失败项 → 有成功项则 `partial_success`，否则 `failed`（`PrivacyModels.cs:90-103`）。
- `PartialFailure` 语义（V1.0.2 收紧，沿用）：存在**任一**失败项即 true
  （`BrightnessService.cs:63-64`、`PrivacyModels.cs:67-68,87-88`）；
  exit 额外把「窗口未全恢复」计入（`PrivacyModels.cs:88`）。

## 3. HTTP 层：状态码规则

路由白名单见 `protocol/PROTOCOL.md` §2.3；实现 `windows/src/DeskTap.Server/HttpApi/ApiServer.cs:113-117`。

| 端点 | 情形 | HTTP | 响应 |
|---|---|---|---|
| `POST /desktop` | 真实成功 / 幂等 / **部分成功** | **200** | `data.success`、`data.outcome`、`data.pending`、`data.message` |
| `POST /desktop` | 硬失败（`!Success && outcome != partial_success`） | 500 | `error.code = DESKTOP_ACTION_FAILED` |
| `POST /brightness` | 任意逐项结果（含全失败） | 200 | `results[].verified`、`data.outcome` |
| `POST /privacy` enter | 未达到 `active` | 500 | `error.code = PRIVACY_ENTER_FAILED` |
| `POST /privacy` enter | 达到 `active`（含 partial） | 200 | 携带 `desktop_fully_hidden` |
| `POST /privacy` exit | 任何结果（含 partial/failed） | 200 | 携带 `windows_pending` |
| `GET /status` | — | 200 | 新增 `hostname` / `agent_id` / `agent_version` |

- **`/desktop` 不再用 500 抹掉部分成功语义**（`ApiServer.cs:191-198`）：
  判定条件明确写成「非硬失败即 200」，即
  `if (!result.Success && result.Outcome != OperationOutcomes.PartialSuccess) → 500 DESKTOP_ACTION_FAILED`（`:194-195`），
  否则 200 且 `DesktopResponseData` 携带 `pending` 与可选 `message`（`:196-198`，DTO `windows/src/DeskTap.Server/HttpApi/Dtos.cs:79-81`）。
  这样客户端能区分「部分完成、记录已保留、可再次执行」与「彻底失败」。
  `DESKTOP_ACTION_FAILED` 在 Android 侧有专门文案分支（`android/.../control/ControlCenter.kt:640-650`）。
- 亮度响应逐项带 `verified`（`Dtos.cs:91-93`；映射 `ApiServer.cs:273-280`、`304-307`）。
- 隐私 enter 响应带 `desktop_fully_hidden`（`Dtos.cs:106-109`；`ApiServer.cs:258-261`）；
  exit 响应带 `windows_pending`（`Dtos.cs:111-114`；`ApiServer.cs:264-268`）。
- `message` 字段的可得性有差别：`show` 部分成功时 `Success=true` → Windows 侧不把文案塞进 error，
  客户端按 `pending` 自行组装「仍有 N 个窗口未能最小化/还原」；
  `restore` 部分成功时 `Success=false` → `message` 携带 Windows 的真实原因。

## 4. Android 侧解释

模型字段（`android/.../core/protocol/Models.kt`）：`DesktopData.pending`（`:107`）、
`BrightnessResult.verified`（`:120`，默认 true 以兼容旧服务端）、
`PrivacyEnterData.desktopFullyHidden`（`:143`，**可空**）、`PrivacyExitData.windowsPending`（`:156`，可空）、
`StatusData.hostname/agentId/agentVersion`（`:50-54`）。
反序列化 `Json { ignoreUnknownKeys = true }`（`core/net/HttpCore.kt:27`）——旧客户端遇到新增字段不崩，
新客户端遇到老服务端缺字段则走默认值。

`OperationOutcome`（`android/.../control/OperationOutcome.kt`）是纯函数解释器：

- `interpret()` 按响应类型分派（`:53-61`）。
- **desktop**（`:63-78`）：`!success && outcome != "partial_success"` → FAILED；
  `no_op` → NO_OP；`partial_success` → **PARTIAL**，文案含 `pending` 数量与「记录已保留可再次执行」；
  `failed` → FAILED。
- **brightness**（`:80-114`）：先算 `failures` 与 `unverified`（成功但未读回确认，`:81-82`）；
  任一存在即 PARTIAL，且**未确认项与失败项分开列举**（`:91-102`）；
  无 `outcome` 字段的旧服务端按「存在失败项即部分」兜底（`:104-112`）。
- **privacy enter**（`:116-149`）：`state != "active"` → FAILED（兜底旧服务端 200+idle 的情形）；
  `desktop_fully_hidden == false` → PARTIAL，文案「仍有窗口未被隐藏（桌面未完全遮蔽）」（`:131-144`）。
  注意用 `== false` 而非 `!`，因此老服务端不返回该字段（null）时不会被误判为遮蔽失败。
- **privacy exit**（`:151-179`）：`windows_pending > 0` 或未 `windowsRestored` 或有失败/未确认项 → PARTIAL，
  文案「部分恢复未完成（窗口/亮度记录已保留，可通过「恢复现场」重试）」（I-06 引导重试）。
- `aggregate()`（`:188-202`）：空集 → NO_OP；全 NO_OP → NO_OP；全 SUCCESS → SUCCESS；
  全 FAILED → FAILED；**其余任何混合 → PARTIAL**（含成功+失败、成功+部分）。
  「恢复现场」用它把退出隐私 + 恢复亮度 + 恢复窗口三步合成单台结论，再用 `status` 复核真实待恢复项
  （`ControlCenter.kt:429-454`：仍有窗口/亮度未恢复时给出 PARTIAL 并写明数量）。

### 4.1 多电脑聚合

`BatchOutcome.verdict`（`android/.../control/BatchDispatch.kt:120-134`）逐台状态汇总：

```
全 SUCCESS                → SUCCESS
全 NO_OP                  → NO_OP
全 (FAILED|SKIPPED|NOT_ATTEMPTED) → FAILED
其余任何混合               → PARTIAL
```

`DeviceExecState` 六态（`BatchDispatch.kt:75-86`）：`SUCCESS / PARTIAL_SUCCESS / FAILED / NO_OP /
SKIPPED_OFFLINE / NOT_ATTEMPTED`。
**绝不用「任一台成功」冒充整体全部成功**（`BatchDispatch.kt:117-119` 注释即该约束声明处）。

## 5. 规格要求的样例：3 台电脑 A 成功 / B 部分 / C 离线

以「最低亮度」为例（A 两块屏均可硬件调节且读回确认；B 有一块屏不支持硬件调光；C 关机）：

| 设备 | Windows 逐项结果 | `outcome` | Android 单台结论 | 批量状态 |
|---|---|---|---|---|
| A | 2/2 `success=true, verified=true` | `success` | `Verdict.SUCCESS` | `SUCCESS` |
| B | 1 成功 + 1 `success=false, method="none"`（不支持硬件亮度） | `partial_success` | `Verdict.PARTIAL` | `PARTIAL_SUCCESS` |
| C | 无响应（探活 2.5s 内失败） | — | — | `SKIPPED_OFFLINE` |

`BatchOutcome.verdict` = **PARTIAL**（`BatchDispatch.kt:120-134`），
`summary()` = 「最低亮度：共 3 台，成功 1，部分完成 1，离线跳过 1」（拼装逻辑 `BatchDispatch.kt:146-158`；
`countsAsDone` 只把 `SUCCESS`/`NO_OP` 计入成功，`BatchDispatch.kt:85`），
反馈条/结果卡为**琥珀色 WARN**（`BatchDispatch.kt:89-94`、`ControlCenter.kt:33-38`），
结果卡逐台列出「成功 / 部分 / 失败 / 无需操作 / 离线跳过 / 未执行」+ 设备名 + 该台明细文案
（`ui/DeskTapNav.kt:529-604`，明细行 563-593），
并提供「仅重试 N 台未完成设备」按钮（`:595-601`）。
**任何情况下 UI 都不会显示「全部成功」**；对应回归断言为
`BatchDispatchTest.aggregation_successPlusOffline_neverSaysAllSucceeded`
（`android/app/src/test/.../BatchDispatchTest.kt:295-315`，其输入正是本节的 A 成功 / B 部分 / C 离线）。

## 6. 三条硬性规则

1. **离线设备被跳过，绝不排队。** 调度器在下发时刻由调用方的 `precheck` 判定，离线即返回 `SKIPPED_OFFLINE`，
   文案写明「电脑离线，未执行（不会延后自动执行）」（`ControlCenter.kt:366-380` → `BatchDispatch.kt:246-247`）；
   系统不存在待执行队列/持久化挂起任务，因此电脑稍后上线也不会突然被调暗或进入隐私模式。
   被撤销 / 证书异常的设备同样在 `precheck` 阶段被拒绝下发，但结论是**该台 `FAILED`** 并附「不影响其他电脑」的
   指引（与离线语义分开），回归见 `BatchDispatchTest.precheck_distinguishesUnauthorizedFromOffline`
   （`android/app/src/test/.../BatchDispatchTest.kt:103`）。
   （`BatchCommand.neverQueueForOffline` 是意图声明，当前未被代码读取——见
   `docs/MULTI_DEVICE_DESIGN.md` §5.1。）
2. **定向重试只覆盖未完成的设备。** `retryableIds` = `FAILED` + `SKIPPED_OFFLINE` + `NOT_ATTEMPTED`
   （`BatchDispatch.kt:136-141`）；`PARTIAL_SUCCESS` 的设备不在其中，
   其逐显示器明细在该电脑详情页处理（`ui/DeviceDetailScreen.kt`）。
3. **精确亮度滑杆只在单台详情页。** 批量通道只提供无歧义指令（最低亮度/恢复亮度）。
   原因：不同电脑的显示器 ID（`MON\…`，由硬件签名签发）与数量完全不同，
   「把第 2 块屏设为 30%」这类跨机映射必然错调（`MonitorIdentity.cs:125-206` 的登记表是**每机本地**的）。
   单台滑杆走 `execOnDevice(pcId, …) → brightnessSet(monitor.id, value)`
   （`ui/DeviceDetailScreen.kt:382-391`、`ControlCenter.kt:468-492`），
   显示器 ID 直接来自该机 `/status`，不做任何跨机推断。

## 7. 自动化覆盖与真实缺口

**已由自动化测试覆盖**：

- 亮度事务/确认/归属：`windows/tests/DeskTap.Tests/V110RecoveryTests.cs`
  （`SetMinimum_UnverifiedWrite_MustNotReportConfirmedSuccess` `:263`、
  `RestoreOriginal_Unverified_KeepsSnapshotRecordForRetry` `:285`、
  `RestoreOriginal_SignatureMismatch_RefusesWriteBack` `:313`、热插拔三连 `:194/:221/:239`）。
- 窗口恢复真实回归（真记事本）：`V110RecoveryTests.cs:40/:64/:94/:126/:155`
  （含挂起窗口 → `first.Pending > 0` 且记录跨重启保留 → 重试成功）。
- Android 解释层 33 项：`OperationOutcomeTest.kt`（含 `brightness_unverified_isNotConfirmedSuccess`、
  音频不可用/未确认/静音保持音量/隐私音频失败等 V1.2.0 用例）；
  `privacyEnter_notFullyHidden_reportsPartial` `:264`、`privacyExit_windowsPending_reportsPartialWithCount` `:276`、
  `desktop_partialRestoreWithPending_reportsPartialAndKeepsRetryHint` `:234`、`aggregate_*` `:291-328`）。
- Android 聚合层 14 项：`BatchDispatchTest.kt`。
- 服务端多 Agent 隔离 8 项（身份/凭据/撤销/证书/并发/恢复记录归属，HTTP 级）：
  `windows/tests/DeskTap.Tests/MultiAgentIntegrationTests.cs:118-300`。
  **注意其边界**：这是同一台物理电脑上的 3 个逻辑 Agent 实例（共享同一桌面会话与同一块屏），
  验证的是认证/身份/调度隔离，**不**验证跨物理机的亮度与窗口互不干扰。

**尚未覆盖（诚实记录）**：

- **HTTP 层没有针对 `/desktop` 部分成功 → 200 + `outcome=partial_success` + `pending` 的端到端断言**，
  也没有 `DESKTOP_ACTION_FAILED` 的自动化用例（全仓仅两处出现：服务端
  `ApiServer.cs:195` 与 Android 文案 `ControlCenter.kt:648`）。
  `MultiAgentIntegrationTests` 只覆盖 `/pair/*` 与 `/status`；
  现有 `Phase5Tests.cs:262-270` 仅断言 `/desktop` 返回 2xx，不构成该语义的证明。
  → 列为 `docs/MULTI_DEVICE_ACCEPTANCE.md` 的必做人工项（§F-03），并在下一轮补 HTTP 级测试。
- 真实 DDC/CI 面板的读回确认路径（本机无外接屏）——`WriteVerdict.Unverified` 的真实硬件成因待实机验证。
- 多台真机的端到端聚合展示（当前聚合语义仅在 JVM 层用注入执行的假客户端验证）。
