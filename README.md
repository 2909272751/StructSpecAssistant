# 结构规范助手

Windows 本地规范阅读、检索与可核验 AI 解读工具。完整目标、数据边界与验收标准见 [PROJECT_BRIEF.md](PROJECT_BRIEF.md)，1.0.0 发布说明见 [RELEASE_NOTES_v1.0.0.md](RELEASE_NOTES_v1.0.0.md)，1.0.1 发布说明见 [RELEASE_NOTES_v1.0.1.md](RELEASE_NOTES_v1.0.1.md)。

开发中的 AI 检索、真实 BGE embedding、数据迁移和验收进度见 [AI_RETRIEVAL_UPGRADE_LEDGER.md](docs/AI_RETRIEVAL_UPGRADE_LEDGER.md)。

## 安装（1.0.1）

同一 GitHub Release 提供**两个 EXE**：

| 安装器 | 说明 |
| --- | --- |
| `StructSpecAssistant-Setup-1.0.1-win-x64.exe` | 主程序安装器 |
| `StructSpecAssistant-Library-Setup-1.0.1-win-x64.exe` | 规范库伴随安装器（体积较大，仅规范库数据） |

**安装顺序**：先安装主程序，再运行规范库数据包（可选但推荐）。**两者都可安装到任意可写的本地磁盘**（如 D 盘或 E 盘），也可保留默认的 C 盘用户目录。规范库数据包默认安装到 `%LOCALAPPDATA%\StructSpecAssistant\Library`；安装完成后主程序通过活动库位置记录自动识别实际安装位置，无需填写路径或重新导入 CHM；该数据包**不包含任何 AI 参数**（AI 设置仍在应用内填写）。

### 主程序安装器

- **系统要求**：Windows 10 1809（64 位）或更高版本；需要 Microsoft Edge WebView2 运行时（安装器会主动检查，未安装时可选择一键静默安装官方版本）。
- **无需**预装 .NET 运行时：安装包为自包含发布，.NET 8 运行时随应用提供。
- **安装位置**：每用户安装，默认 `%LOCALAPPDATA%\Programs\StructSpecAssistant`，安装器显示目录选择页，可改安装到任意可写本地盘，无需管理员权限；创建开始菜单与桌面快捷方式，并注册卸载项。
- **升级**：直接运行新版本安装器覆盖升级，不会删除您的规范库与个人数据。
- **卸载**：通过“设置 → 应用”或控制面板卸载；卸载只删除程序目录，不触碰您的规范库。

### 规范库伴随安装器

- 默认安装到 `%LOCALAPPDATA%\StructSpecAssistant\Library`，安装器显示目录选择页，可改安装到任意可写本地盘；每用户安装、无需管理员权限，注册独立卸载项。
- 仅包含正式规范库运行时内容（`library.sqlite`、manifest、`content/`、`reader-cache/`），不含日志、证据库、备份或任何凭据。
- 安装完成后原子写入活动库位置记录（`%LOCALAPPDATA%\StructSpecAssistant\active-library.json`，仅含绝对库路径与格式版本），主程序据此发现实际库位置；卸载仅在记录仍指向被卸载目录时才清除。
- 安装前若目标目录已有一个就绪规范库，会给出明确的覆盖确认；静默安装需显式 `/OVERWRITE=1` 参数才允许覆盖。
- 卸载只删除本数据包安装的库文件，**不清理**应用 AI 配置。

### 数据盘分布

