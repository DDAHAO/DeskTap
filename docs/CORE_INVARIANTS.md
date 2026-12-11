# CORE_INVARIANTS.md — 核心业务不变量（V1.0.2 定义，V1.1.0 修订）

> 本文件定义 DeskTap 核心功能的强制业务不变量（V1.0.2 起定义，V1.1.0 按第三轮审计结论修订实现要求）。
> 每条不变量必须有对应的自动化测试与验收证据（见 remediation-round2/INVARIANT_VERIFICATION.md）。
> 任何代码变更若与本文件冲突，以本文件为准；修改本文件必须同步更新测试。

## 状态转换图（V1.0.2 语义）

### 桌面/窗口恢复（ShellDesktopService 为唯一所有权人）

```
                    ┌──────────────────────────────────────────────┐
                    │  待恢复窗口记录集（唯一事实来源）              │
                    │  ShellDesktopService._tracked                │
                    │  ⇅ 持久化 window-ownership.json（只存身份）   │
                    └──────────────────────────────────────────────┘
 show:  枚举真实可见应用窗口 ──无可见窗口──▶ NO_OP（不重复最小化，保留已有记录）
                │有可见窗口
                ▼
        MinimizeAll → 逐窗口核对 IsIconic → 新增记录（合并去重，不清空旧记录）
        **记录先落盘，落盘失败即降级为 partial_success（不得承认完整成功）**
 restore: 逐窗口按身份（pid + 进程启动时刻 + 类名，标题仅用于同类择优）重新解析句柄
                → ShowWindowAsync 投递 → 共用一轮复核等待 → 确认不再最小化才算恢复
                → 失败/挂起/写入未生效 → 记录保留（可重试）；Agent 重启后仍可按记录恢复
                → 用户已手动还原 / 进程已退出 / 窗口已消失 → 记录使命完成才移除
 DesktopVisible：每次调用按真实窗口状态（EnumWindows 抽样）计算，不使用缓存布尔值
```

### 隐私模式状态机

```
                     ┌──────────── 持久化 privacy-state.json ────────────┐
                     │  （仅会话期状态；待恢复亮度统一移交 brightness-snapshot.json）│
                     └──────────────────────────────────────────────────┘

 Idle ──enter──▶ Entering ──(show成功 && 亮度事务提交)──▶ Active
   ▲                │ 任一关键步骤失败                        │ exit
   │                ▼                                        ▼
   └───────────── 回滚/失败(如实上报) ◀──────────────────── Exiting

 enter 前置检查：存在残留持久化状态（active/pending）→ 吸收其原始值为真值，不重读当前（已调暗）亮度
 exit：恢复亮度（逐台确认）→ 移交未恢复项到亮度快照通道 → 恢复窗口（有待恢复记录即执行）→ 全部完成后才清除持久化
 exit 异常：保留持久化 active 状态与快照，状态机回到 Active（可重试），绝不虚报已恢复
 崩溃自愈（RecoverIfNeeded）：窗口恢复条件独立于亮度快照数量；移交失败不得删除持久化记录
```

### 操作结果模型（协议 v1 统一语义）

```
SUCCESS          全部目标操作成功
PARTIAL_SUCCESS  部分目标操作成功（results 逐项可查）
FAILED           目标操作失败（存在失败项且无成功项，或关键步骤失败）
NO_OP            目标状态已满足，无需执行（幂等命中）
```

## I-01 实际状态优先

系统必须以实际窗口状态、显示器状态和系统调用结果作为操作结果依据；缓存和内部状态变量不得替代真实状态验证。

- 桌面可见性由真实 `EnumWindows`/`IsIconic` 抽样计算；`show` 不因内部布尔跳过对真实可见窗口的最小化。
- 亮度恢复后按设备能力读回实际亮度核对（设备不允许读回时以调用返回值为准并如实标注）。
- WMI/DDC 写入必须检查方法返回值；非成功返回值不得报告成功。

**测试映射**：`DesktopRealStateTests`（show 后手动还原→再 show 重新最小化）、`MonitorService` WMI ReturnValue 单测、读回校验测试。

## I-02 重复指令安全

重复执行相同指令不得破坏原始快照、不得丢失恢复能力、不得意外切换到相反状态。

- 重复 show：仅最小化当时真实可见的窗口；不重复恢复；不破坏待恢复记录。
- 重复 minimum/enter：已有原始亮度记录时不覆盖。
- restore/exit 空记录时为 NO_OP，不误触其他窗口。

