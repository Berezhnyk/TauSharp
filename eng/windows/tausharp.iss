; The Windows installer, for Inno Setup 6.7 or newer. eng/installer.sh compiles it.
; Defines: Version, Arch (x64 or arm64), Source (the unpacked release archive), Output (a folder)
;
; It installs for one user, into a folder that this user may write to, because the app updates itself there. After such an
; update tausharp.files names the files of the app, not Inno Setup's own log, so updates and removal here go by that list.

#define Dash Pos("-", Version)
#define Numbers Dash ? Copy(Version, 1, Dash - 1) : Version

[Setup]
; Never change the AppId: Installation in Updates.cs and every later installer find the installed copy by it.
AppId={{C52E9DAC-6635-4B67-AD6C-CF331CA762A8}
AppName=TauSharp
AppVersion={#Version}
AppVerName=TauSharp {#Version}
AppPublisher=Ivan Berezhnyk
AppPublisherURL=https://github.com/Berezhnyk/TauSharp
AppSupportURL=https://github.com/Berezhnyk/TauSharp/issues
AppUpdatesURL=https://github.com/Berezhnyk/TauSharp/releases
VersionInfoVersion={#Numbers}
UninstallDisplayName=TauSharp
UninstallDisplayIcon={app}\tausharp-desktop.exe
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\TauSharp
DisableProgramGroupPage=yes
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.14393
; Closing programs is left to the user: an agent may be working in one of them.
CloseApplications=no
ChangesEnvironment=yes
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
WizardStyle=modern dynamic
WizardImageFile=wizard.png
WizardSmallImageFile=wizard-small.png
SetupIconFile=..\..\src\TauSharp.Desktop\Assets\tausharp.ico
OutputDir={#Output}
OutputBaseFilename=tausharp-{#Version}-win-{#Arch}-setup

[Messages]
ConfirmUninstall=Remove %1 from this computer?%n%nYour sessions, settings and sign-ins stay in the .tausharp folder of your user folder.

[Tasks]
Name: path; Description: "Add the commands tau and tausharp to PATH, for use in terminals"
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\TauSharp"; Filename: "{app}\tausharp-desktop.exe"; WorkingDir: "{%USERPROFILE}"
Name: "{autodesktop}\TauSharp"; Filename: "{app}\tausharp-desktop.exe"; WorkingDir: "{%USERPROFILE}"; Tasks: desktopicon

[Run]
Filename: "{app}\tausharp-desktop.exe"; WorkingDir: "{%USERPROFILE}"; Description: "Open TauSharp"; Flags: postinstall nowait skipifsilent

[UninstallDelete]
; Where the app unpacks its updates.
Type: filesandordirs; Name: "{app}\.update"

[Code]
var
  OldFiles: TArrayOfString;

function IsOpen(const Name: String): Boolean;
begin
  Result := False;
  if FileExists(Name) then
    try
      { Windows refuses this for a program that runs. }
      TFileStream.Create(Name, fmOpenReadWrite or fmShareExclusive).Free;
    except
      Result := True;
    end;
end;

{ Waits until the user has closed TauSharp. False when they cancel, or at once in a silent run. }
function IsClosed: Boolean;
begin
  Result := True;
  while IsOpen(ExpandConstant('{app}\tausharp.exe')) or IsOpen(ExpandConstant('{app}\tau.exe')) or IsOpen(ExpandConstant('{app}\tausharp-desktop.exe')) do
    if SuppressibleMsgBox('TauSharp is open. Close its windows, also in terminals, and try again.', mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      Exit;
    end;
end;

procedure LoadFiles(var Files: TArrayOfString);
begin
  if not LoadStringsFromFile(ExpandConstant('{app}\tausharp.files'), Files) then
    SetArrayLength(Files, 0);
end;

{ Deletes a file of the list and the folders that are empty then. }
procedure DeleteListed(Name: String);
begin
  StringChangeEx(Name, '/', '\', True);
  if (Name = '') or (Pos('..', Name) > 0) or (Pos(':', Name) > 0) then Exit;
  DeleteFile(ExpandConstant('{app}\') + Name);
  Name := ExtractFileDir(Name);
  while (Name <> '') and RemoveDir(ExpandConstant('{app}\') + Name) do
    Name := ExtractFileDir(Name);
end;

procedure DeleteOldFiles;
var
  Files: TArrayOfString;
  Kept: TStringList;
  I: Integer;
begin
  LoadFiles(Files);
  Kept := TStringList.Create;
  try
    for I := 0 to GetArrayLength(Files) - 1 do Kept.Add(Files[I]);
    for I := 0 to GetArrayLength(OldFiles) - 1 do
      if Kept.IndexOf(OldFiles[I]) < 0 then DeleteListed(OldFiles[I]);
  finally
    Kept.Free;
  end;
end;

{ Puts the folder at the end of the user's PATH, or takes it out. }
procedure SetPath(Wanted: Boolean);
var
  Path, Rest, Part, Kept: String;
  I: Integer;
  Found: Boolean;
begin
  if not RegQueryStringValue(HKCU, 'Environment', 'Path', Path) then Path := '';
  Rest := Path;
  Kept := '';
  Found := False;
  while Rest <> '' do
  begin
    I := Pos(';', Rest);
    if I = 0 then I := Length(Rest) + 1;
    Part := Copy(Rest, 1, I - 1);
    Delete(Rest, 1, I);
    if CompareText(RemoveBackslashUnlessRoot(Part), ExpandConstant('{app}')) = 0 then Found := True
    else if Part <> '' then
    begin
      if Kept <> '' then Kept := Kept + ';';
      Kept := Kept + Part;
    end;
  end;
  if Found = Wanted then Exit;
  if Wanted then
  begin
    if (Path <> '') and (Path[Length(Path)] <> ';') then Path := Path + ';';
    Kept := Path + ExpandConstant('{app}');
  end;
  if Kept = '' then RegDeleteValue(HKCU, 'Environment', 'Path')
  else RegWriteExpandStringValue(HKCU, 'Environment', 'Path', Kept);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if not IsClosed then Result := 'TauSharp is open, so nothing was changed. Close it and run this installer again.';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then LoadFiles(OldFiles);
  if CurStep = ssPostInstall then
  begin
    DeleteOldFiles;
    SetPath(WizardIsTaskSelected('path'));
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := IsClosed;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Files: TArrayOfString;
  I: Integer;
begin
  if CurUninstallStep <> usUninstall then Exit;
  LoadFiles(Files);
  for I := 0 to GetArrayLength(Files) - 1 do DeleteListed(Files[I]);
  SetPath(False);
end;
