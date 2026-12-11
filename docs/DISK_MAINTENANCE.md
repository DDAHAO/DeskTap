# DISK_MAINTENANCE.md — DeskTap 项目磁盘空间维护手册

> 适用版本：V1.2.0（功能冻结期）
> 配套脚本：`scripts/clean-project.ps1`
> 配套审计：`maintenance/storage-cleanup/`（一次完整的清理过程留痕，含前后实测数据）

---

## 1. 这个项目的空间被什么占着

DeskTap 的源码极小，占用几乎全部来自**可重建的编译缓存**与**发布二进制**：

| 内容 | 典型体积 | 性质 |
|---|---:|---|
| `releases/v*/DeskTap.exe`（单文件自包含） | 177 MiB / 版本 | 发布产物，本地保留、永不入库 |
| `releases/out/win`、`out/zip` | 177 MiB + 177 MiB | 构建中转，可随时重建 |
| `windows/**/bin`、`**/obj` | 约 300 MiB（Release） | 编译产物，可随时重建 |
| `android/app/build` | 约 163 MiB | Gradle 产物，可随时重建 |
| `.git` | 约 2.5 MiB | 历史对象（本仓库为开源初始提交，历史中不含任何发布二进制；原文「483 MiB / 含 9 组发布二进制」是开源前旧仓库的数据，已不适用） |
| 源码 + 协议 + 文档 | **约 2 MiB** | 真正不可再生的部分 |
| 审计/验收证据 | 约 36 MiB | 不可再生，禁止删除 |

结论：**能清的只有缓存；不能清的是证据。** 分清这两者是这个脚本存在的全部理由。

---

## 2. 日常用法：先看，再删

### 2.1 只预览（默认，安全）

```powershell
powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1
```

输出示例（真实运行结果）：

```
当前项目总占用: 1.74 GiB (1,868,994,440 字节)
== 候选清理清单 ==
     234.4 MiB    431 文件  windows\src\DeskTap.App\bin
     163.0 MiB   2911 文件  android\app\build
      ...
合计: 36 个目录, 4,230 个文件, 1.09 GiB (1,167,560,485 字节)
预计可回收: 1.09 GiB，占当前项目占用 36.1%
预览结束，未删除任何文件。
```

**默认绝不删除任何东西。** 不加 `-Execute` 就没有写操作。

### 2.2 执行清理

```powershell
powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute
```

每次执行都会在 `maintenance/storage-cleanup/CLEANUP_EXECUTION_LOG.md` 追加一条运行记录
（时间、主机、前后体积、释放字节、逐目录明细）。

### 2.3 只清理、不写日志

```powershell
powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute -NoLog
```

### 2.4 为什么必须带 `-ExecutionPolicy Bypass`

脚本未签名，Windows 默认执行策略（`Restricted`/`RemoteSigned`）会拒绝运行本地 `.ps1`。
`-ExecutionPolicy Bypass` 只影响这一次进程，不修改系统设置。项目内其他脚本
（`build-*.ps1`、`install-windows.ps1`）同理。

---

## 3. 构建之后怎么清

构建会重新生成 `bin/obj/build`，这是正常的。推荐节奏：

```powershell
# 1) 构建（产物进 releases/v<版本>/，缓存进 bin/obj）
powershell -ExecutionPolicy Bypass -File scripts\build-windows.ps1
powershell -ExecutionPolicy Bypass -File scripts\build-android.ps1

# 2) 构建完立刻清缓存（保留发布包，只删中间产物）
powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute
```

清理后 `releases/v<版本>/` 里的 EXE/APK/ZIP 与 `SHA256SUMS.txt` **不受影响**，
`SHA256SUMS.txt` 仍可通过 `sha256sum -c` 校验。

实测参考：`dotnet build windows/DeskTap.slnx -c Release` 从零重建约 21 秒，产生约 56 MiB 缓存；
`clean-project.ps1 -Execute` 清掉它约 2 秒。

---

## 4. 脚本的安全边界（可逐条代码审查）

| 约束 | 实现方式 |
|---|---|
| 只删白名单目录 | 目录名必须在 `bin`/`obj`/`build`/`.gradle`/`TestResults`/`__pycache__`/`.mimosa`/`.kotlin` 内，或位于 `$ExplicitDirs` 显式清单 |
| 不越出项目根 | 每一项都校验 `FullPath.StartsWith($Root + '\')`，否则拒绝 |
| 不跟随联接点 | 逐级检查 `FileAttributes.ReparsePoint`；`Get-TreeSize` 也跳过重解析点 |
| 不碰源码 | `android\app\src`、`windows\src\...\Assets`、`protocol`、`docs`、`scripts` 在 `$ProtectedPrefixes` 中 |
| 不碰发布包 | `releases\v*` 整体受保护，**只在** `releases\out\{win,zip,android,uia-probe\bin,uia-probe\obj}` 上放行 |
| 不碰密钥 | 路径中含 `keystore` 即拒绝 |
| 不碰 Git | `.git` 前缀拒绝 |
| 出错即停 | 任一项删除失败或删后仍存在，立即 `throw`，后续不再执行 |
| 幂等 | 已不存在的路径直接跳过，可反复运行 |
| 可审计 | 删除前后各测一次体积，逐目录写日志 |

**它不会做的事**：不删文件（只删目录）、不删 Git 对象、不 compress、不改文件内容、
不清理 `%USERPROFILE%\.gradle` 或 `.nuget` 等全局缓存。

---

## 5. 脚本**不**处理、需要手工决定的事

### 5.1 `releases/out/` 根下的 4 个重复证据（91 KB）

