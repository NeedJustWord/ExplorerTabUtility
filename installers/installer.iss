; The version will be set by the build script
#ifndef MyAppVersion
  #define MyAppVersion "v1.0.0"
#endif

; Extract numeric version for VersionInfoVersion (remove 'v' and any suffix after a dash)
#define MyAppVersionWithoutV StringChange(MyAppVersion, "v", "")
#define DashPos Pos("-", MyAppVersionWithoutV)
#define MyAppNumericVersion (DashPos > 0) ? Copy(MyAppVersionWithoutV, 1, DashPos - 1) : MyAppVersionWithoutV

#define MyAppPublisher "w4po"
#define MyAppName "ExplorerTabUtility"
#define MyAppExeName MyAppName + ".exe"
#define MyAppRelativePath MyAppName + "\" + MyAppExeName
#define MyAppURL "https://github.com/dmatrix68-boop/ExplorerTabUtility"
#define DotNet10InstallerUrl "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe"
#define DotNet10InstallerUrlX86 "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x86.exe"
#define DotNet10InstallerUrlArm64 "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-arm64.exe"
#define DotNet10Version "10.0"

; Source directory for build artifacts
#ifndef SourceDir
  #define SourceDir "..\artifacts"
#endif

[Setup]
AppId={{E1F2A3C4-F5D4-3B2E-1D5A-8F7B2F8D3E7A}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={userpf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=lowest
OutputDir={#SourceDir}
OutputBaseFilename={#MyAppName}_{#MyAppVersion}_Setup
SetupIconFile=..\{#MyAppName}\Icon.ico
Compression=lzma
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
; Updates follow the language of Windows, too. Otherwise they would stay English: there was no other language before
UsePreviousLanguage=no
ArchitecturesInstallIn64BitMode=x64compatible arm64
UninstallDisplayIcon={app}\{#MyAppRelativePath}
UninstallDisplayName={#MyAppName}
CloseApplications=yes
RestartApplications=no

; Add version information to the installer
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Installer
VersionInfoTextVersion={#MyAppVersion}
VersionInfoCopyright= {#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppNumericVersion}

[Languages]
; The language of Windows is used, English if there is no translation
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
english.StartWithWindows=Start with Windows
english.WindowsIntegration=Windows Integration
english.VersionTitle=Select Version
english.VersionQuestion=Which version of {#MyAppName} should be installed?
english.VersionSameFeatures=Both versions have the same features.
english.LiteVersionRecommended=Lite version for .NET 10 (recommended)
english.LiteVersionInstalled=Uses the .NET 10 Desktop Runtime that is already installed on this computer.
english.LiteVersionDownload=The .NET 10 Desktop Runtime is not installed yet. Setup will download and install it.
english.FrameworkVersion=Version for .NET Framework 4.8.1
english.FrameworkVersionInfo=Nothing else is needed, .NET Framework 4.8.1 is part of Windows 11.
english.ReadyVersion=Version:
english.LiteVersion=Lite version for .NET 10
english.LiteVersionWithDownload=Lite version for .NET 10, including download of the .NET 10 Desktop Runtime
english.Downloading=Downloading .NET 10 Desktop Runtime (%1)
english.DownloadingWait=Please wait while the installer downloads the required files...
english.Installing=Installing .NET 10 Desktop Runtime...
english.InstallingWait=This may take a few minutes...
english.NoInternet=No internet connection available.
english.DownloadFailed=Failed to download .NET 10 Desktop Runtime: %1
english.InstallFailed=Failed to install .NET 10 Desktop Runtime.
english.UsingFramework=The version for .NET Framework 4.8.1 will be installed instead.

german.StartWithWindows=Mit Windows starten
german.WindowsIntegration=Windows-Integration
german.VersionTitle=Version auswählen
german.VersionQuestion=Welche Version von {#MyAppName} soll installiert werden?
german.VersionSameFeatures=Beide Versionen verfügen über dieselben Funktionen.
german.LiteVersionRecommended=Lite-Version für .NET 10 (empfohlen)
german.LiteVersionInstalled=Verwendet die .NET 10 Desktop Runtime, die bereits auf diesem Computer installiert ist.
german.LiteVersionDownload=Die .NET 10 Desktop Runtime ist noch nicht installiert. Das Setup lädt sie herunter und installiert sie.
german.FrameworkVersion=Version für .NET Framework 4.8.1
german.FrameworkVersionInfo=Es ist nichts weiter erforderlich, .NET Framework 4.8.1 ist Bestandteil von Windows 11.
german.ReadyVersion=Version:
german.LiteVersion=Lite-Version für .NET 10
german.LiteVersionWithDownload=Lite-Version für .NET 10, einschließlich Download der .NET 10 Desktop Runtime
german.Downloading=.NET 10 Desktop Runtime (%1) wird heruntergeladen
german.DownloadingWait=Bitte warten Sie, während das Setup die erforderlichen Dateien herunterlädt...
german.Installing=.NET 10 Desktop Runtime wird installiert...
german.InstallingWait=Das kann ein paar Minuten dauern...
german.NoInternet=Es ist keine Internetverbindung verfügbar.
german.DownloadFailed=Die .NET 10 Desktop Runtime konnte nicht heruntergeladen werden: %1
german.InstallFailed=Die .NET 10 Desktop Runtime konnte nicht installiert werden.
german.UsingFramework=Stattdessen wird die Version für .NET Framework 4.8.1 installiert.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startupicon"; Description: "{cm:StartWithWindows}"; GroupDescription: "{cm:WindowsIntegration}"; Flags: unchecked

[Files]
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

; Application files are installed directly (no ZIP + PowerShell extraction any more, see #148).
; {#SourceDir} must contain each release ZIP extracted into a folder named like the ZIP (without .zip),
; e.g. ..\artifacts\ExplorerTabUtility_v2.5.1_x64_Net10.0_FrameworkDependent\ExplorerTabUtility\ExplorerTabUtility.exe
; (see installers\build-installer.ps1 and .github\workflows\build-release.yml).

; .NET 10.0 Framework-dependent packages
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_x86_Net10.0_FrameworkDependent\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsX86AndDotNet10Available
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_x64_Net10.0_FrameworkDependent\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsX64AndDotNet10Available
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_arm64_Net10.0_FrameworkDependent\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsArm64AndDotNet10Available

; .NET Framework 4.8.1 packages
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_x86_NetFW4.8.1\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsX86AndDotNet10NotAvailable
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_x64_NetFW4.8.1\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsX64AndDotNet10NotAvailable
Source: "{#SourceDir}\{#MyAppName}_{#MyAppVersion}_arm64_NetFW4.8.1\{#MyAppName}\*"; DestDir: "{app}\{#MyAppName}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: IsArm64AndDotNet10NotAvailable

[Dirs]
; Create app directory with uninstall flag to ensure it's removed on uninstall
Name: "{app}"; Flags: uninsalwaysuninstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppRelativePath}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppRelativePath}"; Tasks: desktopicon

[Registry]
; Add to startup if the startup task is selected
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: "{app}\{#MyAppRelativePath}"; Flags: uninsdeletevalue; Tasks: startupicon
; Set StartupApproved registry entry (enabled = 02 00 00 00 00 00 00 00 00 00 00 00)
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run"; ValueType: binary; ValueName: "{#MyAppName}"; ValueData: 02 00 00 00 00 00 00 00 00 00 00 00; Flags: uninsdeletevalue; Tasks: startupicon

[InstallDelete]
; Clean the app directory before installation to avoid leftover files
Type: filesandordirs; Name: "{app}\*"

[UninstallDelete]
; Ensure all files in the app directory are removed during uninstall
Type: filesandordirs; Name: "{app}\*"
Type: dirifempty; Name: "{app}"

[Run]
; Launch the application after installation if selected
Filename: "{app}\{#MyAppRelativePath}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
// Global variables
var
  DotNet10Detected: Boolean;
  UseDotNet10: Boolean;
  DownloadPage: TDownloadWizardPage;
  VersionPage: TInputOptionWizardPage;
  
// Custom uninstall procedure to remove startup registry entries
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    // Remove startup registry entries regardless of how they were added
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppName}');
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run', '{#MyAppName}');
  end;
end;
  
//------------------------------------------------------------------------------
// Runtime and architecture detection functions
//------------------------------------------------------------------------------

// Architecture detection functions
function IsX86: Boolean;
begin
  Result := not IsWin64;
end;

function IsX64: Boolean;
begin
  Result := IsWin64 and (ProcessorArchitecture = paX64);
end;

function IsArm64: Boolean;
begin
  Result := IsWin64 and (ProcessorArchitecture = paARM64);
end;

// Check if the .NET 10 Desktop Runtime is installed. Looks where the app itself will look for it. Running
// "dotnet --list-runtimes | find" is not reliable: other tools also bring a find.exe or their own dotnet.
function IsDotNet10Installed: Boolean;
var
  Arch, Folder: String;
  FindRec: TFindRec;
begin
  Result := False;
  if IsX86 then
    Arch := 'x86'
  else if IsArm64 then
    Arch := 'arm64'
  else
    Arch := 'x64';

  if not RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\' + Arch, 'InstallLocation', Folder) or (Folder = '') then
    Folder := ExpandConstant('{commonpf}\dotnet');

  if FindFirst(AddBackslash(Folder) + 'shared\Microsoft.WindowsDesktop.App\{#DotNet10Version}.*', FindRec) then
  begin
    try
      repeat
        // An empty folder may be left over after uninstalling
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0) and
           FileExists(AddBackslash(Folder) + 'shared\Microsoft.WindowsDesktop.App\' + FindRec.Name + '\PresentationFramework.dll') then
          Result := True;
      until Result or not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
  Log(Format('.NET 10 Desktop Runtime (%s) in %s: %d', [Arch, Folder, Ord(Result)]));
end;

// Get architecture description string
function GetArchitectureString: String;
begin
  if IsX86 then
    Result := 'x86'
  else if IsArm64 then
    Result := 'ARM64'
  else
    Result := 'x64';
end;

// Function to determine if .NET 10 installation is needed
function NeedsDotNet10Installation: Boolean;
begin
  Result := not DotNet10Detected and UseDotNet10;
end;

//------------------------------------------------------------------------------
// .NET 10 installer helper functions
//------------------------------------------------------------------------------

// Get the appropriate .NET 10 installer URL based on architecture
function GetDotNet10Url(Param: string): string;
begin
  if IsX86 then
    Result := '{#DotNet10InstallerUrlX86}'
  else if IsArm64 then
    Result := '{#DotNet10InstallerUrlArm64}'
  else
    Result := '{#DotNet10InstallerUrl}';  // Default to x64
end;

// Get the appropriate .NET 10 installer filename based on architecture
function GetDotNet10Filename: string;
begin
  if IsX86 then
    Result := 'dotnet10-x86.exe'
  else if IsArm64 then
    Result := 'dotnet10-arm64.exe'
  else
    Result := 'dotnet10-x64.exe';  // Default to x64
end;

//------------------------------------------------------------------------------
// File selection check functions
//------------------------------------------------------------------------------

// .NET 10 package selection checks
function IsX86AndDotNet10Available: Boolean;
begin
  Result := IsX86 and UseDotNet10;
end;

function IsX64AndDotNet10Available: Boolean;
begin
  Result := IsX64 and UseDotNet10;
end;

function IsArm64AndDotNet10Available: Boolean;
begin
  Result := IsArm64 and UseDotNet10;
end;

// .NET Framework 4.8.1 package selection checks
function IsX86AndDotNet10NotAvailable: Boolean;
begin
  Result := IsX86 and not UseDotNet10;
end;

function IsX64AndDotNet10NotAvailable: Boolean;
begin
  Result := IsX64 and not UseDotNet10;
end;

function IsArm64AndDotNet10NotAvailable: Boolean;
begin
  Result := IsArm64 and not UseDotNet10;
end;

//------------------------------------------------------------------------------
// Download and installation functions
//------------------------------------------------------------------------------

// Download progress callback
function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  if Progress = ProgressMax then
    Log(Format('Successfully downloaded file to %s', [FileName]));
  Result := True;
end;

// Handle download errors
procedure HandleDownloadError(const ErrorMessage: String);
begin
  // Log the error for silent mode
  Log('Download error: ' + ErrorMessage + '. Using .NET Framework 4.8.1 instead.');
  
  if Pos('12007', ErrorMessage) > 0 then
    SuppressibleMsgBox(CustomMessage('NoInternet') + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK)
  else if Pos('aborted', ErrorMessage) > 0 then
    Log('Download was aborted by user. Using .NET Framework 4.8.1 instead.')
  else if not DownloadPage.AbortedByUser then
    SuppressibleMsgBox(FmtMessage(CustomMessage('DownloadFailed'), [ErrorMessage]) + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK);
end;

// Function to download and install .NET 10 Runtime
function DownloadAndInstallDotNet10: Boolean;
var
  DotNetInstallerPath: String;
  ResultCode: Integer;
  ErrorMessage: String;
  ArchString: String;
begin
  Result := False;
  ArchString := GetArchitectureString;
  
  // Configure download page
  DownloadPage.Clear;
  DownloadPage.Add(GetDotNet10Url(''), GetDotNet10Filename(), '');
  
  try
    // Set download page text
    DownloadPage.SetText(FmtMessage(CustomMessage('Downloading'), [ArchString]),
                         CustomMessage('DownloadingWait'));

    // Show the download page
    DownloadPage.Show;
    
    // Try to download the file
    try
      DownloadPage.Download;
      DotNetInstallerPath := ExpandConstant('{tmp}\') + GetDotNet10Filename();
      
      // Check if the file exists
      if FileExists(DotNetInstallerPath) then
        Result := True
      else
      begin
        Log('Downloaded file is missing');
        Result := False;
      end;
    except
      ErrorMessage := GetExceptionMessage;
      Log('Download exception: ' + ErrorMessage);
      HandleDownloadError(ErrorMessage);
      Result := False;
    end;
    
    // If download was successful, run the installer
    if Result then
    begin
      DownloadPage.SetText(CustomMessage('Installing'), CustomMessage('InstallingWait'));
      DownloadPage.SetProgress(0, 100);
      
      try
        // Run the installer with UI visible
        if Exec(DotNetInstallerPath, '/install /passive /norestart', '', SW_SHOW, ewWaitUntilTerminated, ResultCode) then
        begin
          // Check if installation was successful
          if ResultCode = 0 then
          begin
            Log('Successfully installed .NET 10 Desktop Runtime');
            DownloadPage.SetProgress(100, 100);
            Result := True;
            
            // Verify installation was successful by checking again
            if not IsDotNet10Installed then
            begin
              Log('Installation completed but .NET 10 Desktop Runtime is still not detected');
              SuppressibleMsgBox(CustomMessage('InstallFailed') + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK);
              Result := False;
            end;
          end
          else
          begin
            Log(Format('Failed to install .NET 10 Desktop Runtime. Exit code: %d', [ResultCode]));
            SuppressibleMsgBox(CustomMessage('InstallFailed') + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK);
            Result := False;
          end;
        end
        else
        begin
          Log('Failed to execute .NET 10 Desktop Runtime installer');
          SuppressibleMsgBox(CustomMessage('InstallFailed') + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK);
          Result := False;
        end;
      except
        ErrorMessage := GetExceptionMessage;
        Log('Installation exception: ' + ErrorMessage);
        SuppressibleMsgBox(CustomMessage('InstallFailed') + #13#10 + ErrorMessage + #13#10 + CustomMessage('UsingFramework'), mbInformation, MB_OK, MB_OK);
        Result := False;
      end;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

//------------------------------------------------------------------------------
// Wizard event handlers
//------------------------------------------------------------------------------

// Before installation, check if we need to install .NET 10
function NextButtonClick(CurPageID: Integer): Boolean;
var
  ErrorMessage: String;
begin
  Result := True;

  if CurPageID = VersionPage.ID then
    UseDotNet10 := VersionPage.SelectedValueIndex = 0;

  if (CurPageID = wpReady) and NeedsDotNet10Installation then
  begin
    try
      Result := DownloadAndInstallDotNet10;
    except
      ErrorMessage := GetExceptionMessage;
      Log('Unexpected error in .NET 10 installation process: ' + ErrorMessage);
      Result := False;
    end;
    
    if not Result then
    begin
      // If .NET 10 installation failed, fall back to .NET Framework 4.8.1
      UseDotNet10 := False;
      Result := True;
      Log('Falling back to .NET Framework 4.8.1');
    end;
  end;
end;

// Before uninstallation, make sure the application is closed
function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
begin
  // Try to close the application if it's running
  Exec('taskkill.exe', '/f /im {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;

// Initialize setup
procedure InitializeWizard;
begin
  // Check if .NET 10 Desktop Runtime is installed
  DotNet10Detected := IsDotNet10Installed;
  
  // Let the user choose the version. Preselected is the one that was installed before, otherwise .NET 10.
  VersionPage := CreateInputOptionPage(wpSelectDir, CustomMessage('VersionTitle'),
    CustomMessage('VersionQuestion'),
    CustomMessage('VersionSameFeatures'), True, False);
  VersionPage.CheckListBox.MinItemHeight := ScaleY(44); // two lines and some space, before adding the options
  if DotNet10Detected then
    VersionPage.Add(CustomMessage('LiteVersionRecommended') + #13#10 + CustomMessage('LiteVersionInstalled'))
  else
    VersionPage.Add(CustomMessage('LiteVersionRecommended') + #13#10 + CustomMessage('LiteVersionDownload'));
  VersionPage.Add(CustomMessage('FrameworkVersion') + #13#10 + CustomMessage('FrameworkVersionInfo'));

  UseDotNet10 := GetPreviousData('Runtime', 'net10') <> 'netfw';

  // In silent mode nothing is downloaded: use .NET Framework 4.8.1 if .NET 10 is not installed
  if WizardSilent and not DotNet10Detected then
  begin
    UseDotNet10 := False;
    Log('Silent mode: .NET 10 not detected, defaulting to .NET Framework 4.8.1');
  end;

  if UseDotNet10 then
    VersionPage.SelectedValueIndex := 0
  else
    VersionPage.SelectedValueIndex := 1;

  // Create the download page for .NET 10 installer
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 
    SetupMessage(msgPreparingDesc), @OnDownloadProgress);
  
end;

// Remember the version for the next update
procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  if UseDotNet10 then
    SetPreviousData(PreviousDataKey, 'Runtime', 'net10')
  else
    SetPreviousData(PreviousDataKey, 'Runtime', 'netfw');
end;

// Show the version on the "Ready to Install" page
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo + NewLine + NewLine + CustomMessage('ReadyVersion') + NewLine + Space;
  if not UseDotNet10 then
    Result := Result + '.NET Framework 4.8.1'
  else if DotNet10Detected then
    Result := Result + CustomMessage('LiteVersion')
  else
    Result := Result + CustomMessage('LiteVersionWithDownload');
  if MemoGroupInfo <> '' then Result := Result + NewLine + NewLine + MemoGroupInfo;
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
end;
