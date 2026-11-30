package com.desktap.app.core.store

import android.content.Context
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.desktap.app.core.security.SecretStore
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.first
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.MapSerializer
import kotlinx.serialization.encodeToString
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.json.Json

private val Context.dataStore by preferencesDataStore(name = "desktap_store")

/** 存储结构版本（迁移用）：1 = V1.0.x 单电脑，2 = V1.1.0 多电脑 */
private const val SCHEMA_VERSION_LEGACY = 1
private const val SCHEMA_VERSION_CURRENT = 2

/**
 * 一台已配对电脑的记录（V1.1.0 多电脑）。
 *
 * 身份规则：
 *  - [pcId] 是稳定唯一 ID，来自电脑端 machineId（首次运行生成的 GUID，落盘持久化），
 *    **绝不由 IP 或主机名派生**——同一台电脑换 IP 仍命中同一条记录；
 *  - apiKey 经 AndroidKeyStore AES-GCM 加密后存放，逐台独立，永不跨电脑复用；
 *  - fingerprint 为该电脑自签证书的 SHA-256，逐台独立 pin。
 */
@Serializable
data class PairedPc(
    @SerialName("pc_id") val pcId: String,
    /** 电脑端上报的名称（用户自定义设备名，未设置时为主机名） */
    val pcName: String,
    val host: String,
    val port: Int,
    /** SHA-256 证书指纹（64 位 hex） */
    val fingerprint: String,
    /** AES-GCM 加密后的 apiKey（base64(iv+ct)） */
    val apiKeyEncrypted: String,
    /** 手机端用户自定义备注名（空则用 [pcName]） */
    val userLabel: String = "",
    /** 电脑主机名（多台电脑设备名重复时用于辨识） */
    val hostname: String = "",
    val protocol: Int = 1,
    val agentVersion: String = "",
    /** 设备排序（用户可调整，小者在前） */
    val sortIndex: Int = 0,
    /** 最近一次成功连接（epoch millis，0 = 从未） */
    val lastConnectedAt: Long = 0,
    /** 最近一次已知的显示器数量与能力（离线时也可见） */
    val monitorCount: Int = 0,
    val capabilities: List<String> = emptyList(),
    /** 最近一次成功探测到的真实现场（离线展示与待恢复风险提示用） */
    val lastKnown: DeviceLastKnown = DeviceLastKnown(),
) {
    val displayName: String
        get() = userLabel.ifBlank { pcName.ifBlank { host } }

    /** 展示用副标题：优先「主机名 · IP」，同名电脑可区分 */
    val addressLabel: String get() = "$host:$port"

    fun apiKey(): String = SecretStore.decrypt(apiKeyEncrypted)
}

/**
 * 最近一次已知状态快照。
 * 明确语义：这是「最后一次联系上时看到的样子」，不代表当前真实状态；
 * UI 必须与在线探测结果区分展示，离线时不得据此声称现场已恢复/未恢复。
 */
@Serializable
data class DeviceLastKnown(
    val privacy: String = "idle",
    val windowsPending: Int = 0,
    val brightnessPending: Boolean = false,
    val monitorNames: List<String> = emptyList(),
    val brightness: List<Int?> = emptyList(),
    /** v1.2.0：最近一次已知的系统音量与静音状态（离线展示用，不代表当前真实状态） */
    val audioVolume: Int? = null,
    val audioMuted: Boolean = false,
    val audioEndpointName: String = "",
    val audioPending: Boolean = false,
    val capturedAt: Long = 0,
) {
    val hasPending: Boolean get() = windowsPending > 0 || brightnessPending || audioPending
}

/**
 * 设备仓库：多台已配对电脑 / 默认电脑 / 小组件与磁贴目标 / 主题偏好。
 *
 * 迁移（V1.0.2 单电脑 → V1.1.0）：
 *  - 老字段全部保留，新字段走默认值，配对凭据与指纹原样继承，不强制重新配对；
 *  - 迁移在首次加载时执行且幂等（重复执行结果一致），完成后写入 schema_version；
 *  - 迁移过程中任何一步失败都不删除原始数据。
 */
class DeviceRepository(private val context: Context) {

    private val json = Json { ignoreUnknownKeys = true }

    private val keyDevices = stringPreferencesKey("devices_json")
    private val keyDefault = stringPreferencesKey("default_pc_id")
    private val keyTheme = stringPreferencesKey("theme_mode")
    private val keyDeviceName = stringPreferencesKey("self_device_id")
    private val keySchema = longPreferencesKey("schema_version")
    private val keyTileTargets = stringPreferencesKey("tile_targets_json")
    private val keyWidgetConfigs = stringPreferencesKey("widget_configs_json")
    private val keyWidgetModes = stringPreferencesKey("widget_modes_json")

