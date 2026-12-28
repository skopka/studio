#define StudioAppId "ru.skopka.studio"
[Setup]
AppId={#StudioAppId}
SetupMutex={#StudioAppId}.setup
AppName=Skopka Studio
AppVersion={#ProductVersion}
AppPublisher=Skopka
AppPublisherURL=https://skopka.ru
AppUpdatesURL=https://github.com/skopka/studio/releases
DefaultDirName={localappdata}\Programs\Skopka Studio
PrivilegesRequired=lowest
ShowLanguageDialog=yes
LanguageDetectionMethod=none
UsePreviousLanguage=no
ArchitecturesAllowed={#Architecture}
ArchitecturesInstallIn64BitMode={#Architecture}
WizardStyle=modern dynamic windows11 hidebevels
WizardBackColor=#FFFFFF
WizardBackColorDynamicDark=#1C242C
WizardSizePercent=145,135
SetupIconFile=..\Assets\studio.ico
WizardImageFile=..\Assets\setup-light.png
WizardImageFileDynamicDark=..\Assets\setup-dark.png
WizardSmallImageFile=..\Assets\studio.png
UninstallDisplayIcon={app}\Skopka.Studio.exe
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no
OutputDir={#Dist}
OutputBaseFilename=Skopka-Studio-win-{#Architecture}-Setup
Compression=lzma2/fast
SolidCompression=yes
[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
[LangOptions]
DialogFontName=Segoe UI
DialogFontSize=10
[Tasks]
Name: desktopicon; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "package-version.txt"; DestDir: "{app}"; DestName: "studio.install"; Flags: ignoreversion
Source: "languages\en.txt"; DestDir: "{app}"; DestName: "studio.language"; Languages: en; Flags: ignoreversion
Source: "languages\ru.txt"; DestDir: "{app}"; DestName: "studio.language"; Languages: ru; Flags: ignoreversion
[Icons]
Name: "{autoprograms}\Skopka Studio"; Filename: "{app}\Skopka.Studio.exe"
Name: "{autodesktop}\Skopka Studio"; Filename: "{app}\Skopka.Studio.exe"; Tasks: desktopicon; Check: DesktopShortcutMissing
[Run]
Filename: "{app}\Skopka.Studio.exe"; Description: "{cm:LaunchProgram,Skopka Studio}"; Flags: nowait postinstall skipifsilent

#include "version-guard.iss"
#include "setup-style.iss"

[Code]
function DesktopShortcutMissing: Boolean;
begin
  Result := not FileExists(ExpandConstant('{autodesktop}\Skopka Studio.lnk')) and
            not FileExists(ExpandConstant('{commondesktop}\Skopka Studio.lnk'));
end;
