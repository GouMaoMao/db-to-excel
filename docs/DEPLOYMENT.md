# DB2Sheet 部署说明

## 发布与同步入口

本项目使用 Advanced Installer 打包（`installer/db-to-excel.aip`，不入库），通过根目录 PowerShell 7 脚本执行发布与 Gitee 镜像：

| 用途 | PowerShell 7 命令 |
| --- | --- |
| 发布预检 | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Preflight` |
| 正式发布到 GitHub | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Publish` |
| 核验 GitHub Release | `pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Verify -Version <x.y.z>` |
| 同步或恢复到 Gitee | `pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Sync -Version <x.y.z>` |
| 核验 Gitee Release | `pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Verify -Version <x.y.z>` |

- **环境要求**：Windows PowerShell 7.x（缺失可用 `winget install --id Microsoft.PowerShell --source winget`）与已登录的 GitHub CLI（`gh`）；Gitee 同步另需 `curl.exe`。
- **版本前置**：工作区须干净且在 `main` 分支，同步更新 `Properties/AssemblyInfo.cs` 中的 `AssemblyVersion` 与 `AssemblyFileVersion` 为相同的三段版本号。
- **不可变归档**：`Publish` 会在 `installer/ReleaseArchive/v<版本>/` 生成含 `manifest.json`（记录源提交、大小、SHA-256 与 EXE `ProductVersion`）的归档。`Publish` 与 `Sync` 共用独占锁防止并发，后续上传与同步均复用该归档。
- **Gitee 配置**：复制 [scripts/config/gitee.local.example](../scripts/config/gitee.local.example) 为同目录 `gitee.local`（已 gitignore），填写 `GITEE_TOKEN`、`GITEE_REPO`、`MIRROR_BRANCH`、`MIRROR_TAG_REGEX`。GitHub 为主库，Gitee 强推对齐目标分支与指定标签。
- **退出码与恢复**：`0` 成功，`1` 核验存在差异，`2` 网络/传输失败，`3` 参数、环境、归档或执行失败。Gitee 步骤失败只需重跑 `mirror-gitee.ps1 -Action Sync -Version <版本>`，无需重打安装包。

## 运行环境与安装包组成

- **目标环境**：Windows 桌面系统、Microsoft Excel 桌面版或 WPS 表格、.NET Framework 4.7.2、VSTO Runtime。
- **安装包内容**：
  - Release 编译输出、VSTO 清单与应用程序清单（`LoadBehavior=3`）。
  - 数据库托管程序集及本机库：`duckdb.dll`（仅 64 位）、`x64\SQLite.Interop.dll`。
  - WebView2 托管程序集与 `runtimes\win-x64|win-x86\native\WebView2Loader.dll`（运行依赖系统已安装的 Evergreen WebView2 运行库）。
- **外部自备项**：不打包 JDK 与厂商 JDBC 驱动（用户在「设置 → JDBC 环境」与连接方案中指定）；`db2sheet-jdbc-bridge.jar` 已嵌入 DLL，首次使用自动释放到 `%LocalAppData%\DB2Sheet`。
- **位数限制**：`duckdb.dll` 仅有 64 位版本，32 位 Excel/WPS 无法使用 DuckDB 连接。

## 安全要求

- 当前发布脚本未签名，安装时可能触发 SmartScreen 或未知发布者提示。
- 安装包不预置任何真实凭据；日志目录须普通用户可写。
- `connections.json` 中的数据库密码当前为明文保存；`ai-models.json` 中的模型密钥通过当前 Windows 用户 DPAPI 加密。
- 关于页的更新入口仅通过系统浏览器打开 GitHub/Gitee 官方 Release 附件链接，插件自身不下载安装包、不启动安装器、不绕过系统安全提示。

## 发布前检查

- [ ] Release 构建与 `scripts/tests/Test-ReleaseTools.ps1` 回归通过。
- [ ] 在目标位数的真实 Excel / WPS 中验证加载、各数据源连接（含 `duckdb.dll`、`x64\SQLite.Interop.dll` 与 WebView2）及退出无残留进程。
- [ ] 覆盖安装、升级后用户配置保留与卸载清理验证正常。
