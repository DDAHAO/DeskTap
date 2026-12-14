# CHANGELOG

## 1.2.0-rc.8（2026-12-11，个人试用候选）

> 版本：Android `versionCode=8 / versionName=1.2.0`（本轮未重新构建，仍用 rc.7 APK），Windows `1.2.0`。
> 协议仍为 **v1**（本轮无协议变更）。
> 测试：Windows **247/273**（26 项失败全部为本机无 GUI 会话导致记事本窗口未出现，与改动无关；
> 总数 273 = 审查基线 275 减去本轮删除的 2 个恒真测试）。
> 产物与溯源清单：`releases/v1.2.0-rc.8/`。**已发布：tag `v1.2.0-rc.8` + GitHub Releases 预发布候选（2026-12-14）。**
> 发布资产：`DeskTap-v1.2.0-rc.8-win-x64.zip` / `install-windows.ps1` / `SHA256SUMS.txt` / `BUILD_MANIFEST-windows.md`；不含 APK（Android 端本轮未重建，仍用 rc.7 APK）。
> 构建溯源：rc.8 由提交 `b35b5a1` 在干净工作树构建，`BUILD_MANIFEST-windows.md` 标注 **CLEAN**（产物可由该提交重现）；tag 打在发布说明提交上，产物内嵌 `SourceRevisionId` 仍为 `b35b5a1`。

### 显示器 / DDC-CI

- 修正 `dxva2.dll` 两个入口的导出名大小写（`...FromHMonitor` → `...FromHMONITOR`）。
  此前两个 P/Invoke 必然抛 `EntryPointNotFoundException` 并被 `OpenDdcMonitors` 的 `catch` 静默吞掉，
  外接屏 DDC/CI 通道**从未真正生效**；本次为首次生效。
- 保留 `hPhysicalMonitor = 0` 的物理监视器条目（部分 NVIDIA DisplayPort 驱动栈下 0 仍是可用 DDC/CI 通道），
  并跳过 `DestroyPhysicalMonitor(0)`（0 非 dxva2 分配资源，销毁会被拒绝且污染 last-error）。
- 零句柄歧义保护：同一 HMONITOR 下出现多条零句柄时拒绝写入并如实报错。

### 亮度滑块回显失同步修复（Windows UI）

- R1 提交中状态 + 代次校验；R2 `LastApplied` 仅读回确认后更新；R3 `RefreshLive` 丢弃改合并补跑；
  R4 消除枚举重建导致的缓存对象失效；R5 解除 UI 线程与写锁耦合；R6 单一提交入口。
- 提交前审查补修：提交序号（`PendingSeq`）与状态代次（`StateEpoch`）解耦，
  修复「在途期间来回改值 → `CanEcho` 永久 false、该行冻结」；退回已确认值时补跑一次刷新；
  过期提交不再覆盖全局反馈文案。
- 提交确认日志不再把「钳制后的目标值」写成「读回值」，如实标注为上报值 + ±2 容差。

### 提交前审查（只读体检）后的其他修订

- 新增 `.gitattributes`（`* text=auto` + 9 条 `binary`），跨机器不再出现整文件假 diff。
- 删除 `.gitignore` 中已失效的 `!releases/out/uia-probe/` 例外（该工具在本地与 git 历史中均不存在）。
- 删除 2 个恒真测试（`ShouldKeep` 恒为 `true`），保留 `ShouldDestroy` / `ReleaseAll` 的真实断言；
  `ShouldKeep` 方法与调用点保留为决策留痕。
- 修正 4 处顶格缩进（`NativeMethods.cs`、`MonitorService.cs`）。

### 仓库入库规则（2026-12-11 修订）

- 明确 `releases/` **永不入库**：此前 `docs/CORE_INVARIANTS.md` I-08 写「发布产物提交入库」，
  与「`releases/` 从未入库」的实际做法长期冲突（提交前审查 P2-7）。现统一为产物与溯源清单仅本地保留，
  对外发布走 GitHub Releases，溯源靠产物内嵌 `SourceRevisionId` + `BUILD_MANIFEST-*.md` + `SHA256SUMS.txt`。
