; Export for SolidWorks: the Windows setup program.
; Built by scripts\Package.ps1 (Package.cmd) with Inno Setup 6 from the files Build.cmd puts in build\.
; Package.ps1 passes the version: /DAppVersion=0.1.0

#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#define AppName "Export"
; The add-in's COM GUID, written with "{{" because a single "{" starts an Inno Setup constant.
#define AddInGuid "{{1E64973B-2FDF-42A5-9976-1B3E2C715FC4}"
#define RepoUrl "https://github.com/3Djuche/Export"
#define GuideUrl "https://github.com/3Djuche/Export/blob/main/docs/user-guide.md"
#define WebView2Url "https://developer.microsoft.com/microsoft-edge/webview2/"

[Setup]
; Never change AppId: Windows uses it to recognize upgrades and the uninstaller.
AppId={{852E4D09-52C9-4345-8D67-5F7DD0F25CA9}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=3Djuche
AppPublisherURL={#RepoUrl}
AppSupportURL={#RepoUrl}/issues
AppUpdatesURL={#RepoUrl}/releases
DefaultDirName={autopf}\Export for SolidWorks
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
; SolidWorks is 64-bit only, and so is the add-in.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
SetupIconFile=..\icons\app\icon.ico
UninstallDisplayIcon={app}\rray-export.exe
UninstallDisplayName={#AppName} for SolidWorks
OutputDir=..\build
OutputBaseFilename=Export-setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
; Upgrading while SolidWorks has the add-in loaded: offer to close it rather than fail on a locked file.
CloseApplications=yes
RestartApplications=no
; The "load when SolidWorks starts" choice is a per-user SolidWorks setting, written for the user who ran setup ([Run]).
UsedUserAreasWarning=no
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}

[Tasks]
Name: "startup"; Description: "Load Export every time SolidWorks starts"

[InstallDelete]
; SolidWorks interop DLLs left by script installs; this build has SolidWorks' API types built in.
Type: files; Name: "{app}\SolidWorks.Interop.*.dll"
; Old filenames from earlier Auto Export installs.
Type: files; Name: "{app}\icons\auto-export_*.png"
Type: files; Name: "{app}\AutoExport.dll"
Type: files; Name: "{app}\AutoExport.Worker.exe"
Type: files; Name: "{app}\auto-export-window.exe"

[Files]
Source: "..\build\RRay.Export.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\rray-export.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\build\RRay.Export.Worker.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\icons\addin\*.png"; DestDir: "{app}\icons"; Flags: ignoreversion
Source: "..\LICENSE-MIT"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE-APACHE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\docs\ICON-CREDITS.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Export user guide"; Filename: "{#GuideUrl}"
Name: "{group}\Uninstall Export"; Filename: "{uninstallexe}"

[Run]
; Loads the add-in at SolidWorks start-up, the same as checking Start Up in Tools > Add-Ins. It's a per-user setting, and
; setup runs as an administrator, which can be a different Windows account from the one that uses SolidWorks; so it's
; written by reg.exe run as the user who started setup, into their own registry.
Filename: "{sys}\reg.exe"; Parameters: "add ""HKCU\Software\SolidWorks\AddInsStartup\{#AddInGuid}"" /ve /t REG_DWORD /d 1 /f"; Flags: runasoriginaluser runhidden waituntilterminated; Tasks: startup
Filename: "{#GuideUrl}"; Description: "Open the user guide"; Flags: postinstall shellexec skipifsilent unchecked nowait

[UninstallRun]
; The scheduled task for exports set for later (created by the add-in).
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""RRay Export scheduled"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteScheduledTask"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""Auto Export scheduled"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteLegacyScheduledTask"
; The name and icon for Export's notifications (set by the background program).
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Classes\AppUserModelId\RRay.Export.Notifications"" /f"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteNotificationName"
Filename: "{sys}\reg.exe"; Parameters: "delete ""HKCU\Software\Classes\AppUserModelId\AutoExport.Notifications"" /f"; Flags: runhidden waituntilterminated; RunOnceId: "DeleteLegacyNotificationName"

[Messages]
FinishedLabel=Export is installed. Open SolidWorks and choose Tools > Export > Export Files.%n%nIf it isn't there, check Export under Tools > Add-Ins.

[Code]
const
  WebView2Client = 'Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function SolidWorksRunning(): Boolean;
var
  Locator, Service, Found: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Found := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''SLDWORKS.exe''');
    Result := Found.Count > 0;
  except
    // If Windows can't say, carry on: a locked file is still caught when files are copied.
  end;
end;

procedure StopIdleWorker();
var
  Locator, Service, Found: Variant;
  QueueDir, RunningFile, QuitFile: String;
  WaitCount: Integer;
begin
  QueueDir := ExpandConstant('{localappdata}\RRay\Export\queue');
  RunningFile := QueueDir + '\running.json';
  QuitFile := QueueDir + '\quit';
  if FileExists(RunningFile) then Exit;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Found := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''RRay.Export.Worker.exe'' OR Name = ''AutoExport.Worker.exe''');
    if Found.Count = 0 then Exit;
    ForceDirectories(QueueDir);
    SaveStringToFile(QuitFile, '', False);
    for WaitCount := 1 to 20 do
    begin
      Sleep(500);
      Found := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''RRay.Export.Worker.exe'' OR Name = ''AutoExport.Worker.exe''');
      if Found.Count = 0 then Break;
    end;
  except
  end;
end;

// Asks the user to close SolidWorks until they do, or cancel.
function SolidWorksClosed(Action: String): Boolean;
begin
  StopIdleWorker();
  Result := True;
  while SolidWorksRunning() do
    if SuppressibleMsgBox('SolidWorks is running. Save your work and close SolidWorks, then click Retry to continue ' + Action + '.',
        mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
end;

// Microsoft's documented check: the runtime records its version ("pv") under EdgeUpdate\Clients.
function HasWebView2(): Boolean;
var
  Version: String;
begin
  Result :=
    (RegQueryStringValue(HKLM32, 'SOFTWARE\' + WebView2Client, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM64, 'SOFTWARE\' + WebView2Client, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\' + WebView2Client, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0'));
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := SolidWorksClosed('installing');
  if Result and not HasWebView2() then
    case SuppressibleMsgBox('Export''s window needs the Microsoft Edge WebView2 Runtime, which isn''t installed on this PC.' + #13#10#13#10 +
        'Click Yes to open Microsoft''s download page (install the Evergreen Runtime, then run this setup again), ' +
        'No to install anyway, or Cancel to stop.', mbConfirmation, MB_YESNOCANCEL, IDNO) of
      IDYES:
        begin
          ShellExec('open', '{#WebView2Url}', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
          Result := False;
        end;
      IDCANCEL: Result := False;
    end;
end;

function RegAsm(): String;
begin
  Result := ExpandConstant('{dotnet4064}\RegAsm.exe');
end;

// Registers the add-in with Windows (COM), which is how SolidWorks finds it.
procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    RegDeleteKeyIncludingSubkeys(HKEY_LOCAL_MACHINE, 'SOFTWARE\Classes\CLSID\{1E64973B-2FDF-42A5-9976-1B3E2C715FC4}\InprocServer32');
    if not Exec(RegAsm(), '"' + ExpandConstant('{app}\RRay.Export.dll') + '" /codebase /silent', '', SW_HIDE,
        ewWaitUntilTerminated, Code) or (Code <> 0) then
      SuppressibleMsgBox('Export was copied, but registering it with SolidWorks failed (code ' + IntToStr(Code) + '). ' +
        'Make sure the .NET Framework 4.8 is installed, then run this setup again.', mbError, MB_OK, IDOK);
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := SolidWorksClosed('uninstalling');
end;

// Unregisters before the files are removed. This also removes the add-in from Tools > Add-Ins.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep = usUninstall then
    Exec(RegAsm(), '"' + ExpandConstant('{app}\RRay.Export.dll') + '" /unregister /silent', '', SW_HIDE,
      ewWaitUntilTerminated, Code);
end;
