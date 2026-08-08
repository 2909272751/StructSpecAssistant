# 安装器说明（installer/）

本目录包含「结构规范助手 1.0.0」的 Inno Setup 安装器定义与构建入口。
同一 1.0.0 Release 提供**两个 EXE**：

1. **主程序安装器** `StructSpecAssistant-Setup-1.0.0-win-x64.exe`
2. **规范库伴随安装器** `StructSpecAssistant-Library-Setup-1.0.0-win-x64.exe`（体积较大）

用户先安装主程序，再运行规范库数据包；规范库安装到
`%LOCALAPPDATA%\StructSpecAssistant\Library`，主程序启动时自动识别该目录，
无需填写路径或重新导入 CHM。

## 文件

- `structspecassistant-setup.iss` — 主程序 Inno Setup 6 安装脚本（UTF-8 with BOM）。
- `build-installer.ps1` — 主程序安装器 PowerShell 构建入口，可重复运行。
- `structspecassistant-library.iss` — 规范库伴随安装器 Inno Setup 6 安装脚本（UTF-8 with BOM）。
- `build-library-package.ps1` — 规范库安装器 PowerShell 构建入口，可重复运行。

## 构建（主程序安装器）

前置条件：.NET SDK 8、Inno Setup 6。构建入口不会下载或安装任何外部软件；
缺少 Inno Setup 时会在终端给出中文提示后退出。

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

产物：

- `artifacts\publish\win-x64\` — `dotnet publish -c Release -r win-x64 --self-contained true` 输出（含离线语义模型、KaTeX、第三方声明）。
- `artifacts\installer\StructSpecAssistant-Setup-1.0.0-win-x64.exe` — 单文件安装器。

## 构建（规范库安装器）

前置条件：Inno Setup 6。`-SourceLibrary` 为必填参数，脚本不内置任何用户绝对路径
作为默认值；文档示例给出当前 1.0.0 正式 V2 库目录。

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-library-package.ps1 `
  -SourceLibrary "C:\Users\Lenovo\AppData\Local\StructSpecAssistant\Library.v2.r2.building-b6d368592ac34552bbfc1d6b307eaf30"
```

可选参数：

- `-Version`：数据包版本，默认 `1.0.0`（不提升应用版本号）。
- `-SkipCompile`：仅执行源库验证与 staging，不调用 Inno Setup 编译（用于预检）。

构建流程（脚本自动完成）：

1. **先验证源库**：`manifest.json` 的 `state` 必须为 `ready`，`manifest.v2.json` 的
   `State` 必须为 `ready` 且 `ContentComplete` 为 true，且 V2 证据队列
   （PendingLocal / PendingReview / MissingSource / HumanReviewRequired）全部为 0；
   任一不满足立即停止，不选用旧 `Library` 或任一不完整库。
2. 清理并重新建立项目内 `artifacts\library-staging\Library`。
3. 仅复制白名单内容并写出 `library-package.json`（版本、来源 manifest 摘要、
   每个顶层载荷的 SHA-256 与大小记录；目录载荷含逐文件清单与聚合哈希）。
4. 使用 Inno Setup 6 编译库安装器；未安装时给出明确中文错误，不自行下载。

产物：

- `artifacts\library-staging\Library\` — 白名单 staging（含新增只读 `library-package.json`）。
- `artifacts\library-installer\StructSpecAssistant-Library-Setup-1.0.0-win-x64.exe` — 规范库安装器。

### 打包白名单与排除

仅打包运行时所需的正式库内容：

- `library.sqlite`
- `manifest.json`、`manifest.v2.json`
- `content\`
- `reader-cache\`
- `library-package.json`（构建时新增的只读清单）

**不复制**：旧库、`evidence.v2.sqlite`、备份 SQLite、WAL/SHM、恢复目录、
`reader-cache-smoke`、日志、trace、队列、CHM、提取缓存、AppData 设置、
AI profile、API key、token 或开发 `.tools`。**不打包**主应用或主安装器。

## 安装语义（主程序安装器）

- 每用户安装（无需管理员权限），默认目录 `%LOCALAPPDATA%\Programs\StructSpecAssistant`。
- 创建开始菜单与桌面快捷方式；注册卸载项；同版本/旧版本覆盖升级。
- 卸载只删除程序目录，不触碰 `%LOCALAPPDATA%\StructSpecAssistant\Library`（用户规范库与数据）。
- 安装器仅打包上述 publish 输出；不含 `.codex-helper`、`.tools` 开发环境、SQLite 规范库、
  用户数据、日志、API 凭据或任何临时文件。

## 安装语义（规范库安装器）

- 每用户安装（无需管理员权限），目标目录固定为
  `%LOCALAPPDATA%\StructSpecAssistant\Library`；注册独立卸载项（独立稳定 AppId，
  与主程序安装器互不覆盖）。
- 安装后主程序自动识别该库：无需填写路径、无需重新导入 CHM。
- **覆盖确认**：安装前若目标目录已有一个 ready 库（`manifest.json` 的 `state == ready`）：
  - 交互模式：弹窗询问，选择“否”即取消安装；
  - 静默模式：必须显式追加 `/OVERWRITE=1` 参数才允许覆盖，否则中止安装——
    不会无声地把不匹配库伪装为成功。
- **不包含 AI 参数**：该数据包不读取、不修改 `StructSpecAssistant-Test` 下的
  AI 设置，不包含任何 AI API 地址或凭据；AI 配置仍由用户在应用内填写。
- 卸载仅删除本安装器安装的库文件，**不清理**用户 AI 配置。

## WebView2 运行时

主程序安装器在安装前检查 WebView2 运行时（注册表 `pv` 值）。未安装时：

- 弹出中文提示，说明该组件的作用；
- 提供可选路径：由安装器静默调用官方 Evergreen bootstrapper 下载并安装；
- 不静默失败：用户可稍后手动安装（链接见提示），安装器不会假装已就绪。

规范库安装器为纯数据包，不依赖 WebView2。

## 排除与隐私

安装包不包含任何规范原文（CHM）、用户导入数据、日志、API Key 或
开发期缓存。API Key 由应用使用当前 Windows 用户凭据加密保存，从不落盘为明文文件。
规范库安装包只包含经白名单筛选的正式库运行时内容，不含任何证据/审核数据库、
日志、trace 或凭据。
