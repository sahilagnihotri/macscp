; The installer of MacSCP for Windows, for Inno Setup 7. Run scripts/installer.ps1: it publishes and signs the app and passes
;   /DAppVersion   the version from Directory.Build.props
;   /DPayload      the folder with the published app, with files.txt, the list of everything in it
;   /DArm64        for the installer of the ARM64 build. Without it, that of the x64 build
;   --signtool=macscp=...   how to sign the installer and the uninstaller
; It installs for one user, asks for no administrator rights and adds no certificate anywhere.

#ifndef AppVersion
  #error Run scripts/installer.ps1 instead of compiling this file directly
#endif

[Setup]
; Never change the id: it is how an upgrade and the uninstaller find an installed MacSCP.
AppId={{7B0E3C52-5D0B-4B8E-9C1D-6A8F2E4D9137}
AppName=MacSCP
AppVersion={#AppVersion}
AppVerName=MacSCP {#AppVersion}
AppPublisher=MacSCP
VersionInfoVersion={#AppVersion}
VersionInfoDescription=MacSCP Setup
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\MacSCP
DisableProgramGroupPage=yes
; Both setups are x64 programs. Windows 11 on ARM runs them, and the one with the x64 build is allowed there too.
SetupArchitecture=x64
#ifdef Arm64
ArchitecturesAllowed=arm64
#else
ArchitecturesAllowed=x64compatible
#endif
MinVersion=10.0
SetupIconFile=..\src\MacSCP.App\MacSCP.ico
UninstallDisplayIcon={app}\MacSCP.exe
WizardStyle=modern dynamic
Compression=lzma2/max
SolidCompression=yes
; Asks a running MacSCP to close, as Windows does before a restart. Never by force: a transfer may be running.
CloseApplications=yes
RestartApplications=no
SignTool=macscp
SignedUninstaller=yes

[Messages]
; MacSCP refuses to close while something is unfinished, and asks the user in its own window.
ErrorCloseApplications=MacSCP is still open. It may be asking whether to stop its transfers: answer that question in the window of MacSCP, then choose Try again.
; The usual text says that everything is removed, and that is not so.
ConfirmUninstall=Do you want to remove %1 from this PC?%n%nYour settings, saved sites and passwords stay, for a later installation.

#ifdef Arm64
; What Inno Setup says on a PC with another processor. Its own text speaks of the version of Windows and helps nobody.
WindowsVersionNotSupported=This setup is for PCs with an ARM processor and Windows 11. For this PC, take the setup without arm64 in its name.
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
; The program first: when it still runs, the installation stops here, before anything of the old version is replaced.
Source: "{#Payload}\MacSCP.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\*"; DestDir: "{app}"; Excludes: "\MacSCP.exe"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\MacSCP"; Filename: "{app}\MacSCP.exe"
Name: "{autodesktop}\MacSCP"; Filename: "{app}\MacSCP.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MacSCP.exe"; Description: "{cm:LaunchProgram,MacSCP}"; Flags: nowait postinstall skipifsilent

[Code]
var
  OldFiles: TArrayOfString;

{ Only names below the app folder: the list lies in a folder that others may have changed. }
function IsPlainName(const Name: String): Boolean;
begin
  Result := False;
  if Name = '' then exit;
  Result := (Pos('..', Name) = 0) and (Pos(':', Name) = 0) and (Pos('/', Name) = 0) and (Name[1] <> '\');
end;

{ An upgrade removes what the previous version installed and this one no longer has. It goes by the list of the previous version,
  so a file that somebody else put into the folder stays. }
procedure RemoveStaleFiles;
var
  NewFiles: TArrayOfString;
  I, J: Integer;
  Found: Boolean;
  Path: String;
begin
  if not LoadStringsFromFile(ExpandConstant('{app}\files.txt'), NewFiles) then exit;
  for I := 0 to GetArrayLength(OldFiles) - 1 do
  begin
    if not IsPlainName(OldFiles[I]) then continue;
    Found := False;
    for J := 0 to GetArrayLength(NewFiles) - 1 do
      if SameText(OldFiles[I], NewFiles[J]) then
      begin
        Found := True;
        break;
      end;
    if Found then continue;
    Path := ExpandConstant('{app}\') + OldFiles[I];
    if DeleteFile(Path) then
      Log('Removed a file of the previous version: ' + Path)
    else if FileExists(Path) then
      Log('Could not remove a file of the previous version: ' + Path);
    { Its folder too, when that is empty now. RemoveDir leaves a folder with content alone. }
    if Pos('\', OldFiles[I]) > 0 then RemoveDir(ExtractFileDir(Path));
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    LoadStringsFromFile(ExpandConstant('{app}\files.txt'), OldFiles)
  else if CurStep = ssPostInstall then
    RemoveStaleFiles;
end;

{ Windows does not let anybody write to a program that runs. }
function IsRunning: Boolean;
var
  Path: String;
begin
  Path := ExpandConstant('{app}\MacSCP.exe');
  Result := False;
  if not FileExists(Path) then exit;
  try
    TFileStream.Create(Path, fmOpenReadWrite or fmShareDenyNone).Free;
  except
    Result := True;
  end;
end;

{ The uninstaller, unlike the installer, does not close programs. Without this it would leave half of the app behind. }
function InitializeUninstall: Boolean;
begin
  Result := True;
  while IsRunning do
    if SuppressibleMsgBox('MacSCP is running. Close it and try again.', mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then
    begin
      Result := False;
      exit;
    end;
end;
