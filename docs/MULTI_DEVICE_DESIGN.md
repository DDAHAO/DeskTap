# MULTI_DEVICE_DESIGN.md — V1.1.0 多电脑架构设计

> 适用范围：Android 端多电脑（多 Agent）身份、凭据、调度与隔离设计。
> 协议字段以 `protocol/PROTOCOL.md` 为唯一权威来源；批量结果语义见 `docs/BATCH_COMMAND_SEMANTICS.md`；
> 数据迁移见 `docs/DEVICE_MIGRATION.md`；验收清单见 `docs/MULTI_DEVICE_ACCEPTANCE.md`。
>
> 本文所有结论均来自当前分支源码，标注为「设计意图（无代码强制）」或「待实机验收」的条目除外。

## 1. 身份模型：设备身份永远是 machineId，绝不是 IP 或主机名

### 1.1 身份的来源

| 环节 | 事实 | 代码位置 |
|---|---|---|
| PC 端生成 | 首次运行生成 `Guid.NewGuid()`，落盘 `machine-id.txt`，此后固定 | `windows/src/DeskTap.Server/Infra/AppData.cs:18-29` |
| PC 端上报 | `/pair/complete` 与 `/status` 返回 `pc_id` / `agent_id` = 该 GUID | `windows/src/DeskTap.Server/HttpApi/ApiServer.cs:176-179`、`windows/src/DeskTap.Server/DeskTapHost.cs:195-201` |
| mDNS TXT | `id=<machineId>`，与 `name/fp/v/os` 一同广播 | `windows/src/DeskTap.Server/Discovery/MdnsResponder.cs:199-205` |
| 手机端落盘 | `PairedPc.pcId`（`@SerialName("pc_id")`） | `android/.../core/store/DeviceRepository.kt:37` |

`pcId` 不由 IP、主机名、端口派生（`DeviceRepository.kt:29-33` 的注释即为该约束的声明处）。
显示名与身份彻底解耦：PC 端用户自定义名只影响 `DisplayName`，改名不影响身份
（`DeskTapHost.cs:51-58`），因此改名不会破坏配对、凭据或待恢复记录。

### 1.2 一条记录 = 一台电脑

- 写入按 `pcId` 去重：`addDevice()` 先 `filterNot { it.pcId == device.pcId }` 再追加
  （`DeviceRepository.kt:197-211`，去重在 206 行）。
- IP 变化走 `updateAddress(pcId, host, port)`，只改地址字段，不新建记录
  （`DeviceRepository.kt:213-215`；UI 入口 `ui/DeviceDetailScreen.kt:525`；
  控制层 `control/ControlCenter.kt:619-624` 在改址后立即丢弃该设备的客户端缓存并重新探活）。
- 重新配对同一台电脑（`pcId` 相同）时，`persistPaired()` 复用既有的 `userLabel` 与 `sortIndex`，
  只替换凭据（`ControlCenter.kt:548-579`，其中 557、565-567 行为保留逻辑）；
  首次配对的电脑成为默认目标，后续新增不会抢走默认位
  （`ControlCenter.kt:570` → `makeDefault = repo.defaultPcId.value.isNullOrBlank()`）。

## 2. 凭据隔离：为什么两台电脑不可能串凭据

同一台手机对多台电脑分别持有独立的 `apiKey` 与证书指纹：

1. **存储层逐台独立**：`PairedPc.fingerprint` / `apiKeyEncrypted` 是记录内字段
   （`DeviceRepository.kt:43-45`），`apiKey` 用 AndroidKeyStore AES-GCM 解密后才使用（`DeviceRepository.kt:68`）。
2. **客户端按 pcId 缓存**：`ControlCenter.clients: ConcurrentHashMap<String /*pcId*/, PcClient>`
   （`ControlCenter.kt:91`），缓存键有效性由「代次指纹」`host:port:fingerprint:apiKeyEncrypted` 判定
   （`ControlCenter.kt:93-94,136-147`）。任一要素变化即重建该设备的 `PcClient`，绝不复用其他设备的实例。
3. **认证头逐请求构造**：`PcClient` 只持有自己的 `deviceId`/`apiKey`（`core/net/PcClient.kt:20-26,56`），
   全部端点经唯一入口 `execute()` 透传凭据（`PcClient.kt:132-146`），
   `HttpCore` 用**该请求所属设备**的凭据现算 `Authorization`（`core/net/HttpCore.kt:89-91` → `HttpCore.kt:46-51`）。
