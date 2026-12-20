; S3Pane Windows Installer Script (Inno Setup 6.3+)
; Produces a self-contained Windows Setup executable with per-user (no-admin) default,
; optional all-users elevation dialog, Start Menu/Desktop shortcuts, and safe s3pane-cli PATH integration.

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\..\artifacts\S3Pane-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\artifacts"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "S3Pane-Setup-win-x64"
#endif

[Setup]
AppId={{7E8A4F2C-5B91-4D3E-A6C0-91D4E3B7F821}
AppName=S3Pane
AppVersion={#MyAppVersion}
AppVerName=S3Pane {#MyAppVersion}
AppPublisher=S3Pane Contributors
AppPublisherURL=https://github.com/tienanhemho/S3Pane
AppSupportURL=https://github.com/tienanhemho/S3Pane/issues
AppUpdatesURL=https://github.com/tienanhemho/S3Pane/releases
DefaultDirName={autopf}\S3Pane
DefaultGroupName=S3Pane
AllowNoIcons=yes
LicenseFile=..\..\LICENSE
SetupIconFile=..\..\src\S3Pane.App\Assets\S3Pane.ico
UninstallDisplayIcon={app}\S3Pane.exe
UninstallDisplayName=S3Pane
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no
DisableProgramGroupPage=auto

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "addtopath"; Description: "Add S3Pane CLI (s3pane-cli) to PATH"; GroupDescription: "Other tasks:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\S3Pane"; Filename: "{app}\S3Pane.exe"
Name: "{autodesktop}\S3Pane"; Filename: "{app}\S3Pane.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\S3Pane.exe"; Description: "{cm:LaunchProgram,S3Pane}"; Flags: nowait postinstall skipifsilent

[Code]
procedure GetPathRegistryTarget(var RootKey: Integer; var SubKey: String);
begin
  if IsAdminInstallMode then
  begin
    RootKey := HKEY_LOCAL_MACHINE;
    SubKey := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  end
  else
  begin
    RootKey := HKEY_CURRENT_USER;
    SubKey := 'Environment';
  end;
end;

function NormalizePathEntry(const Value: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(Value));
end;

procedure AddDirToPath(const Dir: String);
var
  RootKey: Integer;
  SubKey, OldPath, Remaining, Segment, CleanDir, NewPath: String;
  SepPos: Integer;
  AlreadyExists: Boolean;
begin
  CleanDir := NormalizePathEntry(Dir);
  if CleanDir = '' then
    Exit;

  GetPathRegistryTarget(RootKey, SubKey);
  if not RegQueryStringValue(RootKey, SubKey, 'Path', OldPath) then
    OldPath := '';

  AlreadyExists := False;
  Remaining := OldPath;
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Segment := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;

    if CompareText(NormalizePathEntry(Segment), CleanDir) = 0 then
    begin
      AlreadyExists := True;
      Break;
    end;
  end;

  if AlreadyExists then
    Exit;

  if Trim(OldPath) = '' then
    NewPath := CleanDir
  else if Copy(OldPath, Length(OldPath), 1) = ';' then
    NewPath := OldPath + CleanDir
  else
    NewPath := OldPath + ';' + CleanDir;

  RegWriteExpandStringValue(RootKey, SubKey, 'Path', NewPath);
end;

procedure RemoveDirFromPath(const Dir: String);
var
  RootKey: Integer;
  SubKey, OldPath, Remaining, Segment, CleanDir, Rebuilt: String;
  SepPos: Integer;
  Removed: Boolean;
begin
  CleanDir := NormalizePathEntry(Dir);
  if CleanDir = '' then
    Exit;

  GetPathRegistryTarget(RootKey, SubKey);
  if not RegQueryStringValue(RootKey, SubKey, 'Path', OldPath) then
    Exit;

  Removed := False;
  Rebuilt := '';
  Remaining := OldPath;
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Segment := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;

    if CompareText(NormalizePathEntry(Segment), CleanDir) = 0 then
    begin
      Removed := True;
    end
    else if Trim(Segment) <> '' then
    begin
      if Rebuilt = '' then
        Rebuilt := Segment
      else
        Rebuilt := Rebuilt + ';' + Segment;
    end;
  end;

  if Removed then
    RegWriteExpandStringValue(RootKey, SubKey, 'Path', Rebuilt);
end;

procedure CurStepChanged(CurrentStep: TSetupStep);
begin
  if (CurrentStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
    AddDirToPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromPath(ExpandConstant('{app}'));
end;
