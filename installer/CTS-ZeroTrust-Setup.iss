; ==============================================================================
; CEL-TECH-SERV PTY LTD - CTS ZERO TRUST ENGINE & OSSC UNIFIED WINDOWS INSTALLER
; Supports: (1) Full Zero-Trust Workstation (Daemon + Avalonia SDUI Client)
;           (2) Headless Server / OSSC Node (Privileged Daemon Service Only)
; License:  GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
; ==============================================================================

#define MyAppName "CTS Zero Trust Engine"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "Cel-Tech-Serv Pty Ltd"
#define MyAppURL "https://celtechserv.com"
#define MyServiceName "CTS Zero Trust Engine Daemon"

[Setup]
AppId={{8D7A4F2C-51E9-4B27-9C3E-2026CE17EC01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppCopyright=Copyright (C) 2026 {#MyAppPublisher}
DefaultDirName={autopf}\Cel-Tech-Serv\ZTE
DefaultGroupName=Cel-Tech-Serv Zero Trust Engine
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\CTS.ZeroTrust.UI\Assets\logo.ico
UninstallDisplayIcon={app}\Daemon\CTS.ZeroTrust.Daemon.exe
OutputDir=Output
OutputBaseFilename=CTS-ZeroTrust-Setup-{#MyAppVersion}-win-x64

; ==============================================================================
; [LANDMARK START: SECTION_ISS_TYPES_AND_COMPONENTS]
; Selectable installation profiles: Full Client vs Headless Daemon Only
; ==============================================================================
[Types]
Name: "full_client"; Description: "Full Zero-Trust Workstation (Privileged Daemon Service + Desktop SDUI Client)"
Name: "daemon_only"; Description: "Headless Server / OSSC Node (Privileged Daemon Service & CLI Only)"
Name: "custom";      Description: "Custom component selection"; Flags: iscustom

[Components]
Name: "daemon"; Description: "Cel-Tech-Serv Privileged WireGuard + mTLS 1.3 Daemon & OSSC Agent (Windows Service)"; Types: full_client daemon_only custom; Flags: fixed
Name: "client"; Description: "Cel-Tech-Serv Avalonia SDUI Desktop Client (Multi-Monitor Workspace UI)";             Types: full_client

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut for CTS Zero Trust Client"; GroupDescription: "Desktop Shortcuts:"; Components: client
Name: "addtopath";   Description: "Add &cts-zte-ctl CLI helper to System PATH (recommended for headless OSSC servers)"; GroupDescription: "Command-Line Tools:"; Components: daemon
; ==============================================================================
; [LANDMARK END: SECTION_ISS_TYPES_AND_COMPONENTS]
; ==============================================================================

; ==============================================================================
; [LANDMARK START: SECTION_ISS_FILES_AND_SHORTCUTS]
; Separate Daemon\ and Client\ subdirectories prevent SDK assembly collisions
; ==============================================================================
[Files]
Source: "staging\win-x64\Daemon\*"; DestDir: "{app}\Daemon"; Components: daemon; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "staging\win-x64\Client\*"; DestDir: "{app}\Client"; Components: client; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\CTS Zero Trust Client";              Filename: "{app}\Client\CTS.ZeroTrust.UI.exe"; WorkingDir: "{app}\Client"; Components: client
Name: "{group}\CTS Daemon & OSSC Status (Admin)";   Filename: "{cmd}"; Parameters: "/k """"{app}\Daemon\cts-zte-ctl.cmd"" --status"""; WorkingDir: "{app}\Daemon"; Components: daemon
Name: "{autodesktop}\CTS Zero Trust Client";        Filename: "{app}\Client\CTS.ZeroTrust.UI.exe"; WorkingDir: "{app}\Client"; Components: client; Tasks: desktopicon

[Registry]
; Optional DEBUG flag in Windows Service environment (defaults to 0 in production; flip to 1 for step-by-step routine tracing)
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Services\{#MyServiceName}"; ValueType: multisz; ValueName: "Environment"; ValueData: "DEBUG=false"; Flags: createvalueifdoesntexist
; ==============================================================================
; [LANDMARK END: SECTION_ISS_FILES_AND_SHORTCUTS]
; ==============================================================================

; ==============================================================================
; [LANDMARK START: SECTION_ISS_SERVICE_LIFECYCLE]
; Registers NT AUTHORITY\SYSTEM service with crash auto-restart & clean teardown
; ==============================================================================
[Run]
Filename: "{app}\Daemon\register-daemon-service.cmd"; StatusMsg: "Registering and starting Cel-Tech-Serv Zero Trust Privileged Daemon..."; Flags: runhidden waituntilterminated
Filename: "{app}\Client\CTS.ZeroTrust.UI.exe"; Description: "Launch Cel-Tech-Serv Zero Trust Client"; Components: client; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\sc.exe"; Parameters: "stop ""{#MyServiceName}""";   Flags: runhidden waituntilterminated; RunOnceId: "StopCtsZteDaemon"
Filename: "{sys}\sc.exe"; Parameters: "delete ""{#MyServiceName}"""; Flags: runhidden waituntilterminated; RunOnceId: "DeleteCtsZteDaemon"

// ==============================================================================
// [LANDMARK START: SECTION_ISS_PASCAL_CODE]
// Pascal Script hooks (must use '//' comments inside [Code], not ';')
// ==============================================================================
[Code]
// Cleanly stop any running Daemon instance prior to upgrading locked .exe / Wintun DLLs
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop "{#MyServiceName}"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1500);
  Result := '';
end;

// Append {app}\Daemon to System PATH if 'addtopath' task was selected
procedure CurStepChanged(CurStep: TSetupStep);
var
  CurrentPath, DaemonDir: String;
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
  begin
    DaemonDir := ExpandConstant('{app}\Daemon');
    if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', CurrentPath) then
    begin
      if Pos(Uppercase(DaemonDir), Uppercase(CurrentPath)) = 0 then
      begin
        if (Length(CurrentPath) > 0) and (CurrentPath[Length(CurrentPath)] <> ';') then
          CurrentPath := CurrentPath + ';';
        CurrentPath := CurrentPath + DaemonDir;
        RegWriteExpandStringValue(HKEY_LOCAL_MACHINE, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', 'Path', CurrentPath);
      end;
    end;
  end;
end;
// ==============================================================================
// [LANDMARK END: SECTION_ISS_PASCAL_CODE]
// ==============================================================================