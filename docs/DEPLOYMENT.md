# DB2Sheet 部署说明

## 发布入口

本项目使用 Advanced Installer，不使用 VSTO ClickOnce。以下入口均从仓库根目录调用；脚本不签名，也不提交安装工程、证书或构建输出。

| 用途 | PowerShell 7 入口 |
| --- | --- |
| 预检 | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Preflight` |
| 正式发布 | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Publish` |
| GitHub 核验 | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Verify -Version 2.2.6` |
| Gitee 同步或恢复 | `pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Sync -Version 2.2.6` |
| Gitee 核验 | `pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Verify -Version 2.2.6` |

`scripts/release.ps1` 只负责 GitHub 预检、发布和核验；`scripts/mirror-gitee.ps1` 只负责 Gitee 同步和核验。路径按入口位置解析，不依赖当前目录。`-Action` 必填，无参数不发版。两个 Verify 和 Gitee Sync 必须显式指定三段版本，不自动选择最高版本；Preflight、Publish 从两项程序集版本读取，禁止 `-Version` 覆盖。

仅支持 Windows 上的 PowerShell 7.x，所有入口都在当前终端同步执行，不支持 Windows PowerShell 5.1，不绕过执行策略、不自动安装依赖。窗口或终端关闭会中断正在执行的步骤，重跑前先用只读 Preflight 或 Verify 确认状态。缺失 pwsh 时运行 `winget install --id Microsoft.PowerShell --source winget`，安装后重开终端；权限拒绝应按权限阻塞处理。

| 参数 | 允许操作 | 行为 |
| --- | --- | --- |
| `-Version` | release Verify、mirror-gitee Sync/Verify | 必填三段号 |
| `-ResetTag` | release Publish | 仅修复从未发布的本地遗留标签 |

### 发布条件与流程

- 工作区干净，当前分支为 `main`；只在 `Properties/AssemblyInfo.cs` 修改 `AssemblyVersion` 和 `AssemblyFileVersion`，两者必须是相同三段号。
- GitHub 发布需要已登录的 GitHub CLI（`gh`），不读取 Gitee 配置，也不检查 `curl.exe`。Gitee 同步另行填写下文的配置。无有效归档时还需安装工程、MSBuild 和 Advanced Installer。
- 首次生成制品时，需安装工程 `CreateVersion` 指定版本的 Advanced Installer，Release 构建成功，工程引用的 `bin/Release` 文件均存在。
- 安装工程须包含 `x64/SQLite.Interop.dll`。缺失时在 Advanced Installer 中补入文件；脚本不改文件表。工程 `ProductVersion` 高于程序集版本时停止，较低时由脚本对齐并生成新的 `ProductCode`。

Preflight 只读检查工作区、版本、工具、登录、远端标签及 Release 和归档。没有归档时额外检查 Advanced Installer 的安装位置和安装工程版本，但不要求尚未构建的产物存在。不 fetch、不建归档目录、锁或日志、不改安装工程或标签、不写远端，也不读取 Gitee 配置。遗留标签仅给修复建议；禁止参数组合在联网前拒绝。正式发布先做同样预检，取得锁后重新确认状态。

正式发布创建或复用归档，使用注解标签 `v<版本>`，推送 `main` 和标签，以归档文件创建或补齐 GitHub Release。有效归档已存在时跳过构建与安装包生成。GitHub 已有版本标签但本机缺少原始归档时拒绝重建。Publish 成功后人工确认 GitHub 结果，再执行输出的 Gitee Sync 命令。

标签必须指向当前提交。远端已有标签而本地没有时先获取标签；已推送或已有 GitHub Release 的标签不移动，应改版本号发布。只有本地遗留标签指向旧提交、且远端没有标签和 Release 时，确认后才用 `scripts/release.ps1 -Action Publish -ResetTag` 重建；先取得独占锁才允许修复。认证或网络读取失败不会被当成 Release 不存在。

### 归档与校验

不可变归档位于 `installer/ReleaseArchive/v<版本>/`。`manifest.json` 记录格式版本、版本、标签、源提交、归档时间及每个文件的名称、字节数、SHA-256 和 EXE ProductVersion。

首次封存先复制到同盘唯一暂存目录，比对源文件与副本的大小和 SHA-256，写清单后原子改名。已有版本只校验并复用；提交不一致、文件损坏或同版本内容冲突时停止，不覆盖。发布归档须恰好一个 EXE。Publish 与 `mirror-gitee.ps1 -Action Sync` 通过同一独占锁排除并行操作，finally 释放，不嵌套取锁；Gitee Verify 只读，不取锁。

GitHub 上传、Gitee 同步和恢复均只使用归档文件。GitHub 已有附件必须提供匹配的 SHA-256 digest 和字节数，不匹配时停止且不覆盖；Gitee 同步还要求 GitHub 附件清单完整匹配，EXE 的实际 ProductVersion 与标签一致。本地归档及 GitHub 校验在 Gitee 分支/标签推送或 Release 修改前完成。

`installer/` 被 Git 忽略，归档不随仓库备份，不自动复制或清理。需另行备份整个版本目录；本机磁盘故障时不能依靠同盘归档恢复。

### Gitee 配置与边界

将 [scripts/config/gitee.local.example](../scripts/config/gitee.local.example) 复制为同目录的 `gitee.local`，填写以下四项。该文件已被 `.gitignore` 排除，含真实令牌，不提交、不打印。旧 `.github/gitee.local` 仍被忽略，但不兼容读取或自动复制；已有用户须手动迁移到新位置，历史归档无需转换。

| 配置 | 含义 |
| --- | --- |
| `GITEE_TOKEN` | 能向目标仓库强制推送的私人令牌 |
| `GITEE_REPO` | `owner/repo` |
| `MIRROR_BRANCH` | GitHub origin 上要同步的分支 |
| `MIRROR_TAG_REGEX` | 版本标签正则，示例匹配 `v主.次.修订` |

只有 `mirror-gitee.ps1` 读取此文件，不从环境变量读取；`release.ps1` 不读取 Gitee 配置。Sync 和 Verify 需要已登录的 `gh` 和 `curl.exe`，要求相同的四个配置键；令牌不写入持久 git 配置或日志。

GitHub 是主，Gitee 是从。先把分支推到 GitHub，同步再从 origin 获取并强制对齐配置分支及一个目标标签，不包含本地未推送提交。Sync 不读取 Gitee 现有引用，始终强推目标分支和标签；其他版本和标签不更新、不删除。指定旧版本只恢复该标签与 Release，分支仍同步 GitHub 当前状态，不回退分支，也不重新打版本标签。指定标签不存在时在远端写入前失败，不降级为仅同步分支。

GitHub 提供 Release 标题、说明、预发布状态及附件清单，因此恢复仍需登录 `gh` 并联网；附件只读归档，不下载、不读取 `gh auth token`，无下载兜底。草稿 Release 不复制；目标标签没有 GitHub Release 时不创建 Gitee Release；自动生成的源码包不算附件。

Gitee 现有附件按名称和字节数判断是否一致，名称不区分大小写，一致则跳过上传，不能证明内容 SHA-256 相同。附件替换非事务：删除旧附件后上传失败可能使远端暂时不完整，但本地归档保留。Gitee 接口和附件传输对可重试失败最多尝试两次，不连续整轮重跑。

### 失败恢复与核验

统一退出码：`0` 成功；`1` 核验发现差异或缺失；`2` 网络/传输失败；`3` 参数（含绑定错误）、环境、配置、归档或执行失败。两个入口均不自动整轮重跑。发布不是事务，不整体回滚或删除已发布内容。

Gitee 步骤失败时 GitHub 已完成，只需重跑 `pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Sync -Version <版本>`，不重建安装包。所有入口只在前台执行，不创建后台状态或日志目录；中断后按退出码和最后阶段输出定位，再运行对应只读核验。

`release.ps1 -Action Verify` 只读核对本地归档 SHA-256、归档与 GitHub 标签提交、GitHub 附件 digest，以及 GitHub 分支和标签，无 fetch、Gitee 访问或远端修改。本地 HEAD、分支、标签只作诊断，历史版本核验不要求 HEAD 相同，不表示开发状态一致。

`mirror-gitee.ps1 -Action Verify` 只读核对本地归档、GitHub 与 Gitee 的分支/标签 SHA、Release 标签/标题/说明/预发布状态，以及附件名称和字节数；不取锁、不 fetch、不修改远端。Gitee 只能核对附件名称和字节数，核验成功不等于 Gitee 远端附件内容哈希已验证。

## 目标环境

- Windows 桌面系统
- Microsoft Excel 桌面版或可用的 WPS 表格
- .NET Framework 4.7.2
- Visual Studio Tools for Office Runtime
- 与目标 Office 位数兼容的数据库本机依赖

## 构建输出

当前 Debug 构建输出：

`bin\Debug\DB2Sheet.dll`

正式安装包应使用 Release 构建，并包含 VSTO 清单、应用程序清单、程序集及运行时依赖。不要只复制 DLL。

## 安装包必须包含的内容

本机安装工程不入库。发布脚本假定 `installer\db-to-excel.aip` 已经存在。安装包需要包含：

- Release 输出、VSTO 清单和应用程序清单。
- Excel 加载项注册项，加载行为 `LoadBehavior=3`。
- .NET Framework 4.7.2 与 VSTO Runtime 的先决条件检测。
- MySQL、PostgreSQL、SQLite 和 DuckDB 的托管程序集，输出目录中的 `duckdb.dll`，以及 `x64\SQLite.Interop.dll`。
- 不包含 JDK，也不包含 MaxCompute 或其他厂商的 JDBC 驱动。用户不用单独安装 DuckDB。
- `runtimes\win-x64\native\WebView2Loader.dll` 与 `runtimes\win-x86\native\WebView2Loader.dll`，以及 WebView2、Markdig 的托管程序集。不包含 WebView2 固定版运行库。目标机器需要已安装的 Evergreen WebView2 运行库；插件不下载它。
- 不需要 `ICSharpCode.AvalonEdit.dll`。SQL 编辑器和 SQL 页高亮已改用纯托管原生实现，`DB2Sheet.dll` 不再引用 `ICSharpCode.AvalonEdit` 或 WPF（`PresentationCore` / `PresentationFramework` / `WindowsBase` / `WindowsFormsIntegration`）。因 `Microsoft.Web.WebView2` NuGet 包附带程序集，`DB2Sheet.dll.manifest` 仍可能列出 WPF 先决条件，但插件运行时不加载 WPF。
- 不需要 `PoorMansTSqlFormatterLib35.dll`。SQL 编辑器格式化已改用纯托管多方言实现，不再引用 `PoorMansTSQLFormatter`。
- 不必单独包含 `db2sheet-jdbc-bridge.jar`。它已嵌入 `DB2Sheet.dll`，首次使用 JDBC 时释放到 `%LocalAppData%\DB2Sheet\db2sheet-jdbc-bridge.jar`。用户通过「JDBC 环境」检测或指定本机 `java.exe`；厂商驱动 jar 在连接方案里选择。

代码签名、Office 位数、安装范围和卸载时是否保留用户数据见「尚待决定」。当前发布脚本不签名。

## 数据和日志

用户配置不放在安装目录。文件和目录见 [ARCHITECTURE](ARCHITECTURE.md)。连接密码仍明文保存在 `connections.json`。

卸载时是否保留这些文件尚未决定，见下文。默认建议保留，避免误删用户配置。

## 安全要求

- 当前发布脚本不签名。生产证书和签名流程见「尚待决定」。临时测试证书不用作生产证书。
- 不在安装包中预置真实数据库凭据。
- 日志目录保持普通用户可写，不要求管理员权限。
- 连接密码仍明文保存在 `connections.json`。模型密钥用 Windows DPAPI（当前用户）保存在 `ai-models.json`，不写入审计日志。连接密码的 DPAPI 或凭据管理器尚未接入。

## 浏览器更新边界

关于页只提供版本检查和官方安装包的浏览器下载入口；交互细则见 [ui-common](specs/ui-common.md) 的「关于与版本」。插件不在宿主进程下载、验证本机文件或启动安装器。

更新边界是不自动关闭工作簿、不强杀进程、不自动重启、不静默安装、不自行替换 DLL 或直接运行 MSI。用户通过浏览器保存并运行安装包，安装完成后重启 Excel/WPS；插件不等待或推断安装器退出码。

浏览器下载保留系统原生来源处理。当前发布脚本不签名，无签名包仍可能被 SmartScreen、未知发布者、UAC 或企业策略提示或阻止；插件不移除来源标记、解除锁定或绕过系统保护。

## Office 位数与依赖

当前发布脚本检查的是 64 位 `x64\SQLite.Interop.dll`。DuckDB 只有 64 位 `duckdb.dll`，32 位 Excel 无法使用该连接。是否同时提供 x86 安装包尚未决定。

`Any CPU` 编译成功并不代表所有本机数据库依赖都能在两种 Office 位数下工作。SQLite 等组件必须在目标机器上实际验证。

## 发布前检查

- [ ] Release 构建成功。
- [ ] 真实 Excel 和可用 WPS 中 Ribbon 和窗体运行正常。
- [ ] VSTO Runtime 缺失机器上的先决条件安装正常。
- [ ] 普通用户权限可以安装或按设计部署。
- [ ] Excel 信任中心的表现与当时的签名状态一致。当前脚本不签名。
- [ ] SQL Server、MySQL、PostgreSQL、SQLite、DuckDB 依赖加载正常。安装目录中有 `duckdb.dll`、DuckDB 托管程序集，以及 `x64\SQLite.Interop.dll`。
- [ ] 未配置 Java 时，JDBC 连接会提示打开「JDBC 环境」，而不是随安装包附带 JDK 或厂商驱动。
- [ ] 已安装 WebView2 运行库时，AI 对话能显示排版。未安装时对话区说明缺少运行库，安装包不因此变大为一整份浏览器。
- [ ] 安装后首次启动正常。
- [ ] 升级后，已决定保留的用户配置仍然可用。卸载是否删除 `%LocalAppData%\DB2Sheet` 尚未决定。
- [ ] 卸载后加载项注册项清理。
- [ ] Excel 可正常退出，无残留进程。
- [ ] 按 [TESTING](TESTING.md) 验证版本检查和浏览器下载入口，不将打开下载页视作安装成功。

## 尚待决定

- 支持的 Office 最低版本。
- x86/x64 支持策略。
- 安装范围：当前用户或所有用户。
- 生产证书和签名流程。
- 用户配置在卸载时的保留策略。
- 无人值守自动更新或企业软件分发方式。