`releases/out/` 里有 4 个文件与已跟踪的 `maintenance/M-001-*` 逐字节相同
（`M-001-overflow-icons.png`、`M-001-tray-icon-final.png`、`uia-before-rc3.txt`、`uia-after-rc4.txt`）。
脚本只删目录不删文件，如需清理：

```powershell
Remove-Item releases\out\M-001-overflow-icons.png, releases\out\M-001-tray-icon-final.png,
            releases\out\uia-before-rc3.txt, releases\out\uia-after-rc4.txt
```

清理前请先确认哈希一致：

```bash
sha256sum releases/out/M-001-overflow-icons.png maintenance/M-001-overflow-icons.png
```

### 5.2 `tests/e2e/out/`（1.8 MiB）

**建议保留**。`acceptance-v1.1.0/RC2_ACCEPTANCE.md`、`design-review/UI_REGRESSION_RESULTS.md`、
`PROGRESS.md` 共 5 处按文件名引用其中的 `e2e-log.txt` 等日志。删除会留下悬空引用。
真要删，先改这 5 处文档，或把日志复制到对应 `acceptance-*/evidence/` 后再删。

### 5.3 历史发布包（467 MiB）

见 `maintenance/storage-cleanup/ARCHIVE_MANIFEST.md` §6 方案 A。
**注意：删工作区不会减小 `.git`**，那 467 MiB 仍在对象库里。

### 5.4 全局缓存（项目外，不属于本仓库治理）

```powershell
dotnet nuget locals all --clear          # NuGet 全局包缓存（可重建）
cd android; .\gradlew.bat --stop         # 先停守护进程
Remove-Item "$env:USERPROFILE\.gradle\caches\transforms-*" -Recurse -Force
```

这些目录在项目外，**本脚本永远不会碰**。清理后首次构建需要重新下载依赖。

---

## 6. 归档与恢复

### 6.1 从 Git 取回任意被删的缓存

不需要——缓存由构建重建。发布包**无法**从 Git 取回：本仓库历史中从未入库任何 `releases/` 路径
（`git log --all -- releases` 为空），且 `releases/` 自 2026-12-11 起已整体 gitignore。
恢复途径只有两条：本地 `releases/` 目录，或 GitHub Releases 页面。

> 旧文档曾写 `git checkout 462bdad -- releases/v1.0.1/DeskTap.exe` 等命令，那些提交号来自
> 开源前的旧仓库，在本仓库中不存在（`git cat-file -t 462bdad` 报 Not a valid object name）。

### 6.2 ⚠️ 行尾陷阱（重要）

> 本仓库 `releases/` 从未入库，本节仅适用于从旧仓库迁移、或未来把文本类产物纳入版本控制的情形。

仓库配置为 `core.autocrlf=true`，**索引里是 LF，检出时会变 CRLF**。
对 `releases/` 下的文本文件（`.md`、`.ps1`）执行 `git checkout` 后，文件字节可能与
`SHA256SUMS.txt` 里登记的哈希不一致，导致 `sha256sum -c` 报 FAILED。

**操作建议**：
- 校验发布包前，先用 `git status` 确认这些文件没有刚被 `checkout` 覆盖过；
- 如需按原始字节恢复单个文本文件，用
  `git cat-file -p HEAD:<path> > <path>`，而不是 `git checkout -- <path>`；
- 二进制文件（`.exe`/`.apk`/`.zip`）不受影响。

### 6.3 清理后如何证明没丢东西

```bash
git status                     # 只应出现你主动修改的文件
git fsck --no-progress         # 只允许 dangling，不允许 error
cd releases/v1.2.0-rc.8 && sha256sum -c SHA256SUMS.txt   # 应全部 OK（当前本地候选包）
```

---

## 7. 定期维护建议

| 频率 | 动作 |
|---|---|
| 每次构建后 | `clean-project.ps1 -Execute`（清 bin/obj/build） |
| 每月 | 预览一次，看总量是否异常增长；检查是否有新的缓存目录出现 |
| 每季度 | `git count-objects -vH` 看松散对象是否堆积；必要时 `git repack -a -d`（无损、不改历史） |
| 每次发布后 | 确认 `SHA256SUMS.txt` 通过；确认 `releases/out` 未被误当作归档目录 |

### `git repack` 的边界

允许：
```bash
git repack -a -d            # 重新打包全部可达对象，不删可达对象，不改历史
```

**禁止**（会破坏回退与溯源能力）：
```bash
git gc --prune=now          # 激进 prune
git filter-repo ...         # 重写历史
git reflog expire --expire=now --all
```
本项目 `BUILD_MANIFEST` 里登记了构建所依据的提交号，历史一旦重写，所有发布包都无法溯源。

---

## 8. 相关文件

| 文件 | 作用 |
|---|---|
| `scripts/clean-project.ps1` | 清理工具（默认预览） |
| `maintenance/storage-cleanup/STORAGE_AUDIT_BEFORE.md` | 清理前逐文件实测审计 |
| `maintenance/storage-cleanup/STORAGE_AUDIT_AFTER.md` | 清理后实测审计 |
| `maintenance/storage-cleanup/CLEANUP_PLAN.md` | 36 项清理决策与理由 |
| `maintenance/storage-cleanup/CLEANUP_EXECUTION_LOG.md` | 每次运行的实际记录 |
| `maintenance/storage-cleanup/DUPLICATE_FILES.md` | 783 组重复文件判定 |
| `maintenance/storage-cleanup/ARCHIVE_MANIFEST.md` | 归档清单与恢复方法 |
| `maintenance/storage-cleanup/INTEGRITY_VERIFICATION.md` | 清理后完整性验证 |
| `maintenance/storage-cleanup/MANUAL_REVIEW.md` | 需人工确认的项 |
| `maintenance/storage-cleanup/FINAL_REPORT.md` | 总结报告 |
