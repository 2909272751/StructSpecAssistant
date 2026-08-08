; ============================================================================
; 结构规范助手 1.0.1 安装器定义（Inno Setup 6）
; ----------------------------------------------------------------------------
; 构建方式：installer/build-installer.ps1（PowerShell 构建入口，可重复运行）
; 打包范围：仅 dotnet publish -c Release -r win-x64 --self-contained true
;           的应用输出（含随软件提供的离线语义模型与公式渲染资源）。
; 不打包：.codex-helper / .tools 开发环境、SQLite 规范库、用户数据、
;         日志、API 凭据与任何临时文件。
; 本脚本文件保存为 UTF-8（含 BOM），以便 Inno Setup 6 正确解析中文提示。
; ============================================================================

#ifndef AppVersion
  #define AppVersion "1.0.1"
#endif

[Setup]
AppId={{7B4E9C2A-6D5F-4E8B-9A3C-1F0D8E6B2A47}
AppName=结构规范助手
AppVersion={#AppVersion}
AppVerName=结构规范助手 {#AppVersion}
AppPublisher=结构规范助手
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=结构规范助手
VersionInfoProductVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\StructSpecAssistant
DefaultGroupName=结构规范助手
DisableProgramGroupPage=yes
; 显示目录选择页，允许主程序安装到任意可写本地盘（如 D:/E:）
DisableDirPage=no
; per-user 安装：无需管理员权限，注册卸载项于当前用户
PrivilegesRequired=lowest
; x64 目标（Windows 10 1809 及以上）
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
; 升级语义：同一 AppId 的旧版本覆盖安装，保留用户库
UsePreviousAppDir=yes
; 图标：多分辨率 ICO，同时用于安装器与快捷方式
SetupIconFile=..\assets\branding\structspecassistant-icon.ico
UninstallDisplayName=结构规范助手 {#AppVersion}
UninstallDisplayIcon={app}\StructSpecAssistant.App.exe
OutputDir=..\artifacts\installer
OutputBaseFilename=StructSpecAssistant-Setup-{#AppVersion}-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
; 仅打包自包含发布输出目录；发布输出已包含离线语义模型、KaTeX 与第三方声明
Source: "..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{userprograms}\结构规范助手"; Filename: "{app}\StructSpecAssistant.App.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\结构规范助手"; Filename: "{app}\StructSpecAssistant.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\StructSpecAssistant.App.exe"; Description: "立即启动结构规范助手"; Flags: nowait postinstall skipifsilent

[Languages]
; 使用 Inno Setup 默认语言资源；界面少量标题改为中文（见 [Messages]）

[Messages]
SetupAppTitle=结构规范助手 {#AppVersion} 安装
SetupWindowTitle=结构规范助手 {#AppVersion} 安装
WelcomeLabel2=此向导将安装 [name] {#AppVersion} 到您的用户目录，无需管理员权限。[n][n]安装前会检查 Microsoft Edge WebView2 运行时。

[Code]
const
  WebView2Key64 = 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2Key32 = 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  WebView2BootstrapUrl = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703';

// 检测 WebView2 运行时是否已安装（检查其安装注册表 pv 值，避免误报）
function IsWebView2Installed(): Boolean;
var
  Value: string;
begin
  Result := RegQueryStringValue(HKLM, WebView2Key64, 'pv', Value) and (Value <> '');
  if not Result then
    Result := RegQueryStringValue(HKLM, WebView2Key32, 'pv', Value) and (Value <> '');
  if not Result then
    Result := RegQueryStringValue(HKCU, WebView2Key32, 'pv', Value) and (Value <> '');
end;

// 可选路径：静默下载并安装官方 Evergreen WebView2 bootstrapper
function DownloadAndInstallWebView2(): Boolean;
var
  SetupPath: string;
  Code: Integer;
begin
  Result := False;
  SetupPath := ExpandConstant('{tmp}\MicrosoftEdgeWebView2Setup.exe');
  if not Exec('curl.exe', '-L -sS -o "' + SetupPath + '" "' + WebView2BootstrapUrl + '"', '',
      SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    Exit;
  Result := Exec(SetupPath, '/silent /install', '', SW_SHOW, ewWaitUntilTerminated, Code) and (Code = 0);
end;

// 安装前明确检查 WebView2；缺失时给出可操作中文提示，绝不静默失败
function InitializeSetup(): Boolean;
var
  Answer: Integer;
begin
  Result := True;
  if IsWebView2Installed() then
    Exit;

  Answer := MsgBox('未检测到 Microsoft Edge WebView2 运行时。' + #13#10 + #13#10 +
    '结构规范助手需要使用 WebView2 运行时显示规范原文、公式预览与 AI 回答。' + #13#10 +
    '您本机似乎尚未安装该组件。' + #13#10 + #13#10 +
    '是否现在下载并静默安装官方 WebView2 运行时（推荐，需联网）？' + #13#10 +
    '选择“否”可稍后手动安装：https://developer.microsoft.com/microsoft-edge/webview2/',
    mbConfirmation, MB_YESNO);

  if Answer = IDYES then
  begin
    if not DownloadAndInstallWebView2() then
    begin
      MsgBox('WebView2 运行时下载或安装失败。' + #13#10 + #13#10 +
        '请手动下载并安装后重新运行本安装程序：' + #13#10 +
        WebView2BootstrapUrl + #13#10 + #13#10 +
        '（未安装 WebView2 时，应用内 WebView 功能将不可用。）',
        mbError, MB_OK);
    end;
  end;
end;