- 同步修订 `AGENTS.md` 目录职责、`docs/CORE_INVARIANTS.md` I-08、`docs/DISK_MAINTENANCE.md` 的「入 Git」表述；
  本仓库历史中从未入库发布产物（`git log --all -- releases` 为空），已一并修正文档中沿用自开源前旧仓库的
  「可从历史提交取回发布包」「`.git` 含 9 组发布二进制」等失真表述。

### 仍未验证 / 已知限制

- 外接屏 DDC/CI 首次生效：`SetMonitorBrightness` 写入与读回确认已于 2026-12-11 实机验证通过；
  零句柄行为、`DestroyPhysicalMonitor(0)` 跳过的 last-error 影响、多外接屏下的零句柄歧义保护**仍无真机证据**。
- 亮度滑块回显失同步修复已于 2026-12-11 实机验证通过（在途期间来回拖动不再冻结）。
- 26 项 GUI / 记事本类用例仅在无 GUI 会话下运行过（必然失败），未在有 GUI 的机器上复跑。
- 音量滑块同类缺陷（一次松手两次写入、乐观记账、无过期快照门控）**本轮未修复**：
  去掉乐观记账后，写入失败时 `ApplyAudio` 的 `current != _audioLastApplied` 纠正反而会失效，
  需连同在途门控一起设计后再改，故本轮仅记为已知遗留。
- CHANGELOG 缺 rc.2～rc.7 条目（历史欠账，本轮未补）。

## 1.2.0-rc.1（2026-11-29，个人试用候选）

> 版本：Android `versionCode=5 / versionName=1.2.0`，Windows `1.2.0`。
> 协议仍为 **v1**（音频为向后兼容的增量字段，见 `protocol/PROTOCOL.md` 顶部 v1.2.0 修订记录）。
> 测试：Windows **186/186**、Android JVM **93/93**、多设备跨端 E2E **56/56**（release APK）。
> 产物与中文指南：`releases/v1.2.0-rc.1/`。**未创建正式 tag，不宣称公开发布 GO。**

### 系统音量控制（真实 Windows Core Audio）

- Windows 新增 `DeskTap.Core/Audio`：`IMMDeviceEnumerator` → 默认多媒体端点（eRender/eMultimedia）
  → `IAudioEndpointVolume`，真实读写主音量/静音；`IAudioEndpointVolumeCallback` 感知外部调节，
  `IMMNotificationClient` 感知默认设备切换与插拔；全部 COM 调用集中于 MTA 线程并成对释放。
- 状态模型区分 `volume=0`、`muted=true`、二者组合；静音不改变音量数值，取消静音不擅自改音量。
- 新增 `/api/v1/audio`：`get/set/mute/unmute/minimum/restore`；显式目标状态、幂等、读回确认；
  `verified=false` 表示已下发但未读回确认，绝不呈现为成功。
- 恢复事务：`audio-recovery.json` 以端点 ID 归属，先读取原始值 → 落盘并回读校验 → 才修改；
  恢复成功且读回一致才清除；默认设备切换后拒绝把旧记录应用到新设备；重启后仍可恢复。
- 隐私模式新增“同时静音系统音频”选项（逐台电脑、默认关闭）：进入前保存原始音量+静音，
  退出按记录精确恢复（原本静音则退出后仍静音）；音频失败不掩盖窗口/亮度结果。
- Android：首页快捷磁贴新增智能静音/最低音量/恢复音量；单机音量卡片（设备名、百分比、静音状态、
  滑块、静音/取消静音、最低、恢复）；多目标卡片如实展示“音量不同/静音状态不同”，
  支持统一设置与逐台恢复；设备详情页独立音量控制。
- 小组件新增“音量控制”用途（按实例配置，紧凑/大尺寸分别 2/4 个操作）；
  快捷磁贴新增“系统静音”（按真实状态高亮，点击使用明确 MUTE/UNMUTE 目标，混合状态不高亮）。
- Windows：概览音量卡片、设置页隐私联动静音、托盘静音/取消静音/最低音量/恢复音量；
  “恢复全部现场”扩展为窗口 + 亮度 + 音量。

### 测试与证据

