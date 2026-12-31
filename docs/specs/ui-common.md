# 窗体与界面通用规格

适用：`UI/` 下的窗体、设置页、共享控件与连接树。其他功能规格引用本文的测量、主题、提示、进度与资源契约。

## DPI、布局与资源所有权

- **DPI 与测量**：Form 使用 `AutoScaleMode.None`，逻辑尺寸按宿主实际 DPI 换算一次（已保存的正常像素尺寸不重复放大）；字体不乘 DPI，区域标题与控件按最终字体及 `PreferredSize` 测量。`SettingsPage` 由自身处理字体缩放。
- **线程与 COM**：控件创建、布局、提示窗与 Excel COM 操作留在宿主 UI 线程；后台仅处理纯数据。COM 仅释放本组件自行取得的引用，不强制分离共享 RCW。
- **资源所有权**：创建者负责释放自有字体、图像、提示与事件订阅；注入服务和进程级缓存图像（`DatabaseTreeImageCatalog`、`OpeningBannerForm`）只借用，调用方按需获取副本并自行释放。
- **Ribbon 生命周期**：加载项持有 Ribbon，重复 `OnLoad` 不重复订阅，卸载时先退订通知并清理 COM 引用。
- **工作表右键菜单**：Excel 与 WPS 统一由 `WorksheetContextMenuHost` 用 `CommandBars` 临时控件维护（`Cell`、`Row`、`List Range Popup` 的全部同名命令栏，Excel 置顶、WPS 置底），不使用 Ribbon XML。菜单项在 `ThisAddIn.ContextMenu.cs` 的 `CreateContextMenuItems` 注册并按顺序显示，新增功能只改该文件；`Key` 须唯一、字母开头且仅含字母数字，用于生成 Tag。每次右键弹出前补齐菜单并刷新启用态，点击异常统一报告，卸载时移除控件；图标设置失败时只显示文字。

## 外观与共享控件

- **主题与字体**：视觉令牌和文案集中在 `AppPresentation`。界面字体 `Microsoft YaHei UI`，进度日志 `Consolas`，代码与 SQL 页 `Cascadia Code Light 9`。主色 `#1296DB`（`PrimaryBackColor`），辅以 `SoftBorderColor`、`InputBorderColor`/`InputFocusBorderColor`、`SelectionBackColor`、两档工作区灰底（`WorkspaceBackColor`、`WorkspaceAccentColor`）及高对比度系统色回退。
- **窗体与输入控件**：功能窗体继承 `AppForm`，使用 `SectionHeader` 标题与 `ActionButton` 圆角扁平按钮（每个区域至多一个主色主操作）；标准弹窗使用 `DialogActionBar` 贴底全宽大按钮。单行文本框由 `InputFrame` 包装，`LightBorder` 提供 1px 外框；`CloseMark` 统一处理页签与芯片的关闭交互；`SimpleTable` 供连接管理与本地保存路径共用；`RecentHistoryList` 供 SQL/AI 无页签首页共用（最多显示最近 10 条）。

## 提示、进度与轻反馈

- **统一提示窗（`MessageDialog`）**：替代系统 `MessageBox`。支持 `DetailText`（等宽日志+复制）、`Table`（可跨行拖选的只读明细）或 `CheckItems` 三选一明细；多行正文自动分层主次字号。
- **异常边界**：非进度路径使用 `MessageDialog.Error` 保留异常类型、消息、堆栈与 `InnerException`；模态进度失败态在原进度日志下追加 `【服务端返回报错信息】` 与 `【C#调用堆栈信息】` 及「复制」按钮，不再重复弹窗。仅清理/取消/释放路径可吞异常并附注释。预期输入校验在窗体底部状态行提示并聚焦字段。
- **配置错误边界**：读取配置仅在文件明确不存在时采用初始值；权限、I/O 或 JSON 结构错误保留原文件并上抛，允许修复后重试。
- **进度窗（`OperationProgressForm`）**：任务成功或取消自动关闭，失败保留并适度增高，所有已上报日志行均显示。
- **非阻塞轻反馈（`WorkspaceNoticePopup`）**：用于低打扰成功提示，停靠目标区顶部居中，显示 0.6s 后 0.4s 淡出，可浮于代码画布与 WebView2 上方且不抢焦点。

## 窗口状态与打开