**测试映射**：show×N → restore 真实窗口矩阵；minimum×2 → 恢复；随机序列模型测试。

## I-03 先记录，后修改

任何降低硬件亮度的操作，必须先成功读取原始亮度并可靠保存恢复记录；无法获取可信原始值或无法持久化快照时，默认拒绝执行该显示器的硬件调暗操作。

- `SetMinimum` / `Privacy.Enter`：读不到原始亮度的显示器不做硬件调暗（结果如实 FAILED）。
- 快照持久化失败 → 中止全部硬件写入，返回 FAILED。

**测试映射**：故障注入（读失败/保存失败）→ 断言无写入且结果 FAILED。

## I-04 恢复记录不可提前删除

恢复失败、显示器离线、系统调用异常、持久化失败时，不得丢失尚未完成恢复的记录。只有确认恢复成功，或用户明确选择放弃恢复时，才能清除对应记录。

- `Restore()` 失败项保留待恢复记录（可重试）。
- 快照移交失败时不得删除源记录（privacy-state.json / brightness-snapshot.json）。
- 离线显示器进入隐私模式时，其未消费的待恢复记录必须被吸收保留（不得因清除旧文件而丢失）。
- 状态文件删除失败 → 视为未清除，后续继续持有记录。

**测试映射**：`Restore_AfterTransientFailure_ShouldKeepPendingRecord`、移交失败注入、删除失败注入。

## I-05 异常不得伪装成功

HTTP 请求成功不代表业务操作成功。Windows API 返回、业务服务、API 响应、Android UI 提示必须语义一致。

- 批量操作结果使用统一 `outcome`（SUCCESS/PARTIAL_SUCCESS/FAILED/NO_OP）；`partialFailure` 表示存在任一失败。
- 全部显示器失败 ≠ 成功；`Privacy.Enter` 未达到 active → 协议层返回失败信封（非 200 成功语义）。
- Android 逐项检查 `outcome`/`results`/`state`，失败显示真实原因，不显示成功文案。

**测试映射**：全失败注入 → 服务端 outcome=FAILED → Android 反馈文本单测。

## I-06 恢复入口始终可用

存在尚未恢复的窗口或亮度记录时，用户必须能够通过独立恢复入口重试，且恢复不依赖手机在线。

- Android 主页「恢复窗口」独立入口；小组件/磁贴「恢复现场」（窗口+亮度+隐私退出）。
- Windows 托盘：恢复窗口 / 紧急恢复亮度 / 恢复全部现场 / 待恢复状态展示。
- `/status` 暴露待恢复状态（窗口数、亮度可恢复），客户端持续提示直到恢复成功或用户明确处理。

**测试映射**：协议字段测试、Android JVM 反馈测试、托盘菜单项集成测试。

## I-07 并发操作可预测

显示桌面、恢复窗口、最低亮度、恢复亮度、进入隐私模式、退出隐私模式之间必须有明确的并发协调；不得出现状态覆盖、快照争用和非预期执行顺序。

- 隐私状态机全程持 `_busy` 信号量；亮度批量操作持独立锁；同一显示器写操作串行化。
- 最低亮度与恢复亮度并发：任一顺序结束都必须保留可恢复的原始值记录。
- 快照存储单一实例、单一文件（brightness-snapshot.json），杜绝双文件移交竞态。

**测试映射**：并发 minimum×restore / enter×exit / show×restore 压力测试（多轮断言不变量）。

## I-08 发布产物可追溯

正式构建必须对应明确的源码版本、提交记录、版本号及签名身份；禁止将脏工作区构建产物冒充正式版本。

- 版本号统一递增（Android versionName/versionCode、Windows Version、协议兼容版本、README/CHANGELOG）。
- 构建前工作区必须干净（仅发布产物新增）；构建元数据嵌入 Commit ID；记录 SHA-256 清单。
- 发布产物**不入库**（`releases/` 已 gitignore）：溯源依靠产物内嵌 Commit ID、`BUILD_MANIFEST-*.md` 与 `SHA256SUMS.txt`，对外发布走 GitHub Releases；正式版本仍须打 tag；未完成独立复核前仅产出 rc 候选包。

> **规则变更（2026-12-11）**：本条原文为「发布产物提交入库并打 tag」，与「`releases/` 从未入库」的实际做法长期冲突
> （见提交前审查 P2-7）。现统一为**产物不入库**：仓库只承载源码、协议、文档与脚本，发布二进制不进 Git 历史。
> 本仓库历史中从未入库发布产物（`git log --all -- releases` 为空），因此不存在需要从旧提交取回的历史版本。

