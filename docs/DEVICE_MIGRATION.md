# DEVICE_MIGRATION.md — V1.0.2 单电脑 → V1.1.0 多电脑数据迁移

> 结论先行：**存储层迁移是自动、幂等、无需重新配对的**；
> 但由于 APK 签名密钥在 v1.0.0/v1.0.1/v1.0.2 之间轮换过，**跨签名密钥的覆盖安装本身不可能**，
> 因此对绝大多数老用户而言，实际路径是「卸载 → 全新安装 → 重新配对」，而不是「升级后自动迁移」。
> 本文同时记录这两件事，避免把前者当成可承诺的升级路径。

## 1. 存储位置与键

DataStore（Preferences）文件名 `desktap_store`（`android/app/src/main/java/com/desktap/app/core/store/DeviceRepository.kt:20`）。

| 键 | 类型 | V1.0.2 | V1.1.0 | 定义位置 |
|---|---|---|---|---|
| `devices_json` | String(JSON 数组) | 单台电脑对象 | **同一字段，变为 1..N 台电脑数组** | `DeviceRepository.kt:100` |
| `default_pc_id` | String | 已有 | 沿用（迁移后确保存在且指向有效设备） | `DeviceRepository.kt:101` |
| `theme_mode` | String | 已有 | 不变 | `DeviceRepository.kt:102` |
| `self_device_id` | String | 已有 | 不变（本机 deviceId，认证头身份） | `DeviceRepository.kt:103` |
| `schema_version` | Long | **不存在** | **新增**，迁移完成写 `2` | `DeviceRepository.kt:104`、`LegacyMigration.kt:19` |
| `tile_targets_json` | String(JSON 数组) | **不存在** | 新增：5 个磁贴共用的控制目标 pcId 列表 | `DeviceRepository.kt:105` |
| `widget_configs_json` | String(JSON 对象) | **不存在** | 新增：`glanceId → pcId 列表`，逐小组件实例 | `DeviceRepository.kt:106` |

新增的两个目标键**不参与迁移写入**：首次加载时缺省为空（`refreshInMemory()` 读不到即为空列表/空映射，
`DeviceRepository.kt:343-353`），语义为「只控制默认电脑」（`resolveTargets`，`DeviceRepository.kt:297-305`）。
这保证升级后磁贴/小组件的行为与 V1.0.2 完全一致，不会因为「突然控制全部电脑」而惊吓用户。

## 2. `PairedPc` 字段的变化

V1.0.2 的对象只有 `pc_id / pcName / host / port / fingerprint / apiKeyEncrypted`。
V1.1.0 在同一序列化类上新增带默认值的字段（`DeviceRepository.kt:36-61`）：
`userLabel`、`hostname`、`protocol`、`agentVersion`、`sortIndex`、`lastConnectedAt`、
`monitorCount`、`capabilities`、`lastKnown`（嵌套 `DeviceLastKnown`，`DeviceRepository.kt:77-86`）。

反序列化使用 `Json { ignoreUnknownKeys = true }`（`DeviceRepository.kt:98`；迁移纯函数内同样配置，
`LegacyMigration.kt:28`），因此：

- **老数据缺字段** → 走 Kotlin 默认值（`sortIndex=0`、`lastKnown=DeviceLastKnown()` 等），不会抛异常；
- **新数据多字段**（回滚到旧版本，或未来版本再扩展）→ 未知字段被忽略，已识别字段照常读出。

## 3. 迁移到底做了什么

### 3.1 触发点

`load()` 读取 `schema_version`，缺失按 `0` 处理；`0 或 1 < 2` 即执行迁移（`DeviceRepository.kt:135-136`）。
`SCHEMA_VERSION_LEGACY = 1`（`DeviceRepository.kt:23`）目前只是可读性常量，**未被任何代码读取**；
判定完全依赖 `version < SCHEMA_VERSION_CURRENT`，因此无 `schema_version` 键的老安装同样会被正确识别为待迁移。

### 3.2 纯函数（可单测的部分）

`LegacyMigration.migrate(rawDevices, rawDefault)`（`android/.../core/store/LegacyMigration.kt:31-55`）：

1. `rawDevices` 为 null/空白 → `changed=false`，原样返回（`LegacyMigration.kt:32-34`）。
   全新安装走这一条，不产生任何写入。
2. JSON 解析失败 → **原样返回输入字符串**，`changed=false`，`reason="设备数据无法解析，已保留原样…"`
   （`LegacyMigration.kt:35-39`）。绝不用空列表覆盖磁盘上的配对数据。
