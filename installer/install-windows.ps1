#Requires -RunAsAdministrator
<#
==============================================================================
 CEL-TECH-SERV PTY LTD - WINDOWS 10/11 & SERVER ZTE INSTALLER
 Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
 License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
 Usage (Run in Administrator PowerShell):
   .\install-windows.ps1 -Mode Full      (Service Daemon + Avalonia Desktop UI)
   .\install-windows.ps1 -Mode Daemon    (Headless Server Endpoint Only)
   .\install-windows.ps1 -Uninstall      (Remove binaries; enforces Vault v4 lock)
==============================================================================
#>
param(
    [ValidateSet("Full", "Daemon")]
    [string]$Mode = "Full",
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$ServiceName = "CTS Zero Trust Engine Daemon"
$InstallRoot = Join-Path $env:ProgramFiles "Cel-Tech-Serv\ZTE"
$VaultDir    = Join-Path $env:ProgramData "Cel-Tech-Serv\ZTE"
$VaultFile   = Join-Path $VaultDir "machine.cai.vault"
$LeaseFile   = Join-Path $VaultDir "machine.decommission.lease"
$PkgDir      = Split-Path -Parent $MyInvocation.MyCommand.Definition

if ($Uninstall) {
    if ((Test-Path $VaultFile) -and -not (Test-Path $LeaseFile)) {
        Write-Error "[Cel-Tech-Serv ZTE] SECURITY LOCK: Endpoint is server-pinned. Run 'cts-zte-ctl --unlock-vault <token>' first."
        exit 2
    }

    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        sc.exe delete "$ServiceName" | Out-Null
    }

    Get-Process -Name "CTS.ZeroTrust.UI", "CTS.ZeroTrust.Daemon" -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue

    Start-Sleep -Seconds 1
    if (Test-Path $InstallRoot) {
        Remove-Item -Path $InstallRoot -Recurse -Force
    }

    $DesktopLnk = Join-Path ([Environment]::GetFolderPath("CommonDesktopDirectory")) "CTS Zero Trust Client.lnk"
    $StartLnk   = Join-Path ([Environment]::GetFolderPath("CommonPrograms")) "CTS Zero Trust Client.lnk"
    Remove-Item -Path $DesktopLnk, $StartLnk -Force -ErrorAction SilentlyContinue

    Write-Host "[Cel-Tech-Serv ZTE] Uninstalled binaries (preserved $VaultDir machine vault)."
    exit 0
}

Write-Host "[Cel-Tech-Serv ZTE] Preparing installation ($Mode) -> $InstallRoot..."
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    Write-Host "[Cel-Tech-Serv ZTE] Stopping existing '$ServiceName' service..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}

Get-Process -Name "CTS.ZeroTrust.UI", "CTS.ZeroTrust.Daemon" -ErrorAction SilentlyContinue |
    Stop-Process -Force -ErrorAction SilentlyContinue

$DaemonDst = Join-Path $InstallRoot "daemon"
New-Item -ItemType Directory -Force -Path $DaemonDst | Out-Null
Copy-Item -Path (Join-Path $PkgDir "daemon\*") -Destination $DaemonDst -Recurse -Force

$WrapperCmd = Join-Path $DaemonDst "cts-zte-ctl.cmd"
"@echo off`r`n`"$DaemonDst\CTS.ZeroTrust.Daemon.exe`" %*`r`n" | Set-Content -Path $WrapperCmd -Encoding ASCII

if ($Mode -eq "Full") {
    $ClientDst = Join-Path $InstallRoot "client"
    New-Item -ItemType Directory -Force -Path $ClientDst | Out-Null
    Copy-Item -Path (Join-Path $PkgDir "client\*") -Destination $ClientDst -Recurse -Force

    $WshShell = New-Object -ComObject WScript.Shell
    foreach ($LnkPath in @(
        (Join-Path ([Environment]::GetFolderPath("CommonDesktopDirectory")) "CTS Zero Trust Client.lnk"),
        (Join-Path ([Environment]::GetFolderPath("CommonPrograms")) "CTS Zero Trust Client.lnk")
    )) {
        $Shortcut = $WshShell.CreateShortcut($LnkPath)
        $Shortcut.TargetPath = Join-Path $ClientDst "CTS.ZeroTrust.UI.exe"
        $Shortcut.WorkingDirectory = $ClientDst
        $Shortcut.Description = "Cel-Tech-Serv Pty Ltd Zero Trust SDUI Workspace"
        $Shortcut.Save()
    }
}

$DaemonExe = Join-Path $DaemonDst "CTS.ZeroTrust.Daemon.exe"
if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
    sc.exe create "$ServiceName" binPath= "`"$DaemonExe`"" start= auto obj= LocalSystem DisplayName= "Cel-Tech-Serv Zero Trust Engine Daemon" | Out-Null
    sc.exe description "$ServiceName" "Cel-Tech-Serv Pty Ltd Privileged WireGuard, Vault v4 & mTLS 1.3 Zero Trust Daemon" | Out-Null
    sc.exe failure "$ServiceName" reset= 60 actions= restart/5000/restart/5000/restart/5000 | Out-Null
} else {
    sc.exe config "$ServiceName" binPath= "`"$DaemonExe`"" start= auto obj= LocalSystem | Out-Null
}

Start-Service -Name $ServiceName
Write-Host "=========================================================================="
Write-Host " Cel-Tech-Serv Pty Ltd - CTS Zero Trust Installed (Windows / Mode: $Mode)"
Write-Host " Check status : `"$WrapperCmd`" --status"
Write-Host " Adopt .cai   : `"$WrapperCmd`" --adopt-cai C:\path\to\node.cai"
Write-Host "=========================================================================="