- Windows 186/186：原 141 项全部保留；新增 37 项音频业务、6 项隐私联动、2 项 HTTP 契约。
- Android JVM 93/93：原 75 项全部保留；新增音频聚合、协议兼容、结果解释 18 项。
- E2E 56/56：release APK ↔ 3 个隔离 Agent；新增真实音量设置/读回、最低音量、恢复、
  静音/取消静音、待恢复记录与批量基线检查。
- 真实 Core Audio 探针：设置/静音/最低/恢复全部读回确认；发现并修复
  `SetMute` 返回 `S_FALSE(1)` 被误判为失败的问题（COM 约定只有负 HRESULT 才是失败）。
- 音频测试前记录原始音量/静音并恢复现场（本轮原始 0%/静音，结束后已恢复）；
  未播放任何测试音频。
- 视觉证据：`design-review/audio/`（Android 9 张 + Windows 6 张）；文档：
  `docs/AUDIO_CONTROL_DESIGN.md`、`docs/AUDIO_RECOVERY_SEMANTICS.md`、`docs/AUDIO_ACCEPTANCE.md`。

### 仍未验证 / 已知限制

- 真实多台物理电脑的**不同音量同时存在与逐台恢复**（本轮逻辑 Agent 共享同一物理音频端点）。
- 真实耳机/蓝牙/USB/HDMI 插拔、音频服务停止、无可用输出设备的界面状态。
- 真实手机、真机小组件/磁贴冷启动、UAC 安装、150% DPI/高对比度。
- 安全门禁正式处置与 Authenticode 签名仍未闭环；因此公开发布仍为 **NO-GO**。

## 1.1.0-rc.2（2026-11-29，个人试用候选）

> 版本：Android `versionCode=4 / versionName=1.1.0`，Windows `1.1.0`。
> 构建：工作树基于提交 `46addf8`，含未提交的 UI/文档改动 → `BUILD_MANIFEST` 标注 **DIRTY**，
> 仅作个人试用候选；**未创建 tag，不宣称公开发布 GO**。
> 测试：Windows 141/141、Android JVM 75/75、多设备跨端 E2E 44/44。
> 产物与中文指南：`releases/v1.1.0-rc.2/`。

### 双端 UI/UX 产品化

- **统一设计系统**：新增语义化颜色/字体/间距/圆角令牌，Android 与 Windows 共用同一套视觉语言；
  关闭 Android 动态取色，品牌强调色只用于主操作、选中态与关键状态。
- **Android**：首页重构为「控制目标 → 快捷控制 → 待恢复 → 批量结果 → 我的电脑」；
  新增单台/多选/全部模式与逐台执行结果；设备详情、设置、扫码、首次引导、设备管理全部重做；
  自定义亮度滑块（松手下发、写入中、读回真实值）；批量明细可展开，问题项始终可见；
  深色模式与 130% 字体实测无溢出。
- **Windows**：主窗口改为侧边栏四页（概览/显示器/设备与配对/设置）；
  重做显示器独立控制、内嵌配对二维码、已授权手机、待恢复横幅、设置分组；
  深浅色主题与原生标题栏深色同步；托盘菜单分组并保留紧急恢复入口；
  新增中文服务错误提示（端口无效/占用/权限/证书）。
- **品牌**：原创「显示器 + 偏置触点涟漪」标记，落地 Android Adaptive/Monochrome 图标、
  Windows ICO/托盘图标与小组件标记；矢量源在 `design-review/assets/desktap-mark.svg`。
- **小组件/磁贴**：Glance 响应式布局（紧凑/中尺寸）、深浅色、目标隔离；磁贴保持系统原生样式。

### 测试与真实性

- 修复多设备 E2E 不识别单台反馈「显示桌面：共 1 台，部分完成 1」的问题：
  同时支持成功/部分完成，校验电脑端 `pending`，使用 `feedback-toast-text` 语义 ID；
  E2E 从 40/41 提升到 **44/44**，并补充弹窗/下拉菜单不滚动的点击路径。
- Windows 测试 141/141（含端口占用启动失败）；Android 75/75（9 个测试类，0 失败/0 错误）。
- 保留全部历史审计证据；本轮未删除或弱化旧测试。

### 发布文档修正