4. **类型不可互换**：`deviceId` 与 `apiKey` 是两个不同的 value class（`core/net/AuthCredentials.kt:10-25`），
   签名调用使用命名参数（`HttpCore.kt:46-51`）。第一轮审计 P0-01（参数顺序颠倒导致全量 401）
   在此从「运行时静默失败」变为「编译期不可表达」。
5. **TLS 连接按指纹复用**：`HttpCore.clients` 以证书指纹为键缓存 `OkHttpClient`
   （`HttpCore.kt:30-43`）。指纹相同才复用连接池——**注意**：连接池共享只到传输层，
   身份仍由逐请求的 `Authorization` 决定，因此即便两台电脑被记录为同一 `host:port:fp`，
   请求头也不会互换（回归测试 `android/app/src/test/.../DeviceIsolationTest.kt:60-85` 用 MockWebServer
   断言两条请求的 `Authorization` 互不含对方 deviceId）。
6. **空身份不发请求**：本机 `deviceId` 未就绪时 `PcClient.forDevice/forPairing` 直接 `require` 失败
   （`PcClient.kt:45-52`；回归 `DeviceIsolationTest.kt:124-131`），避免深链干净冷启动时发出空 `device_id` 配对请求。

## 3. 运行时状态：一切以 pcId 为键

`ControlState`（`ControlCenter.kt:40-72`）：

- `devices: List<PairedPc>` + `runtime: Map<String /*pcId*/, DeviceRuntime>`。
- **不存在**「当前唯一电脑」这类全局可变量，因此不存在跨电脑凭据/状态串用的可能。
- `onlineCount` 按 `runtime[pcId].link == ONLINE` 统计（`ControlCenter.kt:51`）。
- `activeTargets` 按模式解析（`ControlCenter.kt:57-65`）：
  `ALL` → 全部 pcId；`MULTI` → 已选且仍存在的 pcId；`SINGLE` → 选中项，否则默认电脑，否则第一台。
- `pendingRestore()` 只列出「磁盘/在线探测显示仍有待恢复现场」的电脑（`ControlCenter.kt:69-71`）。

设备增删时收敛状态：`syncDevices()` 会裁剪 `runtime`、`selected`，并删除已消失 pcId 的客户端与其代次键
（`ControlCenter.kt:110-127`）。因此**解除配对一台电脑不会触碰其他电脑**：

- `unpair(pcId)` → `repo.removeDevice(pcId)` + `invalidateClient(pcId)` + 从 runtime/selected 中移除该 pcId
  （`ControlCenter.kt:608-616`）。
- 存储侧 `removeDevice()` 只过滤目标 pcId，若删的是默认电脑则把默认位交给剩余 `sortIndex` 最小者，
  并同步剔除磁贴/小组件目标中的该 pcId（`DeviceRepository.kt:247-261`、`330-341`）。
  `ALL_TARGETS`（`DeviceRepository.kt:359`，值 `listOf("__all__")`）指向「全部」这一语义，
  删除成员后其含义自动收缩为剩余设备（`pruneWidgetConfigs` 对此值原样保留，`DeviceRepository.kt:337-339`）。

## 4. 证书失败隔离

- 指纹校验发生在 `PinnedTrustManager.checkServerTrusted`，不匹配抛 `CertificateException`
  （`core/net/PinnedTls.kt:22-30`）；TLS 层的 `SSLException` 在 `HttpCore` 中被归类为
  「证书校验失败」而不是普通网络故障（`HttpCore.kt:107-112`、`143-150`）。
- `ControlCenter.linkOf()` 把它映射为该设备的 `DeviceLink.CERT_ERROR`（`ControlCenter.kt:299-305`），
  只写入该 pcId 的 runtime。`DeviceLink` 五态语义互不合并：
  `UNKNOWN / ONLINE / OFFLINE / UNAUTHORIZED / CERT_ERROR`（`control/BatchDispatch.kt:21-40`）——
  离线、被撤销、证书异常对用户是三种不同的处理动作（重试 / 重新配对 / 在电脑端确认证书重装）。
