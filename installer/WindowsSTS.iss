[Setup]
AppId={{A9A17252-64CB-4FC8-98C0-B57445BE7DE6}
AppName=WindowsSTS
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName=WindowsSTS
VersionInfoDescription=WindowsSTS Setup
AppPublisher=coloredscratch
AppPublisherURL=https://github.com/coloredscratch/WindowsSTS
DefaultDirName={localappdata}\Programs\WindowsSTS
PrivilegesRequired=lowest
MinVersion=10.0.19041
AppMutex=Local\ScreenLens
DisableProgramGroupPage=yes
WizardStyle=modern
SetupIconFile={#LogoIcon}
WizardSmallImageFile={#WizardLogo}
UninstallDisplayIcon={app}\WindowsSTS.ico
OutputDir=..\dist
OutputBaseFilename=WindowsSTS-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes

[Files]
Source: "..\LensWindow.cs"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\ScreenLens.cs"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Run-ScreenLens.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Start-WindowsSTS.vbs"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Start-ScreenLens.vbs"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Start-ScreenLens.cmd"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#LogoIcon}"; DestDir: "{app}"; DestName: "WindowsSTS.ico"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\WindowsSTS"; Filename: "{sys}\wscript.exe"; Parameters: """{app}\Start-WindowsSTS.vbs"""; WorkingDir: "{app}"; IconFilename: "{app}\WindowsSTS.ico"

[Run]
Filename: "{sys}\wscript.exe"; Parameters: """{app}\Start-WindowsSTS.vbs"""; Description: "Launch WindowsSTS"; Flags: nowait postinstall skipifsilent

[Code]
procedure InitializeWizard();
begin
  Log('WindowsSTS setup wizard initialized.');
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Command: String;
  RunKey: String;
begin
  if Step <> usUninstall then
    Exit;
  RunKey := 'Software\Microsoft\Windows\CurrentVersion\Run';
  if RegQueryStringValue(HKCU, RunKey, 'ScreenLens', Command) then
  begin
    Command := Lowercase(Command);
    if (Pos(Lowercase(ExpandConstant('"{app}\Start-WindowsSTS.vbs"')), Command) > 0) or
       (Pos(Lowercase(ExpandConstant('"{app}\Start-ScreenLens.vbs"')), Command) > 0) then
      RegDeleteValue(HKCU, RunKey, 'ScreenLens');
  end;
end;
