# AUDIO_ACCEPTANCE.md — 系统音量专项验收（V1.2.0-rc.1）

> 验收日期：2026-11-29。验收性质：个人试用候选，未创建正式 tag。
> 原则：只记录实际执行过的真实证据；未验证项单独列出，**不以自动化替身冒充真实硬件验收**。

## 1. 现场与安全

- 真实系统音频端点：`{0.0.0.00000000}.{2efca195-88ab-483e-afba-36cda84797d1}`
  （`扬声器 (Realtek(R) Audio)`，本机默认多媒体输出）。
- 测试前记录原始状态：**volume=0%，muted=true**。所有真实音量测试结束后已恢复该状态
  （最后一次核对输出：`FINAL vol=0 muted=True`；E2E 恢复日志：`系统音量已恢复现场：0% muted=True`）。
- 全程未播放任何测试音频，未使用高音量播放素材。
- 3 个 E2E Agent 共享同一物理音频端点；因此本轮**不**用逻辑 Agent 证明多台物理电脑的音频独立性。

## 2. 自动化结果（本轮实测）

| 层级 | 结果 | 证据 |
|---|---|---|
| Windows xUnit | **186 / 186 通过**（约 4m09s） | `dotnet test windows/DeskTap.slnx -c Debug`；141 项基线与断言全部保留 |
| ├─ 音频业务 | 37 项 `AudioServiceTests` | 0/25/50/75/100、静音不改变音量、重复幂等、零音量与静音区分、最低音量事务、重启恢复、端点切换、持久化失败、读回未确认、事件回调 |
| ├─ 隐私联动 | 6 项 `PrivacyAudioTests` | 原始静音保持、原始未静音恢复、音频失败不掩盖窗口/亮度、恢复失败保留记录、关闭选项不触碰音频、崩溃自愈 |
| └─ HTTP 契约 | 2 项 `AudioHttpSemanticsTests` | `/status.audio`、`/audio get`、同值 `no_op`、非法参数 400、未认证 401；不改变系统状态 |
| Android JVM | **93 / 93 通过** | 原 75 项全部保留；新增 `AudioSummaryTest` 7、`AudioProtocolTest` 4、`OperationOutcomeTest` 音频 7 |
| 跨端 E2E | **56 / 56 通过**（最终 Release APK ↔ 3 个隔离 Agent） | `acceptance-v1.2.0/evidence/e2e-final-release.txt`；使用 `releases/v1.2.0-rc.1/DeskTap-v1.2.0-rc.1.apk` 安装执行 |
| APK | versionCode=5 / versionName=1.2.0，release 签名与既往一致 | `aapt dump badging`；最终候选 APK 已用于 E2E |
| Windows EXE | 启动冒烟通过，内嵌 `1.2.0+321bc64…` | 最终候选 EXE 以临时数据目录启动并打开控制台 |

E2E 新增的音频检查（全部真实系统调用，测试后恢复现场）：

1. `/status.audio` 暴露真实端点 ID、名称、音量、静音与可用性；
2. 直接设置到测试值并读回确认；
3. 点击「最低音量」→ 系统音量为 0 且**未改变静音位**；
4. 电脑端暴露待恢复音频记录；
5. 点击「恢复音量」→ 恢复到保存的原始值（不是固定默认值）；
6. 恢复成功后待恢复记录清除；
7. 点击智能「静音」→ 静音生效且 25% 音量数值保持；
8. 再次点击智能静音 → 明确取消静音且音量不变；
9. 反馈文案与电脑端真实状态一致；
10. 批量显示桌面/离线跳过等基线行为不回归；
11. 配对/凭据隔离基线不回归；
12. 删除一台电脑后另一台仍可认证。

## 3. 真实 Core Audio 探测（非 Mock）

独立探针（引用真实 `CoreAudioBackend`，临时数据目录）实际输出：