- 批量下发前的前置检查把这三种情形**分别处理，绝不混为「离线跳过」**（`ControlCenter.kt:366-380`）：
  `ONLINE` 直接执行；`OFFLINE` → `SKIPPED_OFFLINE`（「电脑离线，未执行（不会延后自动执行）」）；
  `UNAUTHORIZED` → 该台记为 `FAILED`，文案「该电脑已撤销本机授权或凭据失效，请在电脑端重新配对（不影响其他电脑）」；
  `CERT_ERROR` → 该台记为 `FAILED`，文案「该电脑证书与已记录指纹不一致，请核对指纹后重新配对（不影响其他电脑）」；
  其余（`UNKNOWN`）先做一次 2.5s 探活，探活不通过同样按离线跳过。
  证书可疑/被撤销的设备**不再下发指令**（避免误执行），其余设备照常执行。
- 回归测试：`DeviceIsolationTest.kt:88-121`（一台证书异常，另一台真实完成 `/status`）。

## 5. 批量调度（`control/BatchDispatch.kt`）

`BatchScheduler.run()` 是纯调度逻辑、无 Android 依赖，前置检查与执行由调用方注入
（`BatchDispatch.kt:194-219`），因此可被 JVM 单测完整覆盖（`android/app/src/test/.../BatchDispatchTest.kt`）。

| 机制 | 实际实现 | 位置 |
|---|---|---|
| 目标快照固定 | 入口 `targets.distinctBy { it.pcId }`，`snapshot` 贯穿整批 | `BatchDispatch.kt:201-202` |
| 跨电脑并行 | 每设备一个 `async(Dispatchers.IO)`，全局 `Semaphore(maxParallel)` | `BatchDispatch.kt:221-234`（信号量 `:228`） |
| 并发上限 | `DEFAULT_PARALLEL = 4`（`ControlCenter` 使用默认值） | `BatchDispatch.kt:270-274` |
| 同机串行 | `perPcLocks: pcId → Mutex`，同设备指令串行，避免亮度/窗口/隐私互踩 | `BatchDispatch.kt:180,249` |
| 单台超时 | `withTimeout(commandTimeoutMs)`，默认 `DEFAULT_COMMAND_TIMEOUT_MS = 12_000`；`ControlCenter.execOn` 内层再收紧 1 秒 | `BatchDispatch.kt:250,273`；`ControlCenter.kt:405,426` |
| 离线跳过 | `precheck` 返回结论即跳过（不发请求、不阻塞整批），判定见 `ControlCenter.batchNow` | `BatchDispatch.kt:246-247`；`ControlCenter.kt:366-380`；探活 `ControlCenter.kt:160-163` |
| 防连点 | `inFlight` 集合以 `command\|sorted(pcIds)` 为键；重复点击整批判为 `NOT_ATTEMPTED`，不堆积任务 | `BatchDispatch.kt:181,205-212,267-268` |
| 单台失败隔离 | 超时/异常仅记为该设备的 `FAILED`，其他设备结果保留 | `BatchDispatch.kt:253-257` |

指令集合是白名单枚举 `BatchCommand`（显示桌面 / 恢复窗口 / 最低亮度 / 恢复亮度 / 隐私进入 / 隐私退出 / 恢复现场），
与协议端点一一对应（`BatchDispatch.kt:57-65`），**不含任何远程命令执行能力**。

### 5.1 「离线设备绝不排队延后执行」的实现方式（诚实说明）

- 行为保障在调用方：`ControlCenter.batchNow` 的 `precheck` 在**下发时刻**按该设备当前 runtime 判定，
  离线即返回 `SKIPPED_OFFLINE` 并附文案「电脑离线，未执行（不会延后自动执行）」
  （`ControlCenter.kt:366-380`）；调度器见 `precheck` 非 null 就直接采用该结论、不进入执行分支
  （`BatchDispatch.kt:246-247`）。整批结果是一次性产物（`BatchOutcome`，`BatchDispatch.kt:107-161`），
  **没有任何跨进程/跨时段的待执行队列**，因此电脑稍后上线也不会补执行隐私/亮度指令。
- `BatchCommand.neverQueueForOffline`（`BatchDispatch.kt:67-71`）目前是**设计意图声明，代码中未被读取**
  （全仓仅此一处定义）。真正的约束由上述跳过逻辑与「无持久化队列」结构性保证。后续如新增重试队列，
  必须显式实现并消费该标志。
