# db-to-excel

嵌入 Windows Excel / WPS 表格的只读 SQL 查询与批量数据同步插件，支持多数据库、DuckDB 本地文件分析与 AI SQL 助手。

[核心能力](#核心能力) · [快速开始](#快速开始) · [DuckDB 查询本地文件](docs/DUCKDB_LOCAL_FILES.md) · [MaxCompute 配置](docs/JDBC_MAXCOMPUTE.md) · [数据安全](#数据安全与隐私边界)

![db-to-excel 首页图](docs/images/插件截图.png)

## 痛点与定位

数据分析、财务和运营日常最枯燥的重复劳动：打开 DBeaver / Navicat → 跑 SQL → 导出结果 → 复制粘贴进 Excel。一旦底稿涉及多张 Sheet 定期更新，手工搬运不仅耗时，还极易遗漏或贴错列。

```mermaid
flowchart LR
    subgraph SRC["多源数据"]
        direction TB
        s1["关系型数据库<br/>SQL Server / MySQL / PG / SQLite"]
        s2["本地文件引擎<br/>DuckDB（Parquet / Excel / CSV）"]
        s3["JDBC 通用连接<br/>阿里云 MaxCompute 等数仓"]
    end

    subgraph PLUGIN["db-to-excel 插件（内嵌 Excel / WPS）"]
        direction TB
        p1["AI SQL 助手<br/>自然语言 + Skill 生成只读 SQL"]
        p2["SQL 编辑与预览<br/>补全 · 预览 · 对比 · 钻取明细"]
        p3["SQL 页批量刷新<br/>多表一键同步 · 审计日志"]
        p1 -.->|"生成 / 对比"| p2
    end

    subgraph EXCEL["原生 Excel / WPS 生态（无需重构）"]
        direction TB
        e1["数据底表 Sheet<br/>自动覆盖更新 · 保留原格式"]
        e2["公式 · 透视表 · 图表 · 看板<br/>随底表刷新自动联动"]
        e1 --> e2
    end

    SRC -->|"只读查询"| PLUGIN
    PLUGIN -->|"直接写入工作表"| EXCEL

    classDef srcBox fill:#F8FAFC,stroke:#94A3B8,stroke-width:1.5px,color:#1E293B
    classDef plugBox fill:#FFFFFF,stroke:#1296DB,stroke-width:1.5px,color:#0C4A6E
    classDef excelBox fill:#FFFFFF,stroke:#16A34A,stroke-width:1.5px,color:#14532D
    class s1,s2,s3 srcBox
    class p1,p2,p3 plugBox
    class e1,e2 excelBox

    style SRC fill:#F1F5F9,stroke:#CBD5E1,stroke-width:1px,color:#334155
    style PLUGIN fill:#E0F2FE,stroke:#1296DB,stroke-width:2px,color:#0369A1
    style EXCEL fill:#ECFDF5,stroke:#22C55E,stroke-width:1.5px,color:#15803D
```

**db-to-excel** 只负责「数据源 → 工作表」的只读同步，完全保留原有的 Excel 生态——公式、透视表、图表、经营看板无需重构；同时内置 AI SQL 助手，使用自然语言描述业务需求即可生成只读 SQL。

### 核心能力

| 能力模块 | 主要特性 |
| --- | --- |
| 多源连接与本地文件分析 | 内置 SQL Server、MySQL、PostgreSQL、SQLite、DuckDB（直查本地 Excel / Parquet / CSV），以及支持任意厂商驱动的 JDBC 通用连接 |
| 批量刷新与审计 | 在 `SQL` 工作表中按列管理任务，支持串/并行批量同步、单列或批量设置写入选项、一键美化 SQL 页，并自动维护 `SQL_LOG` 刷新日志 |
| 交互查询与高效编辑 | 多页签高亮、字段与注释智能补全（支持多选插入）、SQL 格式化、一键统计行数、预览筛选排序、导入新工作簿、双击查数与看表结构 |
| AI SQL 助手 | 支持 OpenAI 兼容 / Claude / Gemini、Skill 业务知识库、思考强度调节、SQL 双栏对比替换、右键「钻取明细」与保存/导表「AI 命名」 |


## 快速开始

### 1. 安装插件

1. 先关闭并退出 Excel 和 WPS。
2. 下载并运行安装包 `db-to-excel.exe`（国内推荐 Gitee）：
   - GitHub：[db-to-excel.exe](https://github.com/GouMaoMao/db-to-excel/releases/latest/download/db-to-excel.exe)
   - Gitee：打开 [Releases](https://gitee.com/GouMaoMao/db-to-excel/releases) 下载 `db-to-excel.exe`
3. 打开 Excel 或 WPS，菜单栏出现「**db-to-excel**」选项卡即表示安装成功。

> 安装包当前未购买数字签名，浏览器或 Windows 可能提示未知发布者；确认来源为官方仓库后可选择「保留 → 仍然保留 → 仍要运行」。后续有新版本时，可在「设置 → 关于」或退出提醒弹窗中前往浏览器下载。
>
> 如果 WPS 菜单栏未出现「db-to-excel」，请在加载项设置中信任加载项：
>
> ![WPS 信任加载项](docs/images/wps_信任加载项.png)

### 2. 新建连接

插件支持三类数据源接入方式，按需选择：

| 接入方式 | 支持数据源 / 场景 | 前置条件 | 专题文档 |
| --- | --- | --- | --- |
| 内置关系型数据库 | SQL Server、MySQL、PostgreSQL、SQLite | 开箱即用，无需额外驱动 | 按下方通用步骤配置 |
| 内置本地文件引擎 | DuckDB（直查本地 `.parquet` / `.xlsx` / `.csv`） | 仅支持 64 位 Excel / WPS，无需单独安装 DuckDB | [DuckDB 查询本地文件指南](docs/DUCKDB_LOCAL_FILES.md) |
| 通用连接（JDBC） | 阿里云 MaxCompute 等数仓与小众数据库 | 本机 JDK 8+ 及厂商 `.jar` 驱动 | [阿里云 MaxCompute JDBC 连接配置](docs/JDBC_MAXCOMPUTE.md) |

**通用建连步骤**：打开「**db-to-excel → 设置 → 数据库连接 → 新建**」→ 选择数据源类型 → 填写连接参数 → 点击「**测试连接**」通过后「**保存**」。JDBC 用户需先在「设置 → JDBC 环境」检测或指定本机 `java.exe`。

### 3. 批量刷新（多 SQL 批量拉取数据）

#### 3.1 准备 `SQL` 工作表

- 在工作簿里准备一张名为 `SQL` 的工作表，一列对应一个独立查询任务。
- 第 1 行填写目标输出工作表名称（可按需在 `//` 后附加参数）。
- 从第 2 行开始编写完整 SQL 查询语句。

> 效果：每一列的 SQL 执行完成后，结果自动写入对应的目标工作表。SQL 代码随工作簿一起保存和复用，适合定期更新的底稿或报表。
>
> ![SQL 页示例](docs/images/SQL页.png)

#### 3.2 执行批量刷新

打开功能区「**批量刷新**」，在左侧连接树将已保存的连接设为当前连接，勾选要更新的任务列，点击「**批量刷新**」即可。

- 支持按列或使用「批量设置」统一调整：附带注释、附带数据类型、起始单元格、清空多余列。
- 点击「美化格式」可一键美化已勾选任务的 SQL 列；每次批量刷新都会自动在隐藏的 `SQL_LOG` 工作表中记录耗时、行数与 SQL 快照。

![批量刷新操作演示](docs/images/批量刷新_6.gif)

### 4. 单次查询与预览

- 点击顶部功能区「**SQL 编辑**」打开查询窗；在左侧连接树可展开库表，双击对象直接「查看数据」，右键可「查看表结构」。
- 编辑器支持语法高亮、`SELECT` 子句复选框多选字段补全（可自动附带注释）、SQL 格式化与「行数统计（生成查询SQL）」。
- 点击「**执行**」可先预览结果（支持筛选、排序与复制），再点击「**导入Excel**」写入新工作簿（可选同时保存 SQL 任务列）；也可在执行下拉中选择「**执行并导入Excel**」直接导出。
- 查询文件可保存复用；在查询窗加入自己的 SQL 文件夹后，文件保留在所选位置，不统一搬到插件数据目录。

![SQL 查询操作演示](docs/images/SQL查询.gif)

### 5. AI 助手（自然语言生成 SQL）

#### 5.1 配置模型

- 菜单：「**db-to-excel → 设置 → AI 模型 → 新增模型**」。
- 填写显示名称、API 协议（支持 OpenAI 兼容、Claude、Gemini）、接口地址与密钥。
- 点击「**检测模型**」，插件会读取型号清单并逐项发起真实基础聊天请求（可能产生费用）。
- 勾选检测通过的型号后保存，即可在 AI 对话栏手动选择具体型号。

#### 5.2 配置 Skill 知识库（强烈推荐）

- 菜单：「**db-to-excel → 设置 → AI Skill**」，导入已写好的文本或 Markdown 文件（页面支持预览与删除，不在此直接编辑）。

> AI 不会自动读取库表目录或字段结构；未提供充分上下文时，生成的 SQL 可能引用不存在的字段。建议由熟悉业务的数分人员维护 Skill，录入表结构、字段含义、统计口径与常用筛选条件。

#### 5.3 生成、对比与钻取

- 打开「SQL 编辑」，点击工具栏最右侧的「**AI**」按钮展开对话栏。
- 选择具体模型型号、思考强度（自动 / 低 / 中 / 高）与所需 Skill（支持多选）。
- 默认附带当前查询页签的 SQL 全文（不想发送时可点页签引用上的「×」移除）；输入 `@` 可附加已保存查询、文本文件或当前预览。回车发送，`Shift+Enter` 换行。
- AI 输出 SQL 代码块后，可直接**复制**，或点击「**对比**」在双栏对比窗中查看差异并一键「**替换当前页签**」（支持 `Ctrl+Z` 一步撤销）。
- 此外还支持右键「**钻取明细（生成查询SQL）**」（在结果预览或 Excel 工作表中选中汇总行直接生成明细查询）和保存/导入弹窗内的「**AI 命名**」（一键生成 3 个规范名称）。

![AI 生成 SQL](docs/images/ai_sql.png)

## 数据安全与隐私边界

- **只读查询**：插件内置只读校验，不执行写入或删改操作（仍建议配合数据库只读账号使用）。
- **AI 只生成、不自动执行**：AI 助手仅返回文字与 SQL，不会自动跑 SQL 或改本地文件。
- **发送范围透明可控**：默认只发你的提问、所选 Skill、历史对话、数据库类型以及当前页签 SQL（可点「×」移除），**不会自动发送数据库地址、账号密码、库表结构或查询结果**；仅在你主动 `@` 引用预览/文件，或右键「钻取明细」时才附带少量选中内容。
- **随时核对记录**：每条对话都支持点击「查看请求详情」「查看响应详情」，随时核对实际发给了模型什么内容。
- **纯本地存储、零上传**：插件不收集任何用户信息，配置与日志全部保存在本机（可在「设置 → 本地保存路径」查看；AI 密钥加密存储，数据库连接密码本地明文保存，分享本地文件前请注意脱敏）。

## 运行环境与文档

- **运行环境**：Windows 电脑，Microsoft Excel 桌面版或 WPS 表格（使用 DuckDB 需 64 位版本）。
- **相关文档**：
  - [DuckDB 查询本地 Excel / Parquet 指南](docs/DUCKDB_LOCAL_FILES.md)
  - [阿里云 MaxCompute JDBC 连接配置](docs/JDBC_MAXCOMPUTE.md)
  - [架构说明](docs/ARCHITECTURE.md)
  - [第三方软件声明](THIRD_PARTY_NOTICES.md)
