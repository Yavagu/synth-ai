#ifndef AppVersion
  #error AppVersion must be specified
#endif
#ifndef PublishDir
  #error PublishDir must be specified
#endif
#ifndef OutputDir
  #error OutputDir must be specified
#endif

[Setup]
AppId={{880F2D76-80C6-48CA-9365-888867AB195C}
AppName=Synth
AppVersion={#AppVersion}
AppPublisher=Synth
DefaultDirName={localappdata}\Programs\Synth
DefaultGroupName=Synth
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=synth-{#AppVersion}-full-installer
SetupIconFile=..\assets\Synth.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\Synth.exe

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "installed.marker"; DestDir: "{app}"; DestName: "synth-installed.marker"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Synth"; Filename: "{app}\Synth.exe"
Name: "{autodesktop}\Synth"; Filename: "{app}\Synth.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\Synth.exe"; Description: "Launch Synth"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Synth.exe"; Flags: nowait; Check: RestartAfterUpdate

[Code]
function OpenProcess(dwDesiredAccess: Cardinal; bInheritHandle: Boolean; dwProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function RestartAfterUpdate: Boolean;
begin
  Result := ExpandConstant('{param:SYNTHRESTART|0}') = '1';
end;

function InitializeSetup: Boolean;
var
  Pid: Integer;
  Handle: THandle;
begin
  Result := True;
  Pid := StrToIntDef(ExpandConstant('{param:SYNTHWAITPID|0}'), 0);
  if Pid > 0 then
  begin
    Handle := OpenProcess($00100000, False, Pid);
    if Handle <> 0 then
    begin
      Result := WaitForSingleObject(Handle, 30000) = 0;
      CloseHandle(Handle);
      if not Result then
        MsgBox('Synth did not close in time. Please close it and try the update again.', mbError, MB_OK);
    end;
  end;
end;
