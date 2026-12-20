#ifndef AppVersion
  #error AppVersion must be specified
#endif
#ifndef FullHash
  #error FullHash must be specified
#endif
#ifndef OutputDir
  #error OutputDir must be specified
#endif

[Setup]
AppId={{1E7778DE-ED91-45B4-8AD5-02514D1619E5}
AppName=Synth downloader
AppVersion={#AppVersion}
DefaultDirName={tmp}\SynthDownload
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=synth-{#AppVersion}-mini-installer
SetupIconFile=..\assets\Synth.ico
Uninstallable=no
CreateAppDir=no
WizardStyle=modern

[Code]
var
  DownloadPage: TDownloadWizardPage;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := not DownloadPage.AbortedByUser;
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Downloading Synth', 'Downloading the full installer from GitHub.', @OnDownloadProgress);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ResultCode: Integer;
  Installer: String;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    Result := False;
    Installer := 'synth-{#AppVersion}-full-installer.exe';
    DownloadPage.Clear;
    DownloadPage.Add('https://github.com/Yavagu/synth-ai/releases/download/v{#AppVersion}/' + Installer, Installer, '{#FullHash}');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        if not Exec(ExpandConstant('{tmp}\') + Installer, '', '', SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode) then
          MsgBox('Could not start the full installer: ' + SysErrorMessage(ResultCode), mbError, MB_OK)
        else if ResultCode = 0 then
        begin
          Result := True;
        end
        else
          MsgBox('The full installer did not complete (exit code ' + IntToStr(ResultCode) + ').', mbError, MB_OK);
      except
        if not DownloadPage.AbortedByUser then MsgBox(GetExceptionMessage, mbError, MB_OK);
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;