3. 解析成功但列表为空 → 只在「`default_pc_id` 原本有值」时标记变更，并把默认值清掉（`LegacyMigration.kt:40-42`）。
4. 正常路径：逐条 `copy(sortIndex = if (d.sortIndex >= 0) d.sortIndex else i)` 补齐排序号；
   默认电脑 = 现有 `default_pc_id`（须仍存在于列表中），否则回退为列表第一台（`LegacyMigration.kt:44-46`）；
   仅当重新编码后的字符串与原值不同、或默认值变化时才标记 `changed=true`（`LegacyMigration.kt:47-48`）。
   **`pcId`、`apiKeyEncrypted`、`fingerprint`、`host`、`port` 逐字继承**——迁移不触碰任何凭据材料。

### 3.3 写回（DataStore 侧）

`DeviceRepository.migrate()`（`DeviceRepository.kt:146-157`）：

```kotlin
context.dataStore.edit { prefs ->
    if (result.changed) { prefs[keyDevices] = …; result.defaultId?.let { prefs[keyDefault] = it } }
    prefs[keySchema] = LegacyMigration.TARGET_VERSION      // 恒为 2
}
```

- 全部写入在**同一个 `edit {}` 块**内完成：DataStore 的 edit 是「读-改-写」串行事务，
  对外呈现为一次性原子替换，不会留下「devices 已改、schema 未改」的半程状态。
- 无论 `changed` 与否都会写 `schema_version=2`，因此老数据只迁移一次；后续启动直接跳过（`DeviceRepository.kt:135`）。
- 迁移后同步内存态：`_defaultPcId = result.defaultId`；`changed` 时再 `refreshInMemory()` 重读（`DeviceRepository.kt:155-156`）。
- **老字段一律保留**：迁移只做「补字段 + 写版本号」，不删除、不重命名任何既有键
  （`default_pc_id` / `self_device_id` / `theme_mode` 原样可用）。

### 3.4 崩溃/中断安全性

| 风险 | 实际防护 | 证据 |
|---|---|---|
| 迁移中途进程被杀 | DataStore 单次 edit 原子落盘；未完成则下次启动仍按 `schema_version < 2` 重新执行 | `DeviceRepository.kt:135-136,146-157` |
| 重复执行造成漂移 | 纯函数重编码是规范化的，`changed` 比较的是「字符串是否真的不同」，第二次执行 `changed=false` | `LegacyMigration.kt:47-48`；测试 `LegacyMigrationTest.kt:37-47` |
| 迁移逻辑遇到不认识的结构 | 解析失败即「保留原样、不清空」 | `LegacyMigration.kt:35-39`；测试 `LegacyMigrationTest.kt:50-57` |
| 数据来自**更新**的版本（回滚场景） | `ignoreUnknownKeys` + 带默认值的字段，未知键被忽略、已迁移数据不被重写 | `LegacyMigration.kt:28`；测试 `LegacyMigrationTest.kt:82-95` |
| `default_pc_id` 指向已不存在的设备 | 回退为第一台（迁移与每次加载都做同一层校验） | `LegacyMigration.kt:45-46`、`DeviceRepository.kt:127-128,347-348`；测试 `LegacyMigrationTest.kt:72-79` |

**诚实补充（不是缺陷，但必须知道）**：`decodeDevices()` 在解析失败时返回空列表
（`DeviceRepository.kt:322-324`）。所以如果磁盘上的 `devices_json` 已经损坏，
迁移会保留原始字符串（不覆盖），但内存设备列表为空，UI 表现为「尚未配对」。
此时用户仍需重新配对——**迁移保证的是「不破坏数据」，不是「必然救回损坏数据」**。

## 4. 用户可见结果

- 老版本已配对的那台电脑在 V1.1.0 中成为**列表里的第一台，同时是默认电脑**
  （`LegacyMigration.kt:45-46` + `DeviceRepository.kt:127-128`）。
- **无需重新配对**：`pcId`、证书指纹、KeyStore 加密的 apiKey 全部继承，
  认证头与 TLS pin 与升级前逐字节相同（`PairedPc` 字段 `DeviceRepository.kt:37-45`）。
- 磁贴/小组件保持「只控制默认电脑」，直到用户显式配置目标（`DeviceRepository.kt:297-305`）。
- 详情页展示的 `hostname`、`monitorCount`、`lastKnown` 在第一次成功探测后才填充
  （`ControlCenter.persistKnown()`，`ControlCenter.kt:261-283`）；升级后未联网探测前显示为默认值，
  UI 不得（也未）把它当成当前真实状态。

