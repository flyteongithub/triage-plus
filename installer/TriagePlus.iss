; Triage+ installer (Inno Setup 6). CI builds it once per architecture:
;   iscc /DAppVersion=0.9.0 /DArch=x64 /DSourceExe=..\publish\win-x64\TriagePlus.exe TriagePlus.iss
; Silent update, as the app runs it:  TriagePlus-Setup-x64.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /relaunch=1

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef SourceExe
  #define SourceExe "..\publish\win-" + Arch + "\TriagePlus.exe"
#endif

[Setup]
AppId={{6F0B9C2E-3E7A-4B8E-9D52-7A1C4E2B9F31}
AppName=Triage+
AppVersion={#AppVersion}
AppVerName=Triage+ {#AppVersion}
AppPublisher=flyte
AppPublisherURL=https://github.com/flyteongithub
AppSupportURL=https://github.com/flyteongithub/triage-plus/issues
AppUpdatesURL=https://github.com/flyteongithub/triage-plus/releases
AppCopyright=flyte
VersionInfoVersion={#AppVersion}
VersionInfoCompany=flyte
VersionInfoDescription=Triage+ Setup
DefaultDirName={autopf}\Triage+
DefaultGroupName=Triage+
AllowNoIcons=yes
DisableWelcomePage=no
DisableDirPage=no
DisableProgramGroupPage=no
LicenseFile=..\LICENSE
PrivilegesRequired=admin
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.17763
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\src\TriagePlus.App\Assets\TriagePlus.ico
UninstallDisplayIcon={app}\TriagePlus.exe
UninstallDisplayName=Triage+
WizardStyle=modern
WizardImageFile=wizard.bmp,wizard-2x.bmp
WizardSmallImageFile=wizard-small.bmp,wizard-small-2x.bmp
Compression=lzma2/max
SolidCompression=yes
OutputDir=..\out
OutputBaseFilename=TriagePlus-Setup-{#Arch}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel2=This will install Triage+ {#AppVersion} on your computer.%n%nTriage+ collects a Windows PC's logs, health and temperatures into one report to paste into the AI chat of your choice. It only reads: nothing on the PC is changed.

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "pawnio"; Description: "Install &PawnIO for CPU, motherboard and RAM temperatures (downloads about 3 MB; skip on PCs that play FACEIT games)"; GroupDescription: "Temperatures:"; Check: not PawnIoInstalled
Name: "updates"; Description: "Check for &updates when Triage+ opens"; GroupDescription: "Updates:"

[Files]
Source: "{#SourceExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{group}\Triage+"; Filename: "{app}\TriagePlus.exe"
Name: "{group}\Uninstall Triage+"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Triage+"; Filename: "{app}\TriagePlus.exe"; Tasks: desktopicon

[Registry]
Root: HKLM; Subkey: "Software\flyte\Triage+"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\flyte\Triage+"; ValueType: dword; ValueName: "CheckUpdates"; ValueData: "1"; Tasks: updates
Root: HKLM; Subkey: "Software\flyte\Triage+"; ValueType: dword; ValueName: "CheckUpdates"; ValueData: "0"; Tasks: not updates
Root: HKLM; Subkey: "Software\flyte"; Flags: uninsdeletekeyifempty

[Run]
Filename: "{app}\TriagePlus.exe"; Description: "Open Triage+"; Flags: nowait postinstall skipifsilent shellexec
Filename: "{app}\TriagePlus.exe"; Flags: nowait shellexec; Check: Relaunch

[Code]
var
  DownloadPage: TDownloadWizardPage;
  PawnIoDownloaded: Boolean;

function PawnIoInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

{ A silent update started by Triage+ passes /relaunch=1 so the app opens again afterwards. }
function Relaunch: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:relaunch|0}') = '1');
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Downloading PawnIO', 'Getting the PawnIO driver installer from its author''s GitHub releases.', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpReady) and WizardIsTaskSelected('pawnio') then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe', 'PawnIO_setup.exe', '');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        PawnIoDownloaded := True;
      except
        SuppressibleMsgBox('PawnIO couldn''t be downloaded, so Triage+ will install without it. You can add it later from the Triage+ window.'#13#10#13#10 + GetExceptionMessage, mbInformation, MB_OK, IDOK);
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

{ Only run the PawnIO installer if Windows says it's validly signed by PawnIO's author. }
function PawnIoSignatureOk(const Path: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -Command "$s = Get-AuthenticodeSignature -LiteralPath ''' + Path + '''; if ($s.Status -eq ''Valid'' -and $s.SignerCertificate.Subject -like ''*O=namazso*'') { exit 0 } else { exit 1 }"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Path: String;
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and PawnIoDownloaded then
  begin
    Path := ExpandConstant('{tmp}\PawnIO_setup.exe');
    WizardForm.StatusLabel.Caption := 'Installing PawnIO...';
    if not PawnIoSignatureOk(Path) then
      SuppressibleMsgBox('The PawnIO download isn''t validly signed by its author, so it wasn''t installed.', mbError, MB_OK, IDOK)
    else if not Exec(Path, '-install -silent', '', SW_HIDE, ewWaitUntilTerminated, Code) or ((Code <> 0) and not PawnIoInstalled) then
      SuppressibleMsgBox('PawnIO didn''t install (code ' + IntToStr(Code) + '). You can try again later from the Triage+ window.', mbInformation, MB_OK, IDOK);
  end;
end;
