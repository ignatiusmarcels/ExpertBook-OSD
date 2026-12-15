param(
    [switch]$Run
)

$ErrorActionPreference = "Stop"
$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
Set-Location $ProjectRoot

$CscPath = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $CscPath)) {
    throw "Built-in Windows C# compiler not found at: $CscPath"
}

$OutExe = Join-Path $ProjectRoot "ExpertBookOSD.exe"
$IconPath = Join-Path $ProjectRoot "src\app.ico"
$ManifestPath = Join-Path $ProjectRoot "app.manifest"
$Sources = Get-ChildItem -Path (Join-Path $ProjectRoot "src") -Filter "*.cs" | ForEach-Object { $_.FullName }

# Stop existing running instance cleanly if rebuilding in-place (supports elevated Task Scheduler instance)
$existing = Get-Process -Name "ExpertBookOSD" -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Stopping running ExpertBookOSD instance..." -ForegroundColor Yellow
    & schtasks.exe /End /TN "ExpertBookThermalOSD" 2>$null | Out-Null
    Start-Sleep -Milliseconds 350
    $stillRunning = Get-Process -Name "ExpertBookOSD" -ErrorAction SilentlyContinue
    if ($stillRunning) {
        $stillRunning | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
    }
}

Write-Host "[1/2] Compiling ExpertBookOSD bootstrapper..." -ForegroundColor Cyan
$baseArgs = @(
    "/nologo",
    "/target:winexe",
    "/platform:x64",
    "/optimize+",
    "/win32manifest:$ManifestPath",
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Management.dll",
    "/r:System.Windows.Forms.dll",
    "/out:$OutExe"
) + $Sources

& $CscPath @baseArgs
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "[2/2] Generating & embedding native Win32 application icon..." -ForegroundColor Cyan
$iconProc = Start-Process -FilePath $OutExe -ArgumentList @("--generate-icon", "`"$IconPath`"") -Wait -PassThru
if (($iconProc.ExitCode -eq 0) -and (Test-Path $IconPath)) {
    $finalArgs = @("/win32icon:$IconPath") + $baseArgs
    & $CscPath @finalArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Final icon-embedded compilation failed with exit code $LASTEXITCODE"
    }
    Remove-Item $IconPath -Force -ErrorAction SilentlyContinue
}

$sizeKb = [Math]::Round(((Get-Item $OutExe).Length / 1KB), 1)
Write-Host ""
Write-Host "Build succeeded: $OutExe ($sizeKb KB standalone x64 executable)" -ForegroundColor Green

if ($Run) {
    Write-Host "Launching ExpertBookOSD.exe..." -ForegroundColor Cyan
    Start-Process -FilePath $OutExe
}