    private val _devices = MutableStateFlow<List<PairedPc>>(emptyList())
    val devices: StateFlow<List<PairedPc>> = _devices

    private val _defaultPcId = MutableStateFlow<String?>(null)
    val defaultPcId: StateFlow<String?> = _defaultPcId

    private val _themeMode = MutableStateFlow("system")
    val themeMode: StateFlow<String> = _themeMode

    /** 本机 deviceId（首次使用生成，用于认证头） */
    private val _selfDeviceId = MutableStateFlow<String?>(null)
    val selfDeviceId: StateFlow<String?> = _selfDeviceId

    /** 首次 load() 完成信号（P2-08：小组件/磁贴冷启动时等待，消除加载竞态） */
    private val loadedSignal = kotlinx.coroutines.CompletableDeferred<Unit>()

    suspend fun load() {
        val prefs = context.dataStore.data.first()
        val list = decodeDevices(prefs[keyDevices])
        val defaultId = prefs[keyDefault]?.takeIf { id -> id.isNotBlank() && list.any { it.pcId == id } }
            ?: list.firstOrNull()?.pcId
        _devices.value = list
        _defaultPcId.value = defaultId
        _themeMode.value = prefs[keyTheme] ?: "system"
        _selfDeviceId.value = prefs[keyDeviceName] ?: java.util.UUID.randomUUID().toString().also { id ->
            context.dataStore.edit { it[keyDeviceName] = id }
        }
        val version = prefs[keySchema] ?: 0L
        if (version < SCHEMA_VERSION_CURRENT) migrate(prefs[keyDevices], prefs[keyDefault])
        else refreshInMemory()
        loadedSignal.complete(Unit)
    }

    /**
     * 幂等迁移（纯函数在 [LegacyMigration] 里，便于 JVM 单测）：
     * 补齐排序号、确保存在默认电脑、写入 schema_version。
     * 不改动 pcId / apiKey / 指纹，因此用户无需重新配对；
     * 迁移失败或数据无法解析时保留原样，绝不清空用户配对。
     */
    private suspend fun migrate(rawDevices: String?, rawDefault: String?) {
        val result = LegacyMigration.migrate(rawDevices, rawDefault)
        context.dataStore.edit { prefs ->
            if (result.changed) {
                prefs[keyDevices] = result.devicesJson ?: ""
                result.defaultId?.let { prefs[keyDefault] = it }
            }
            prefs[keySchema] = LegacyMigration.TARGET_VERSION
        }
        _defaultPcId.value = result.defaultId
        if (result.changed) refreshInMemory()
    }

    /** 等待首次加载完成（幂等；重复调用立即返回） */
    suspend fun awaitLoaded() {
        loadedSignal.await()
    }

    /**
     * 确保本机 deviceId 就绪并返回。
     * 深链干净冷启动直接进入配对流程时，load() 可能尚未完成；同步读取会拿到空串，
     * 服务端会按非法参数拒绝配对——这里强制等待加载并按需生成（幂等）。
     */
    suspend fun requireSelfDeviceId(): String {
        awaitLoaded()
        _selfDeviceId.value?.let { if (it.isNotBlank()) return it }
        val id = java.util.UUID.randomUUID().toString()
        context.dataStore.edit { it[keyDeviceName] = id }
        _selfDeviceId.value = id
        return id
    }

    fun deviceById(pcId: String): PairedPc? = _devices.value.firstOrNull { it.pcId == pcId }

    fun defaultDevice(): PairedPc? {
        val id = _defaultPcId.value
        return _devices.value.firstOrNull { it.pcId == id } ?: _devices.value.firstOrNull()
    }

    /** 按 sortIndex（其次名称）排序后的设备列表 */
    val sortedDevices: List<PairedPc>
        get() = _devices.value.sortedWith(compareBy({ it.sortIndex }, { it.displayName }))

