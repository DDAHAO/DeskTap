# DeskTap 构建溯源公共辅助
# 由 build-windows.ps1 / build-android.ps1 点源使用。
# 目标：让每一个发布产物都能对应到一个确定的 Git 提交（audit-round3 B-03 关闭条件）。

function Invoke-DeskTapGit {
    param([Parameter(Mandatory = $true)][string[]]$GitArgs)
    # git 的 stderr 提示（如「无标签」）不得被当成终止性错误中断构建
    $preference = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $out = & git @GitArgs 2>$null
        if ($LASTEXITCODE -ne 0) { return "" }
        return (($out | Out-String).Trim())
    } catch {
        return ""
    } finally {
        $ErrorActionPreference = $preference
    }
}

function Get-DeskTapGitInfo {
    $prev = Get-Location
    try {
        # 必须从仓库根判断脏树：在 scripts/ 下执行 `status -- .` 只会检查 scripts/，
        # 会把整棵含未提交源码的工作树误判为 CLEAN。
        Set-Location (Split-Path -Parent $PSScriptRoot)
        $head = Invoke-DeskTapGit -GitArgs @("rev-parse", "HEAD")
        if (-not $head) { return $null }
        return [pscustomobject]@{
            Head = $head
            Abbrev = (Invoke-DeskTapGit -GitArgs @("rev-parse", "--short", "HEAD"))
            Branch = (Invoke-DeskTapGit -GitArgs @("rev-parse", "--abbrev-ref", "HEAD"))
            Dirty = -not [string]::IsNullOrWhiteSpace((Invoke-DeskTapGit -GitArgs @("status", "--porcelain", "--", ".", ":(exclude)releases")))
            Tag = (Invoke-DeskTapGit -GitArgs @("describe", "--tags", "--exact-match", "HEAD"))
            CommitDate = (Invoke-DeskTapGit -GitArgs @("log", "-1", "--format=%cI", "HEAD"))
        }
    } finally {
        Set-Location $prev
    }
}

function Get-DeskTapArtifacts {
    param([string]$Dir)
    Get-ChildItem -Path $Dir -File | Where-Object {
        $_.Name -notmatch '^(SHA256SUMS\.txt|BUILD_MANIFEST(-[A-Za-z0-9]+)?\.md)$'
    } | ForEach-Object {
        [pscustomobject]@{
            Name = $_.Name
            Bytes = $_.Length
            Sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
}

function Write-DeskTapProvenance {
    <#
    生成 BUILD_MANIFEST.md + SHA256SUMS.txt。
    要求：只允许在干净提交上产出「可发布」标记；工作树有未提交改动时必须显式标注为测试候选，
    不得让内嵌版本号假装成该提交的内容。
    #>
    param(
        [string]$OutDir,
        [string]$Version,
        [string]$Component,          # windows / android
        [hashtable]$Toolchain = @{}, # 名称 → 版本
        [hashtable]$Extra = @{}      # 额外说明（签名证书、versionCode 等）
    )
    $git = Get-DeskTapGitInfo
    if (-not $git) { throw "无法读取 Git 信息，产物不可溯源，构建中止" }

    $artifacts = Get-DeskTapArtifacts -Dir $OutDir
    $sums = $artifacts | ForEach-Object { "$($_.Sha256) *$($_.Name)" }
    [IO.File]::WriteAllText((Join-Path $OutDir "SHA256SUMS.txt"), (($sums -join "`n") + "`n"), (New-Object System.Text.UTF8Encoding($false)))

    $status = if ($git.Dirty) { "DIRTY（工作树含未提交改动 → 仅可作测试候选）" } else { "CLEAN（产物可由该提交重现）" }
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine("# 构建溯源清单 — DeskTap $Version（$Component）")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("| 项 | 值 |")
    [void]$sb.AppendLine("|---|---|")
    [void]$sb.AppendLine("| 版本 | $Version |")
    [void]$sb.AppendLine("| 分支 | ``$($git.Branch)`` |")
    [void]$sb.AppendLine("| 提交 | ``$($git.Head)`` |")
    [void]$sb.AppendLine("| 提交时间 | $($git.CommitDate) |")
    [void]$sb.AppendLine("| 提交标签 | $(if ($git.Tag) { $git.Tag } else { "无" }) |")
    [void]$sb.AppendLine("| 工作树状态 | **$status** |")
    [void]$sb.AppendLine("| 构建时间 | $((Get-Date).ToString("yyyy-MM-dd HH:mm:ss zzz")) |")
    foreach ($k in $Toolchain.Keys) { [void]$sb.AppendLine("| $k | $($Toolchain[$k]) |") }
    foreach ($k in $Extra.Keys) { [void]$sb.AppendLine("| $k | $($Extra[$k]) |") }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("## 产物哈希（SHA-256）")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("| 文件 | 字节 | SHA-256 |")
    [void]$sb.AppendLine("|---|---:|---|")
    foreach ($a in $artifacts) {
        [void]$sb.AppendLine("| ``$($a.Name)`` | $($a.Bytes) | ``$($a.Sha256)`` |")
    }
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("> 复核方式：在 ``$OutDir`` 执行 ``Get-FileHash`` 比对，或校验 SHA256SUMS.txt。")
    if ($git.Dirty) {
        [void]$sb.AppendLine()
        [void]$sb.AppendLine("> **注意**：本次构建包含未提交改动，产物内容不等于上表提交的内容，")
        [void]$sb.AppendLine("> 不能视为正式发布产物；提交后必须重新构建并复核。")
    }
    # 每个组件写自己的清单文件，避免 Android/Windows 互相覆盖；
    # SHA256SUMS.txt 始终覆盖整个发布目录（含两个组件产物）
    [IO.File]::WriteAllText((Join-Path $OutDir "BUILD_MANIFEST-$Component.md"), $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))

    return [pscustomobject]@{ Git = $git; Artifacts = $artifacts; Clean = -not $git.Dirty }
}

function Test-DeskTapSums {
    <#
    写完 SHA256SUMS.txt 立即自查：清单里记录的哈希必须与磁盘上的文件一致。
    防止「文档/产物随后又被改动，而清单仍是旧哈希」这类自相矛盾的发布物。
    #>
    param([Parameter(Mandatory = $true)][string]$OutDir)
    $bad = @()
    foreach ($line in [IO.File]::ReadAllLines((Join-Path $OutDir "SHA256SUMS.txt"))) {
        if (-not $line.Trim()) { continue }
        $parts = $line -split '\s\*', 2
        if ($parts.Count -ne 2) { continue }
        $file = Join-Path $OutDir $parts[1]
        if (-not (Test-Path $file)) { $bad += "$($parts[1]) 缺失"; continue }
        $actual = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $parts[0]) { $bad += "$($parts[1]) 哈希不符" }
    }
    if ($bad.Count -gt 0) {
        throw "SHA256SUMS 自查失败：$($bad -join '；')。请在改动产物/文档后重新执行构建脚本。"
    }
    return $true
}
