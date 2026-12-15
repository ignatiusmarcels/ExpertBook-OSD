param(
    [switch]$Install
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
Set-Location $ProjectRoot

$CscPath = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $CscPath)) {
    throw "Built-in Windows C# compiler not found at: $CscPath"
}

$StageDir      = Join-Path $ProjectRoot "installer\stage"
$IconPath      = Join-Path $StageDir "app.ico"
$StagedAppExe  = Join-Path $StageDir "ExpertBookOSD.exe"
$StagedUninst  = Join-Path $StageDir "Uninstall.exe"
$AppManifest   = Join-Path $ProjectRoot "app.manifest"
$AdminManifest = Join-Path $ProjectRoot "installer\admin.manifest"
$SetupOutExe   = Join-Path $ProjectRoot "ExpertBookOSD-Setup.exe"
$LocalOutExe   = Join-Path $ProjectRoot "ExpertBookOSD.exe"

if (Test-Path $StageDir) {
    Remove-Item $StageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

try {
    $AppSources = Get-ChildItem -Path (Join-Path $ProjectRoot "src") -Filter "*.cs" | ForEach-Object { $_.FullName }

    Write-Host "[1/4] Compiling standalone x64 ExpertBookOSD.exe & generating app icon..." -ForegroundColor Cyan
    $appBaseArgs = @(
        "/nologo",
        "/target:winexe",
        "/platform:x64",
        "/optimize+",
        "/win32manifest:$AppManifest",
        "/r:System.dll",
        "/r:System.Core.dll",
        "/r:System.Drawing.dll",
        "/r:System.Management.dll",
        "/r:System.Windows.Forms.dll",
        "/out:$StagedAppExe"
    ) + $AppSources

    & $CscPath @appBaseArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Bootstrap compilation of ExpertBookOSD.exe failed ($LASTEXITCODE)."
    }

    $iconProc = Start-Process -FilePath $StagedAppExe -ArgumentList @("--generate-icon", "`"$IconPath`"") -Wait -PassThru
    if (($iconProc.ExitCode -ne 0) -or (-not (Test-Path $IconPath))) {
        throw "Failed generating procedural Win32 application icon."
    }

    $appFinalArgs = @("/win32icon:$IconPath") + $appBaseArgs
    & $CscPath @appFinalArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Icon-embedded compilation of ExpertBookOSD.exe failed ($LASTEXITCODE)."
    }

    # Keep local ExpertBookOSD.exe updated if not currently locked
    try {
        Copy-Item $StagedAppExe $LocalOutExe -Force -ErrorAction SilentlyContinue
    } catch { }

    Write-Host "[2/4] Compiling native x64 Uninstall.exe..." -ForegroundColor Cyan
    $uninstSource = Join-Path $ProjectRoot "installer\UninstallProgram.cs"
    $uninstArgs = @(
        "/nologo",
        "/target:winexe",
        "/platform:x64",
        "/optimize+",
        "/win32icon:$IconPath",
        "/win32manifest:$AdminManifest",
        "/r:System.dll",
        "/r:System.Core.dll",
        "/r:System.Windows.Forms.dll",
        "/out:$StagedUninst",
        $uninstSource
    )
    & $CscPath @uninstArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation of Uninstall.exe failed ($LASTEXITCODE)."
    }

    Write-Host "[3/4] Packaging single-file x64 installer ExpertBookOSD-Setup.exe..." -ForegroundColor Cyan
    $setupSource = Join-Path $ProjectRoot "installer\SetupProgram.cs"
    $setupArgs = @(
        "/nologo",
        "/target:winexe",
        "/platform:x64",
        "/optimize+",
        "/win32icon:$IconPath",
        "/win32manifest:$AdminManifest",
        "/resource:$StagedAppExe,ExpertBookOSD.exe",
        "/resource:$StagedUninst,Uninstall.exe",
        "/r:System.dll",
        "/r:System.Core.dll",
        "/r:System.Drawing.dll",
        "/r:System.Windows.Forms.dll",
        "/out:$SetupOutExe",
        $setupSource
    )
    & $CscPath @setupArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation of ExpertBookOSD-Setup.exe failed ($LASTEXITCODE)."
    }

    $setupSizeKb = [Math]::Round(((Get-Item $SetupOutExe).Length / 1KB), 1)
    $appSizeKb   = [Math]::Round(((Get-Item $StagedAppExe).Length / 1KB), 1)
    Write-Host ""
    Write-Host "Installer build succeeded:" -ForegroundColor Green
    Write-Host "  Setup Package : $SetupOutExe ($setupSizeKb KB self-contained x64 installer)"
    Write-Host "  Embedded App  : ExpertBookOSD.exe ($appSizeKb KB) + Uninstall.exe"
}
finally {
    if (Test-Path $StageDir) {
        Remove-Item $StageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($Install) {
    Write-Host "[4/4] Running ExpertBookOSD-Setup.exe --silent..." -ForegroundColor Cyan
    $instProc = Start-Process -FilePath $SetupOutExe -ArgumentList "--silent" -Wait -PassThru
    if ($instProc.ExitCode -ne 0) {
        throw "ExpertBookOSD-Setup.exe failed with exit code $($instProc.ExitCode)."
    }
    Write-Host "Installed cleanly to 'C:\Program Files\ExpertBook OSD'!" -ForegroundColor Green
}