- 统一实际构建提交（`46addf8` + DIRTY 工作树）、双端版本、测试数量、已验证/未验证项与已知限制。
- 更正升级说明并实测签名：v1.0.0（`8e2ad8dc…`）不可覆盖安装；v1.0.1 / v1.0.2-rc.1 / v1.1.0-rc.1
  （`11db984b…`）可覆盖升级；卸载会清除手机配对数据。
- 明确未验证：真实手机、真实多台物理电脑、DDC/CI 双屏/热插拔、真机小组件/磁贴冷启动、
  UAC 安装、多网卡 mDNS、150% DPI/高对比度、Authenticode、安全门禁正式处置。

## 1.1.0-rc.1（2026-11-29，候选版本）

> 版本已递增：Android `versionCode=3 / versionName=1.1.0`，Windows `<Version>1.1.0</Version>`。
> 协议仍为 **v1**（全部为向后兼容的增量字段，见 `protocol/PROTOCOL.md` 顶部 v1.1.0 修订记录）。
> **发布状态**：源码已提交（`6dbb461`、`c8f7dbe`），候选包 `releases/v1.1.0-rc.1/`
> 从干净提交重建：`BUILD_MANIFEST-{android,windows}.md` 标注 **CLEAN / 可由该提交重现**，
> EXE 内嵌 `1.1.0+c8f7dbe…`，APK `versionCode=3 / versionName=1.1.0`、签名证书 `11db984b…`，
> `SHA256SUMS.txt` 已通过 `sha256sum -c` 复核。**仍未打 tag**：
> 真实手机 / DDC- CI 双屏 / UAC / 3 台物理电脑的实机验收与官方门禁处置结论未闭环。

### 第三轮审计阻断项关闭

- **B-01 窗口所有权跨进程持久化 + 诚实的恢复核验**：
  新增 `DeskTap.Core/Desktop/WindowOwnership.cs`（只存身份 pid + 进程启动时刻 + 类名 + 标题，不存句柄），
  `ShellDesktopService` 成为唯一所有权人：show **先落盘再承认成果**、记录合并去重不清空、
  restore 逐窗口按身份重解析句柄并复核真实状态（`ShowWindowAsync` + 共用一轮等待），
  挂起/未生效一律 `Blocked` 保留记录；`RestoreAllIconic` 部分失败不再清空记录；
  记录清空必须真删文件，删除失败视为未清除；Agent 重启后生产恢复入口（`/desktop restore`、托盘「恢复窗口」）
  按落盘记录继续可用。
- **B-02 亮度事务 / 写后读回确认 + 显示器标识稳定性**：
  新增 `WriteVerdict{Confirmed/Unverified/Rejected}` 与 `IMonitorWriteVerification`：
  DDC/WMI 写入后**不经缓存读回核对**，读回失败判为 `Unverified`（不再是成功），
  `results[].verified=false` 且 `current=null`，聚合 `outcome` 落到 `partial_success`；
  恢复亮度只有「写入成功且读回确认」才移除快照，未确认/离线一律保留可重试；
  隐私模式热插拔路径改为严格「读原值 → 落盘并回读校验 → 才调暗」；
  新增 `Monitors/MonitorIdentity.cs`：显示器 ID 由 EDID 序列号 / PnP 实例 / WMI 实例等**硬件签名**签发并登记到
  `monitor-ids.json`，快照保存签名做归属校验（签名不符拒绝回写），
  启动时 `State/StateMigration.cs` 把旧 GDI 派生 ID 的待恢复记录改写为稳定 ID。
- **跨端结果语义统一**：`/desktop` 部分成功改为 **HTTP 200 + `outcome="partial_success"` + `pending`**
  （不再用 500 抹掉部分成功），硬失败新增 `DESKTOP_ACTION_FAILED`；
  `/status` 新增 `hostname` / `agent_id` / `agent_version`；`/pair/cert-fp` 新增 `hostname` / `agent_version`；
  `/pair/complete` 新增 `hostname` / `protocol`；亮度结果新增 `verified`；
  隐私进入新增 `desktop_fully_hidden`、退出新增 `windows_pending`。
- **深链干净冷启动修复**：配对入口改用 `DeviceRepository.requireSelfDeviceId()` 等待仓库就绪，
  `PcClient.forPairing/forDevice` 对空 `deviceId` 结构性拒绝（不再发出必被服务端判非法的空身份请求）；
  磁贴/小组件统一 `awaitLoaded()` 后再取目标与判定配对状态，消除冷启动误判「未配对」。

