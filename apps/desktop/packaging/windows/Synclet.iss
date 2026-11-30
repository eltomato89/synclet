; Inno Setup 6 script for the Synclet Windows client: a per-user setup, no administrator rights.
; Built by build.ps1 -Task setup (windows-remote.sh setup), which publishes first and passes the version
; from Directory.Build.props:
;   iscc /DAppVersion=0.0.1 /DPublishDir=<publish dir> /DOutputDir=<out dir> Synclet.iss
; Silent uninstall keeps sync roots and data unless asked: unins000.exe /VERYSILENT /REMOVEROOTS /REMOVEDATA
; /REMOVEDATA only counts together with /REMOVEROOTS: the state of a still registered folder is never removed.

#ifndef AppVersion
  #define AppVersion "0.0.1"
#endif
#ifndef PublishDir
  #define PublishDir "..\..\out\windows"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\out\setup"
#endif

[Setup]
; A fixed GUID: updates install over the previous version and share one uninstall entry.
AppId={{B7D0A2C4-5E31-4F8A-9C62-3A1E5D7F9B40}
AppName=Synclet
AppVersion={#AppVersion}
AppPublisher=Synclet
DefaultDirName={localappdata}\Programs\Synclet
DefaultGroupName=Synclet
DisableProgramGroupPage=yes
; Per user without administrator rights: the sync folders live in the user profile.
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Cloud Files / StorageProviderSyncRootManager: Windows 10 2004 (build 19041) or newer.
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=Synclet-Setup-{#AppVersion}
SetupIconFile=..\..\src\Synclet.Windows.App\Assets\synclet.ico
UninstallDisplayIcon={app}\Synclet.exe
VersionInfoVersion={#AppVersion}.0
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; The running app is ended by its own --quit switch (PrepareToInstall), not by the Restart Manager.
CloseApplications=no
RestartApplications=no
; Not signed yet (decision before the first release). Then: SignTool=... and SignedUninstaller=yes.

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
en.AutostartTask=Start Synclet when I sign in to Windows
en.RunNow=Start Synclet
en.RemoveRoots=Synclet is about to be removed.%n%nUnregister the Synclet folders from Windows? Files that were only online will be removed (they stay on the server; %1 file(s)); files that exist locally stay as normal files (%2 file(s)).%n%nChoose No to leave the folders registered (Synclet can pick them up again after a reinstall).
en.RemoveData=The Synclet folders are unregistered. Also remove the sign-in (device token) and the local state of Synclet? You have to sign in again after a reinstall.
en.StillRunning=Synclet is still running and did not quit. Quit it from the tray icon (Quit Synclet), then try again.
de.AutostartTask=Synclet beim Anmelden an Windows starten
de.RunNow=Synclet starten
de.RemoveRoots=Synclet wird entfernt.%n%nSynclet-Ordner bei Windows abmelden? Dateien, die nur online waren, werden entfernt (sie bleiben auf dem Server; %1 Datei(en)); lokal vorhandene Dateien bleiben als normale Dateien (%2 Datei(en)).%n%nMit Nein bleiben die Ordner registriert (Synclet kann sie nach einer Neuinstallation wieder aufnehmen).
de.RemoveData=Die Synclet-Ordner werden bei Windows abgemeldet. Auch die Anmeldung (Geräte-Token) und den lokalen Zustand von Synclet entfernen? Nach einer Neuinstallation müssen Sie sich erneut anmelden.
de.StillRunning=Synclet läuft noch und hat sich nicht beendet. Beenden Sie es über das Tray-Symbol (Synclet beenden) und versuchen Sie es erneut.

[Tasks]
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{group}\Synclet"; Filename: "{app}\Synclet.exe"
Name: "{group}\{cm:UninstallProgram,Synclet}"; Filename: "{uninstallexe}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Synclet"; \
  ValueData: """{app}\Synclet.exe"" --autostart"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\Synclet.exe"; Description: "{cm:RunNow}"; Flags: nowait postinstall skipifsilent
; A silent update restarts the app (in the tray) when it was running before; not skipped when silent.
Filename: "{app}\Synclet.exe"; Parameters: "--autostart"; Flags: nowait; Check: RestartAfterSilentUpdate

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

{ A command-line switch of the uninstaller, e.g. /REMOVEROOTS. }
function HasSwitch(Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/' + Name) = 0 then Result := True;
end;

var
  WasRunning: Boolean;

{ Quits this user's running Synclet through its own switch (it signals the app's mutex-named event, waits for the
  mutex and the process to end); never by process name. Exit code 0: nothing was running, 1: it was running and ended,
  2: it did not end. Remembers whether it was running. }
function QuitApp: Boolean;
var
  Exe: String;
  Code: Integer;
begin
  Result := True;
  Exe := ExpandConstant('{app}\Synclet.exe');
  if FileExists(Exe) then
  begin
    Result := Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) and ((Code = 0) or (Code = 1));
    if Result and (Code = 1) then WasRunning := True;
  end;
end;

function RestartAfterSilentUpdate: Boolean;
begin
  Result := WasRunning and WizardSilent;
end;

{ Before files are replaced (update over a running app). }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not QuitApp then Result := CustomMessage('StillRunning');
end;

{ The app must be gone before anything is removed; if it does not end, nothing is touched. }
function InitializeUninstall: Boolean;
begin
  Result := QuitApp;
  if not Result then
  begin
    Log('Synclet did not quit; the uninstall is aborted.');
    if not UninstallSilent then MsgBox(CustomMessage('StillRunning'), mbError, MB_OK);
  end;
end;

function ReportValue(const Lines: TArrayOfString; const Key: String): String;
var
  I: Integer;
begin
  Result := '?';
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos(Key + '=', Lines[I]) = 1 then Result := Copy(Lines[I], Length(Key) + 2, MaxInt);
end;

{ What unregistering would remove (online-only files) and keep (files with local content), from a dry run of the app. }
function RootsQuestion: String;
var
  Report, Params: String;
  Lines: TArrayOfString;
  Code: Integer;
begin
  Report := ExpandConstant('{tmp}\roots-report.txt');
  Params := '--unregister-roots --dry-run "--report=' + Report + '"';
  if Exec(ExpandConstant('{app}\Synclet.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0)
     and LoadStringsFromFile(Report, Lines) then
    Result := FmtMessage(CustomMessage('RemoveRoots'), [ReportValue(Lines, 'OnlineOnly'), ReportValue(Lines, 'Local')])
  else
    Result := FmtMessage(CustomMessage('RemoveRoots'), ['?', '?']);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  RemoveRoots, RemoveData: Boolean;
begin
  if CurUninstallStep = usUninstall then
  begin
    { Questions only when the user is present; a silent uninstall keeps everything unless /REMOVEROOTS and /REMOVEDATA say so. }
    { The sign-in and state are only removed together with the folders' registration: a folder that stays registered
      needs its state (Synclet picks it up again after a reinstall). }
    if UninstallSilent then
    begin
      RemoveRoots := HasSwitch('REMOVEROOTS');
      RemoveData := RemoveRoots and HasSwitch('REMOVEDATA');
      if HasSwitch('REMOVEDATA') and not RemoveRoots then
        Log('/REMOVEDATA without /REMOVEROOTS: the data is kept.');
    end else
    begin
      RemoveRoots := MsgBox(RootsQuestion, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
      RemoveData := RemoveRoots and (MsgBox(CustomMessage('RemoveData'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES);
    end;

    { Removes online-only files, then unregisters the sync roots of the stored accounts (folders and local files stay).
      Before the state is removed; if that fails, the state stays too. }
    if RemoveRoots then
      if not Exec(ExpandConstant('{app}\Synclet.exe'), '--unregister-roots', '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      begin
        Log('--unregister-roots failed (exit code ' + IntToStr(Code) + '); the data is kept.');
        RemoveData := False;
      end;

    { The Run entry also exists when autostart was switched on in the app. }
    RegDeleteValue(HKEY_CURRENT_USER, RunKey, 'Synclet');

    if RemoveData then
      DelTree(ExpandConstant('{localappdata}\Synclet'), True, True, True);
  end;
end;
