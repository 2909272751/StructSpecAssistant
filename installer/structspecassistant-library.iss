; ============================================================================
; 结构规范助手 1.0.1 规范库伴随安装器定义（Inno Setup 6）
; ----------------------------------------------------------------------------
; 构建方式：installer/build-library-package.ps1（PowerShell 构建入口，可重复运行）
; 打包范围：仅 artifacts\library-staging\Library\*（白名单：library.sqlite、
;           manifest.json、manifest.v2.json、content\、reader-cache\、
;           library-package.json）。
; 不打包：主应用、主安装器、AI 设置、日志、trace、evidence、备份、CHM。
; 安装目标：默认 {localappdata}\StructSpecAssistant\Library，但允许选择任意
;           可写本地盘目录（DisableDirPage=no）。安装完成后写入活动库
;           位置记录（当前用户注册表；兼容旧 active-library.json），
;           主程序据此发现实际安装位置；卸载仅在记录仍指向本目录时清除。
; 该数据安装器不读取或修改 StructSpecAssistant-Test 下的 AI 设置；
; 卸载仅删除本安装器安装的库文件，不清理用户 AI 配置。
; 本脚本文件保存为 UTF-8（含 BOM），以便 Inno Setup 6 正确解析中文提示。
; ============================================================================

#ifndef AppVersion
  #define AppVersion "1.0.1"
#endif

[Setup]
; 独立稳定 AppId：与主程序安装器（{7B4E9C2A-...}）不同，互不覆盖、独立卸载
AppId={{8F5C3E7B-1A4D-4C62-9B8E-2D7A0F3E5C81}
AppName=结构规范助手 规范库
AppVersion={#AppVersion}
AppVerName=结构规范助手 规范库 {#AppVersion}
AppPublisher=结构规范助手
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=结构规范助手 规范库
VersionInfoProductVersion={#AppVersion}
; per-user 安装：无需管理员权限；默认规范库目录，但允许安装到任意可写本地盘
DefaultDirName={localappdata}\StructSpecAssistant\Library
DisableProgramGroupPage=yes
DisableDirPage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\assets\branding\structspecassistant-icon.ico
UninstallDisplayName=结构规范助手 规范库 {#AppVersion}
OutputDir=..\artifacts\library-installer
OutputBaseFilename=StructSpecAssistant-Library-Setup-{#AppVersion}-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern

[Files]
; 只从 library staging 打包；不得包含主应用或主安装器
Source: "..\artifacts\library-staging\Library\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Code]
// 目标目录是否已存在一个 ready library（manifest.json 的 state 字段 == ready）
function IsExistingReadyLibrary(): Boolean;
var
  ManifestPath: string;
  Content: AnsiString;
  Tail: string;
  P: Integer;
begin
  Result := False;
  ManifestPath := ExpandConstant('{localappdata}\StructSpecAssistant\Library\manifest.json');
  if not FileExists(ManifestPath) then
    Exit;
  if not LoadStringFromFile(ManifestPath, Content) then
    Exit;
  // manifest.json 为单行紧凑 JSON，取 "state" 字段的字符串值
  P := Pos('"state"', Content);
  if P = 0 then
    Exit;
  Tail := Copy(Content, P + Length('"state"'), 40);
  P := Pos('"', Tail);
  if P = 0 then
    Exit;
  Tail := Copy(Tail, P + 1, 40);
  P := Pos('"', Tail);
  if P = 0 then
    Exit;
  Result := (Copy(Tail, 1, P - 1) = 'ready');
end;

// 安装前覆盖确认：
// - 交互模式：检测到已就绪库时弹窗询问，选“否”取消安装；
// - 静默模式：必须显式带 /OVERWRITE=1 才允许覆盖，否则中止安装——
//   绝不无声地把不匹配库伪装为成功。
function InitializeSetup(): Boolean;
var
  Answer: Integer;
begin
  Result := True;
  if not IsExistingReadyLibrary() then
    Exit;
  if WizardSilent() then
  begin
    if Pos('/OVERWRITE=1', UpperCase(GetCmdTail())) = 0 then
    begin
      MsgBox('检测到目标目录已安装就绪的规范库（' +
        ExpandConstant('{localappdata}\StructSpecAssistant\Library') + '）。' + #13#10 +
        '静默安装不允许无声覆盖；如确认覆盖，请改用交互模式安装，' + #13#10 +
        '或在命令行追加 /OVERWRITE=1 参数后重新运行。',
        mbError, MB_OK);
      Result := False;
    end;
    Exit;
  end;
  Answer := MsgBox('检测到目标目录已安装就绪的规范库：' + #13#10 +
    ExpandConstant('{localappdata}\StructSpecAssistant\Library') + #13#10 + #13#10 +
    '是否用本数据包覆盖该库？' + #13#10 +
    '（选择“否”将取消安装，现有规范库保持不变。）',
    mbConfirmation, MB_YESNO);
  if Answer <> IDYES then
    Result := False;
end;

// ----------------------------------------------------------------------------
// 活动规范库位置记录（1.0.1）
// 使用当前用户注册表保存单个 Unicode 路径，避免安装器把中文目录以错误编码
// 写入文本文件；不含 API Key、用户问题、规范内容或日志。
// 主程序仍兼容已有的 active-library.json 文件记录。
// ----------------------------------------------------------------------------
const
  ActiveLocationRegistryKey = 'Software\StructSpecAssistant';
  ActiveLocationRegistryValue = 'ActiveLibraryPath';

procedure WriteActiveLibraryLocation(const LibraryPath: string);
begin
  RegWriteStringValue(HKCU, ActiveLocationRegistryKey, ActiveLocationRegistryValue, LibraryPath);
end;

// 安装完成后记录实际安装的库位置。
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    WriteActiveLibraryLocation(ExpandConstant('{app}'));
end;

// 卸载时仅在记录仍指向被卸载目录时才清除，绝不误删其它库的记录。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExistingPath: string;
begin
  if (CurUninstallStep = usUninstall) and
     RegQueryStringValue(HKCU, ActiveLocationRegistryKey, ActiveLocationRegistryValue, ExistingPath) and
     (CompareText(RemoveBackslashUnlessRoot(ExistingPath), RemoveBackslashUnlessRoot(ExpandConstant('{app}'))) = 0) then
    RegDeleteValue(HKCU, ActiveLocationRegistryKey, ActiveLocationRegistryValue);
end;