**测试映射**：BUILD_PROVENANCE.md 构建清单 + aapt2/dotnet 版本核验记录。

---

## 实现状态（V1.1.0，第三轮审计 B-01/B-02 修复后 · 2026-11-28）

> 记录口径：`代码级闭合` = 源码路径 + 自动化测试足以证明该不变量在**已实现路径**上成立；
> `待实机验收` = 结论依赖真实 DDC/CI 面板、真实多台电脑/真机或 UAC 环境，**不得提前判定为通过**。
> 上一轮判定见 `audit-round3/CORE_INVARIANTS_VERIFICATION.md`（I-03/I-04/I-08 判「失败」，I-01/I-02/I-06 判「部分通过」）。
> 本节只做增量记录，不修改上文任何不变量定义。

| 不变量 | 第三轮判定 | 当前状态 | 关闭依据（file:line） | 仍未闭合的部分 |
|---|---|---|---|---|
| I-01 实际状态优先 | 部分通过 | **代码级闭合 + 待实机验收** | 桌面可见性实时枚举 `Desktop/ShellDesktopService.cs:89`；show 逐窗 `IsIconic` 复核 `:129-140`；restore 投递后共用一轮复核等待、最后再读一次真实状态 `:295-319`；亮度写后读回 DDC `Monitors/MonitorService.cs:586-612` / WMI `:656-683`（容差 `:733`）；未确认即作废读缓存 `:693-705`；未确认项 `current` 报 null `Brightness/BrightnessService.cs:254`、`:422`；隐私遮蔽以真实枚举 `Privacy/PrivacyStateMachine.cs:268` | 真实 DDC/CI 面板上 `Unverified` 的实际触发条件（本机无外接屏）；真实多台机的现场与提示一致性（`docs/MULTI_DEVICE_ACCEPTANCE.md` §C/§E/§F） |
| I-02 重复指令安全 | 部分通过 | **代码级闭合** | show 无可见窗口 → NO_OP 且保留记录 `ShellDesktopService.cs:116-122`；记录合并去重不清空 `:374-386`（回归 `RemediationTests.cs:426-433`）；minimum 已有快照不覆盖 `BrightnessService.cs:176-223`；隐私 enter 非 Idle 幂等返回 `PrivacyStateMachine.cs:95-105`；批量目标按 pcId 去重 `control/BatchDispatch.kt:202` | 「重启 × 重复指令」组合在真机 + 多台环境下的回归 |
| I-03 先记录，后修改 | **失败** | **代码级闭合 + 待实机验收** | 快照持久化失败 → 中止全部硬件写入 `BrightnessService.cs:191-217`；读不到原值 → 拒绝调暗 `:232-243`；隐私热插拔严格「读原值 → `TrySavePersisted`（写后回读校验）→ 才调暗」`PrivacyStateMachine.cs:710-777`、`:787-800`；快照记录一并保存硬件签名 `:135-157` | 真实热插拔（拔插外接屏）下的时序；真实 DDC 读取失败注入 |
| I-04 恢复记录不可提前删除 | **失败** | **代码级闭合** | `Blocked` 一律保留并同步落盘 `ShellDesktopService.cs:181-189`、`:325-334`；记录清空必须真删文件、删除失败=未清除 `Desktop/WindowOwnership.cs:74-81` + `State/JsonFile.cs:72-106`；`RestoreAllIconic` 部分失败不清空自有记录 `ShellDesktopService.cs:230-238`（回归 `V110RecoveryTests.cs:155`）；亮度未确认/离线保留记录 `BrightnessService.cs:362-392`（回归 `:285`）；隐私移交失败保留 `privacy-state` `PrivacyStateMachine.cs:408-416`；签名不符拒绝回写 `BrightnessService.cs:344-358` | 磁盘只读/权限异常等真实故障下的删除失败路径 |
| I-05 异常不得伪装成功 | 待跨端专项确认 | **代码级闭合 + HTTP 层断言已补齐** | 四态唯一定义 `BrightnessService.cs:34-49`；`/desktop` 部分成功 → 200 + `pending`，仅硬失败 → 500 `DESKTOP_ACTION_FAILED` `Server/HttpApi/ApiServer.cs:191-198`；enter 未 active → 500 `:250-257`；`verified` 字段贯通 `HttpApi/Dtos.cs:91-93`、`ApiServer.cs:273-280`；Android 逐项解释 `control/OperationOutcome.kt:63-179` 与聚合 `BatchDispatch.kt:120-134` ~~HTTP 层没有 `/desktop` 部分成功→200 的自动化用例~~ → 已由 `windows/tests/DeskTap.Tests/DesktopHttpSemanticsTests.cs` 补齐（真实挂起窗口触发部分恢复 → 断言 200 + `outcome=partial_success` + `success:false` + `pending:1` + `message`；幂等 restore → `no_op`；非白名单动作 → 400 `INVALID_PARAM`）。仍待补：多台**物理**真机的端到端反馈文案（§MULTI_DEVICE_ACCEPTANCE F 组） |
| I-06 恢复入口始终可用 | 部分通过 | **代码级闭合 + 待实机验收** | 所有权记录跨进程加载（句柄置 0，按身份重解析）`ShellDesktopService.cs:63-83`；启动自愈走**生产入口** `Desktop.Restore()` `DeskTapHost.cs:128-141`；托盘「恢复窗口 / 查看待恢复状态 / 恢复全部现场」`DeskTap.App/TrayIcon.cs:139,148,185-187,205-218`；`/status` 暴露 pendingRestore `DeskTapHost.cs:198`；Android 独立入口 `ui/DeskTapNav.kt:520`、`ui/DeviceDetailScreen.kt:251-302`、磁贴 `tiles/DeskTapTiles.kt:134-137,159-162` | 真实用户窗口组合（浏览器/Office/UAC 提权窗口）与 Agent 重启后的现场恢复（`docs/MULTI_DEVICE_ACCEPTANCE.md` §F-04/§F-05） |
| I-07 并发操作可预测 | 通过（有限证据） | **通过（维持）** | 隐私 `_busy` 单许可信号量 `PrivacyStateMachine.cs:34`；亮度 `_gate` 锁 `BrightnessService.cs:91`；桌面 `_gate` + STA 工作线程 `ShellDesktopService.cs:38-39`；亮度与隐私共用单一快照实例 `DeskTapHost.cs:86-87`；多设备同机 Mutex 串行 + 并行上限 4 `BatchDispatch.kt:180,230,257,280` | 多台真机同时下发的真实时序（JVM 层已用注入验证调度语义） |
| I-08 发布产物可追溯 | **失败** | **部分闭合（发布治理，非代码缺陷）** | 版本号统一：Android `versionCode=4 / versionName="1.1.0"`（`android/app/build.gradle.kts:27-28`）、Windows `<Version>1.1.0</Version>`（三个 csproj）；RC2 候选包 `releases/v1.1.0-rc.2/` 含 APK + EXE + ZIP + `SHA256SUMS.txt` + `BUILD_MANIFEST-{android,windows}.md`，**清单如实标注 DIRTY（工作树基于 `46addf8`，含未提交 UI/文档改动，仅测试候选）**；Windows EXE 内嵌 `1.1.0+46addf8…`，APK `versionCode=4`、签名证书 `11db984b…`；构建脚本注入 `SourceRevisionId`（`scripts/provenance.ps1`，本轮修复了在 `scripts/` 下执行 `git status -- .` 导致脏树误判 CLEAN 的缺陷） | 仍**未闭合**：无 `v1.1.0` 正式 tag（现仅 `v1.0.0`）；官方 sealed scan 依赖覆盖仍为 partial，2 条历史 finding 的授权处置结论未出具；签名密钥 SOP 未闭环（`remediation-round2/KNOWN_LIMITATIONS.md` 第 7/8 条）；Windows 无 Authenticode。**在实机验收 + 门禁结论 + 人工授权之前不得打正式 tag 或宣称 V1.1.0 已发布** |