```
ORIGINAL: success=True verified=True available=True vol=0 muted=True
SET20: success=True verified=True vol=20 muted=True
MUTE: success=True verified=True vol=20 muted=True outcome=no_op
UNMUTE: success=True verified=True vol=20 muted=False
SET0: success=True verified=True vol=0 muted=False
SET20_AGAIN: success=True verified=True vol=20 muted=False
MINIMUM: success=True verified=True vol=0 muted=False saved=True restoreAvail=True
RESTORE_MIN: success=True verified=True vol=20 muted=False
PRIVACY_MUTE: success=True verified=True vol=20 muted=True saved=True
PRIVACY_RESTORE: success=True verified=True vol=20 muted=False
EVENTS=8
REAL_AUDIO_PROBE_OK
FINAL vol=0 muted=True (original 0/True)
```

发现并修复的真实缺陷：`IAudioEndpointVolume.SetMute` 在目标状态已满足时返回 `S_FALSE(1)`，
原实现把任何非 0 当成失败，导致恢复误报失败。现已按 COM 约定只把负 HRESULT 视为失败。

## 4. 视觉证据

真实运行截图见 `design-review/audio/`：

- Android 浅色：亮度与音量并列、65% 未静音、65% 已静音（仍显示 65%）、0% 未静音、
  最低音量待恢复、恢复后 65%、批量静音结果、多目标音量卡片；
- Android 深色：亮度与音量卡片；
- Windows 浅色：概览音量卡片、设置页“隐私模式同时静音系统音频”、待恢复音量横幅、
  静音 65% 状态、托盘菜单音量入口；
- Windows 深色：概览音量卡片。

视觉复核结论：音量组件复用现有卡片、滑块、状态胶囊与按钮样式；未引入新的视觉语言；
深浅主题、125% 缩放下部局正常；未发现新增裁切或对比度问题。
（自评为开发者自评，不等同于第三方设计验收。）

## 5. 未验证 / 阻塞项（不得视为通过）

| 项 | 原因 | 当前处理 |
|---|---|---|
| 真实多台物理电脑各自不同音量/静音的独立性 | 本轮 3 个 Agent 共享同一物理音频端点，无法产生“各机不同”的真实状态 | 逻辑层由 `AudioSummaryTest` 与逐台记录隔离测试覆盖；实机验收保留在 `docs/MULTI_DEVICE_ACCEPTANCE.md` |
| 多设备混合音量截图 | 同上，真实状态无法在同一端点同时呈现两个音量 | 未伪造截图；界面混合态由单元测试验证 |
| 无可用音频设备 / 音频服务停止 | 需要停用/拔出真实设备，可能影响用户现场 | 代码路径与单元测试覆盖 `available=false`；未做真实设备移除截图 |
| 恢复失败 UI | 需要注入真实硬件失败，风险高 | 单元测试与 HTTP 语义覆盖；未伪造真实失败截图 |
| 耳机/蓝牙/USB/HDMI 插拔 | 本机无对应设备自动化环境 | 回调逻辑已实现；需实机验收 |
| 真实 Android 手机 | 仅模拟器 Pixel_7_API_35 | 安装、release APK、UI、E2E 均在模拟器完成 |
| 小组件/磁贴真机添加与冷启动首击 | 模拟器无法可靠模拟启动器添加流程 | 代码与目标隔离测试已覆盖；视觉未截到 |
| Windows 150% DPI / 高对比度 | 本轮仍为 125% | 沿用 RC2 已知限制 |

## 6. 结论

| 场景 | 结论 | 条件 |
|---|---|---|
| 个人测试使用 | **GO** | 已知悉未验证项；先完成真机基础链路 |
| 个人日常稳定使用 | **CONDITIONAL GO** | 完成真实手机、真实多机、音频设备插拔、UAC 安装验收 |
| 公开发布 | **NO-GO** | 安全门禁未正式处置、无 Authenticode、真实多机/真机/高 DPI 未验收、工作树未打 tag |

本轮**不宣布**公开发布 GO，也不宣称“多台物理电脑音频独立性”已验收。
