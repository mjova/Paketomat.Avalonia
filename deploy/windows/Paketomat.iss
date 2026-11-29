; Windows instaler kiosk-a v4 (InnoSetup 6), osnovni — odluka korisnika 29.11.2026: v4 u svom folderu, bez prelaza sa
; v2 (Migrator, C:\LockerStation, profil u Agentu) — to je F7. Gradi ga deploy/build-release.ps1:
;   ISCC /DMyAppVersion=<ver> /DSourceDir=<win-x64 publish> /O<izlaz> /F<ime> deploy\windows\Paketomat.iss
; Agent ga pokreće u sesiji kiosk korisnika sa /VERYSILENT /SUPPRESSMSGBOXES /NORESTART (kao v2 setup).
; Instaler ne nosi konfiguraciju mašine: bez app-configuration.json kiosk čeka podešavanje (nepodešen paketomat).

#ifndef MyAppVersion
  #error "MyAppVersion nije zadat (/DMyAppVersion=...)"
#endif
#ifndef SourceDir
  #error "SourceDir nije zadat (/DSourceDir=...)"
#endif

#define MyAppName "Paketomat"
#define MyAppPublisher "TPSX d.o.o"
#define MyAppURL "https://www.tpsx.rs/"
#define MyAppExeName "TopPos.Kiosk.exe"

[Setup]
; Nov AppId: v4 ne sme da zameni v2 instalaciju (AppId v2 {F4BF41EC-…}) dok prelaz nije dogovoren (F7).
AppId={{918F39BD-2639-456C-A9E9-2CFA035ACC67}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
; Svoj folder, pored v2 (C:\LockerStation); konačna putanja posle prelaza je odluka F7.
DefaultDirName=C:\LockerStationV4
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Kao v2: instalira kiosk korisnik (Agent pokreće setup u njegovoj sesiji).
PrivilegesRequired=lowest
SetupIconFile=MailBox-WF.ico
SolidCompression=yes
WizardStyle=modern
; Kiosk koji radi se zatvara preko Restart Manager-a (kiosk na WM_CLOSE uredno završava: status.lock, kontroler) i ne
; pokreće se ponovo: pokretanje je posao Agenta.
CloseApplications=yes
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
; Self-contained win-x64 publish sa paketomat.ver; konfiguracija mašine (app-configuration*.json) se ne isporučuje, a
; postojeća se pri nadogradnji ne dira (Inno ne briše fajlove koje nije instalirao).
Source: "{#SourceDir}\*"; Excludes: "*.pdb,app-configuration*.json,serilog.json"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; Podešavanje logovanja mašine (kao na Linuxu u /etc): samo pri prvoj instalaciji; nadogradnja i deinstalacija ga ne diraju.
Source: "{#SourceDir}\serilog.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall