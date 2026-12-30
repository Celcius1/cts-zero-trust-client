# ==============================================================================
# CEL-TECH-SERV PTY LTD - CTS ZERO TRUST ENGINE WINDOWS INSTALLER BUILDER
# Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
# License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
# ==============================================================================
param(
    [switch]$DebugTrace
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
$SolutionRoot = Split-Path -Parent $ScriptDir
$VersionFile = Join-Path $SolutionRoot "VERSION"
$AppVersion = if (Test-Path $VersionFile) { (Get-Content $VersionFile -Raw).Trim() } else { "1.4.1" }
$StagingRoot = Join-Path $ScriptDir "staging\win-x64"
$DaemonStage = Join-Path $StagingRoot "Daemon"
$ClientStage = Join-Path $StagingRoot "Client"

function Write-CtsStep([string]$msg) {
    Write-Host "[Cel-Tech-Serv ZTE Builder v$AppVersion] $msg" -ForegroundColor Cyan
}

if ($DebugTrace -or $env:DEBUG -eq "true") {
    Write-CtsStep "DEBUG tracing active for build routine."
}

if (Test-Path $StagingRoot) {
    Remove-Item -Recurse -Force $StagingRoot
}
New-Item -ItemType Directory -Force -Path $DaemonStage | Out-Null
New-Item -ItemType Directory -Force -Path $ClientStage | Out-Null

Write-CtsStep "Publishing CTS.ZeroTrust.Daemon v$AppVersion (win-x64, self-contained single-file + native DLLs)..."
dotnet publish (Join-Path $SolutionRoot "CTS.ZeroTrust.Daemon\CTS.ZeroTrust.Daemon.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=embedded `
    -p:Version=$AppVersion `
    -o $DaemonStage

Write-CtsStep "Publishing CTS.ZeroTrust.UI v$AppVersion (win-x64, self-contained single-file + native Skia/Avalonia DLLs)..."
dotnet publish (Join-Path $SolutionRoot "CTS.ZeroTrust.UI\CTS.ZeroTrust.UI.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=embedded `
    -p:Version=$AppVersion `
    -o $ClientStage

foreach ($nativeDll in @("wireguard.dll", "wintun.dll")) {
    $SrcDll = Join-Path $SolutionRoot "CTS.ZeroTrust.Daemon\$nativeDll"
    $DstDll = Join-Path $DaemonStage $nativeDll
    if ((-not (Test-Path $DstDll)) -and (Test-Path $SrcDll)) {
        Copy-Item -Path $SrcDll -Destination $DstDll -Force
    }
    if (-not (Test-Path $DstDll)) {
        Write-Warning "Native tunnel driver '$nativeDll' was not found in '$DaemonStage'."
    } else {
        Write-CtsStep "Verified native driver present: $nativeDll"
    }
}

$RegisterCmd = @'
@echo off
REM ============================================================================
REM Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine Windows Service Registrar
REM License: AGPL-3.0-or-later
REM ============================================================================
set "SVC_NAME=CTS Zero Trust Engine Daemon"
set "BIN_PATH=%~dp0CTS.ZeroTrust.Daemon.exe"

sc.exe query "%SVC_NAME%" >nul 2>&1
if %ERRORLEVEL% EQU 0 (
    sc.exe stop "%SVC_NAME%" >nul 2>&1
    timeout /t 2 /nobreak >nul
    sc.exe config "%SVC_NAME%" binPath= "\"%BIN_PATH%\"" start= auto obj= LocalSystem DisplayName= "Cel-Tech-Serv Zero Trust Engine Daemon" >nul
) else (
    sc.exe create "%SVC_NAME%" binPath= "\"%BIN_PATH%\"" start= auto obj= LocalSystem DisplayName= "Cel-Tech-Serv Zero Trust Engine Daemon" >nul
)

sc.exe description "%SVC_NAME%" "Cel-Tech-Serv Pty Ltd - Privileged WireGuard, Vault v4 & mTLS 1.3 Zero Trust Engine Daemon" >nul
sc.exe failure "%SVC_NAME%" reset= 86400 actions= restart/5000/restart/10000/restart/30000 >nul
sc.exe start "%SVC_NAME%" >nul 2>&1
exit /b 0
'@
Set-Content -Path (Join-Path $DaemonStage "register-daemon-service.cmd") -Value $RegisterCmd -Encoding ASCII

$CliWrapperCmd = @'
@echo off
REM Cel-Tech-Serv Pty Ltd - CTS Zero Trust Engine Privileged Daemon CLI Wrapper
"%~dp0CTS.ZeroTrust.Daemon.exe" %*
'@
Set-Content -Path (Join-Path $DaemonStage "cts-zte-ctl.cmd") -Value $CliWrapperCmd -Encoding ASCII

$IssPath = Join-Path $ScriptDir "CTS-ZeroTrust-Setup.iss"
if (Test-Path $IssPath) {
    $IssContent = Get-Content $IssPath -Raw
    $UpdatedIss = $IssContent -replace '(#define\s+MyAppVersion\s+")[^"]+(")', "`${1}$AppVersion`${2}"
    if ($UpdatedIss -ne $IssContent) {
        Set-Content -Path $IssPath -Value $UpdatedIss -NoNewline
        Write-CtsStep "Synced CTS-ZeroTrust-Setup.iss MyAppVersion -> $AppVersion"
    }
}

$CandidatePaths = @(
    "C:\Program Files\Inno Setup 7\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 7\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)

$IsccExe = $CandidatePaths | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $IsccExe) {
    $CmdLookup = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($CmdLookup) { $IsccExe = $CmdLookup.Source }
}

if (-not $IsccExe) {
    Write-Warning "Staging completed at '$StagingRoot', but Inno Setup (ISCC.exe) was not found."
    Write-Host "Install Inno Setup 7 via:  winget install --id JRSoftware.InnoSetup.7 -e" -ForegroundColor Yellow
    exit 0
}

Write-CtsStep "Compiling Windows EXE installer with '$IsccExe'..."
& $IsccExe "/DMyAppVersion=$AppVersion" $IssPath
if ($LASTEXITCODE -ne 0) {
    throw "[Cel-Tech-Serv ZTE Builder] ERROR: ISCC.exe failed with exit code $LASTEXITCODE."
}
Write-CtsStep "Installer ready in: $(Join-Path $ScriptDir 'Output')"