param(
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$ExePath = Join-Path $ProjectRoot "ExpertBookOSD.exe"
$LogonTaskName = "ExpertBookThermalOSD"
$BootTaskName  = "ExpertBookBatteryBoot"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator
)

if (-not $isAdmin) {
    Write-Host "Requesting Administrator privileges to configure Task Scheduler..." -ForegroundColor Yellow
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Definition)`""
    if ($Uninstall) { $argList += " -Uninstall" }
    Start-Process -FilePath "powershell.exe" -ArgumentList $argList -Verb RunAs -Wait
    exit $LASTEXITCODE
}

if ($Uninstall) {
    foreach ($tn in @($LogonTaskName, $BootTaskName)) {
        schtasks.exe /Query /TN $tn 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            schtasks.exe /Delete /TN $tn /F | Out-Null
            Write-Host "Removed scheduled task '$tn'." -ForegroundColor Green
        } else {
            Write-Host "Scheduled task '$tn' is not currently registered." -ForegroundColor Yellow
        }
    }
    exit 0
}

if (-not (Test-Path $ExePath)) {
    Write-Host "ExpertBookOSD.exe not found; building first..." -ForegroundColor Cyan
    & (Join-Path $ProjectRoot "build.ps1")
}

$proc = Start-Process -FilePath $ExePath -ArgumentList "--install-startup" -Wait -PassThru
if ($proc.ExitCode -ne 0) {
    throw "Failed to register startup scheduled tasks (exit code $($proc.ExitCode))."
}

Write-Host "Registered system-wide tasks in Windows Task Scheduler:" -ForegroundColor Green
Write-Host "  1. '$BootTaskName' (NT AUTHORITY\SYSTEM)"
Write-Host "     Trigger : At system startup (pre-login / lock screen) + Power wake"
Write-Host "     Action  : `"$ExePath`" --apply-boot"
Write-Host "  2. '$LogonTaskName' (BUILTIN\Administrators - All Users)"
Write-Host "     Trigger : At log on of any user (Fast User Switching supported, no UAC)"
Write-Host "     Action  : `"$ExePath`" --silent"
