; ---------------------------------------------------------------------------
; Unlock GPU - script do Inno Setup
;
; Edicao sem o kit de vBIOS. AppId, pasta, dados e tarefa proprios: instala ao lado da edicao com o kit, sem tocar nela.
;
; Build local:   ISCC /DAppVersion=4.4.0 installer\unlock-gpu.iss
; CI (release):  o workflow publica em dist\portable e chama o ISCC com a
;                versao vinda da tag (ver .github/workflows/release.yml).
;
; O app nao grava nada na pasta de instalacao em tempo de execucao: dados em
; %LOCALAPPDATA%\UnlockGPU-SemKit, sessoes em Documentos\UnlockGPU\sessions.
; ---------------------------------------------------------------------------

#define AppName "Unlock GPU (sem kit)"
#ifndef AppVersion
  #define AppVersion "4.4.0"
#endif
#define ExeName "UnlockGPU.exe"
; Pasta com o app publicado (exe unico).
#define PublishDir "..\dist\portable"

[Setup]
; Igual a UpdateService.InstallerAppId.
AppId={{6C1B6E0B-6F0E-4C57-9B1E-3A7D52C8F414}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Unlock GPU
DefaultDirName={autopf}\Unlock GPU SemKit
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=UnlockGPU-SemKit-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
UninstallDisplayIcon={app}\{#ExeName}
SetupIconFile=..\assets\UnlockGPU.ico
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop icon"; GroupDescription: "Additional tasks:"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#ExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#ExeName}"; Tasks: desktopicon

[Run]
; runascurrentuser: o exe exige administrador; sem isto o Windows recusa (erro 740).
Filename: "{app}\{#ExeName}"; Description: "Launch {#AppName} now"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallRun]
; Tarefa "iniciar com o Windows" criada pelo app (StartupService.TaskName).
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN UnlockGPU-SemKit /F"; Flags: runhidden; RunOnceId: "DelStartupTask"
