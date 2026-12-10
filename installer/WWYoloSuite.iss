; ============================================================================
; WWYoloSuite Inno Setup 安装脚本
; 由 installer/build-installer.ps1 调用 ISCC.exe 编译。
; 前置：先执行 dotnet publish 输出到 installer\publish（见 build-installer.ps1）。
; ============================================================================

#define AppName "WWYoloSuite"
#define AppVersion "2.0.0"
#define AppPublisher "WWYoloSuite"
#define AppExeName "WWYoloSuite.exe"

[Setup]
; 固定 AppId，用于升级覆盖安装与控制面板卸载条目（勿随意更改）
AppId={{8F2C6A41-7D3E-4B9A-9C2F-6E1D5A8B3C04}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppSupportURL=mailto:nnmmll5237@163.com
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=WWYoloSuite-Setup-{#AppVersion}
SetupIconFile=..\WWYoloSuite\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
LanguageDetectionMethod=none
ShowLanguageDialog=no

[Languages]
; 简体中文语言文件随仓库提供（Inno Setup 官方安装包默认不含中文），路径相对本 .iss 所在目录
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "附加图标:"; Flags: unchecked

[Files]
; 打包 dotnet publish 的整个目录（自包含运行时 + 应用 + 依赖）
Source: "publish\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "安装完成后启动 {#AppName}"; Flags: nowait postinstall skipifsilent
