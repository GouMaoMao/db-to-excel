# DB2Sheet 架构说明

## 技术基础

Windows Excel / WPS 插件，基于 VSTO、Windows Forms、Office Interop、.NET Framework 4.7.2 与 C# 7.3。SQL 编辑器使用纯 WinForms 虚拟化代码画布（单编辑器多文档）和自研词法状态机；AI 对话正文使用 WebView2。工程使用旧式 `DB2Sheet.csproj`，构建见 [TESTING](TESTING.md)，发布见 [DEPLOYMENT](DEPLOYMENT.md)。

## 模块划分

| 模块 | 职责与主要类型 |
| --- | --- |
| `Contracts/` | 数据源、流式结果、执行、设置、仓储、进度与工作簿读写接口 |
| `Models/` | 连接快照、请求、结果块、元数据、设置定义、批量任务及 AI 数据 |
| `Providers/` | SQL Server、MySQL、PostgreSQL、SQLite、DuckDB（ADO.NET）与进程外 JDBC 实现 |
| `Services/` | 按子域划分为 `Execution/`（执行、缓冲与批量刷新）、`SqlText/`（只读校验、限行、格式化、补全与差异对比）、`Ai/`（AI 请求、多模态与审计）及 `Runtime/`（预热、环境与更新），跨域或通用组件保留在根目录（如 `SettingsRegistry`、`SqlScriptFolderProbe`） |
| `Storage/` | 连接、设置、SQL 文件及 AI 数据的本地持久化 |
| `Infrastructure/` | `ApplicationPaths` 路径计算与 `FileLogger` 日志 |
| `Excel/` | `SqlSheetTaskReader` / `SqlSheetTaskParser`、`ExcelResultWriter`、`BatchRefreshAudit` |
| `UI/` | `Query/`、`BatchRefresh/`、`Settings/`、`Ai/` 及 `Shared/`（`DB2SheetRibbon.cs` 留在 `DB2Sheet.UI` 根命名空间以保持 COM 标识） |
| `Prompts/` | 嵌入程序集的 AI 提示模板，契约见 [AI 规格](specs/ai-assistant.md) |

`ThisAddIn` 负责组装核心服务并向 Ribbon 注入回调；启动就绪后通过 `AddInWarmupCoordinator` 在空闲帧预热词法表、图标缓存和常驻查询壳层。查询窗关闭时隐藏复用、卸载时销毁；刷新窗按需单实例创建；设置中心为临时模态宿主。

### 数据源与原生依赖

- ADO.NET Provider 继承 `DatabaseProviderBase`，由 `DatabaseResultStream` 负责分块读取、上限、取消与释放。
- `JdbcProvider` 进程外启动 `java.exe` 运行嵌入的 `db2sheet-jdbc-bridge.jar`，由用户自备 JDK 与厂商驱动 jar。
- DuckDB 支持路径留空以内存模式（`:memory:`）直查本地文件，指定 `.duckdb` 文件时以 `READ_ONLY` 只读打开；`duckdb.dll` 随插件发布，按程序集 `CodeBase` 从原始插件目录加载。

### UI、线程与资源

- `AppForm` 处理窗口骨架、DPI 测量与工作区收敛；`SettingsForm` 延迟创建并缓存各 `SettingsPage`。
- Excel COM 操作留在宿主 UI 线程，仅释放本组件取得的引用。页面拥有自建控件、字体与图像，注入服务和进程级图标缓存只借用。
- WebView2 环境在对应 STA 线程按需创建。加载项在 `Shutdown` 时退订版本通知并清理 Ribbon 引用。

## 核心数据流

1. **交互查询**：查询窗取当前连接快照生成 `DataSourceRequest` → Provider 校验只读 SQL 并配置只读会话 → `QueryBufferService` 分块缓冲结果 → `ExcelResultWriter` 将可见缓存或直接执行结果写入新建未保存工作簿（见 [查询规格](specs/sql-query-form.md)、[预览与写入](specs/preview-and-write.md)）。
2. **批量刷新**：`SqlSheetTaskReader` 解析 `SQL` 工作表各列任务 → `BatchRefreshService` 串行或受限并行查库并回到 UI 线程串行写入 → `BatchRefreshAudit` 在 `SQL_LOG` 记录任务生命周期与行数校验（见 [批量刷新](specs/batch-refresh.md)）。
3. **AI 与更新**：`AiAssistant` 组合问题、Skill、对话历史、未移除 SQL 与显式 `@` 附件，发送前先写审计；`ReleaseUpdateMonitor` 每会话后台检查 GitHub/Gitee Release，关于页通过系统浏览器打开官方下载链接（见 [AI 规格](specs/ai-assistant.md)）。

## 本地存储

默认数据目录为 `%LocalAppData%\DB2Sheet`（由 `ApplicationPaths` 管理，可在设置中心「本地保存路径」查看）。

| 位置 | 内容与安全说明 |
| --- | --- |
| `connections.json` | 数据库连接方案（当前密码为明文） |
| `settings.json` | 注册参数与 `session.*` 会话状态 |
| `database-tree-cache.json` | 连接树的库与架构缓存（按非凭据参数指纹校验，不含密码与表清单） |
| `query-drafts.json` | 最近关闭的未保存查询（最多 10 页） |
| 用户 SQL 目录 | 保留在用户原路径，以无 BOM UTF-8 读写（根列表存 `session.querySchemeFolders`） |
| `jdbc-environment.json` | 已保存的本机 `java.exe` 路径 |
| `db2sheet-jdbc-bridge.jar` | 首次使用 JDBC 时释放的转接程序 |
| `ai-models.json` | 模型配置、逐项检测快照与启用集合（密钥使用当前用户 DPAPI 加密） |
| `ai-thinking-mappings.json` | 用户可编辑的思考强度参数映射 |
| `ai-skills/` | 每份 Skill 一个 `.md` 文件 |
| `ai-conversations/` | 逐对话问答及脱敏请求/响应快照 |
| `webview2/` | WebView2 浏览器用户数据 |
| `Logs/yyyyMMdd.log` | 日常运行日志（单文件满 5 MiB 自动归档） |
| `Logs/ai-audit-yyyyMMdd.log` | AI 请求审计日志（写入失败则阻止发送；删除对话不删审计） |

仓储统一采用临时文件替换写入（`AtomicFile`）。配置文件仅在明确不存在时初始化为空，I/O 或 JSON 解析异常直接保留原文件并上抛。

### 日志与敏感数据

`DataSourceExecutionService` 与 `SQL_LOG` 会记录执行的 SQL 正文与哈希，`FileLogger` 仅对已知凭据字段做脱敏，无法过滤 SQL 字面量中的业务数据。分享日志或工作簿前请检查脱敏，安全边界见 [DEPLOYMENT](DEPLOYMENT.md#安全要求)。