- 同理，`BatchScheduler.isInFlight()`（`BatchDispatch.kt:184-185`）是对外查询用的公开辅助方法，
  当前 `ControlCenter` 并未调用它；拒绝重复下发是在 `run()` 内部完成的。

### 5.2 定向重试

`retryFailed()` 只取上一批的 `retryableIds`（`FAILED` / `SKIPPED_OFFLINE` / `NOT_ATTEMPTED`），
用同一指令重跑该子集（`ControlCenter.kt:389-394`、`BatchDispatch.kt:137-141`）。
`PARTIAL_SUCCESS` 的设备**不在**定向重试集合内（`BatchDispatch.kt:136` 的注释为设计说明），
需在该电脑详情页按逐显示器明细处理——这是有意取舍，避免把「已部分生效」的现场重复覆盖。
注意：被撤销/证书异常的设备在该批中被记为 `FAILED`，因此**会**出现在重试集合里；
重试仍会因同样的前置检查被跳过，直到用户处理完配对/指纹。

## 6. 设备发现（`core/discovery/PcDiscovery.kt`）

- NsdManager，服务类型 `_desktap._tcp.`，`discoverOnce()` 为一次性有限窗口（默认 4 秒），
  Flow 停止收集即 `stopServiceDiscovery`（`PcDiscovery.kt:77-139`，其中 128、133-138）。
- 结果按 `machineId` 累积去重：一次窗口可发现多台电脑；同名但不同 `machineId` 的电脑各自成条
  （`PcDiscovery.kt:39-40,52-68`，去重条件在 58-60 行）。
- `refresh()` 用 `AtomicBoolean` 做互斥：上一轮未结束时的重复调用被忽略，避免监听器/线程堆积
  （`PcDiscovery.kt:42,52-53`）。`forget(machineId)` 在删除/配对后清理缓存条目（`PcDiscovery.kt:71-74`）。
- 发现只负责给出「候选地址 + 指纹 + machineId」；**配对身份仍以 `pc_id` 为准**，
  手工 IP 配对同样经 `PairCompleteData.pcId` 落身份（`ControlCenter.kt:517-538`）。

## 7. 性能与电量取舍

| 取舍 | 实现 | 位置 |
|---|---|---|
| 无常驻轮询 | 仓库与 APP 中不存在 `WorkManager`/`AlarmManager`/常驻 Service；仅前台按需探测 | `AndroidManifest.xml:41-120`（只有 1 个小组件 Receiver + 5 个 `QS_TILE` TileService） |
| 探测触发点 | 进入主页/设备数变化时一次 `refreshAll()`；回到前台 `refresh()`（默认电脑）；单条指令结束后只刷新本批设备 | `ui/DeskTapNav.kt:157,735`；`MainActivity.kt:42-46`；`ControlCenter.kt:339-347` |
| 探测并发受限 | `REFRESH_PARALLEL = 3` 信号量 + 2.5s 短超时，设备数增长不会造成轮询风暴 | `ControlCenter.kt:207-247`（信号量在 216），`ControlCenter.kt:656-661` |
| 已在线免二次探活 | 批量前若该设备 runtime 已 ONLINE 则直接进入执行（`precheck` 返回 null） | `ControlCenter.kt:366-380` |
| 连接复用 | 按指纹缓存 `OkHttpClient`（连接池/TLS 会话复用） | `HttpCore.kt:30-43` |
| 指令耗时预算 | 探活 2.5s、单台批量 12s、单台即时指令 9s | `ControlCenter.kt:657-658`；`BatchDispatch.kt:273` |

## 8. UI 层影响范围控制

- 只有一台电脑时保持 V1.0.2 的轻量体验：不显示目标模式卡与选择步骤（`ControlState.singlePcFlow`，
  `ControlCenter.kt:53-54`；使用处 `ui/DeskTapNav.kt:187,201`）。
- 快捷入口目标显式可配：磁贴共用一组目标（`ui/DevicesScreen.kt:470-509`），
  每个小组件实例独立目标（`widget/QuickWidget.kt:320-419`，写入在 403-407）。
- **未配置时只作用于默认电脑**（`DeviceRepository.resolveTargets`，`DeviceRepository.kt:297-305`；
  空列表 → `listOfNotNull(defaultDevice())`）。绝不因「配对了多台」就默认对全部电脑下发。
- 磁贴/小组件副标题必须显示影响范围（单台名 / N 台 / 全部 / 「全部离线」）
  （`tiles/DeskTapTiles.kt:100-113`）。
