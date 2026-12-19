; ─────────────────────────────────────────────────────────────────────────────
;  Tyxov Tools — Inno Setup script.
;
;  Produces a normal Windows setup wizard (TyxovTools-Setup-<version>.exe) that
;  installs per-user, adds Start Menu + optional Desktop shortcuts, and
;  registers a proper uninstaller.
;
;  Compile it through installer\package.ps1, or by hand:
;      ISCC.exe /DAppVersion=1.0.0 installer\TyxovTools.iss
;
;  Install is deliberately per-user (PrivilegesRequired=lowest) because the app
;  itself runs asInvoker and never needs elevation to work.
; ─────────────────────────────────────────────────────────────────────────────

#ifndef SrcDir
  #define SrcDir "..\bin\publish\win-x64"
#endif
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif

[Setup]
; A fixed AppId keeps upgrades and the uninstall entry tied to this product.
AppId={{0F4A7C31-9D52-4B87-A6E1-5C2B8D91E740}
AppName=Tyxov Tools
AppVersion={#AppVersion}
AppVerName=Tyxov Tools {#AppVersion}
AppPublisher=Tyxov
AppContact=Tyxov
; Shown in the file properties of Setup.exe itself.
VersionInfoCompany=Tyxov
VersionInfoDescription=Tyxov Tools Setup
VersionInfoProductName=Tyxov Tools
VersionInfoProductVersion={#AppVersion}
VersionInfoVersion={#AppVersion}

DefaultDirName={localappdata}\Programs\Tyxov Tools
DefaultGroupName=Tyxov Tools
DisableProgramGroupPage=yes
PrivilegesRequired=lowest

; What Windows shows in Settings > Apps.
UninstallDisplayName=Tyxov Tools
UninstallDisplayIcon={app}\TyxovTools.exe
; Let the installer close a running copy so it can replace the executable.
CloseApplications=yes

OutputDir={#OutDir}
OutputBaseFilename=TyxovTools-Setup-{#AppVersion}
SetupIconFile=..\Assets\Images\TyxovTools.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; The whole app is one self-contained executable.
Source: "{#SrcDir}\TyxovTools.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\Tyxov Tools"; Filename: "{app}\TyxovTools.exe"
Name: "{group}\Uninstall Tyxov Tools"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Tyxov Tools"; Filename: "{app}\TyxovTools.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\TyxovTools.exe"; Description: "{cm:LaunchProgram,Tyxov Tools}"; Flags: nowait postinstall skipifsilent
