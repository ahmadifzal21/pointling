; Clicky's per-user installer (Inno Setup 6). Built by `windows/publish.ps1 -Installer`, which passes:
;   /DSha=<short commit sha>  /DPublishDir=<windows\publish\<sha>>  /O<repo>\releases  /FClicky-Setup-<sha>
; It installs the framework-dependent publish folder as it is. Speech models (Kokoro etc.) are downloaded by the app
; itself into %LOCALAPPDATA%\Clicky\models, and the optional Woof Juno voice is set up from inside the app, so nothing
; here checks for or installs Python or any voice engine.

#ifndef Sha
  #error Pass /DSha=<commit sha> (publish.ps1 -Installer does).
#endif
#ifndef PublishDir
  #error Pass /DPublishDir=<publish folder> (publish.ps1 -Installer does).
#endif

[Setup]
; Fixed for every build: the same AppId is what makes a newer setup upgrade the installed Clicky.
AppId={{6B0E8F4D-2C71-4E6A-9F3B-8D5C1A7E2B94}
AppName=Clicky
AppVersion={#Sha}
AppVerName=Clicky {#Sha}
AppPublisher=Clicky
VersionInfoTextVersion={#Sha}
VersionInfoProductTextVersion={#Sha}
; Per-user: no admin prompt, files under %LOCALAPPDATA%\Programs, uninstall entry under HKCU.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\Clicky
DisableProgramGroupPage=yes
; Lets /NOICONS skip the Start Menu shortcut (see WizardNoIcons below).
AllowNoIcons=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
SetupIconFile=Clicky.ico
UninstallDisplayIcon={app}\Clicky.ico
UninstallDisplayName=Clicky
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
; Clicky is a single-instance tray app: Restart Manager asks a running copy to close (never forced) before files are
; replaced or removed, and it is not restarted afterwards (the Launch box on the last page does that).
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; The publish folder already carries LICENSE, LICENSE-APACHE and CREDITS.md (the csproj copies them).
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "Clicky.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Clicky"; Filename: "{app}\Clicky.exe"; IconFilename: "{app}\Clicky.ico"; Check: not WizardNoIcons
Name: "{autodesktop}\Clicky"; Filename: "{app}\Clicky.exe"; IconFilename: "{app}\Clicky.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\Clicky.exe"; Description: "{cm:LaunchProgram,Clicky}"; Flags: nowait postinstall skipifsilent

; No [UninstallDelete]: uninstall removes only what was installed. Settings (%APPDATA%\Clicky) and the models, logs
; and meetings data (%LOCALAPPDATA%\Clicky) are left alone.

[Code]
// Clicky is published framework-dependent, so it needs the .NET 10 Windows Desktop Runtime (x64).
// shortcut: only looks in the default dotnet folder (where the official installer puts it); a runtime installed
// elsewhere through DOTNET_ROOT only gets a needless warning, and setup still installs.
function DesktopRuntime10Installed: Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec);
  if Result then
    FindClose(FindRec);
end;

function InitializeSetup: Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if DesktopRuntime10Installed then
    Exit;
  // Silent installs (/SUPPRESSMSGBOXES) take No: the page is never opened without the user asking.
  if SuppressibleMsgBox('Clicky needs the .NET 10 Desktop Runtime (x64), which is not installed on this PC.' + #13#10#13#10 +
      'Setup will still install Clicky; it starts once the runtime is installed.' + #13#10#13#10 +
      'Open the official .NET 10 download page now? Pick ".NET Desktop Runtime" for Windows x64 there.',
      mbConfirmation, MB_YESNO, IDNO) = IDYES then
    ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
end;
