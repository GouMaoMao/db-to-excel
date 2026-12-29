# DB2Sheet 架构说明

## 技术基础

Windows Excel / WPS 插件，使用 VSTO、Windows Forms、Office Interop、.NET Framework 4.7.2 和 C# 7.3。SQL 编辑器基于纯 WinForms 虚拟化代码画布（单编辑器多文档模型）与独立托管 T-SQL 词法状态机实现，不依赖 WPF 或 AvalonEdit；AI 正文使用 WebView2。旧式 `DB2Sheet.csproj` 显式列出源码及发布依赖，构建见 [TESTING](TESTING.md)，安装与发布见 [DEPLOYMENT](DEPLOYMENT.md)。

## 模块边界

| 模块 | 职责与主要类型 |
| --- | --- |
| `Contracts/` | 数据源、流式结果、执行、设置、仓储、进度、工作簿读写与批量服务接口，隔离 UI 和具体实现 |
| `Models/` | 连接快照、请求、结果块、元数据、设置定义、批量任务及 AI 数据；执行使用 `ConnectionProfileSnapshot` 固定本次连接参数 |
| `Providers/` | SQL Server、MySQL、PostgreSQL、SQLite、DuckDB 的 ADO.NET 实现，以及进程外 JDBC 实现 |
| `Services/` | Provider/设置注册、只读校验、查询执行与缓冲、批量协调、SQL 格式化/补全、AI 请求及版本检查 |
| `Storage/` | 连接、设置、SQL 文件及 AI 数据的本地持久化 |
| `Infrastructure/` | `ApplicationPaths` 路径与 `FileLogger` 日志 |
| `Excel/` | `SqlSheetTaskReader` / `SqlSheetTaskParser` 读取 SQL 页任务，`ExcelResultWriter` 写结果，`BatchRefreshAudit` 维护 SQL_LOG |
| `UI/` | 查询、刷新和设置宿主、业务页面及共享控件；展示名称、字体与配色集中在 `AppPresentation` |
| `Prompts/` | 嵌入的 AI 提示模板；代码填充占位符，功能契约见 [AI 规格](specs/ai-assistant.md) |

UI 按功能分为 `Query/`、`BatchRefresh/`、`Settings/` 和 `Ai/`；仅服务单个功能的窗口、控件及辅助类放在对应目录。跨功能复用的窗口与对话框、控件、展示与绘制支持分别放在 `Shared/Forms/`、`Shared/Controls/` 和 `Shared/Presentation/`。命名空间与目录对应；`DB2SheetRibbon.cs` 留在 UI 根目录和 `DB2Sheet.UI` 命名空间，以保持其 COM 类型标识。这些目录表达归属，不保证现有依赖严格单向。

`ThisAddIn` 组装路径、日志、ProviderRegistry、设置与仓储、AI 助手、执行/进度/缓冲及 Excel/批量服务，并向 Ribbon 注入操作回调。启动就绪后通过 `AddInWarmupCoordinator` 分两阶段在后台与宿主 UI 空闲帧静默预热只读词法表、图标缓存及常驻查询壳层；查询窗在用户关闭时完成保存询问、草稿提交并重置会话状态后隐藏复用，仅在加载项卸载时彻底销毁，刷新窗按需创建并保持单实例；设置中心是临时模态宿主，`ShowSettings` 集中处理 owner、页面和字段定位，版本入口同样定位关于页。

启动初始化和 Ribbon 命令共用应用层错误边界，显示原异常的类型、消息、堆栈及内部原因；诊断日志不阻断报告。服务全部构造成功才标记就绪，失败清理尚未交付的 JDBC 宿主，后续操作可重试。Provider 连接测试只对预期参数校验返回失败结果，连接、网络及驱动运行错误沿被等待的任务上抛；模态进度已保留完整失败详情时，调用窗只恢复状态，不重复弹错。

### 数据源与原生依赖

