# DeskTap Android 构建脚本（含构建溯源）
# 产物：releases/v<版本><后缀>/DeskTap-v<版本><后缀>.apk
# 用法：powershell -ExecutionPolicy Bypass -File scripts/build-android.ps1 [-Version 1.1.0] [-Suffix -rc.1] [-SkipTests]
# 依赖：JDK 21（Temurin）、Android SDK（ANDROID_HOME）、android/keystore/desktap.properties（gitignored）
param(
    [switch]$SkipTests,
    [string]$Version,
    [string]$Suffix = ""
)

# 允许传 "rc.1" 或 "-rc.1"，统一成带前导连字符的形式
if ($Suffix -and -not $Suffix.StartsWith("-")) {
    $Suffix = "-$Suffix"
}

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "provenance.ps1")

$repoRoot = Split-Path -Parent $PSScriptRoot
$androidDir = Join-Path $repoRoot "android"
$gradleProps = Join-Path $androidDir "app\build.gradle.kts"

if (-not $Version) {
    # 版本号唯一来源：build.gradle.kts 的 versionName（避免脚本与工程漂移）
    $Version = (Select-String -Path $gradleProps -Pattern 'versionName = "([^"]+)"').Matches[0].Groups[1].Value
}
$name = "v$Version$Suffix"
Write-Host "== DeskTap Android 构建 $name ==" -ForegroundColor Cyan

# 固定使用 Temurin JDK 21（Gradle 构建一致性）
$jdkCandidates = @(
    "C:\Program Files\Eclipse Adoptium\jdk-21*",
    $env:JAVA_HOME
) | Where-Object { $_ }
foreach ($c in $jdkCandidates) {
    $resolved = Resolve-Path $c -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($resolved) { $env:JAVA_HOME = $resolved.Path; break }
}
if (-not $env:JAVA_HOME) { throw "未找到 JDK 21，请安装 Temurin JDK 21" }
Write-Host "JAVA_HOME: $env:JAVA_HOME"

if (-not $env:ANDROID_HOME) {
    $defaultSdk = "$env:LOCALAPPDATA\Android\Sdk"
    if (Test-Path $defaultSdk) { $env:ANDROID_HOME = $defaultSdk }
}
Write-Host "ANDROID_HOME: $env:ANDROID_HOME"

$git = Get-DeskTapGitInfo
if (-not $git) { throw "无法读取 Git 提交信息，产物将无法溯源" }
Write-Host "提交: $($git.Abbrev) ($($git.Branch)) 工作树: $(if ($git.Dirty) { 'DIRTY' } else { 'CLEAN' })"

Push-Location $androidDir
try {
    if (-not $SkipTests) {
        Write-Host "`n-- 运行单元测试 --" -ForegroundColor Yellow
        .\gradlew.bat testDebugUnitTest --no-daemon
        if ($LASTEXITCODE -ne 0) { throw "单元测试未全部通过" }
    }
    Write-Host "`n-- 构建 Release APK --" -ForegroundColor Yellow
    .\gradlew.bat assembleRelease --no-daemon
    if ($LASTEXITCODE -ne 0) { throw "APK 构建失败" }
} finally {
    Pop-Location
}

$apk = Get-ChildItem (Join-Path $androidDir "app\build\outputs\apk\release\*.apk") | Select-Object -First 1
if (-not $apk) { throw "未找到 APK 产物" }

$outDir = Join-Path $repoRoot "releases\$name"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$target = Join-Path $outDir "DeskTap-$name.apk"
Copy-Item $apk.FullName $target -Force

# 签名与版本信息（apksigner / aapt2 来自 build-tools）
$buildTools = Get-ChildItem (Join-Path $env:ANDROID_HOME "build-tools\*") | Sort-Object Name -Descending | Select-Object -First 1
$signerInfo = "未校验"
$versionInfo = "未校验"
if ($buildTools) {
    $apksigner = Join-Path $buildTools.FullName "apksigner.bat"
    $aapt2 = Join-Path $buildTools.FullName "aapt2.exe"
    if (Test-Path $apksigner) {
        $sig = & $apksigner verify --print-certs $target 2>&1 | Out-String
        $sha = ([regex]::Match($sig, "SHA-256 digest: ([0-9a-f]+)")).Groups[1].Value
        $signerInfo = if ($sha) { $sha } else { "无法解析（可能未签名）" }
    }
    if (Test-Path $aapt2) {
        $badging = & $aapt2 dump badging $target 2>&1 | Out-String
        $vc = ([regex]::Match($badging, "versionCode='?(\d+)'?")).Groups[1].Value
        $vn = ([regex]::Match($badging, "versionName='?([^']+)'?")).Groups[1].Value
        $versionInfo = "versionCode=$vc versionName=$vn"
    }
}

$prov = Write-DeskTapProvenance -OutDir $outDir -Version $name -Component "android" -Toolchain @{
    "JDK" = $env:JAVA_HOME
    "Android SDK" = $env:ANDROID_HOME
    "Gradle" = "wrapper 8.13"
} -Extra @{
    "APK 签名证书 SHA-256" = $signerInfo
    "APK 版本" = $versionInfo
    "构建来源提交" = $git.Head
    "溯源结论" = $(if ($git.Dirty) { "测试候选（工作树非干净）" } else { "可由该提交重现" })
}

# 产物与清单写完后立即自查哈希：防止「文档/产物随后又改动而清单仍是旧哈希」
Test-DeskTapSums -OutDir $outDir

Write-Host "`n✅ 构建完成: $target" -ForegroundColor Green
Write-Host "   溯源清单: $(Join-Path $outDir 'BUILD_MANIFEST-android.md')" -ForegroundColor Green
if ($git.Dirty) {
    Write-Host "   ⚠ 工作树存在未提交改动：本产物只能作为测试候选，不得打正式 tag" -ForegroundColor Yellow
}
