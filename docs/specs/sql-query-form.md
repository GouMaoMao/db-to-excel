# SQL 编辑窗体规格

入口：`UI/Query/QueryEditorForm.cs`（及其 `Layout` / `Files` / `Execution` / `Preview` / `Completion` 分部类）、`SqlEditorControl.cs`、`SqlEditorDocument.cs`、`SqlCodeView.cs`、`SqlCompletionPopup.cs`、`SqlSyntax.cs`、`Services/SqlText/QuerySchemeNote.cs`。

共享 DPI、主题、提示与资源契约见 [ui-common](ui-common.md)；执行上限与导入见 [preview-and-write](preview-and-write.md)；AI 对话见 [ai-assistant](ai-assistant.md)。

## 工作区与页签

- **三栏布局**：左侧「数据库连接」与「SQL 文件」（比例 `session.workspaceSplitRatio`），右侧编辑器与结果预览（上下比例 `session.queryResultSplitRatio`），最右可展开 AI 栏。顶栏最左端左栏开关按钮（`Ctrl+B`）同步收起/展开左栏（状态存 `session.querySidebarVisible`）；左栏收起时窗口标题与按钮提示同步显示当前连接与库。
- **无页签首页**：显示「SQL编辑器（仅限只读查询）」与最近查询首页。
- **单编辑器多文档**：全窗共用一个 `SqlEditorControl` 视图，切页时切换内存 `SqlEditorDocument`。已保存页签带 `.sql`，未保存修改末尾加 `*`。关闭有修改页签或关闭整窗时逐页询问保存；常驻壳层模式下关闭窗口后重置会话状态并隐藏复用，卸载时销毁。

## 命令与快捷键

- 工具栏按钮顺序：「新建查询」（`Ctrl+N`）、「执行」（`Ctrl+Enter`）+ 下拉（「执行并导入Excel」）、「格式化 SQL」（`Ctrl+Shift+F`）+ 下拉（「格式化SQL（紧凑型）」）、「保存SQL」（`Ctrl+S`），右侧为「更多 ▾」（`Ctrl+F` 查找、`Ctrl+H` 替换、`Ctrl+/` 注释、`Ctrl+Shift+R` 行数统计）与「AI」按钮。
- 窗体 `ProcessCmdKey` 统一分发上述 9 组快捷键（含 `Ctrl+B`）；AI 栏、树或筛选框聚焦时不拦截编辑器专属键。
- **选区联动**：有非空选区时，「执行」变为「执行已选择的」，「格式化 SQL」与下拉分别切换为「按逗号展开为多行」与「折叠为1行」。
- **行数统计（`SqlRowCountGenerator`）**：剥离方案说明、外提 JDBC 前置 `SET` 与顶层 CTE、保守移除最外层纯尾部 `ORDER BY`（保留带 `LIMIT`/`TOP` 及窗口/子查询排序），生成 `select count(*) as total_count from (...) t` 并新建未保存 `行数统计_<原页名>` 页签（继承连接绑定）。
- **格式化引擎（`SqlFormattingService`）**：纯托管多方言无损词法排版，2 空格缩进、上下文安全关键字大写（保留 `.` 后成员名、别名、函数名及常见非保留列名原大小写），完整保留字符串、注释、模板变量（如 `${bizdate}`）与引号标识符。选区「折叠为1行」保留含真实 `--` 单行注释的独立行。
- **参数入口**：行数说明中「预览最大行数」「导入Excel最大行数」「查询超时」三个数值可点击定位到设置中心对应字段。

## 编辑与查找替换

- `SqlCodeView` 使用纯蓝色常规字重关键字、行号、可折叠跨行圆括号与 `/* */` 块注释。
- 每个普通页独立持有折叠式查找/替换栏（`Ctrl+F` / `Ctrl+H`、`F3` / `Shift+F3` 跳转），支持区分大小写与全字匹配，不支持正则；「全部替换」支持单步撤销。

## SQL 补全

- **非激活弹窗（`SqlCompletionPopup`）**：不抢编辑器焦点，在输入注释、字符串或中文组字期间不弹出。
- **子句模式**：仅在顶层 `SELECT` 投影子句中显示左侧复选框与底部操作栏（「全选/取消全选」、「附带注释」开关 `session.completionIncludeComments`、「插入已选」），支持多选批量写入并按 `col, -- 注释` 附带压平后的字段注释；其他子句及括号内为轻量单项补全。
- **匹配与缓存**：关键字取自 `SqlSyntax`；库、架构、表、视图与列通过 `IDatabaseMetadataProvider` 按当前语句涉及的表按需加载并缓存，连接树刷新时同步失效。
- **状态提示**：补全框底部仅在加载中、失败或缺少连接/库时显示单行提示。

## 文件树与最近查询

- **SQL 文件树**：支持多个用户文件夹（`session.querySchemeFolders`），展开状态存 `session.querySchemeExpanded`。支持 DBeaver / DataGrip / Navicat 历史目录扫描导入，以及按名称/文件名的递归筛选。
- **保存与方案说明**：保存文件使用无 BOM UTF-8 并在文件头写入或更新六行方案说明（方案、连接、创建人、创建时间、修改人、修改时间）。判断空 SQL 与提取 AI 摘要时自动剥离该说明块。重命名不覆盖未保存正文；存在可用 AI 模型时保存与重命名弹窗支持「AI命名」（见 [ai-assistant](ai-assistant.md#命名建议)）。
- **最近查询（`query-drafts.json`）**：仅在正常关闭非空且未保存的 SQL 页签时写入快照，最多保留最近 10 页；保存成功或撤销回基线后移除。

## 准备、发布与轻反馈

- 空白「新建查询」在 UI 线程瞬时创建；文件打开与对象读取使用 `OperationProgressForm` 进度窗，由窗体 `BeginInvoke` 调度回 UI 线程发布。
- 新建页签、保存、重命名、格式化、切换连接等低打扰成功操作统一使用 `WorkspaceNoticePopup` 提示。

## 连接与对象操作

- **当前连接与懒加载**：`session.activeConnectionId` 记住当前连接；查询窗新开或常驻重开时只从缓存同步恢复展开分支，不主动连库。
- **查看数据与来源绑定**：双击或右键「查看数据」按对象列生成小写 `SELECT`（SQL Server 用 `top 100`，其余用 `limit 100`）并附带列注释，新建页签并在本窗会话内绑定该数据源快照（不影响其他页或全局连接）。
- **复制名称与路径**：「复制名称」取原名；「复制完整路径」按各数据源规则逐段引用（PostgreSQL/SQLite/DuckDB 为架构.对象，MySQL 为库.对象，SQL Server 为库.架构.对象，JDBC 使用目录返回的限定能力）。
- **表结构页**：右键「查看表结构」在共用预览表中只读展示 7 列结构元数据（列名、数据类型、注释、可空、主键、外键、默认值），折叠代码区并禁用编辑类命令。
