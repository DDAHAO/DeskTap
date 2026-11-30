# DeskTap 项目空间清理脚本
#
# 设计目标：只清理「已确认可从源码/依赖重建」的编译缓存与构建中转目录，
#           不触碰源码、Git 历史、签名密钥、发布包、审计与验收证据。
#
# 默认只预览（dry-run），不删除任何文件；必须显式加 -Execute 才执行。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1              # 预览
#   powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute     # 执行
#   powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute -NoLog
#
# 安全约束（硬编码，不可通过参数放宽）：
#   1. 只删除白名单内的目录名（bin/obj/TestResults/__pycache__/.mimosa 等）或显式列出的路径。
#   2. 待删路径必须位于项目根目录内部，且路径中不得出现重解析点（联接点/符号链接）。
#   3. .git、android/keystore、releases/v*、protocol、docs、scripts 及所有源码目录一律拒绝。
#   4. 任何一步失败立即终止，不再继续删除后续项。
#   5. 可重复执行：已不存在的路径自动跳过（幂等）。

[CmdletBinding()]
param(
    # 显式执行删除；缺省为只预览
    [switch]$Execute,
    # 不追加写入执行日志
    [switch]$NoLog
)

$ErrorActionPreference = "Stop"

# ---------- 控制台编码（保证中文输出可读） ----------
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $OutputEncoding = [System.Text.Encoding]::UTF8
} catch {
    # 某些宿主不支持改写编码，忽略即可，不影响功能
}