### 多电脑支持（V1.1.0 主特性）

- 一台手机可配对**多台** Windows 电脑：设备身份 = PC 端 `machineId`（GUID），
  绝不以 IP/主机名充当身份；IP 变化只更新地址、不产生重复条目、不需重新配对。
- 逐台隔离：独立的 `apiKey`（AndroidKeyStore 加密）、独立证书指纹 pin、独立运行时状态与客户端缓存；
  某台被撤销 / 证书异常 / 超时 / 离线只影响它自己。
- 批量控制：跨电脑并行（上限 4）+ 同电脑串行 + 逐台超时 + 已知离线跳过（**不排队延后执行**）
  + 同指令同目标防连点 + 目标集合批次内固定；聚合结论为四态，任一台成功不为整体背书。
- 设备管理：默认电脑、备注名、上下排序、解除配对（同步剔除磁贴/小组件目标）、检查/修改连接地址。
- 快捷入口按目标配置：5 个下拉磁贴共用一组目标；每个小组件实例可绑定不同电脑；
  **未配置时只控制默认电脑**，磁贴副标题显示影响范围。
- 单台精确亮度滑杆仅在设备详情页提供（避免跨电脑显示器错误映射）。
- 文档：`docs/MULTI_DEVICE_DESIGN.md`、`docs/DEVICE_MIGRATION.md`、
  `docs/BATCH_COMMAND_SEMANTICS.md`、`docs/MULTI_DEVICE_ACCEPTANCE.md`。

### 数据迁移

- Android 存储 `schema_version` 1 → 2 自动迁移（`core/store/LegacyMigration.kt` 纯函数，幂等）：
  凭据与指纹逐字继承、老字段全部保留、解析失败保留原样不清空、既有设备成为默认电脑。
- **现实限制（未变更）**：v1.0.0/v1.0.1/v1.0.2 的 APK 签名密钥已轮换，**无法覆盖安装**；
  老包用户必须卸载（配对数据随卸载消失）→ 安装 V1.1.0 → 逐台重新配对。不承诺跨签名密钥的升级路径。

### 测试

- 新增 Windows `V110RecoveryTests.cs`（16 项：真实记事本重启恢复、挂起窗口保留记录、
  热插拔三连、未确认写入、签名归属拒绝回写、EDID 签名与登记表、所有权文件往返）。
- 新增 Android JVM 测试：`BatchDispatchTest.kt`（14 项调度语义，含 precheck 区分未授权与离线）、
  `DeviceIsolationTest.kt`（3 项凭据/证书隔离）、
  `LegacyMigrationTest.kt`（6 项迁移）、`OperationOutcomeTest.kt` 扩充跨端结果解释用例。
- 新增 Windows 多 Agent 集成测试 `MultiAgentIntegrationTests.cs`（8 项，HTTP 级）：
  3 个 Agent 实例的 machineId/证书互不相同且不由主机名派生、自定义设备名不改身份、
  跨 Agent 凭据不可互换（401）、单台撤销不影响其他台、同一手机配对 3 台得到 3 份 key、
  并发 `/status` 不串台、指纹不匹配逐台拒绝、待恢复记录为逐 Agent 文件。
  **边界如实声明**：这是同一台物理电脑上的 3 个逻辑实例，共享同一桌面会话与同一块屏，
  不等同于 3 台真机的亮度/窗口互不干扰验收（后者见 `docs/MULTI_DEVICE_ACCEPTANCE.md`）。
- **已知缺口（如实记录）**：HTTP 层缺少 `/desktop` 部分成功→200 与 `DESKTOP_ACTION_FAILED` 的端到端断言；
  真实 DDC/CI 面板、真实 3 台电脑、真机小组件/磁贴的多电脑场景全部待实机验收
  （清单见 `docs/MULTI_DEVICE_ACCEPTANCE.md`）。

## 1.0.2-rc.1（2026-11-28，候选版本）

### 核心状态一致性重建（对应 audit-round2 N-01~N-09 / 第一轮 P0-02）