- 精确到单台显示器的亮度滑杆只存在于设备详情页，且走 `execOnDevice(pcId, …)` 单设备通道
  （`ui/DeviceDetailScreen.kt:382-391`），批量通道只提供「最低亮度/恢复亮度」这类无歧义指令
  ——原因见 `docs/BATCH_COMMAND_SEMANTICS.md` 第 6 节。

## 9. 自动化测试覆盖与缺口

已覆盖（JVM 单测，`android/app/src/test/java/com/desktap/app/`）：

- 调度语义 14 项：`BatchDispatchTest.kt`（离线跳过、探活失败即跳、`precheck` 区分「未授权」与「离线」`:103`、
  单台超时隔离、同机串行、跨机并行、并发上限、防连点、目标快照固定、去重、
  全 NO_OP/全 FAILED 聚合、「成功+离线」绝不得称全部成功）。
- 设备隔离 3 项：`DeviceIsolationTest.kt:60,88,124`。
- 结果解释 26 项：`OperationOutcomeTest.kt`（四态、未确认读回、隐私未完全遮蔽、窗口待恢复计数）。
- 迁移 6 项：`LegacyMigrationTest.kt`（见 `docs/DEVICE_MIGRATION.md`）。

已覆盖（Windows 侧多 Agent 集成测试，`windows/tests/DeskTap.Tests/MultiAgentIntegrationTests.cs`）：

- 3 个 Agent 实例各有独立 `machineId` 与独立自签证书指纹，且**同一主机名/同一 IP 下身份仍互不相同**
  （`:118-143`）；`cert-fp` 在配对前即返回 `hostname` / `agent_version`。
- 自定义设备名只改显示、不改身份（`:145-169`）。
- 凭据不可跨 Agent 使用：用 A 的 apiKey 请求 B → 401 `UNAUTHORIZED`（`:173-190`）。
- 一台 Agent 撤销授权不影响其他 Agent（`:192-211`，返回 `DEVICE_REVOKED`）。
- 同一手机配对 3 台得到 3 份不同 apiKey，新增/删除一台不覆盖其他台的凭据（`:213-230`）。
- 3 台并发 `/status` 各自返回自己的 machineId，不串台（`:234-252`）。
- 指纹不匹配的握手按**单台**失败，其他台不受影响（`:254-275`）。
- 待恢复记录是**逐 Agent 文件**，一台的亮度快照不会出现在另一台的 `/status`（`:279-300`）。
- **该测试的边界必须如实声明**（文件头 `:12-20` 已写明）：它是**同一台物理电脑上的 3 个逻辑独立 Agent**，
  共享同一块物理显示器与同一个桌面会话，因此**不**断言跨实例的亮度/窗口互不干扰——
  那需要 3 台真实电脑（见 `docs/MULTI_DEVICE_ACCEPTANCE.md`）。

**尚未覆盖（必须实机/人工验收）**：真实多台 PC 的端到端、真实 Wi-Fi 下 mDNS 多台并发发现、
真机小组件多实例分别绑定不同电脑、磁贴目标配置持久化后的冷启动首击、
真实 IP 变更（DHCP 续约）后的自动改址、真实证书重装（Agent 重装）后的人工指纹核对、
真实多台显示器/亮度/窗口的物理互不干扰。逐项见 `docs/MULTI_DEVICE_ACCEPTANCE.md`。

## 10. 系统音量（V1.2.0）

- 音频状态同样是**每台电脑各自**的默认输出端点状态，运行时以 `pcId` 为键存入 `DeviceRuntime.audio`；
  批量音量/静音由既有 `BatchScheduler` 扇出，不新增第二套批量系统。
- 恢复记录按 **端点 ID** 归属，每台电脑的 `audio-recovery.json` 完全独立；
  `RESTORE_VOLUME` 对每台读取自己的原始值，绝不统一恢复成固定值。
- 离线设备在 `precheck` 阶段直接跳过，不排队；批量结果逐台列出。
- 多目标音量聚合（`AudioSummary`）只在全部目标真实可用且全部静音时报告“全部静音”；
  音量不同显示“音量不同”，不使用平均值。
- 磁贴/小组件仍使用既有目标配置（默认只控制默认电脑），不因新增音量功能而改变目标隔离规则。