- **定位与尺寸记忆**：顶层窗体从隐藏变为显示时，按当时鼠标所在屏幕 `WorkingArea` 居中并限位（支持负坐标），已可见窗体只激活不重居中。`session.formBounds` 仅记录 SQL 编辑、批量刷新、设置中心的宽高与最大化状态，弹窗与详情窗不记忆尺寸；分栏比例仅在用户拖动时持久化。
- **前置校验与首开横幅**：打开 SQL 编辑或批量刷新前校验是否已有连接方案（批量刷新另须有 `SQL` 工作表）。Ribbon 四入口各自在当前会话首次实际打开时显示非激活 `OpeningBannerForm`（`Resources/banner_opening.png`），主窗首帧呈现后立即关闭。

## 连接管理与连接树

- **连接列表**：设置页展示名称、类型与操作（编辑/复制/删除），链接独立命中，管理操作即时生效。
- **右键菜单与默认库**：连接根支持设为当前、编辑、新建、删除、复制名称/完整路径与刷新；表/视图支持查看数据、查看表结构、复制名称/完整路径。设为当前或刷新连接根时打开数据源验证（SQLite/DuckDB 须实际打开数据源，DuckDB 路径留空时打开 `:memory:` 返回 `memory`），默认库依次取匹配方案库名、连接默认库、唯一库、方案库名。
- **缓存与展开恢复**：`DatabaseTreeCatalogCache`（`database-tree-cache.json`）按非凭据参数指纹持久化库与架构列表，表和视图列表仅缓存在进程内内存中。查询窗新建或常驻重开时按 `session.queryConnectionTreeExpanded` 仅从缓存同步恢复，不主动连库；用户展开未命中节点时按需加载。批量刷新窗按 `session.refreshConnectionTreeExpanded` 恢复。分组未加载时不显示数量，加载后显示 `表 (N)` / `视图 (N)`。

## 连接编辑

- 下拉框左侧自绘 16px 数据源图标；顶部只读步骤条按数据源展示进度（JDBC 在填写参数前包含「配置 JDBC 环境」）。
- JDBC 选中时检测本机 Java，未就绪时禁用参数编辑、测试与保存，并提供「配置 JDBC 环境…」跳转（跳转前确认放弃草稿并关闭当前编辑窗）。
- 仅本次测试连接成功后启用「保存」；字段说明集中在悬浮提示。

## 设置中心

### 入口与布局

- Ribbon「设置」组纵向排列「设置」与「版本」两个标准按钮；业务快捷入口通过 `ShowSettings` 传入 owner、目标页面及可选定位字段。
- 左侧导航共七项：数据库连接、JDBC环境、参数设置、分隔、AI 模型、AI Skill、分隔、本地保存路径、关于（吸底）。选中项绘制浅蓝胶囊与左侧主色竖标。
- 无底部关闭栏，由右上角 `×` 与 `Esc` 触发未保存草稿确认。各页首次访问创建并缓存，独立保存；操作忙碌期间禁止切页与关闭。

### 各设置页契约

- **参数设置（`SettingsParametersPage`）**：按注册表分四卡（查询执行与预览、Excel 结果写入、SQL Sheet 批量执行、常规与更新），参数名右侧带 `icon_question.png` 悬浮提示。`SetMany` 写盘失败时回滚内存且不通知。
- **本地保存路径（`LocalDataPage`）**：只读展示各类数据文件与目录的实际本机路径，支持复制路径或定位到已存在位置，不自动创建缺失目录。
- **JDBC 环境（`JdbcEnvironmentPage`）**：仅检测或指定本机 `java.exe`，首次显示后台快速检查，保存后持久化；驱动 jar 仍在连接方案中配置。

### 关于与版本

- `AboutSettingsPage` 展示版本与更新、本机环境（OS、Office、WPS 安装探测）与开源仓库链接。
- Ribbon 启动后每会话异步查询一次 GitHub/Gitee 最新 Release，存在更高版本时按钮显示「版本 x.y.z（有新版）」。新版有官方附件时仅提供「浏览器下载」按钮，校验官方仓库 HTTPS 地址后调用系统浏览器打开。
- **退出时新版本主动提醒**：`ReleaseUpdateMonitor` 同步解析 Release 正文；宿主卸载且 `update.promptOnExit` 开启、目标版本未跳过（`session.skippedUpdateVersion`）时，由 `ReleaseUpdatePromptService` 弹窗提示更新说明，提供「前往下载」「跳过此版本」「稍后提醒」。