- **桌面恢复状态机重写**（N-01/N-03/N-04）：show 以真实可见窗口为准（不再依赖内部布尔）；
  待恢复记录合并去重、失败保留可重试；恢复前身份校验 pid+类名+标题；
  `show → privacy.Enter → privacy.Exit` 验收场景修复并经真实记事本窗口回归。
- **亮度恢复事务化**（I-03）：先读原始值并持久化 → 再写入；读取失败/持久化失败的显示器
  **拒绝调暗**；隐私 enter 吸收残留原始值（含离线显示器），绝不把已调暗值当新原始值（N-07）。
- **WMI 写入验证**（N-05）：ReturnValue 可得时检查，并增加写后读回校验（±2 容差）；
  探针实证 .NET 10 System.Management 同步 InvokeMethod 返回 null（写入仍生效），
  以读回校验为权威验证（FIX_PLAN F-3 允许的替代方案）。
- **单一事实来源**（I-04/N-06）：隐私退出/崩溃自愈的未恢复亮度统一移交 brightness-snapshot.json；
  移交失败保留 privacy-state.json；状态文件删除失败留痕不丢记录（N-27）。
- **统一操作结果语义**（N-08/N-09）：协议新增 `outcome`（success/partial_success/failed/no_op）；
  `partialFailure` 收紧为「存在任一失败」；`/privacy enter` 未达 active 返回 500+PRIVACY_ENTER_FAILED；
  Android `OperationOutcome` 逐项解释，失败不再显示成功文案。
- **独立恢复入口**（N-02/I-06）：Android 主页「恢复窗口」+「待恢复现场」提示卡（/status 新增
  pendingRestore 驱动）；磁贴新增「恢复窗口」；「恢复现场」= 退出隐私+亮度+窗口三合一；
  Windows 托盘新增「恢复全部现场」「查看待恢复状态」，紧急恢复部分失败弹窗如实展示（N-20）。
- **崩溃自愈**（N-14）：窗口恢复条件独立于亮度快照数量；空快照也恢复窗口。

### 安全与边界（阶段 E）

- 撤销语义真实实现（N-18）：DeviceStore 记忆已撤销设备 → 401 + `DEVICE_REVOKED`（旧为笼统 UNAUTHORIZED）。
- 网络边界代码级强制（N-17）：非私有/环回网段来源 403 + `NETWORK_BOUNDARY`。
- 配对每 IP 限速（N-19）：10 分钟内 15 次错误凭证即限速，防故意作废令牌 DoS。
- Android 深链/手动 IP 仅允许局域网网段（N-24），公网 IP 拒绝。
- 协议对齐（N-18）：cert-fp 更正为 GET；错误码表补齐 PAIRING_RATE_LIMITED；
  协议版本检查实现（N-29）；设备「删除记录」语义如实说明（N-26）。

### 测试可信度（阶段 F）

- 修复前失败证据：12 项 V1.0.2 回归测试在修复代码前运行失败（evidence/prefix-tests-failed.txt）。
- 修复后：Windows xUnit **112/112**（原 83 全保留）、Android JVM **37/37**（原 14 全保留）。
- 新增跨服务并发测试（minimum×restore、enter×exit、重复 minimum 并发）与固定种子随机序列
  模型测试（6 种子 × 30 步，快照污染/终局恢复断言）。
- 真实窗口回归：真实记事本 show×1/3/10 → restore、show→隐私→退出恢复、用户手动还原再 show、
  挂起窗口失败保留可重试、关闭窗口/Agent 重启场景。
- audit-round2 独立探针复跑：15/17 通过（未修改原始探针）；2 项差异如实记录见 TEST_INTEGRITY。

### 已知限制

- .NET 10 System.Management 同步 InvokeMethod 返回 null（框架行为），ReturnValue 不可得，
  以读回校验为权威验证（本机实测写入生效）。
- mDNS 单查询在多网卡环境接收侧可能观察到 OS 组播回环复制（发送侧为单次 SendTo，代码级证据），
  与第二轮审计结论一致（无法区分发送/接收重复）。
- 待恢复窗口记录不跨进程持久化（Agent 重启后依赖 RestoreAllIconic 自愈路径）。
- 发布 EXE 无 Authenticode 签名（个人分发可接受，公开发布需签名）。