    /**
     * 新增或更新一台电脑（身份 = pcId）。
     *
     * 关键约束（防串扰 / 防误覆盖）：
     *  - 同一 pcId → 更新地址与名称，凭据以新值替换（仅当确实重新配对了才走到这条路径）；
     *  - 不同 pcId 即便 host/port 相同也各自独立保存，绝不互相覆盖 apiKey 或指纹；
     *  - makeDefault=false 时不改变当前默认电脑。
     */
    suspend fun addDevice(device: PairedPc, makeDefault: Boolean = true) {
        context.dataStore.edit { prefs ->
            val current = decodeDevices(prefs[keyDevices])
            val existing = current.firstOrNull { it.pcId == device.pcId }
            val merged = device.copy(
                // 重新配对同一台电脑：保留用户已经改过的备注名与排序位置
                userLabel = device.userLabel.ifBlank { existing?.userLabel ?: "" },
                sortIndex = existing?.sortIndex ?: current.size,
            )
            val updated = current.filterNot { it.pcId == device.pcId } + merged
            prefs[keyDevices] = json.encodeToString(devicesJson, updated)
            if (makeDefault) prefs[keyDefault] = device.pcId
        }
        refreshInMemory()
    }

    /** 仅更新连接地址（IP 变化时命中同一 pcId，不新建设备） */
    suspend fun updateAddress(pcId: String, host: String, port: Int) {
        mutateDevice(pcId) { it.copy(host = host, port = port) }
    }

    suspend fun rename(pcId: String, label: String) {
        mutateDevice(pcId) { it.copy(userLabel = label.trim()) }
    }

    suspend fun setDefault(pcId: String) {
        context.dataStore.edit { it[keyDefault] = pcId }
        _defaultPcId.value = pcId
    }

    /** 重排序：按给定 pcId 顺序重新编号（未列出的设备排在其后） */
    suspend fun reorder(orderedIds: List<String>) {
        context.dataStore.edit { prefs ->
            val current = decodeDevices(prefs[keyDevices])
            val byId = current.associateBy { it.pcId }
            val ordered = orderedIds.mapNotNull { byId[it] } + current.filterNot { orderedIds.contains(it.pcId) }
            val reindexed = ordered.mapIndexed { i, d -> d.copy(sortIndex = i) }
            prefs[keyDevices] = json.encodeToString(ListSerializer(PairedPc.serializer()), reindexed)
        }
        refreshInMemory()
    }

    /**
     * 写入在线探测得到的真实状态（最近连接时间、显示器能力、待恢复现场）。
     * 只碰目标设备，其他设备的凭据与记录不受影响。
     */
    suspend fun recordStatus(pcId: String, block: (PairedPc) -> PairedPc) {
        mutateDevice(pcId, block)
    }

    /** 解除配对：删除本机对该台电脑的记录与加密凭据（其他电脑保持不变） */
    suspend fun removeDevice(pcId: String) {
        context.dataStore.edit { prefs ->
            val current = decodeDevices(prefs[keyDevices])
            val updated = current.filterNot { it.pcId == pcId }
            prefs[keyDevices] = json.encodeToString(devicesJson, updated)
            if (prefs[keyDefault] == pcId) {
                prefs[keyDefault] = updated.minByOrNull { it.sortIndex }?.pcId ?: ""
            }
            // 快捷入口目标同步剔除，避免磁贴/小组件继续指向已删除的电脑
            prefs[keyTileTargets] = pruneTargets(prefs[keyTileTargets], pcId)
            prefs[keyWidgetConfigs] = pruneWidgetConfigs(prefs[keyWidgetConfigs], pcId)
        }
        refreshInMemory()
    }

    suspend fun setThemeMode(mode: String) {
        context.dataStore.edit { it[keyTheme] = mode }
        _themeMode.value = mode
    }

    // ============ 快捷入口目标配置 ============

    /**
     * 磁贴固定控制目标：pcId 列表；空列表 = 仅默认电脑；[ALL_TARGETS] = 全部已配对电脑。
     * 默认「仅默认电脑」——绝不在用户未明确配置时控制全部电脑。
     */
    suspend fun setTileTargets(targets: List<String>) {
        context.dataStore.edit { it[keyTileTargets] = json.encodeToString(stringList, targets) }
        _tileTargets.value = targets
    }

    private val _tileTargets = MutableStateFlow<List<String>>(emptyList())
    val tileTargets: StateFlow<List<String>> = _tileTargets

    /** 单个小组件的控制目标（多个小组件互不干扰） */
    suspend fun setWidgetTargets(glanceId: String, targets: List<String>) {
        val next = _widgetConfigs.value + mapOf(glanceId to targets)
        context.dataStore.edit { it[keyWidgetConfigs] = json.encodeToString(idTargetsMap, next) }
        _widgetConfigs.value = next
    }