### 小结

- 第三轮判「失败」的 I-03 / I-04 已在源码层闭合，并有针对性回归（`V110RecoveryTests.cs` 16 项，
  含真实记事本进程重启与故障注入替身）。
- I-01 / I-02 / I-06 的「部分通过」项已补齐生产路径，其中 **B-01（重启后窗口恢复）** 与
  **B-02（读回未确认 / 显示器标识稳定）** 有直接对应的自动化用例（`V110RecoveryTests.cs` 共 16 项）。
- 仍然**不能**判定为整体通过的原因有两类，且都不属于可用代码补丁消除的缺陷：
  1. 真实硬件（DDC/CI 面板读回、热插拔、多显示器）与真实多台设备/真机的验收环境缺失；
  2. 发布治理中**仍需人工**的部分：官方安全门禁的处置结论、正式 tag、Windows Authenticode 签名。
     （RC2 工作树未提交：清单标注 DIRTY，只能作为个人试用候选，不得据此打正式 tag。）
- 因此 V1.1.0 的正确表述是：**功能与一致性实现完成 + 自动化测试通过，等待实机验收与发布治理闭环**，
  而非「不变量全部通过、可发布」。

---

## V1.2.0 音频不变量（定义与验证状态）

> 本节为 V1.2.0 增量定义；不修改上文 I-01～I-08 的定义。
> 与亮度不同，音频的核心风险是「端点身份」与「静音/音量分离」，因此单列。