## 5. 已知且未变更的发布限制：跨签名密钥无法覆盖安装

V1.1.0 的存储迁移逻辑本身与签名无关，但**用户能否走到这段逻辑**取决于能否装上 APK：

- v1.0.0 / v1.0.1 / v1.0.2-rc.1 的 APK 使用了**不同的签名密钥**（旧密钥已灭失），
  Android 不允许不同签名密钥之间覆盖安装。
  依据：`remediation-round2/KNOWN_LIMITATIONS.md` 第 7 条、`releases/v1.0.2-rc.1/README.md`「从旧版本升级（重要）」。
- **卸载会清除手机本地 DataStore 与 AndroidKeyStore 条目**，即配对数据随卸载消失。
- 因此对 v1.0.0/v1.0.1/v1.0.2 老安装包用户，唯一可行路径是：
  **卸载旧 APK → 安装 V1.1.0 → 重新逐台配对（可配对多台）**。
  本文第 3 节的自动迁移只对「已经用 V1.1.0 同签名密钥安装过、后续升级到 V1.1.x 补丁版本」的用户生效。
- **禁止对用户承诺「老版本升级后自动继承多电脑」**——该路径在当前签名现实下不存在。
  签名密钥备份 SOP 仍待用户执行（`remediation-round2/KNOWN_LIMITATIONS.md` 第 8 条）；
  V1.1.0 起必须使用同一 keystore，否则再次出现无法覆盖升级。

## 6. Windows 端配套的升级迁移（与 Android 迁移相互独立）

手机侧多电脑化不需要 Windows 端改动，但 V1.1.0 的 Windows 端自身有一项**状态文件迁移**，
因为显示器稳定 ID 的生成方式变了（详见 `docs/BATCH_COMMAND_SEMANTICS.md` 第 4 节）：

- 启动时 `StateMigration.MigrateMonitorIds()` 把 `brightness-snapshot.json` 与 `privacy-state.json` 中
  以旧 GDI 派生 ID 记录的待恢复条目改写为新的稳定 ID，避免待恢复记录变成永远命中不了的孤儿键
  （`windows/src/DeskTap.Core/State/StateMigration.cs:20-28,30-46,48-60`；
  调用点 `windows/src/DeskTap.Server/DeskTapHost.cs:107-115`；
  旧 ID → 新 ID 解析 `windows/src/DeskTap.Core/Monitors/MonitorService.cs:73-89`；
  稳定签名取值链 `windows/src/DeskTap.Core/Monitors/MonitorIdentity.cs:21-61`）。
- 无法解析的条目保持原值不动（不改写即不破坏）。

## 7. 自动化测试覆盖

`android/app/src/test/java/com/desktap/app/LegacyMigrationTest.kt`（6 项，JVM 单测）：

| 测试 | 断言 |
|---|---|
| `legacyRecord_keepsIdentityCredentialsAndFingerprint`（`:24`） | pcId / 加密 apiKey 密文 / 64 位指纹 / 主机名逐字保留，默认电脑 = 该 pcId |
| `migration_isIdempotent`（`:37`） | 第二次执行 `changed=false`，输出与第一次逐字节一致 |
| `corruptedDevicesJson_isPreservedNotWiped`（`:51`） | 解析失败保留原始串、`changed=false`、`reason` 含「无法解析」 |
| `emptyOrMissingData_isNoOp`（`:61`） | null/空输入不写入；空列表 + 悬空默认值时被清理 |
| `staleDefaultId_fallsBackToFirstDevice`（`:73`） | 默认电脑指向不存在设备 → 回退第一台 |
| `futureFields_areNotDestroyed`（`:82`） | 已含 V1.1.0 字段的数据再迁移不产生变化 |

**未覆盖（需真机验收）**：在装有 v1.0.2 数据的真实设备上安装 V1.1.0 后，
真实 DataStore 中的凭据能否解密（AndroidKeyStore 条目是否随卸载丢失 → 见第 5 节，答案会丢失）、
迁移后首条指令是否直接可用而不必重新配对。该项只能人工在真机上按
`docs/MULTI_DEVICE_ACCEPTANCE.md` 的「Legacy」用例验证；由于签名密钥现实，
对 v1.0.0~v1.0.2 用户它等价于「全新安装 + 重新配对」验收。