    private val _widgetConfigs = MutableStateFlow<Map<String, List<String>>>(emptyMap())
    val widgetConfigs: StateFlow<Map<String, List<String>>> = _widgetConfigs

    suspend fun widgetTargetsOf(glanceId: String): List<String> {
        awaitLoaded()
        return _widgetConfigs.value[glanceId].orEmpty()
    }

    /**
     * 小组件用途（v1.2.0）：control = 快捷控制；audio = 音量控制。
     * 与目标配置一样按实例独立保存；未配置时保持原有快捷控制布局。
     */
    suspend fun setWidgetMode(glanceId: String, mode: String) {
        val next = _widgetModes.value + (glanceId to mode)
        context.dataStore.edit { it[keyWidgetModes] = json.encodeToString(idModeMap, next) }
        _widgetModes.value = next
    }

    private val _widgetModes = MutableStateFlow<Map<String, String>>(emptyMap())
    val widgetModes: StateFlow<Map<String, String>> = _widgetModes

    suspend fun widgetModeOf(glanceId: String): String {
        awaitLoaded()
        return _widgetModes.value[glanceId] ?: WIDGET_MODE_CONTROL
    }

    /** 目标解析（委托给纯函数 [QuickTargets.resolve]，便于 JVM 单测覆盖安全默认值） */
    fun resolveTargets(ids: List<String>): List<PairedPc> =
        QuickTargets.resolve(sortedDevices, ids, _defaultPcId.value)

    // ============ 内部 ============

    private suspend fun mutateDevice(pcId: String, block: (PairedPc) -> PairedPc) {
        context.dataStore.edit { prefs ->
            val updated = decodeDevices(prefs[keyDevices])
                .map { if (it.pcId == pcId) block(it) else it }
            prefs[keyDevices] = json.encodeToString(devicesJson, updated)
        }
        refreshInMemory()
    }

    private val devicesJson = ListSerializer(PairedPc.serializer())
    private val stringList = ListSerializer(String.serializer())
    private val idTargetsMap = MapSerializer(String.serializer(), stringList)
    private val idModeMap = MapSerializer(String.serializer(), String.serializer())

    private fun decodeDevices(raw: String?): List<PairedPc> = raw?.let {
        runCatching { json.decodeFromString(devicesJson, it) }.getOrDefault(emptyList())
    } ?: emptyList()

    private fun decodeWidgetConfigs(raw: String?): Map<String, List<String>> = raw?.let {
        runCatching { json.decodeFromString(idTargetsMap, it) }.getOrDefault(emptyMap())
    } ?: emptyMap()

    /** 删除设备时同步剔除快捷入口目标，避免磁贴/小组件继续指向已删除的电脑 */
    private fun pruneTargets(raw: String?, removedId: String): String {
        val targets = raw?.let { runCatching { json.decodeFromString(stringList, it) }.getOrNull() }.orEmpty()
        return json.encodeToString(stringList, targets.filterNot { it == removedId })
    }

    private fun pruneWidgetConfigs(raw: String?, removedId: String): String {
        val configs = decodeWidgetConfigs(raw).mapValues { (_, v) ->
            if (v == ALL_TARGETS) v else v.filterNot { it == removedId }
        }
        return json.encodeToString(idTargetsMap, configs)
    }

    private suspend fun refreshInMemory() {
        val prefs = context.dataStore.data.first()
        val list = decodeDevices(prefs[keyDevices])
        _devices.value = list
        _defaultPcId.value = prefs[keyDefault]?.takeIf { id -> id.isNotBlank() && list.any { it.pcId == id } }
            ?: list.firstOrNull()?.pcId
        _tileTargets.value = prefs[keyTileTargets]?.let {
            runCatching { json.decodeFromString(stringList, it) }.getOrDefault(emptyList())
        } ?: emptyList()
        _widgetConfigs.value = decodeWidgetConfigs(prefs[keyWidgetConfigs])
        _widgetModes.value = prefs[keyWidgetModes]?.let {
            runCatching { json.decodeFromString(idModeMap, it) }.getOrDefault(emptyMap())
        } ?: emptyMap()
    }

    val selfDeviceIdSync: String get() = _selfDeviceId.value ?: ""

    companion object {
        /** 特殊目标值：全部已配对电脑 */
        val ALL_TARGETS = listOf("__all__")

        /** 小组件用途：快捷控制 / 音量控制（v1.2.0） */
        const val WIDGET_MODE_CONTROL = "control"
        const val WIDGET_MODE_AUDIO = "audio"
    }
}