### A-01 音量与静音必须分离

- `volume=0` 与 `muted=true` 是两种状态；静音不得修改音量数值，取消静音不得擅自改音量。
- 界面在静音时必须继续显示真实保存的音量（例如 65%），不得显示为 0%。
- **验证**：`AudioServiceTests.ZeroVolume_And_Muted_AreDistinctStates`、
  `AudioServiceTests.MuteTwice_DoesNotToggleBack`、Android `AudioSummaryTest`。

### A-02 可恢复操作先记录后修改

- `minimum` / 隐私联动静音：读取原始音量+静音失败，或恢复记录写入/回读失败 → **不得修改系统音频**。
- 普通 `set` / `mute` / `unmute` 不创建长期恢复记录。
- 重复 `minimum` 不覆盖更早的原始值；重复静音/取消静音是幂等目标状态。
- **验证**：`Minimum_ReadFailure_RejectsWithoutAnyWrite`、`Minimum_SaveFailure_RejectsWithoutAnyWrite`、
  `Minimum_Twice_DoesNotOverwriteOriginalRecord`、`MuteTwice_DoesNotToggleBack`、
  `PrivacyMute_SaveFailure_DoesNotMute`。

### A-03 恢复必须读回确认且按端点归属

- 只有写入后读回「同端点 + 音量一致 + 静音一致」才移除记录；未确认保留记录并报告 `partial_success`。
- 默认设备切换后，旧端点记录不应用到新端点；同名不同端点 ID 同样拒绝。
- 删除状态文件失败 = 未清除，必须保留可恢复状态。
- **验证**：`Restore_Unverified_KeepsRecordAndReportsPartial`、`Restore_ClearFailure_ReportsPartialAndKeepsRecord`、
  `DefaultDeviceChange_DoesNotApplyOldRecordToNewDevice`、`SameDeviceName_DifferentEndpointId_RefusesRestore`。

### A-04 隐私联动静音精确恢复进入前状态

- 进入前 `muted=true` → 退出后仍静音；进入前未静音 → 退出后取消静音；音量数值始终恢复为进入前值。
- 音频失败不得掩盖窗口/亮度的真实结果；隐私可进入 `active`，整体结论降级为部分完成。
- 隐私音频记录与亮度快照、最低音量记录互不覆盖；崩溃/重启后仍可恢复。
- **验证**：`PrivacyAudioTests` 6 项（含 `Enter_WhenOriginallyMuted_ExitStaysMuted`、
  `Exit_WhenAudioRestoreFails_ReportsPartialAndKeepsRecord`、`CrashRecovery_RestoresPrivacyAudio`）。

### A-05 多电脑音频逐台隔离，不得以偏概全

- 每台电脑的默认端点、恢复记录、凭据、运行时缓存独立；批量音量是客户端并发扇出。
- 只有全部目标真实可用且全部静音才可显示“全部静音”；音量不同必须显示“音量不同”，不得用平均值。
- 离线设备跳过且不排队；批量结果逐台呈现。
- **验证**：`AudioSummaryTest` 7 项、`BatchDispatchTest`（既有离线/并发/隔离断言）、
  `MultiAgentIntegrationTests`（逐 Agent 凭据/记录隔离）；真实多台物理电脑待实机验收。

### 当前判定

| 不变量 | 代码级状态 | 仍未闭合 |
|---|---|---|
| A-01 | 已闭合 | 真实手机 TalkBack 对“已静音 + 65%”的朗读顺序未验证 |
| A-02 | 已闭合 | 真实音频服务异常/磁盘只读等系统级故障未实机注入 |
| A-03 | 已闭合 | 真实 USB/蓝牙/HDMI 端点重连未验收 |
| A-04 | 已闭合 | 真实硬件插拔期间进入/退出隐私未验收 |
| A-05 | 代码级闭合 | 多台物理电脑的真实独立音量与恢复未验收 |

> 结论：音频不变量在**已实现路径**上由自动化测试覆盖；真实硬件组合与多台物理电脑仍未验收，
> 因此不得宣称“公开发布 GO”。
