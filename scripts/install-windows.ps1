# DeskTap Windows 安装脚本
# 功能：复制程序 → 防火墙规则（限本地子网）→ 可选开机自启 → 创建卸载入口
# 用法（需管理员权限运行，脚本会自动请求提升）：
#   发布包（解压 ZIP 后）：powershell -ExecutionPolicy Bypass -File .\install-windows.ps1
#   开发仓库：            powershell -ExecutionPolicy Bypass -File scripts\install-windows.ps1
# 自定义端口（默认 48317，端口变更后需用相同参数重跑以更新防火墙规则）：
#   powershell -ExecutionPolicy Bypass -File .\install-windows.ps1 -Port 48888
# 卸载：
#   powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\DeskTap\uninstall.ps1"
param(
    [int]$Port = 48317
)

$ErrorActionPreference = "Stop"

# 自动请求管理员权限（防火墙规则需要）
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $script = $MyInvocation.MyCommand.Path
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -File `"$script`" -Port $Port"
    exit
}

# P1-05 修复：优先使用发布包内与脚本同级的 DeskTap.exe（解压即装），
# 其次才是开发仓库内的构建产物——不依赖任何开发环境绝对路径。
$repoRoot = Split-Path -Parent $PSScriptRoot # scripts/ 的上一级即仓库根（原多跳一级为路径错误）
$candidates = @(
    (Join-Path $PSScriptRoot "DeskTap.exe"),
    (Join-Path $repoRoot "releases\out\win\DeskTap.exe"),
    (Join-Path $repoRoot "windows\src\DeskTap.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\publish\DeskTap.exe")
)
$srcExe = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $srcExe) {
    throw "未找到 DeskTap.exe。发布包场景下它必须与 install-windows.ps1 在同一目录；`n" +
          "开发环境请先运行 scripts\build-windows.ps1"
}

$installDir = "$env:LOCALAPPDATA\Programs\DeskTap"
$targetExe = Join-Path $installDir "DeskTap.exe"

Write-Host "== DeskTap Windows 安装 ==" -ForegroundColor Cyan
Write-Host "程序来源: $srcExe"

# 1. 停止正在运行的实例
Get-Process DeskTap -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

# 2. 复制程序
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
Copy-Item $srcExe $targetExe -Force
Write-Host "程序已安装: $targetExe"

# 3. 防火墙规则（仅本地子网可访问；端口与参数一致）
$ruleName = "DeskTap (LAN only)"
netsh advfirewall firewall delete rule name="$ruleName" | Out-Null
netsh advfirewall firewall add rule name="$ruleName" `
    dir=in action=allow program="$targetExe" protocol=TCP localport=$Port `
    remoteip=localsubnet profile=private | Out-Null
Write-Host "防火墙规则已创建（仅限本地子网访问 TCP $Port）"

# 4. 开机自启（HKCU，无需管理员；用户可在应用内关闭）
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
Set-ItemProperty -Path $runKey -Name "DeskTap" -Value "`"$targetExe`""
Write-Host "开机自动启动已启用（登录用户会话）"

# 5. 卸载脚本（保留用户数据：配对密钥在 %LOCALAPPDATA%\DeskTap）
$uninstall = @'
# DeskTap 卸载
Get-Process DeskTap -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "DeskTap" -ErrorAction SilentlyContinue
netsh advfirewall firewall delete rule name="DeskTap (LAN only)" | Out-Null
Remove-Item "$env:LOCALAPPDATA\Programs\DeskTap" -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "DeskTap 已卸载。"
Write-Host "注意: 配对数据与密钥保留在 %LOCALAPPDATA%\DeskTap，如需彻底清除请手动删除该目录。"
'@
Set-Content -Path (Join-Path $installDir "uninstall.ps1") -Value $uninstall -Encoding UTF8

# 6. 启动
Start-Process $targetExe
Write-Host "`n✅ 安装完成！DeskTap 已在系统托盘运行（端口 $Port）。" -ForegroundColor Green
Write-Host "   下一步：右键托盘图标 → 配对新设备，用手机扫描二维码。"
if ($Port -ne 48317) {
    Write-Host "   注意：你使用了非默认端口 $Port，手机端手动连接时需填写相同端口。" -ForegroundColor Yellow
}
