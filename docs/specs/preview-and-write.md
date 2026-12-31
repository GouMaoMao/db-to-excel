# 预览与写入规格

适用：查询预览、服务端限行、复制、导入新工作簿及 `ExcelResultWriter` / `QueryBufferService`。

## 执行范围与上限

- **语句范围**：「执行」与「执行并导入Excel」优先取选区，否则取光标所在单条语句（支持 JDBC 前置 `SET`、DuckDB 前置 `SET` 或临时 `CREATE [OR REPLACE] [TEMPORARY] SECRET` + 单条只读查询，禁止 `PERSISTENT` 密钥）。预览入口与直接导入入口发起后在行号左侧绘制 3px 系统高亮竖条标记本次执行范围。
- **Unicode 空格规范化**：所有用户 SQL 执行前，在统一执行边界将引号与注释外的 Unicode 空格分隔符（Zs）转为普通 ASCII 空格，仅修改执行副本，不改源文本、SQL 文件与快照。
- **服务端预览限行（`SqlPreviewLimit`）**：仅 `ExecutionPurpose.Preview && RowLimit > 0` 时，先校验原 SQL 只读性，再按 N+1 改写执行副本（多余 1 行用于准确判断截断，恰好 N 行不报截断）：
  - 内置 MySQL、PostgreSQL、SQLite、DuckDB 对可确认的 `SELECT`/`WITH`/集合查询添加或收紧最外层 `LIMIT`；内置 SQL Server 使用会话 `SET ROWCOUNT N+1`。
  - JDBC 仅按白名单驱动类（`OdpsDriver`、MySQL、MariaDB、PostgreSQL、SQLite、DuckDB、`SQLServerDriver`）应用对应方言 `LIMIT`/`TOP`，同时 Java 端读取最多 `N+1` 行并尝试 `setMaxRows(N+1)`。
  - 无法安全识别的语法或未知方言保持原文执行并在进度日志给出警告；改写后执行失败直接报错，不自动去掉上限重跑。
- **导出与批量上限**：「执行并导入Excel」与批量刷新使用 `ExecutionPurpose.Export` 和最大导出行数；预览导入直接写出可见缓存，不重新查询。确认截断后调用 `Cancel()` 结束剩余读取。
- **截断预览总行数统计**：结果预览区底部设有独立紧凑状态栏（显示行数、筛选命中数、列数、查询耗时（单位秒，保留两位小数）与截断状态，不随全窗状态栏被其他操作覆盖）。预览被上限截断后，底栏紧随显示可点击的 `统计总行数` 链接，点击后用原预览 SQL 快照与连接快照在后台静默执行 `COUNT(*)`（不阻塞或干扰当前预览，支持取消与失败重试）；设置项 `query.autoCountTruncatedPreview`（默认开启）可控制是否截断后自动统计。

## 预览表、元数据与表结构

- **独立预览表**：使用 `DataGridView`，浅灰表头、三行元数据（字段名、comment、灰色斜体 CLR 类型短名）。CLR 数值显示千分位与两位小数（右对齐），排序、筛选高亮（`RGB(255,243,176)`）、复制与导入均保留原始值。
- **列注释来源**：优先读取驱动真实来源（PostgreSQL 通过表 OID 与字段编号）；JDBC 无来源时仅对简单单表 `SELECT` 做保守解析，不推测复杂查询。
- **表结构结果**：固定 7 列（列名、数据类型、注释、可空、主键、外键、默认值），不截断数据行；附加约束属性读取失败时仍发布基础列结构并在进度关闭后报告警告。

## 复制、钻取与导入新工作簿

- **右键与快捷键**：支持 `Ctrl+C`（复制）、`Ctrl+Shift+C`（带三行标题复制）、`Ctrl+A`（全选可见行）；选中可见行支持触发「钻取明细(生成查询SQL)」（见 [ai-assistant](ai-assistant.md#钻取明细)）。
- **导入入口**：预览右侧「导入Excel」与右键菜单共用可见已排序缓存；执行下拉中的「执行并导入Excel」先弹窗收集选项再独立执行导出上限查询（不改变旧预览）。
- **新工作簿写入**：每次在同一 Excel/WPS 实例新建未保存工作簿并从 `A1` 写入，不覆盖原工作簿；写入前失败/取消关闭新簿并恢复原活动窗口。正常结束通过 `MessageDialog` 确认新簿名、表名与行数。
- **偏好记忆**：三个入口共享 `session.excelIncludeComments`、`session.excelIncludeDataTypes`、`session.excelSaveSql`，并在非结构 SQL 导入且有可用 AI 模型时提供「AI命名」（见 [ai-assistant](ai-assistant.md#命名建议)）。

## Excel 结果格式与 SQL 页保存

- **标题与状态色**：字段名行加粗，未截断叶绿 `RGB(92,184,124)`、截断橙 `RGB(255,184,98)`；comment/类型行浅灰 `RGB(230,230,230)`；数据区域绘灰色细网格 `RGB(128,128,128)`。批量状态圆点共用成功/截断色，待刷新 `RGB(162,162,162)`，失败 `RGB(217,57,57)`。
- **背景水印**：`ExcelResultWriter` 写入结果表时固定设置白色实底、`-30°` 斜向浅灰平铺背景水印（`db-to-excel` + `用户名  时间`，不打印不导出 PDF），设置失败仅记警告日志不阻断写入。
- **保存 SQL 到新簿**：勾选保存时写入新簿 `SQL` 工作表并仅美化本次新增/更新列（`--` 开头行前加空格防误作公式）。
