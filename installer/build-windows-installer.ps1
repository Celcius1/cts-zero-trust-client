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
$StagingRoot = Join-Path $ScriptDir "staging\win-x64"
$DaemonStage = Join-Path $StagingRoot "Daemon"
$ClientStage = Join-Path $StagingRoot "Client"

function Write-CtsStep([string]$msg) {
    Write-Host "[Cel-Tech-Serv ZTE Builder] $msg" -ForegroundColor Cyan
}

if ($DebugTrace -or $env:DEBUG -eq "true") {
    Write-CtsStep "DEBUG tracing active for build routine."
}

# ==============================================================================
# [LANDMARK START: SECTION_PS1_CLEAN_AND_PUBLISH]
# Clean staging tree and publish self-contained win-x64 Daemon & UI payloads
# ==============================================================================
if (Test-Path $StagingRoot) {
    Remove-Item -Recurse -Force $StagingRoot
}
New-Item -ItemType Directory -Force -Path $DaemonStage | Out-Null
New-Item -ItemType Directory -Force -Path $ClientStage | Out-Null

Write-CtsStep "Publishing CTS.ZeroTrust.Daemon (win-x64, self-contained single-file + native DLLs)..."
dotnet publish (Join-Path $SolutionRoot "CTS.ZeroTrust.Daemon\CTS.ZeroTrust.Daemon.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=embedded `
    -o $DaemonStage

Write-CtsStep "Publishing CTS.ZeroTrust.UI (win-x64, self-contained single-file + native Skia/Avalonia DLLs)..."
dotnet publish (Join-Path $SolutionRoot "CTS.ZeroTrust.UI\CTS.ZeroTrust.UI.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=embedded `
    -o $ClientStage

foreach ($nativeDll in @("wireguard.dll", "wintun.dll")) {
    $dllPath = Join-Path $DaemonStage $nativeDll
    if (-not (Test-Path $dllPath)) {
        Write-Warning "Native tunnel driver '$nativeDll' was not found in '$DaemonStage'. Place wireguard.dll and wintun.dll in CTS.ZeroTrust.Daemon\ before shipping!"
    } else {
        Write-CtsStep "Verified native driver present: $nativeDll"
    }
}
# ==============================================================================
# [LANDMARK END: SECTION_PS1_CLEAN_AND_PUBLISH]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_PS1_HELPER_SCRIPTS]
# Generate Windows Service registration helper and headless CLI wrapper
# ==============================================================================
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
    sc.exe config "%SVC_NAME%" binPath= "\"%BIN_PATH%\"" start= auto DisplayName= "Cel-Tech-Serv Zero Trust Engine Daemon" >nul
) else (
    sc.exe create "%SVC_NAME%" binPath= "\"%BIN_PATH%\"" start= auto DisplayName= "Cel-Tech-Serv Zero Trust Engine Daemon" >nul
)

sc.exe description "%SVC_NAME%" "Cel-Tech-Serv Pty Ltd - Privileged WireGuard, mTLS 1.3 Vault & Open Source Secure Central (OSSC) Agent" >nul
sc.exe failure "%SVC_NAME%" reset= 86400 actions= restart/5000/restart/10000/restart/30000 >nul
sc.exe start "%SVC_NAME%" >nul 2>&1
exit /b 0
'@
Set-Content -Path (Join-Path $DaemonStage "register-daemon-service.cmd") -Value $RegisterCmd -Encoding ASCII

$CliWrapperCmd = @'
@echo off
REM Cel-Tech-Serv Pty Ltd - Headless OSSC & Zero Trust Daemon CLI Wrapper
"%~dp0CTS.ZeroTrust.Daemon.exe" %*
'@
Set-Content -Path (Join-Path $DaemonStage "cts-zte-ctl.cmd") -Value $CliWrapperCmd -Encoding ASCII
# ==============================================================================
# [LANDMARK END: SECTION_PS1_HELPER_SCRIPTS]
# ==============================================================================

# ==============================================================================
# [LANDMARK START: SECTION_PS1_INNO_COMPILE]
# Locate ISCC.exe (Inno Setup 7 or 6) and compile single-EXE installer
# ==============================================================================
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
    Write-Host "Then re-run .\build-windows-installer.ps1 to produce CTS-ZeroTrust-Setup-1.2.0-win-x64.exe." -ForegroundColor Yellow
    exit 0
}

Write-CtsStep "Compiling installer with '$IsccExe'..."
& $IsccExe (Join-Path $ScriptDir "CTS-ZeroTrust-Setup.iss")
if ($LASTEXITCODE -ne 0) {
    throw "[Cel-Tech-Serv ZTE Builder] ERROR: ISCC.exe failed with exit code $LASTEXITCODE."
}
Write-CtsStep "Installer ready in: $(Join-Path $ScriptDir 'Output')"
# ==============================================================================
# [LANDMARK END: SECTION_PS1_INNO_COMPILE]
# ==============================================================================