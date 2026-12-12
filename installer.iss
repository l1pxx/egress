; RAZBLOCK — установщик
;
; Собирает программу в инсталлятор: ярлыки, установка в Program Files,
; автозапуск, удаление через «Программы и компоненты».
;
; Сборка:
;   "C:\Users\anima\AppData\Local\Programs\Inno Setup 6\ISCC.exe" installer.iss

#define AppName "RAZBLOCK"
#define AppVersion "1.0"
#define AppPublisher "RAZBLOCK"
#define AppExe "RAZBLOCK.exe"

[Setup]
AppId={{8F3A2B71-4C5D-4E9A-9B21-7D6E8F0A1C33}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=RAZBLOCK-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#AppExe}
ChangesAssociations=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; GroupDescription: "Дополнительно:"
Name: "autostart"; Description: "Запускать при входе в Windows"; GroupDescription: "Дополнительно:"

[Files]
Source: "C:\Program Files\RAZBLOCK\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{group}\Удалить {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "RAZBLOCK"; ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#AppExe}"; Description: "Запустить {#AppName}"; \
    Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}\logs"

[Code]
{ ------------------------------------------------------------------
  Подготовка перед установкой.

  Зачем: драйвер WinDivert загружается в память и держит
  WinDivert64.sys открытым. Пока он работает, установщик не может
  заменить файл — появляется «Отказано в доступе».

  Что делаем:
    1. Закрываем RAZBLOCK.exe и razsplitcore.exe, если запущены.
    2. Останавливаем драйвер WinDivert через sc stop.
    3. Ждём немного, чтобы файл освободился.
  ------------------------------------------------------------------ }

procedure StopProcess(const FileName: string);
var
  ResultCode: Integer;
begin
  { /F — принудительно, /IM — по имени образа }
  Exec(ExpandConstant('{sys}\taskkill.exe'),
       '/F /IM "' + FileName + '"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure StopDriver();
var
  ResultCode: Integer;
begin
  { останавливаем драйвер, если он загружен }
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop WinDivert',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function InitializeSetup(): Boolean;
begin
  Result := True;

  { 1. закрываем программу и движок }
  StopProcess('RAZBLOCK.exe');
  StopProcess('razsplitcore.exe');

  { 2. останавливаем драйвер }
  StopDriver();

  { 3. даём время освободить файлы }
  Sleep(1500);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';

  { повторно перед копированием — пользователь мог запустить программу }
  StopProcess('RAZBLOCK.exe');
  StopProcess('razsplitcore.exe');
  StopDriver();
  Sleep(1000);
end;