- ADO.NET Provider 由 `DatabaseProviderBase` 负责连接、只读会话与命令，`DatabaseResultStream` 负责顺序分块读取、上限、取消和释放。
- `JdbcProvider` 直接实现数据源接口，不继承 ADO.NET 基类；进程外 `java.exe` 通过 `JdbcResultStream` 返回结果。用户提供 Java、完整 JDBC URL、驱动 jar 和驱动类；转接 jar 嵌入 DLL，使用时释放到本地数据目录。
- DuckDB 支持路径留空以内存模式（`:memory:`）直查本地文件，指定 `.duckdb` 文件时以 `READ_ONLY` 只读模式打开；`duckdb.dll` 随插件发布，按程序集 `CodeBase` 从原始插件目录加载。JDK 与厂商 JDBC 驱动不打包。
- 新数据源实现 `IDataSourceProvider`，通过参数元数据生成连接字段，返回 `IDataResultStream` 并在 `ThisAddIn` 注册，不让 UI 依赖具体 Reader 或响应格式。

### UI、线程与资源

`AppForm` 负责窗口骨架、首显、DPI 测量及工作区边界，`FormSizeMemory` 保存功能窗尺寸。`SettingsForm` 延迟创建并缓存 `SettingsPage`，负责导航、草稿关闭检查和忙碌协调；各页独立提交，不建设跨仓储事务。后台只准备纯数据，控件创建、布局和发布回到所属 UI 线程；`HostEnvironmentInfo` 合并后台环境读取并缓存进程内成功快照。

Excel COM 读取、写入和日志操作在宿主 UI 线程串行执行；只释放本组件取得的引用，不强制分离共享 RCW。页面拥有自建控件、字体、图像和事件订阅，注入服务和进程级图像缓存只借用（`DatabaseTreeImageCatalog` 进程级缓存图标母版并返回调用方拥有的副本）。查询窗 AI 侧栏在折叠状态下延迟装配，对话列表与页签使用 `AiConversationStore.GetSummaries()` 轻量摘要。WebView2 环境在正文或详情所属 STA 创建，不静态缓存环境 COM 对象；原生历史首页不初始化浏览器。详细布局和生命周期见 [通用规格](specs/ui-common.md)。

加载项持有 Ribbon，重复 OnLoad 不重复订阅版本状态；Shutdown 首先幂等退订并清除借用的 Ribbon COM 引用。已投递通知在释放后不刷新，活跃期刷新失败由注入的应用错误报告回调处理，不当作网络检查失败或卸载。关于页仅忽略已释放或句柄销毁竞争，活跃控件更新错误在页面通知边界报告。

## 数据流

### 交互查询

1. 查询窗从全局连接或页签绑定来源取得连接快照，生成 `DataSourceRequest`。
2. Provider 校验 SQL 与连接、配置只读会话并返回流式结果；客户端校验不能替代数据库只读账号和最小权限。
3. `QueryBufferService` 消费结果块，保留类型、列元数据及截断状态；取消贯通命令和读取器。
4. 预览绑定内存缓冲并保留对应原始 SQL 快照；按钮与右键「导入Excel」共用当前可见已排序缓存，由 `ExcelResultWriter` 写入新建、保持打开且未保存的工作簿，可同时保存预览对应的 SQL 任务列，不重新查询或另套导出上限。
5. `IOperationRunner` 协调真实阶段进度与取消，失败保留完整异常；功能边界见 [查询规格](specs/sql-query-form.md) 和 [预览与写入](specs/preview-and-write.md)。

### 批量刷新

`SqlSheetTaskReader` 扫描固定名称 `SQL` 的工作表，每列由解析器生成一个任务。刷新窗统一选择连接，任务首行参数控制该任务的输出；全局模式、并发、导出上限和超时通过说明区链接定位设置中心「参数设置」。

`BatchRefreshService` 串行或受限并行读取数据库，回到启动时的 Excel UI 上下文串行写入。`BatchRefreshAudit` 在查询前记录开始与 SQL 快照，写入后终结日志并核对程序计数的查询/写入行数；日志失败是批次级错误。任务协议、失败及取消语义见 [批量刷新](specs/batch-refresh.md)。

### AI 与版本检查

AI 助手组合用户问题、选中 Skill、可见历史问答、未移除的页签 SQL、显式引用和数据库类型；不自动发送连接地址、凭据、结果行或目录。发送前先写审计，失败则不发送。模型检测快照与用户启用集合分开，聊天仅使用已提交的通过交集；手动型号选择与请求详情契约见 [AI 规格](specs/ai-assistant.md)。

