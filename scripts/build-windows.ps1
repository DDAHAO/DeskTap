# DeskTap Windows 构建脚本（含构建溯源）
# 产物：releases/v<版本><后缀>/DeskTap.exe、DeskTap-<版本目录>-win-x64.zip、SHA256SUMS.txt、BUILD_MANIFEST.md
# 用法：powershell -ExecutionPolicy Bypass -File scripts/build-windows.ps1 [-SelfContained] [-Version 1.1.0] [-Suffix rc.1] [-SkipTests]
param(
    [switch]$SelfContained,
    [switch]$SkipTests,
    [string]$Version,
    # 候选版本标记，如 rc.1 → 输出目录 releases/v1.1.0-rc.1
    [string]$Suffix = ""
)

# 允许传 "rc.1" 或 "-rc.1"，统一成带前导连字符的形式
if ($Suffix -and -not $Suffix.StartsWith("-")) {
    $Suffix = "-$Suffix"
}

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "provenance.ps1")

$repoRoot = Split-Path -Parent $PSScriptRoot
$winDir = Join-Path $repoRoot "windows"
$appProj = Join-Path $winDir "src\DeskTap.App\DeskTap.App.csproj"

if (-not $Version) {
    # 版本号只能有一个来源：项目文件（避免脚本与工程漂移导致 EXE 内嵌版本与产物名不一致）
    $Version = (Select-String -Path $appProj -Pattern "<Version>([^<]+)</Version>").Matches[0].Groups[1].Value
}
Write-Host "== DeskTap Windows 构建 v$Version$Suffix ==" -ForegroundColor Cyan

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "未找到 dotnet CLI，请先安装 .NET 10 SDK"
}
$git = Get-DeskTapGitInfo
if (-not $git) { throw "无法读取 Git 提交信息，产物将无法溯源" }
$ws = if ($git.Dirty) { "DIRTY" } else { "CLEAN" }
Write-Host "提交: $($git.Abbrev) ($($git.Branch)) 工作树: $ws"

$sdkVersion = (dotnet --version) 2>$null
Write-Host ".NET SDK: $sdkVersion"

if (-not $SkipTests) {
    Write-Host "`n-- 运行测试 --" -ForegroundColor Yellow
    dotnet test (Join-Path $winDir "tests\DeskTap.Tests") -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "测试未全部通过，停止发布" }
}

$name = "v$Version$Suffix"
$outDir = Join-Path $repoRoot "releases\$name"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$publishDir = Join-Path $repoRoot "releases\out\win"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

# 内嵌「本次构建所依据的提交」，使 EXE 属性可参与溯源核对
$publishArgs = @(
    "publish", $appProj,
    "-c", "Release", "-r", "win-x64",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:Version=$Version",
    "-p:SourceRevisionId=$($git.Head)",
    "-o", $publishDir
)
if ($SelfContained) { $publishArgs += "--self-contained"; $publishArgs += "true" }
else { $publishArgs += "--self-contained"; $publishArgs += "false" }

dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "发布失败" }

$exe = Join-Path $publishDir "DeskTap.exe"
if (-not (Test-Path $exe)) { throw "未找到产物 $exe" }
Copy-Item $exe (Join-Path $outDir "DeskTap.exe") -Force

# 发布 ZIP：脚本与 EXE 同级 + 中文文档（与 releases/v1.0.2-rc.1 布局一致）
$stage = Join-Path $repoRoot "releases\out\zip"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $outDir "DeskTap.exe") $stage -Force
Copy-Item (Join-Path $repoRoot "scripts\install-windows.ps1") $stage -Force
foreach ($doc in @("README.md", "docs\FAQ.md", "docs\兼容性说明.md", "docs\安装教程.md")) {
    $src = if ($doc -eq "README.md") { Join-Path $outDir "README.md" } else { Join-Path $repoRoot $doc }
    if (Test-Path $src) { Copy-Item $src (Join-Path $stage ([IO.Path]::GetFileName($src))) -Force }
}
$zip = Join-Path $outDir "DeskTap-$name-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip

# 安装脚本随包一起发布，便于单独校验
Copy-Item (Join-Path $repoRoot "scripts\install-windows.ps1") (Join-Path $outDir "install-windows.ps1") -Force

$verInfo = (Get-Item $exe).VersionInfo
$prov = Write-DeskTapProvenance -OutDir $outDir -Version $name -Component "windows" -Toolchain @{
    ".NET SDK" = $sdkVersion
    "JDK" = "不涉及"
} -Extra @{
    "EXE FileVersion" = $verInfo.FileVersion
    "EXE ProductVersion" = $verInfo.ProductVersion
    "内嵌 SourceRevisionId" = $git.Head
    "SelfContained" = [string]$SelfContained
    "溯源结论" = $(if ($git.Dirty) { "测试候选（工作树非干净）" } else { "可由该提交重现" })
}

# 产物与清单写完后立即自查哈希：防止「文档/产物随后又改动而清单仍是旧哈希」
Test-DeskTapSums -OutDir $outDir

Write-Host "`n✅ 构建完成: $zip" -ForegroundColor Green
Write-Host "   溯源清单: $(Join-Path $outDir 'BUILD_MANIFEST-windows.md')" -ForegroundColor Green
if ($git.Dirty) {
    Write-Host "   ⚠ 工作树存在未提交改动：本产物只能作为测试候选，不得打正式 tag" -ForegroundColor Yellow
}