- 主程序、规范库均可安装到 D/E 等任意可写本地盘。
- C 盘仅保留少量活动库位置记录与用户设置（`%LOCALAPPDATA%\StructSpecAssistant\`）；大型规范库可放置于任意磁盘，不会把大型库复制回 C 盘。

## 首次运行

1. 双击桌面“结构规范助手”启动（首次启动自动准备本地库）。
2. 在“设置”中填写并测试您自己的 AI API 地址与 Key（Key 使用 Windows 凭据加密保存，仅当前用户可解密）。
3. 在“规范库”中选择本机 CHM 文件导入。**应用不分发、不内置任何规范原文**，规范库由您导入自己的合法文件建立；若已安装“规范库伴随安装器”，此步可跳过——应用自动识别 `%LOCALAPPDATA%\StructSpecAssistant\Library` 中已就绪的规范库。
4. 导入完成后即可按条文编号或关键词检索，或直接提出工程问题获取带可核验引用的 AI 解读。

## 功能

- 受控 CHM 导入：使用 7-Zip 本地解包，净化 HTML/CSS，拒绝脚本、外链和越界路径。
- 条文切分：识别条文编号，生成稳定锚点，并将原页面的公式图片保留在本地规范库。
- 页面分流：图集/PDF 目录保留为可浏览资源目录，前言与修订说明保留为文档说明，空白系统页自动排除；只有“有正文但缺少解析规则”的页面才进入复核队列。
- SQLite 本地条文库：支持条文号精确命中、FTS5 全文与本地 BGE Embedding 混合检索，并保留精确页内/原图锚点。
- 离线语义索引：随软件提供 ONNX 模型与运行库，目标电脑无需安装 Python、Torch 或 OCR 环境；规范库首次建立一次，后续按内容哈希增量更新。
- 动态证据预算：直接事实选 4–8 条、普通问题最多 20 条、综合问题最多 40 条，按内容长度和覆盖范围收敛，硬上限 50 条。
- 工程问答体验：自动识别数值、条文、构造汇总、公式、对比和核查意图；在本地进行二次重排、关联条文补齐、主题分组、覆盖/版本提示。
- 规范范围与排序：默认推荐并勾选工程结构通用、荷载、混凝土、钢结构、抗震、地基基础和高规 7 本常用规范；支持全选、仅当前、仅常用、反选、置顶、最近使用、使用频率和自定义顺序，设置随用户持久化。
- 双检索视图：人工检索以条文为主，表格/公式折叠为相关数据证据；AI 使用独立的“勾选优先、全库补充”检索链，并为图表补齐同页适用条文。
- 可核验工作区：项目条件、收藏、查询历史、核查清单、反馈和报告均独立保存于本机用户数据，不改写原始规范库。
- 表格与公式：Markdown 表格可在应用内排序查看；KaTeX 公式预览离线随软件打包；可导出 HTML/Word 或 PDF 核查报告。
- WPF + WebView2 阅读器：只映射本地净化后的规范库，不启动本地服务或监听端口；连续原文滚动时同步高亮规范和章节，并显示当前原页及条文。
- 可核验 AI 协议层：OpenAI Responses、OpenAI Chat Completions / 兼容 API、Anthropic Messages、Gemini generateContent；模型只能引用程序提供的条文 ID，并可在界面中单独测试 API 地址、鉴权、模型和返回格式。

## 数据与隐私边界

- 规范库、收藏、查询历史、项目笔记与核查报告均保存在本机用户目录；应用不收集遥测，不启动常驻服务，不监听网络端口。
- API Key 使用当前 Windows 用户凭据加密保存，从不写入源码、安装包或明文配置文件。
- 主程序安装包不含任何规范原文（CHM）、SQLite 规范库、用户数据、日志或凭据；规范库伴随安装包仅包含经白名单筛选的正式库运行时内容（`library.sqlite`、manifest、`content/`、`reader-cache/` 与 `library-package.json`），不含日志、证据库、备份或凭据。
- 图片表格/公式的开发期编译与最终软件的问答检索是两条独立链路，最终软件不会调用云端图片识别。

## 本地开发运行

```powershell
dotnet restore .\StructSpecAssistant.sln
dotnet run --project .\src\StructSpecAssistant.App\StructSpecAssistant.App.csproj
```

首次运行后，在程序中选择本机 CHM 导入。也可用命令行导入小样本：

```powershell
dotnet run --project .\src\StructSpecAssistant.Importer\StructSpecAssistant.Importer.csproj -- "F:\lhb\结构专业规范图集大全2024年3月版.CHM" ".\data\probe" 30
```

对一个已编译规范库建立或增量刷新离线语义索引：

```powershell
dotnet run --project .\src\StructSpecAssistant.Importer\StructSpecAssistant.Importer.csproj -- --build-semantic-index "C:\path\to\Library"
```

构建主程序安装器（需要 Inno Setup 6；缺失时脚本会给出中文提示，不会自动安装）：

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

构建规范库伴随安装器（需要 Inno Setup 6；`-SourceLibrary` 必填，示例为当前 1.0.1 正式 V2 库）：

```powershell
powershell -ExecutionPolicy Bypass -File .\installer\build-library-package.ps1 -SourceLibrary "C:\Users\Lenovo\AppData\Local\StructSpecAssistant\Library.v2.r2.building-b6d368592ac34552bbfc1d6b307eaf30"
```

`data/`、索引、日志、`.tools/` 开发环境与 API Key 都不会进入版本控制。