# ---------- 根目录定位与基本校验 ----------
$Root = Split-Path -Parent $PSScriptRoot
if (-not $Root) { throw "无法定位项目根目录（脚本应位于 <项目根>\scripts\ 下）" }
$Root = (Resolve-Path -LiteralPath $Root).Path.TrimEnd('\')

if (-not (Test-Path -LiteralPath (Join-Path $Root ".git"))) { throw "拒绝执行：$Root 下未找到 .git，疑似不是 DeskTap 项目根" }
if (-not (Test-Path -LiteralPath (Join-Path $Root "AGENTS.md"))) { throw "拒绝执行：$Root 下未找到 AGENTS.md，疑似不是 DeskTap 项目根" }

$RootPrefix = $Root + '\'

# ---------- 白名单 ----------
# 允许按「目录名」清理的编译产物目录（仅在下列父目录下生效）
$ParentScopes = @(
    "android",
    "windows\src",
    "windows\tests",
    "audit\tests",
    "audit-round2\tests",
    "audit-round3",
    "remediation\evidence",
    "remediation-round2\evidence",
    "remediation-v1.2.0\evidence",
    "tests\e2e"
)
$CacheDirNames = @("bin", "obj", "TestResults", "__pycache__", ".mimosa")

# 显式允许清理的目录（相对路径）。这些是 Gradle / 打包中转等不以 bin|obj 命名的缓存
$ExplicitDirs = @(
    "android\app\build",
    "android\.gradle",
    "android\.kotlin",
    "releases\out\win",
    "releases\out\zip",
    "releases\out\android",
    "releases\out\uia-probe\bin",
    "releases\out\uia-probe\obj",
    ".screenshots"
)

# 工具状态缓存（mimosa 为本地审查工具的运行状态，非项目资产）
$ToolStateDirs = @(
    ".mimosa",
    "android\.mimosa",
    "windows\.mimosa"
)

# 绝对禁止进入/删除的路径前缀（相对根目录）
$ProtectedPrefixes = @(
    ".git",
    "android\keystore",
    "windows\keystore",
    "protocol",
    "docs",
    "scripts",
    "android\app\src",
    "android\gradle",
    "windows\src\DeskTap.App\Assets",
    "tests\data"
)

# ---------- 工具函数 ----------
function Test-IsReparsePoint {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if (-not $item) { return $false }
    return [bool]($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)
}

function Get-TreeSize {
    # 递归统计目录大小，遇到重解析点直接跳过（不跟随、不计入）
    param([string]$Path)
    $total = [long]0
    $files = 0
    $stack = New-Object System.Collections.Generic.Stack[string]
    $stack.Push($Path)
    while ($stack.Count -gt 0) {
        $cur = $stack.Pop()
        try {
            $entries = [System.IO.Directory]::GetFileSystemEntries($cur)
        } catch {
            continue
        }
        foreach ($e in $entries) {
            try {
                $fi = New-Object System.IO.FileInfo $e
                if ($fi.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { continue }
                if ($fi.Attributes -band [System.IO.FileAttributes]::Directory) {
                    $stack.Push($e)
                } else {
                    $total += $fi.Length
                    $files++
                }
            } catch { }
        }
    }
    return [pscustomobject]@{ Bytes = $total; Files = $files }
}

function Format-Size {
    param([long]$Bytes)
    if ($Bytes -ge 1GB) { return ("{0:N2} GiB" -f ($Bytes / 1GB)) }
    return ("{0:N1} MiB" -f ($Bytes / 1MB))
}

function Convert-ToRelative {
    param([string]$FullPath)
    if ($FullPath.StartsWith($RootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $FullPath.Substring($RootPrefix.Length)
    }
    return $null
}

function Assert-SafeTarget {
    # 返回 $null 表示安全；否则返回拒绝原因
    param([string]$FullPath)

    if ([string]::IsNullOrWhiteSpace($FullPath)) { return "路径为空" }
    if (-not $FullPath.StartsWith($RootPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        return "不在项目根目录内"
    }

    $rel = Convert-ToRelative $FullPath
    if (-not $rel) { return "无法解析相对路径" }

    $leaf = Split-Path -Leaf $FullPath
    $segments = $rel.Split('\')

    # 逐级检查重解析点，防止经由联接点跳转到项目外
    $probe = $Root
    foreach ($s in $segments) {
        $probe = Join-Path $probe $s
        if (Test-IsReparsePoint $probe) { return "路径包含重解析点（联接点/符号链接）：$probe" }
    }

    # 受保护前缀
    foreach ($p in $ProtectedPrefixes) {
        if ($rel -eq $p) { return "命中受保护路径 $p" }
        if ($rel.StartsWith($p + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return "命中受保护路径 $p" }
    }

    # releases\v* 整个目录树一律保护（发布包与证据）
    if ($rel -like 'releases\v*') { return "命中受保护前缀 releases\v*（发布包）" }
    if ($rel -like 'releases\v*\*') { return "命中受保护前缀 releases\v*（发布包）" }

    # 签名密钥相关一律保护
    if ($rel -match '(?i)keystore') { return "命中受保护关键字 keystore（签名资产）" }

    return $null
}

# ---------- 收集候选 ----------
$candidates = New-Object System.Collections.Generic.List[object]
$seen = New-Object System.Collections.Generic.HashSet[string]

function Add-Candidate {
    param([string]$FullPath, [string]$Reason)

    if (-not (Test-Path -LiteralPath $FullPath)) { return }
    $item = Get-Item -LiteralPath $FullPath -Force
    if (-not ($item.Attributes -band [System.IO.FileAttributes]::Directory)) { return }

    $key = $FullPath.ToLowerInvariant()
    if ($seen.Contains($key)) { return }

    $deny = Assert-SafeTarget -FullPath $FullPath
    if ($deny) {
        Write-Host ("  [跳过] {0} —— {1}" -f (Convert-ToRelative $FullPath), $deny) -ForegroundColor DarkYellow
        return
    }

    $size = Get-TreeSize -Path $FullPath
    $seen.Add($key) | Out-Null
    $candidates.Add([pscustomobject]@{
        Path   = $FullPath
        Rel    = (Convert-ToRelative $FullPath)
        Bytes  = $size.Bytes
        Files  = $size.Files
        Reason = $Reason
    }) | Out-Null
}

Write-Host ""
Write-Host "== DeskTap 项目空间清理 ==" -ForegroundColor Cyan
Write-Host ("项目根: {0}" -f $Root)
Write-Host ("模式  : {0}" -f $(if ($Execute) { "执行删除（-Execute）" } else { "仅预览（不删除任何文件）" }))
Write-Host ""

$beforeBytes = (Get-TreeSize -Path $Root).Bytes
Write-Host ("当前项目总占用: {0} ({1:N0} 字节)" -f (Format-Size $beforeBytes), $beforeBytes)
Write-Host ""

Write-Host "-- 扫描显式缓存目录 --" -ForegroundColor Yellow
foreach ($rel in $ExplicitDirs) {
    Add-Candidate -FullPath (Join-Path $Root $rel) -Reason "显式白名单"
}

Write-Host "-- 扫描编译产物目录（bin/obj/TestResults/__pycache__）--" -ForegroundColor Yellow
foreach ($scope in $ParentScopes) {
    $scopePath = Join-Path $Root $scope
    if (-not (Test-Path -LiteralPath $scopePath)) { continue }
    $found = Get-ChildItem -LiteralPath $scopePath -Directory -Recurse -Force -ErrorAction SilentlyContinue |
        Where-Object { $CacheDirNames -contains $_.Name }
    foreach ($d in $found) {
        Add-Candidate -FullPath $d.FullName -Reason "编译产物"
    }
}

Write-Host "-- 扫描工具状态缓存 --" -ForegroundColor Yellow
foreach ($rel in $ToolStateDirs) {
    Add-Candidate -FullPath (Join-Path $Root $rel) -Reason "工具状态缓存"
}

# ---------- 汇总 ----------
$totalBytes = [long]0
$totalFiles = 0
foreach ($c in $candidates) { $totalBytes += $c.Bytes; $totalFiles += $c.Files }

Write-Host ""
Write-Host "== 候选清理清单 ==" -ForegroundColor Cyan
if ($candidates.Count -eq 0) {
    Write-Host "没有发现可清理的缓存目录（可能已经清理过）。" -ForegroundColor Green
    return
}

$candidates | Sort-Object -Property Bytes -Descending | ForEach-Object {
    Write-Host ("  {0,12}  {1,5} 文件  {2}" -f (Format-Size $_.Bytes), $_.Files, $_.Rel)
}

Write-Host ""
Write-Host ("合计: {0} 个目录, {1:N0} 个文件, {2} ({3:N0} 字节)" -f `
    $candidates.Count, $totalFiles, (Format-Size $totalBytes), $totalBytes) -ForegroundColor Cyan
$pct = 0
if ($beforeBytes -gt 0) { $pct = [math]::Round($totalBytes * 100.0 / $beforeBytes, 1) }
Write-Host ("预计可回收: {0}，占当前项目占用 {1}%" -f (Format-Size $totalBytes), $pct)
Write-Host ""
Write-Host "以下内容永不清理：.git、android\keystore、releases\v*、protocol、docs、scripts、全部源码与证据。"
Write-Host ""

if (-not $Execute) {
    Write-Host "预览结束，未删除任何文件。确认无误后加 -Execute 执行：" -ForegroundColor Green
    Write-Host "  powershell -ExecutionPolicy Bypass -File scripts\clean-project.ps1 -Execute" -ForegroundColor Green
    return
}

# ---------- 执行删除 ----------
$freedBytes = [long]0
$removed = New-Object System.Collections.Generic.List[object]
$failed = New-Object System.Collections.Generic.List[object]
$sw = [System.Diagnostics.Stopwatch]::StartNew()

Write-Host "== 开始清理 ==" -ForegroundColor Yellow
foreach ($c in ($candidates | Sort-Object -Property Bytes -Descending)) {
    # 删除前再次确认安全（防止扫描后被替换为联接点）
    $deny = Assert-SafeTarget -FullPath $c.Path
    if ($deny) {
        Write-Host ("  [中止] {0} —— {1}" -f $c.Rel, $deny) -ForegroundColor Red
        throw "安全校验失败，已终止后续删除：$($c.Rel) —— $deny"
    }

    $sizeBefore = (Get-TreeSize -Path $c.Path).Bytes
    try {
        Remove-Item -LiteralPath $c.Path -Recurse -Force -ErrorAction Stop
    } catch {
        Write-Host ("  [失败] {0} —— {1}" -f $c.Rel, $_.Exception.Message) -ForegroundColor Red
        $failed.Add([pscustomobject]@{ Rel = $c.Rel; Error = $_.Exception.Message }) | Out-Null
        throw "删除失败，已终止后续删除：$($c.Rel)"
    }

    if (Test-Path -LiteralPath $c.Path) {
        throw "删除后路径仍然存在，已终止：$($c.Rel)"
    }

    $freedBytes += $sizeBefore
    $removed.Add([pscustomobject]@{ Rel = $c.Rel; Bytes = $sizeBefore }) | Out-Null
    Write-Host ("  [已删除] {0,12}  {1}" -f (Format-Size $sizeBefore), $c.Rel) -ForegroundColor Gray
}
$sw.Stop()

$afterBytes = (Get-TreeSize -Path $Root).Bytes
Write-Host ""
Write-Host "== 清理完成 ==" -ForegroundColor Cyan
Write-Host ("已删除目录: {0} 个" -f $removed.Count)
Write-Host ("实际释放  : {0} ({1:N0} 字节)" -f (Format-Size $freedBytes), $freedBytes)
Write-Host ("项目占用  : {0} → {1}" -f (Format-Size $beforeBytes), (Format-Size $afterBytes))
Write-Host ("耗时      : {0:N1} 秒" -f $sw.Elapsed.TotalSeconds)
Write-Host ""
Write-Host "提示：这些目录会在下次构建时自动重建（dotnet build / gradlew assemble / build-*.ps1）。"

# ---------- 写日志 ----------
if (-not $NoLog) {
    $logDir = Join-Path $Root "maintenance\storage-cleanup"
    if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Force -Path $logDir | Out-Null }
    $logPath = Join-Path $logDir "CLEANUP_EXECUTION_LOG.md"

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("## 运行记录 $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("| 项 | 值 |")
    [void]$sb.AppendLine("|---|---|")
    [void]$sb.AppendLine("| 主机 | $env:COMPUTERNAME |")
    [void]$sb.AppendLine("| 项目根 | ``$Root`` |")
    [void]$sb.AppendLine("| 清理前占用 | $beforeBytes 字节 ($(Format-Size $beforeBytes)) |")
    [void]$sb.AppendLine("| 清理后占用 | $afterBytes 字节 ($(Format-Size $afterBytes)) |")
    [void]$sb.AppendLine("| 实际释放 | $freedBytes 字节 ($(Format-Size $freedBytes)) |")
    [void]$sb.AppendLine("| 删除目录数 | $($removed.Count) |")
    [void]$sb.AppendLine("| 耗时 | $([math]::Round($sw.Elapsed.TotalSeconds,1)) 秒 |")
    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("| 已删除目录 | 释放字节 |")
    [void]$sb.AppendLine("|---|---:|")
    foreach ($r in ($removed | Sort-Object -Property Bytes -Descending)) {
        [void]$sb.AppendLine("| ``$($r.Rel)`` | $($r.Bytes) |")
    }
    [void]$sb.AppendLine("")

    [System.IO.File]::AppendAllText($logPath, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("日志已追加: {0}" -f (Convert-ToRelative $logPath))
}