`ReleaseUpdateMonitor` 每会话检查 GitHub/Gitee Release，关于页订阅已有快照，不新增检查请求。下载按钮只用系统浏览器打开所选官方附件地址；插件不下载文件、不启动安装器，也不判断安装结果。

## Storage

应用数据默认位于 `%LocalAppData%\DB2Sheet`，由 `ApplicationPaths` 计算；设置中心「本地保存路径」展示实际位置。

| 位置 | 内容与保护 |
| --- | --- |
| `connections.json` | 数据库连接；当前连接密码为明文 |
| `settings.json` | 注册参数与 `session.*` 状态，包括用户查询根目录、窗口尺寸及选择记忆 |
| `database-tree-cache.json` | 连接树的库与架构持久化缓存，按连接非凭据参数指纹校验，不包含密码或表对象清单；读取损坏或写失败仅记警告不阻断树操作 |
| `query-drafts.json` | 最近关闭的未保存查询，最多 10 页，按页覆盖。含明文 SQL、页名、标识、关闭时间及可选来源路径和正文指纹；不含连接配置和结果，不读取旧 `session.queryRecentFiles` 历史 |
| 用户加入的文件夹 | SQL 文件留在原地，以无 BOM UTF-8 保存；根列表是 `session.querySchemeFolders`。仓储不读取 `queries.json`，也不再创建历史 `queries` 目录 |
| `jdbc-environment.json` | 已提交 Java 环境；驱动 jar 路径在连接方案中 |
| `db2sheet-jdbc-bridge.jar` | 从程序集释放的 JDBC 转接程序 |
| `ai-models.json` | 模型连接、完整逐项检测快照与启用集合；密钥为当前 Windows 用户 DPAPI 密文 |
| `ai-thinking-mappings.json` | 首次由嵌入默认配置生成的用户可编辑思考强度映射 |
| `ai-skills/` | 每份 Skill 为 `名称.md`；名称是不区分大小写的唯一标识，正文（含已有 YAML）原样保存，发送前按规则脱敏；旧 JSON 不读取 |
| `ai-conversations/` | 逐对话问答及 token/脱敏请求响应快照 |
| `webview2/` | 浏览器用户数据 |
| `Logs/yyyyMMdd.log` | 日常结构化日志；追加前若现有文件达到 5 MiB，归档为 `yyyyMMdd-HHmmssfff.log`。写入失败不打断主流程 |
| `Logs/ai-audit-yyyyMMdd.log` | AI 请求审计；写失败阻止发送，删除对话不删除审计 |

各文件仓储使用临时文件/替换写入；通用设置、连接方案和 JDBC 环境共用 `AtomicFile` 执行替换写入，文件格式由各仓储维护。只有文件明确不存在才能采用初始空配置；权限、I/O、损坏 JSON、null 根或缺必需集合均保留源文件并上抛，不自动备份改名、清空或恢复。真正可选字段、未知设置键和单项无效设置采用注册默认值的契约不变。对话列表先完整读取再提交内存，任一文件失败不遗漏该记录或发布半加载列表，修复后可重试。

JDBC 环境接口直接读写 Java 路径字符串；`JsonSettingsStore.Set` / `SetMany` 各自校验并共用提交逻辑，写盘失败恢复内存且不发通知。AI 模型、Skill 保存/删除与对话修改先落盘再发布状态；提交后的同步订阅者异常不代表写盘失败，本轮不引入跨仓储事务或通知隔离框架。Skill 目录不因读取失败改名或删除源文件。

### 日志与敏感数据

`DataSourceExecutionService` 的查询启动/启动失败日志包含 SQL 正文与 `queryHash`，后续日志另记行数、块数、目标表及耗时。`FileLogger` 对密码、令牌、授权和连接串类键及部分键值片段脱敏，但这不是任意 SQL 字面量的通用隐私过滤；SQL 本身和异常仍可能含业务敏感信息。工作簿 SQL_LOG 也保存 SQL 快照及完整原文 SHA-256。分享日志、工作簿或本地数据前须检查并脱敏；凭据保护与部署边界见 [DEPLOYMENT](DEPLOYMENT.md#安全要求)。
