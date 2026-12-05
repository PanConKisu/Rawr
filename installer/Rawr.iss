#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\artifacts\publish"
#endif
#ifndef OutputName
  #define OutputName "Rawr-Offline-Setup-" + AppVersion
#endif

[Setup]
AppId={{7C2B4E1A-5F3D-4B8E-9A61-2D0C8E4F7B35}
AppName=Rawr
AppVersion={#AppVersion}
AppVerName=Rawr {#AppVersion}
AppPublisher=Kiisum!
AppPublisherURL=https://github.com/PanConKisu/Rawr
AppSupportURL=https://github.com/PanConKisu/Rawr/issues
DefaultDirName={autopf}\Kiisum!\Rawr
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
OutputDir=..\artifacts
OutputBaseFilename={#OutputName}
SetupIconFile=..\src\Rawr\Assets\rawr.ico
UninstallDisplayIcon={app}\Rawr.exe
UninstallDisplayName=Rawr
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=Kiisum.Rawr
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
LanguageDetectionMethod=none

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[CustomMessages]
en.LoadingTitle=Getting things ready
es.LoadingTitle=Preparando todo
en.LoadingText=Heya! I'm just grabbing a few things before we can start the installation :3
es.LoadingText=¡Heya! Estoy trayendo unas cositas antes de empezar con la instalación :3
en.PartDotnet=.NET runtime
es.PartDotnet=Entorno .NET
en.PartObs=Recording engine (OBS)
es.PartObs=Motor de grabación (OBS)
en.PartChromium=Web layers (Chromium)
es.PartChromium=Capas web (Chromium)
en.PartFfmpeg=FFmpeg
es.PartFfmpeg=FFmpeg
en.PartLibmpv=Video preview (libmpv)
es.PartLibmpv=Vista previa de video (libmpv)
en.DownloadingPart=Downloading %1 (%2 of %3)
es.DownloadingPart=Descargando %1 (%2 de %3)
en.DownloadedSize=%1 · %2 MB of %3 MB
es.DownloadedSize=%1 · %2 MB de %3 MB
en.Unpacking=Unpacking %1...
es.Unpacking=Descomprimiendo %1...
en.DownloadFailed=Could not download %1.%n%n%2%n%nCheck your internet connection, or install Rawr with Rawr-Offline-Setup from the releases page.
es.DownloadFailed=No se pudo descargar %1.%n%n%2%n%nRevisa tu conexión a internet, o instala Rawr con Rawr-Offline-Setup desde la página de releases.
en.UnpackFailed=Could not unpack %1 (error %2). Nothing was installed.%n%n%3%n%nCheck that there is enough free disk space, restart your PC and try again, or install Rawr with Rawr-Offline-Setup from the releases page.
es.UnpackFailed=No se pudo descomprimir %1 (error %2). No se instaló nada.%n%n%3%n%nRevisa que haya espacio libre en el disco, reinicia el PC y vuelve a intentar, o instala Rawr con Rawr-Offline-Setup desde la página de releases.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef Online
Source: "{tmp}\parts\*"; DestDir: "{app}"; Flags: external ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{autoprograms}\Rawr"; Filename: "{app}\Rawr.exe"
Name: "{autodesktop}\Rawr"; Filename: "{app}\Rawr.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Rawr.exe"; Description: "{cm:LaunchProgram,Rawr}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Rawr.exe"; Parameters: "--updated"; Flags: nowait runasoriginaluser skipifnotsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7C2B4E1A-5F3D-4B8E-9A61-2D0C8E4F7B35}_is1';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

#ifdef Online
const
  BaseUrl = 'https://github.com/PanConKisu/Rawr/releases/download/v{#AppVersion}/';
  PartCount = 5;

var
  DownloadPage: TDownloadWizardPage;
  Downloaded: Boolean;
  CurrentPart: Integer;

function PartFile(Index: Integer): String;
begin
  case Index of
    0: Result := 'rawr-dotnet.zip';
    1: Result := 'rawr-obs.zip';
    2: Result := 'rawr-chromium.zip';
    3: Result := 'rawr-ffmpeg.zip';
  else
    Result := 'rawr-libmpv.zip';
  end;
end;

function PartHash(Index: Integer): String;
begin
  case Index of
    0: Result := '{#HashDotnet}';
    1: Result := '{#HashObs}';
    2: Result := '{#HashChromium}';
    3: Result := '{#HashFfmpeg}';
  else
    Result := '{#HashLibmpv}';
  end;
end;

function PartName(Index: Integer): String;
begin
  case Index of
    0: Result := CustomMessage('PartDotnet');
    1: Result := CustomMessage('PartObs');
    2: Result := CustomMessage('PartChromium');
    3: Result := CustomMessage('PartFfmpeg');
  else
    Result := CustomMessage('PartLibmpv');
  end;
end;

function PartTitle(Index: Integer): String;
begin
  Result := FmtMessage(CustomMessage('DownloadingPart'), [PartFile(Index), IntToStr(Index + 1), IntToStr(PartCount)]);
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
var
  Size: String;
begin
  if DownloadPage <> nil then
  begin
    Size := PartName(CurrentPart);
    if ProgressMax > 0 then
      Size := FmtMessage(CustomMessage('DownloadedSize'), [PartName(CurrentPart), IntToStr(Progress div 1048576), IntToStr(ProgressMax div 1048576)]);
    DownloadPage.SetText(PartTitle(CurrentPart), Size);
    DownloadPage.SetProgress(Progress, ProgressMax);
  end;
  Result := True;
end;

function DownloadParts: String;
var
  I: Integer;
begin
  Result := '';
  if Downloaded then exit;
  for I := 0 to PartCount - 1 do
  begin
    CurrentPart := I;
    try
      DownloadTemporaryFile(BaseUrl + PartFile(I), PartFile(I), PartHash(I), @OnDownloadProgress);
    except
      Result := FmtMessage(CustomMessage('DownloadFailed'), [PartName(I), GetExceptionMessage]);
      exit;
    end;
  end;
  Downloaded := True;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Error: String;
begin
  Result := True;
  if CurPageID <> wpReady then exit;
  DownloadPage.Show;
  try
    DownloadPage.SetText(PartTitle(0), PartName(0));
    Error := DownloadParts;
  finally
    DownloadPage.Hide;
  end;
  if Error <> '' then
  begin
    SuppressibleMsgBox(Error, mbCriticalError, MB_OK, IDOK);
    Result := False;
  end;
end;

function UnpackParts: String;
var
  I, Code: Integer;
  Zip, Target, ErrorFile, Command: String;
  Output: AnsiString;
  Page: TOutputProgressWizardPage;
begin
  Result := '';
  Target := ExpandConstant('{tmp}\parts');
  ErrorFile := ExpandConstant('{tmp}\unpack.txt');
  ForceDirectories(Target);
  Page := CreateOutputProgressPage(CustomMessage('LoadingTitle'), '');
  Page.Show;
  try
    for I := 0 to PartCount - 1 do
    begin
      Zip := ExpandConstant('{tmp}\') + PartFile(I);
      Page.SetText(FmtMessage(CustomMessage('Unpacking'), [PartName(I)]), '');
      Page.SetProgress(I, PartCount);
      Command := '/S /C ""' + ExpandConstant('{sys}\tar.exe') + '" -xf "' + Zip + '" -C "' + Target + '" 2> "' + ErrorFile + '""';
      Code := -1;
      if not Exec(ExpandConstant('{cmd}'), Command, '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      begin
        Output := '';
        LoadStringFromFile(ErrorFile, Output);
        Log('Could not unpack ' + PartFile(I) + ' (' + IntToStr(Code) + '): ' + String(Output));
        Result := FmtMessage(CustomMessage('UnpackFailed'), [PartName(I), IntToStr(Code), Trim(Copy(String(Output), 1, 400))]);
        exit;
      end;
    end;
  finally
    Page.Hide;
  end;
end;
#endif

procedure InitializeWizard;
begin
  if CompareText(RemoveBackslashUnlessRoot(WizardForm.DirEdit.Text), ExpandConstant('{localappdata}\Programs\Rawr')) = 0 then
    WizardForm.DirEdit.Text := ExpandConstant('{autopf}\Kiisum!\Rawr');
#ifdef Online
  DownloadPage := CreateDownloadPage(CustomMessage('LoadingTitle'), CustomMessage('LoadingText'), @OnDownloadProgress);
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Uninstaller: String;
  Code: Integer;
begin
  Result := '';
#ifdef Online
  Result := DownloadParts;
  if Result <> '' then exit;
  Result := UnpackParts;
  if Result <> '' then exit;
#endif
  if RegQueryStringValue(HKCU, UninstallKey, 'UninstallString', Uninstaller) then
    Exec(RemoveQuotes(Uninstaller), '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep <> usUninstall then exit;
  if RegQueryStringValue(HKCU, RunKey, 'Rawr', Command) and
     (Pos(Lowercase(ExpandConstant('{app}')), Lowercase(Command)) > 0) then
    RegDeleteValue(HKCU, RunKey, 'Rawr');
end;
