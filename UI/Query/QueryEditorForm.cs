using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Excel;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using ExcelInterop = Microsoft.Office.Interop.Excel;
using DB2Sheet.UI.Ai;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>提供 SQL 方案编辑、只读查询预览以及结果写入 Excel 的主界面。</summary>
    /// <remarks>
    /// 每个页签是一份查询：SQL、方案名称和上次预览结果都留在该页。预览表格只有一份，切换页签时重画当前页的结果。
    /// 用户输入包括连接方案、SQL 和方案名称。导入时另问目标工作表，并可把预览 SQL 快照写入 SQL 页。
    /// 预览标题和右键入口将可见已排序缓存导入新建未保存工作簿，不重新查询、不修改原工作簿。
    /// 输出副作用包括保存 SQL 文件、未保存查询快照和创建工作簿。无页签时显示历史首页，移除记录不删除文件。
    /// 页签在界面线程上增减，不访问 Excel。
    /// 第一次显示保持透明，分栏按最终尺寸摆完后再画出来。
    /// </remarks>
    public sealed partial class QueryEditorForm : AppForm
    {
        // 服务与宿主引用：构造时注入，Excel 引用仅在宿主 UI 线程使用。
        private readonly IQueryProfileRepository _queries;
        private readonly IConnectionProfileRepository _connections;
        private readonly IProviderRegistry _providers;
        private readonly IDataSourceExecutionService _executionService;
        private readonly IQueryBufferService _queryBuffer;
        private readonly IExcelResultWriter _writer;
        private readonly ISqlSheetTaskReader _taskReader;
        private readonly IOperationRunner _operationRunner;
        private readonly ISettingsStore _settings;
        private readonly IJdbcEnvironmentStore _jdbcEnvironment;
        private readonly Action<IWin32Window, string> _openSettings;
        private ExcelInterop.Workbook _workbook;
        private bool _residentShellEnabled;
        private bool _forceShutdownClose;
        private bool _suppressNextActivatedAiReload;
        // 文件树、编辑页签及共享预览控件。
        private readonly DatabaseConnectionTree _connectionTree;
        private readonly SqlCompletionCatalog _completionCatalog = new SqlCompletionCatalog();
        private string _backgroundKey = string.Empty;
        private readonly SqlSchemeTree _schemeTree;
        private readonly Panel _schemeHost;
        private readonly FilterBox _schemeFilter;
        private FilterBox _previewFilter;
        private int[] _previewVisibleNumbers = new int[0];
        private string _previewKeyword = string.Empty;
        private readonly Panel _schemeEmpty;
        private readonly Button _schemeNewButton;
        private readonly Button _schemeImportButton;
        private readonly ISqlFormattingService _formatting;
        private readonly TabControl _queryTabs;
        private readonly ImageList _queryTabIcons;
        private readonly Panel _editorSurface;
        private readonly SqlEditorControl _sharedEditor;
        private readonly RecentHistoryList _queryHistory;
        private readonly QueryHistoryStore _recentQueries;
        private readonly WorkspaceNoticePopup _workspaceNotice = new WorkspaceNoticePopup();
        private long _editSequence;
        private Panel _queryTabBar;
        private Panel _sqlHomeHeader;
        private Panel _sqlTopFrame;
        private readonly DataGridView _preview;
        private readonly ToolTip _profileTip = new ToolTip();
        private readonly LinkLabel _sqlLimitHint;
        private readonly Font _sqlLimitHintFont;
        private readonly Action<IWin32Window, string> _openSetting;
        private readonly ToolStripStatusLabel _status;
        private readonly ToolStripStatusLabel _rowCountLink;
        // 工作区分栏与窗体拥有的绘制资源。
        private readonly SplitContainer _workspace;
        private readonly SplitContainer _leftSplit;
        private readonly SplitContainer _resultsSplit;
        private readonly List<Image> _actionIcons = new List<Image>();
        private readonly Font _commandFont;
        private readonly Font _previewFont;
        private readonly Font _previewHeaderFont;
        // 命令按钮、下拉项和菜单状态。
        private readonly ContextMenuStrip _formatPopup;
        private readonly ToolStripMenuItem _formatCompactPopupItem;
        /// <summary>窗体拥有的直接导入菜单；关闭窗体时释放。</summary>
        private readonly ContextMenuStrip _executePopup;
        private readonly ToolStripMenuItem _executeImportPopupItem;
        private readonly ContextMenuStrip _morePopup;
        private readonly ToolStripMenuItem _moreFindItem;
        private readonly ToolStripMenuItem _moreReplaceItem;
        private readonly ToolStripMenuItem _moreCommentItem;
        private readonly ToolStripMenuItem _moreRowCountItem;
        private Button _executeArrow;
        private Button _executeButton;
        private Button _formatButton;
        private Button _formatArrow;
        private Button _importPreviewButton;
        private Button _saveButton;
        private Button _moreButton;
        private Button _aiButton;
        /// <summary>页签条最左端的左栏开关；首页、SQL 页和结构页都可见。</summary>
        private TabActionButton _sidebarButton;
        private Image _sidebarIcon;
        private string _sidebarIconFile;
        private Color _sidebarIconColor;
        private readonly ContextMenuStrip _schemeBlankMenu;
        private readonly ContextMenuStrip _schemeFolderMenu;
        private readonly ContextMenuStrip _schemeFileMenu;
        private readonly ToolStripMenuItem _schemeRemoveItem;
        private readonly ContextMenuStrip _queryTabMenu;
        private readonly ContextMenuStrip _previewMenu;
        private ToolStripMenuItem _previewCopyItem;
        private ToolStripMenuItem _previewCopyHeadersItem;
        private ToolStripMenuItem _previewImportItem;
        private ToolStripSeparator _previewDrillDownSeparator;
        private ToolStripMenuItem _previewDrillDownItem;
        private ToolStripMenuItem _previewCopyTitleItem;
        private int _previewHeaderColumn = -1;
        private bool _previewMenuFromMouse;
        private bool _previewMenuHeader;
        private bool _suppressPreviewMenu;
        private readonly ToolStripMenuItem _tabSaveMenuItem;
        private readonly ToolStripMenuItem _tabRenameMenuItem;
        private readonly Font _previewHeaderTypeFont;
        // 页签、分栏与 AI 面板的 UI 线程生命周期状态。
        private bool _adjustingTabs;
        private bool _closePromptActive;
        private bool _resourcesDisposed;
        private bool _applyingWorkspaceSplit;
        private bool _userDraggingWorkspaceSplit;
        private bool _applyingResultSplit;
        private bool _userDraggingResultSplit;
        private readonly AiAssistant _assistant;
        private AiChatControl _aiChat;
        private readonly SplitContainer _editorSplit;
        private bool _applyingAiSplit;
        private bool _userDraggingAiSplit;
        private bool _adjustingAiFrame;
        private int _toggleChatWidth = -1;
        /// <summary>收起左栏时的像素宽度，供展开恢复；收起期间窗口缩放后作废，改按已存比例。</summary>
        private int _sidebarWidth = -1;

        /// <summary>创建 SQL 编辑窗体。</summary>
        /// <param name="queries">查询方案仓储。</param>
        /// <param name="connections">连接方案仓储。</param>
        /// <param name="providers">数据源提供程序注册表。</param>
        /// <param name="executionService">查询执行和连接测试服务。</param>
        /// <param name="queryBuffer">用于预览和写入前缓冲查询结果。</param>
        /// <param name="writer">Excel 结果写入器。</param>
        /// <param name="taskReader">SQL 页读写器。勾选写入 SQL 时用来追加或更新任务列。</param>
        /// <param name="operationRunner">进度窗体运行器。</param>
        /// <param name="settings">查询行数、超时和分块大小设置。</param>
        /// <param name="workbook">当前操作的 Excel 工作簿。</param>
        /// <param name="jdbcEnvironment">本机 Java 路径，传给连接树里的编辑窗。</param>
        /// <param name="assistant">AI 提问、模型、Skill 和审计。不执行 SQL。</param>
        /// <param name="openSettings">以当前窗为所有者导航统一设置中心；连接编辑退出后定位 JDBC 环境，AI 定位模型或 Skill。</param>
        /// <param name="openSetting">打开参数设置并聚焦到指定键。为空时说明里的数值不可点。</param>
        /// <param name="history">当前用户的查询快照仓储，未指定时使用默认本地目录。</param>
        /// <param name="treeCatalogCache">共享的连接树目录缓存；为空时仅在当前树实例内存缓存。</param>
        public QueryEditorForm(
            IQueryProfileRepository queries,
            IConnectionProfileRepository connections,
            IProviderRegistry providers,
            IDataSourceExecutionService executionService,
            IQueryBufferService queryBuffer,
            IExcelResultWriter writer,
            ISqlSheetTaskReader taskReader,
            IOperationRunner operationRunner,
            ISettingsStore settings,
            ExcelInterop.Workbook workbook,
            IJdbcEnvironmentStore jdbcEnvironment,
            AiAssistant assistant,
            Action<IWin32Window, string> openSettings = null,
            Action<IWin32Window, string> openSetting = null,
            QueryHistoryStore history = null,
            DatabaseTreeCatalogCache treeCatalogCache = null)
        {
            _queries = queries ?? throw new ArgumentNullException(nameof(queries));
            _connections = connections ?? throw new ArgumentNullException(nameof(connections));
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
            _queryBuffer = queryBuffer ?? throw new ArgumentNullException(nameof(queryBuffer));
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
            _taskReader = taskReader ?? throw new ArgumentNullException(nameof(taskReader));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _recentQueries = history ?? new QueryHistoryStore(new Infrastructure.ApplicationPaths());
            _workbook = workbook;
            _jdbcEnvironment = jdbcEnvironment ?? throw new ArgumentNullException(nameof(jdbcEnvironment));
            _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
            _openSettings = openSettings;
            _openSetting = openSetting;

            InitializeWindow(
                AppPresentation.SqlEditorTitle,
                1320,
                860,
                new Size(820, 600),
                _settings,
                "QueryEditor");

            _connectionTree = new DatabaseConnectionTree(
                _connections, _providers, _executionService, _operationRunner, _settings, _jdbcEnvironment,
                () => _openSettings?.Invoke(this, "JdbcEnvironment"),
                CoreSettings.QueryConnectionTreeExpanded,
                treeCatalogCache);
            _connectionTree.CatalogReloaded += ConnectionCatalogReloaded;
            _connectionTree.ActiveConnectionChanged += CurrentTargetChanged;
            _connectionTree.ObjectStructureRequested += ShowObjectStructure;
            _connectionTree.ObjectDataRequested += ShowObjectData;
            Panel connectionHost = CreateTreeHost(_connectionTree, null);
            _schemeTree = new SqlSchemeTree(_queries, false, _settings);
            _schemeFilter = new FilterBox { Dock = DockStyle.Top };
            _schemeFilter.SetPlaceholder(AppPresentation.SchemeFilterCue);
            _schemeFilter.SetTip(_profileTip, AppPresentation.SchemeFilterTip);
            _schemeFilter.ApplyRequested += (sender, args) => _schemeTree.ApplyFilter(_schemeFilter.Keyword);
            _schemeNewButton = new ActionButton(AppPresentation.EmptySchemeNewCaption, false) { TabStop = false };
            _schemeImportButton = new ActionButton(AppPresentation.EmptySchemeImportCaption, false) { TabStop = false };
            _schemeNewButton.Click += (sender, args) => CreateRootFolder();
            _schemeImportButton.Click += (sender, args) => ImportRootFolder();
            _profileTip.SetToolTip(_schemeNewButton, AppPresentation.EmptySchemeNewTip);
            _profileTip.SetToolTip(_schemeImportButton, AppPresentation.EmptySchemeImportTip);
            _schemeEmpty = CreateSchemeEmptyHost(_schemeNewButton, _schemeImportButton);
            _schemeHost = CreateTreeHost(_schemeTree, _schemeFilter, _schemeEmpty);
            _schemeBlankMenu = BuildSchemeBlankMenu();
            _schemeFolderMenu = BuildSchemeFolderMenu(out _schemeRemoveItem);
            _schemeFileMenu = BuildSchemeFileMenu();
            _formatting = new SqlFormattingService();
            _queryTabs = CloseMark.CreateTabs();
            _queryTabIcons = DatabaseTreeImageCatalog.CreateSingleIconList("icon_script.png");
            _queryTabIcons.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_table.png"));
            _queryTabs.ImageList = _queryTabIcons;
            _queryTabs.ShowToolTips = true;
            _queryTabs.Dock = DockStyle.Fill;
            _editorSurface = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Window };
            _sharedEditor = new SqlEditorControl(_formatting) { Dock = DockStyle.Fill, Visible = false };
            _sharedEditor.SetCompletionSource(SuggestCompletions, DescribeCompletion);
            _sharedEditor.IncludeCompletionComments = _settings.Get(CoreSettings.CompletionIncludeComments);
            _sharedEditor.IncludeCompletionCommentsChanged += (sender, args) =>
                _settings.Set(CoreSettings.CompletionIncludeComments, _sharedEditor.IncludeCompletionComments);
            _queryHistory = new RecentHistoryList("icon_script.png", AppPresentation.EmptyQueryHistory,
                AppPresentation.QueryHistoryOpenTip, AppPresentation.QueryHistoryRemoveTip,
                RestoreRecentQuery, RemoveRecentQuery);
            _editorSurface.Controls.Add(_sharedEditor);
            _editorSurface.Controls.Add(_queryHistory);
            _queryTabMenu = BuildQueryTabMenu(out _tabSaveMenuItem, out _tabRenameMenuItem);
            _previewFont = AppPresentation.CreateUiFont(8.25f);
            _previewHeaderFont = AppPresentation.CreateUiFont(8.25f, FontStyle.Bold);
            _previewHeaderTypeFont = AppPresentation.CreateUiFont(8.25f, FontStyle.Italic);
            _preview = CreatePreviewGrid(_previewFont, _previewHeaderFont);
            _status = new ToolStripStatusLabel { Text = "就绪。", ForeColor = SystemColors.GrayText, Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            _rowCountLink = new ToolStripStatusLabel
            {
                Visible = false,
                LinkColor = AppPresentation.LinkColor,
                ActiveLinkColor = AppPresentation.LinkColor,
                VisitedLinkColor = AppPresentation.LinkColor,
                LinkBehavior = LinkBehavior.HoverUnderline,
                Padding = new Padding(8, 0, 8, 0)
            };
            _rowCountLink.Click += RowCountLinkClick;
            _previewMenu = BuildPreviewMenu();
            _preview.ContextMenuStrip = _previewMenu;
            _preview.FontChanged += (sender, args) => MeasurePreviewRows();
            _preview.HandleCreated += (sender, args) => MeasurePreviewRows();

            _commandFont = AppPresentation.CreateUiFont(AppPresentation.CommandButtonFontSize);
            _formatPopup = CreateCommandMenu(AppPresentation.FormatSqlCompactAction, "icon_format.png", AppPresentation.FormatSqlCompactTip,
                () => FormatActiveSql(true), out _formatCompactPopupItem);
            _executePopup = CreateCommandMenu(AppPresentation.ExecuteImportAction, "icon_run.png",
                AppPresentation.ExecuteImportTip, ExecuteActiveQueryToExcel, out _executeImportPopupItem);
            _morePopup = BuildMoreCommandMenu(
                out _moreFindItem,
                out _moreReplaceItem,
                out _moreCommentItem,
                out _moreRowCountItem);
            Button newButton = CommandButton("新建查询", "icon_add_query.png", AppPresentation.NewQueryTip);
            _executeButton = CommandButton("执行", "icon_run.png", AppPresentation.PreviewQueryTip, true);
            _executeArrow = CommandDropDown.CreateArrow(_executeButton.PreferredSize.Height, AppPresentation.ExecuteImportTip, true);
            _profileTip.SetToolTip(_executeArrow, AppPresentation.ExecuteImportTip);
            _formatButton = CommandButton(AppPresentation.FormatSqlAction, "icon_format.png", AppPresentation.FormatSqlTip);
            _formatArrow = CommandDropDown.CreateArrow(_formatButton.PreferredSize.Height, AppPresentation.FormatSqlCompactTip);
            _profileTip.SetToolTip(_formatArrow, AppPresentation.FormatSqlCompactTip);
            _importPreviewButton = CommandButton(AppPresentation.PreviewImportAction, "icon_to_excel.png", AppPresentation.PreviewImportTip);
            _saveButton = CommandButton(AppPresentation.SaveQueryAction, "icon_save.png", AppPresentation.SaveQueryTip);
            _moreButton = CommandDropDown.CreateDropDownButton(AppPresentation.MoreActionsButtonText, _commandFont, AppPresentation.MoreActionsButtonTip);
            _moreButton.AutoSize = false;
            _profileTip.SetToolTip(_moreButton, AppPresentation.MoreActionsButtonTip);
            _aiButton = CommandButton("AI", "icon_robot.png", AppPresentation.ToggleAiTip);
            _aiButton.AutoSize = false;
            _aiButton.Margin = Padding.Empty;
            Panel sqlHeader = BuildSqlHeader();
            _sqlHomeHeader = sqlHeader;
            _sqlLimitHintFont = AppPresentation.CreateUiFont(8.25f);
            _sqlLimitHint = CreateSqlLimitHint(_sqlLimitHintFont);
            _sqlLimitHint.LinkClicked += SqlLimitHintLinkClicked;
            _profileTip.SetToolTip(_sqlLimitHint, AppPresentation.SettingValueLinkTip);
            Panel hintRow = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = SystemColors.Control };
            hintRow.Controls.Add(_sqlLimitHint);
            Panel commandBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 42,
                Padding = new Padding(8, 2, 8, 2),
                Margin = Padding.Empty,
                BackColor = AppPresentation.WorkspaceAccentColor
            };
            _formatButton.Margin = new Padding(0, 2, 1, 2);
            _executeButton.Margin = new Padding(0, 2, 1, 2);
            FlowLayoutPanel executePair = CommandPair(_executeButton, _executeArrow);
            FlowLayoutPanel formatPair = CommandPair(_formatButton, _formatArrow);
            Control[] leftCommands = { newButton, executePair, formatPair, _saveButton };
            commandBar.Controls.AddRange(leftCommands);
            commandBar.Controls.Add(_moreButton);
            commandBar.Controls.Add(_aiButton);
            Action layoutCommands = () => LayoutSqlCommands(commandBar, hintRow, leftCommands, _moreButton, _aiButton);
            commandBar.Layout += (sender, args) => layoutCommands();
            commandBar.SizeChanged += (sender, args) => layoutCommands();
            hintRow.SizeChanged += (sender, args) => layoutCommands();
            _sqlLimitHint.TextChanged += (sender, args) => layoutCommands();
            commandBar.MouseDown += (sender, args) => ClearActiveExecutionMark();
            foreach (Control command in commandBar.Controls)
            {
                command.MouseDown += (sender, args) => ClearActiveExecutionMark();
            }
            hintRow.MouseDown += (sender, args) => ClearActiveExecutionMark();
            _queryTabBar = new Panel { Dock = DockStyle.Top, Height = CloseMark.MeasureTabBarHeight(_queryTabs, sqlHeader), BackColor = AppPresentation.WorkspaceAccentColor };
            _queryTabs.Dock = DockStyle.Fill;
            _queryTabBar.Controls.Add(_queryTabs);
            Panel editorHost = new Panel { Dock = DockStyle.Fill };
            editorHost.Controls.Add(_editorSurface);
            editorHost.Controls.Add(commandBar);
            Panel sqlPanel = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Control };
            sqlPanel.Controls.Add(editorHost);
            sqlPanel.Controls.Add(hintRow);

            _previewFilter = new FilterBox { Dock = DockStyle.Fill };
            _previewFilter.SetPlaceholder(AppPresentation.PreviewFilterCue);
            _previewFilter.SetTip(_profileTip, AppPresentation.PreviewFilterTip);
            _previewFilter.ApplyRequested += (sender, args) => ApplyPreviewFilter();
            Panel previewPanel = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Control };
            previewPanel.Controls.Add(_preview);
            previewPanel.Controls.Add(PreviewHeader());

            _resultsSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                Panel2Collapsed = true,
                FixedPanel = FixedPanel.None
            };
            Panel sqlFrame = LightBorder.Wrap(sqlPanel);
            sqlFrame.Padding = new Padding(1, 0, 1, 1);
            _resultsSplit.Panel1.Controls.Add(sqlFrame);
            _resultsSplit.Panel2.Controls.Add(LightBorder.Wrap(previewPanel));

            _editorSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 6,
                Panel2Collapsed = true
            };
            _editorSplit.Panel1.Controls.Add(_resultsSplit);
            Panel sqlTop = new Panel { BackColor = AppPresentation.WorkspaceAccentColor };
            sqlTop.Controls.Add(_queryTabBar);
            sqlTop.Controls.Add(sqlHeader);
            // 最后加入才会先于两个顶部停靠面板布局，始终占据最左端。
            _sidebarButton = new TabActionButton { Dock = DockStyle.Left };
            sqlTop.Controls.Add(_sidebarButton);
            _sidebarButton.SystemColorsChanged += (sender, args) => MeasureSidebarButton();
            RefreshSidebarTip();
            _sqlTopFrame = LightBorder.Wrap(sqlTop);
            _sqlTopFrame.Dock = DockStyle.Top;
            _sqlTopFrame.Height = _queryTabBar.Height + 1;
            _sqlTopFrame.Padding = new Padding(1, 1, 1, 0);
            _editorSplit.Panel1.Controls.Add(_sqlTopFrame);
            _sqlTopFrame.Layout += (sender, args) => MeasureQueryTabBar();
            _queryTabs.FontChanged += (sender, args) => MeasureQueryTabBar();
            _queryTabs.HandleCreated += (sender, args) => MeasureQueryTabBar();

            _leftSplit = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal
            };
            _leftSplit.Panel1.Controls.Add(SectionHeader.CreateSection("数据库连接", connectionHost));
            _leftSplit.Panel2.Controls.Add(SectionHeader.CreateSection("SQL 文件（历史查询保存）", _schemeHost));

            _workspace = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 6
            };
            _workspace.Panel1.Controls.Add(_leftSplit);
            _workspace.Panel2.Controls.Add(_editorSplit);

            StatusStrip statusStrip = new StatusStrip { Dock = DockStyle.Bottom, SizingGrip = false, ShowItemToolTips = true };
            statusStrip.Items.Add(_status);
            statusStrip.Items.Add(_rowCountLink);
            _completionCatalog.StateChanged += CompletionStateChanged;

            Controls.Add(_workspace);
            Controls.Add(statusStrip);

            BindWorkspaceEvents(newButton, sqlHeader);

            ReloadSchemeTreeAsync();
            ShowEmptyEditor();
            // 缓存恢复可能切换当前库并同步触发 CurrentTargetChanged，须在页签、编辑器与补全字段就绪后执行。
            _connectionTree.RestoreRememberedExpansionFromCache();
        }

        /// <summary>启用常驻壳层模式：用户关闭窗体时完成保存与草稿提交后隐藏保留，宿主卸载时再彻底销毁。</summary>
        internal void EnableResidentShell()
        {
            _residentShellEnabled = true;
        }

        /// <summary>在宿主 UI 线程重新绑定活动工作簿并单帧显示已准备好的常驻查询窗体。</summary>
        /// <param name="workbook">当前活动 Excel 工作簿。</param>
        internal void OpenResidentSession(ExcelInterop.Workbook workbook)
        {
            _workbook = workbook ?? throw new ArgumentNullException(nameof(workbook));
            _suppressNextActivatedAiReload = true;
            ShowEmptyEditor();
            UpdateSqlLimitHint();
            ReloadSchemeTreeAsync();
            ApplyWorkspaceSplit();
            WorkspaceLayout.SetDistanceClamped(_leftSplit, _leftSplit.Height / 2);
            ApplyAiSplit();
            _connectionTree.RestoreRememberedExpansionFromCache();
            BeginQueryAiSession();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Show();
            if (Opacity < 1)
                RevealFirstShow();
            Activate();
        }

        /// <summary>宿主关闭加载项时强制走真实销毁路径，释放常驻窗体、编辑器句柄与托管资源。</summary>
        internal void CloseForShutdown()
        {
            _forceShutdownClose = true;
            if (!IsDisposed)
            {
                Close();
                if (!IsDisposed)
                    Dispose();
            }
        }

        /// <summary>在 UI 线程集中绑定工作区命令、页签、预览及分栏事件，不创建或重新赋值只读资源。</summary>
        /// <param name="newButton">构造函数创建的新建查询按钮。</param>
        /// <param name="sqlHeader">构造函数创建的 SQL 首页标题。</param>
        private void BindWorkspaceEvents(Button newButton, Panel sqlHeader)
        {
            newButton.Click += (sender, args) => NewQuery();
            _executeButton.Click += (sender, args) => ExecuteActiveQueryToPreview();
            _executeArrow.Click += (sender, args) => ShowCommandMenu(_executeButton, _executePopup);
            _formatButton.Click += (sender, args) => FormatActiveSql(false);
            _formatArrow.Click += (sender, args) => ShowCommandMenu(_formatButton, _formatPopup);
            _importPreviewButton.Click += (sender, args) => ImportActivePreviewToExcel();
            _saveButton.Click += (sender, args) => SaveQuery();
            _moreButton.Click += (sender, args) => ShowCommandMenuRightAligned(_moreButton, _morePopup);
            _aiButton.Click += (sender, args) => ToggleAiPanel();
            _sidebarButton.Click += (sender, args) => ToggleSidebar();
            // 当前连接可能被改名或切库，进入时再取最新值。
            _sidebarButton.MouseEnter += (sender, args) => RefreshSidebarTip();
            sqlHeader.MouseDown += (sender, args) => ClearActiveExecutionMark();
            _queryTabs.MouseDown += QueryTabsMouseDown;
            _queryTabs.MouseUp += QueryTabsMouseUp;
            _queryTabs.SelectedIndexChanged += QueryTabsSelectedIndexChanged;
            _sharedEditor.SqlTextChanged += DocumentSqlTextChanged;
            _sharedEditor.ExecuteSelectionRequested += DocumentExecuteSelectionRequested;
            _sharedEditor.RowCountRequested += DocumentRowCountRequested;
            _sharedEditor.StatusMessageRequested += (sender, message) =>
            {
                if (!string.IsNullOrEmpty(message))
                    _status.Text = message;
            };
            _sharedEditor.ActionNoticeRequested += OnWorkspaceActionNotice;
            _sharedEditor.ExecutionContextChanged += SharedEditorExecutionContextChanged;
            _editorSurface.MouseUp += EmptyEditorMouseUp;
            _queryHistory.MouseUp += EmptyEditorMouseUp;
            _schemeTree.FileChosen += SchemeFileChosen;
            _schemeTree.LoadFailed += (sender, exception) => ShowError(exception, "读取文件夹失败。");
            _schemeTree.MouseDown += (sender, args) => ClearActiveExecutionMark();
            _schemeTree.MouseUp += SchemeTreeMouseUp;
            _preview.RowPostPaint += PreviewRowPostPaint;
            _preview.CellPainting += PreviewCellPainting;
            _preview.CellFormatting += PreviewCellFormatting;
            _preview.SortCompare += PreviewSortCompare;
            _preview.Sorted += (sender, args) => RebuildPreviewRowNumbers();
            _preview.MouseDown += PreviewMouseDown;
            _preview.KeyDown += PreviewGridKeyDown;
            _previewMenu.Opening += PreviewMenuOpening;
            _connectionTree.SurfaceClicked += (sender, args) => ClearActiveExecutionMark();
            _connectionTree.NoticeChanged += (sender, args) => _status.Text = _connectionTree.Notice;
            _connectionTree.ActionNoticeRequested += OnWorkspaceActionNotice;
            FormClosing += QueryEditorFormFormClosing;
            FormClosed += QueryEditorFormFormClosed;
            Activated += (sender, args) =>
            {
                UpdateSqlLimitHint();
                RefreshSidebarTip();
                if (_suppressNextActivatedAiReload)
                {
                    _suppressNextActivatedAiReload = false;
                    return;
                }
                if (_aiChat != null && !_aiChat.IsDisposed)
                    _aiChat.ReloadChoices();
            };
            UpdateSqlLimitHint();
            _workspace.SizeChanged += (sender, args) =>
            {
                if (!_adjustingAiFrame)
                    ApplyWorkspaceSplit();
            };
            _workspace.SplitterMoving += (sender, args) => _userDraggingWorkspaceSplit = true;
            _workspace.SplitterMoved += (sender, args) => RememberWorkspaceSplit(_workspace);
            _editorSplit.SizeChanged += (sender, args) =>
            {
                if (!_adjustingAiFrame)
                    ApplyAiSplit();
            };
            _editorSplit.SplitterMoving += (sender, args) => _userDraggingAiSplit = true;
            _editorSplit.SplitterMoved += (sender, args) => RememberAiSplit();
            _resultsSplit.SizeChanged += (sender, args) =>
            {
                if (!_applyingResultSplit)
                    ApplyResultSplit();
            };
            _resultsSplit.SplitterMoving += (sender, args) => _userDraggingResultSplit = true;
            _resultsSplit.SplitterMoved += (sender, args) => RememberResultSplit();
        }

        /// <summary>直接在 UI 线程瞬时创建空白查询页签，不再弹出模态进度窗阻断输入焦点。</summary>
        private void NewQuery()
        {
            QueryTab tab = AddTab(NextNewQueryName(), string.Empty, Guid.NewGuid().ToString("N"), DateTime.UtcNow, null, false, null);
            NotifyQueryTabCreated(tab, AppPresentation.QueryTabCreatedNotice(tab.Name));
            _status.Text = "新文件。";
        }

        /// <summary>向用户展示新建独立查询页签的顶部非阻塞提示。</summary>
        /// <param name="tab">刚创建并已选中的查询页签。</param>
        /// <param name="noticeText">显示在编辑区顶部的单行提示文案。</param>
        private void NotifyQueryTabCreated(QueryTab tab, string noticeText)
        {
            if (IsDisposed || tab == null || tab.Page == null) return;
            ShowWorkspaceNotice(noticeText);
        }

        /// <summary>统一在编辑区（结构页回退到右侧主面板）顶部显示非阻塞自动淡出提示。</summary>
        /// <param name="noticeText">要展示的单行提示文案。</param>
        private void ShowWorkspaceNotice(string noticeText)
        {
            if (IsDisposed || !Visible || string.IsNullOrWhiteSpace(noticeText)) return;
            Control anchor = _editorSurface.Visible && !_resultsSplit.Panel1Collapsed
                ? (Control)_editorSurface
                : _editorSplit.Panel1;
            _workspaceNotice.ShowNotice(anchor, noticeText, this);
        }

        /// <summary>转发共享编辑器与连接树发出的操作完成轻提示。</summary>
        private void OnWorkspaceActionNotice(object sender, string message)
        {
            ShowWorkspaceNotice(message);
        }

        /// <summary>清掉当前页的执行竖条。没有页签或没有标记时什么也不做。</summary>
        private void ClearActiveExecutionMark()
        {
            QueryTab tab = ActiveTab;
            if (tab != null && !tab.IsStructure)
                _sharedEditor.ClearExecuted();
        }

        /// <summary>确认关闭后结束 AI 会话；存储失败仍显示完整详情，不影响随后释放控件。</summary>
        private void QueryEditorFormFormClosed(object sender, FormClosedEventArgs e)
        {
            EndQueryAiSession();
        }

        /// <summary>在 UI 线程停止通知并释放控件，最后释放控件借用的字体与图像；未显示直接销毁也有效。</summary>
        /// <remarks>销毁不隐式归档 AI 会话；会话副作用只在确认关闭事件执行。</remarks>
        protected override void Dispose(bool disposing)
        {
            if (!disposing || _resourcesDisposed)
            {
                base.Dispose(disposing);
                return;
            }
            _resourcesDisposed = true;
            try
            {
                foreach (QueryTab tab in Tabs()) tab.CancelTotalRowCount();
                DetachWorkspaceEvents();
                if (_completionCatalog != null)
                {
                    _completionCatalog.StateChanged -= CompletionStateChanged;
                    _completionCatalog.Dispose();
                }
                if (_queryTabs != null) _queryTabs.ImageList = null;
            }
            finally
            {
                try { base.Dispose(disposing); }
                finally { DisposeOwnedResources(); }
            }
        }

        /// <summary>在控件树销毁前退订跨组件及界面通知，不释放注入服务或宿主工作簿。</summary>
        private void DetachWorkspaceEvents()
        {
            if (_connectionTree != null)
            {
                _connectionTree.CatalogReloaded -= ConnectionCatalogReloaded;
                _connectionTree.ActiveConnectionChanged -= CurrentTargetChanged;
                _connectionTree.ObjectStructureRequested -= ShowObjectStructure;
                _connectionTree.ObjectDataRequested -= ShowObjectData;
                _connectionTree.ActionNoticeRequested -= OnWorkspaceActionNotice;
            }
            FormClosing -= QueryEditorFormFormClosing;
            if (_queryTabs != null)
            {
                _queryTabs.MouseDown -= QueryTabsMouseDown;
                _queryTabs.MouseUp -= QueryTabsMouseUp;
                _queryTabs.SelectedIndexChanged -= QueryTabsSelectedIndexChanged;
            }
            if (_sharedEditor != null)
            {
                _sharedEditor.SqlTextChanged -= DocumentSqlTextChanged;
                _sharedEditor.ExecuteSelectionRequested -= DocumentExecuteSelectionRequested;
                _sharedEditor.RowCountRequested -= DocumentRowCountRequested;
                _sharedEditor.ActionNoticeRequested -= OnWorkspaceActionNotice;
                _sharedEditor.ExecutionContextChanged -= SharedEditorExecutionContextChanged;
            }
            if (_editorSurface != null) _editorSurface.MouseUp -= EmptyEditorMouseUp;
            if (_queryHistory != null) _queryHistory.MouseUp -= EmptyEditorMouseUp;
            if (_schemeTree != null)
            {
                _schemeTree.FileChosen -= SchemeFileChosen;
                _schemeTree.MouseUp -= SchemeTreeMouseUp;
            }
            if (_preview != null)
            {
                _preview.RowPostPaint -= PreviewRowPostPaint;
                _preview.CellPainting -= PreviewCellPainting;
                _preview.CellFormatting -= PreviewCellFormatting;
                _preview.SortCompare -= PreviewSortCompare;
                _preview.MouseDown -= PreviewMouseDown;
                _preview.KeyDown -= PreviewGridKeyDown;
            }
            if (_previewMenu != null) _previewMenu.Opening -= PreviewMenuOpening;
        }

        /// <summary>控件树停止使用后释放窗体拥有的独立菜单、提示、字体和图像。</summary>
        private void DisposeOwnedResources()
        {
            _workspaceNotice?.Dispose();
            _profileTip?.Dispose();
            _schemeBlankMenu?.Dispose();
            _schemeFolderMenu?.Dispose();
            _schemeFileMenu?.Dispose();
            _queryTabMenu?.Dispose();
            _previewMenu?.Dispose();
            if (_formatPopup != null) _formatPopup.Dispose();
            if (_executePopup != null) _executePopup.Dispose();
            if (_morePopup != null) _morePopup.Dispose();
            if (_commandFont != null) _commandFont.Dispose();
            if (_previewFont != null) _previewFont.Dispose();
            if (_previewHeaderFont != null) _previewHeaderFont.Dispose();
            foreach (Image icon in _actionIcons)
                icon.Dispose();
            _actionIcons.Clear();
            _queryTabIcons?.Dispose();
            _previewHeaderTypeFont?.Dispose();
            _sqlLimitHintFont?.Dispose();
        }

        /// <summary>把完成说明写入状态栏，并弹出必须点确定的提示。</summary>
        /// <param name="title">提示框标题。</param>
        /// <param name="message">与状态栏相同的一句说明。</param>
        /// <param name="truncated">结果被截断时用警告图标，否则用信息图标。</param>
        /// <remarks>在界面线程上以模态方式显示。调用方只在正常结束时调用。取消和失败不走这里。</remarks>
        private void ShowOutcome(string title, string message, bool truncated)
        {
            _status.Text = message;
            MessageDialog.Show(this, new MessageOptions
            {
                Kind = truncated ? MessageKind.Warning : MessageKind.Success,
                Title = title,
                Body = message
            });
        }

        /// <summary>弹出错误详情，状态栏只写一句短说明。</summary>
        /// <param name="exception">完整异常。详情窗显示类型、消息、堆栈和 InnerException。</param>
        /// <param name="statusText">状态栏上的一句说明，不包含异常原文。</param>
        /// <remarks>必须在界面线程调用。异常原文只出现在错误详情里，避免多行消息把状态栏撑高。</remarks>
        private void ShowError(Exception exception, string statusText)
        {
            _status.Text = statusText;
            MessageDialog.Error(this, exception);
        }

        /// <summary>在窗口级统一承接原查询菜单快捷键，并在 AI 对话栏、树控件或筛选框聚焦时跳过编辑类按键。</summary>
        /// <remarks>焦点位于 SQL 编辑器时，<c>Ctrl+F</c>/<c>Ctrl+H</c> 已由 <see cref="SqlEditorControl.ProcessCmdKey"/> 先行消费，不会重复触发。</remarks>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool aiFocused = IsAiChatFocused();
            if (keyData == (Keys.Control | Keys.N) && !aiFocused)
            {
                NewQuery();
                return true;
            }

            if (keyData == (Keys.Control | Keys.S) && !aiFocused)
            {
                UpdateCommandAvailability();
                if (_saveButton.Enabled) SaveQuery();
                return true;
            }

            if (keyData == (Keys.Control | Keys.B) && !aiFocused)
            {
                ToggleSidebar();
                return true;
            }

            bool treeOrFilterFocused = IsTreeOrFilterFocused();
            if (keyData == (Keys.Control | Keys.Shift | Keys.F) && !aiFocused && !treeOrFilterFocused)
            {
                UpdateCommandAvailability();
                if (_formatButton.Enabled) FormatActiveSql(false);
                return true;
            }

            if ((keyData == (Keys.Control | Keys.OemQuestion) || keyData == (Keys.Control | Keys.Divide))
                && !aiFocused && !treeOrFilterFocused)
            {
                if (ActiveTab != null && !ActiveTab.IsStructure) ToggleActiveComment();
                return true;
            }

            if (keyData == (Keys.Control | Keys.F) && !aiFocused && !treeOrFilterFocused)
            {
                if (ActiveTab != null && !ActiveTab.IsStructure) ShowActiveFind(false);
                return true;
            }

            if (keyData == (Keys.Control | Keys.H) && !aiFocused && !treeOrFilterFocused)
            {
                if (ActiveTab != null && !ActiveTab.IsStructure) ShowActiveFind(true);
                return true;
            }

            if (keyData == (Keys.Control | Keys.Enter) && !aiFocused && !treeOrFilterFocused)
            {
                UpdateCommandAvailability();
                if (_executeButton.Enabled) ExecuteActiveQueryToPreview();
                return true;
            }

            if (keyData == (Keys.Control | Keys.Shift | Keys.R) && !aiFocused && !treeOrFilterFocused)
            {
                UpdateCommandAvailability();
                if (_moreRowCountItem.Enabled) GenerateActiveRowCountSql();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private bool IsAiChatFocused()
        {
            return _aiChat != null && !_aiChat.IsDisposed && _aiChat.ContainsFocus;
        }

        private bool IsTreeOrFilterFocused()
        {
            return _schemeTree.ContainsFocus
                || _connectionTree.ContainsFocus
                || _schemeFilter.ContainsFocus
                || _previewFilter.ContainsFocus;
        }

        /// <summary>新开页签并选中。载入文本记为未修改基线，发布失败释放未交付控件并恢复原页。</summary>
        /// <param name="name">页签标题使用的方案名称。</param>
        /// <param name="sql">写入编辑器的 SQL。新建时为空。</param>
        /// <param name="id">方案标识。新建时是尚未落盘的新标识。</param>
        /// <param name="createdUtc">方案创建时间。</param>
        /// <param name="savedUtc">上次保存时间。尚未保存时为空。</param>
        /// <param name="persisted">该标识已经在查询方案仓储中时为 true。</param>
        /// <param name="createdBy">创建人。新建或旧方案没有记录时为空，第一次保存才写入。</param>
        /// <param name="structureTarget">结构页签的来源标识；普通 SQL 页签为空。</param>
        /// <param name="structurePreview">结构页签的内存预览，不执行 SQL；普通页签为空。</param>
        /// <param name="queryTarget">生成查询时绑定的来源，连接已切到所选数据库；手动查询为空。</param>
        /// <param name="markDirty">为 true 时将 <see cref="QueryTab.SavedSql"/> 置为空，使新建页签显示未保存标记并受草稿保护。</param>
        /// <returns>新建的页签。编辑器由页签持有，关闭页签时释放。</returns>
        private QueryTab AddTab(string name, string sql, string id, DateTime createdUtc, DateTime? savedUtc, bool persisted, string createdBy,
            DatabaseObjectEventArgs structureTarget = null, BufferedQueryResult structurePreview = null,
            DatabaseObjectEventArgs queryTarget = null, bool markDirty = false)
        {
            TabPage previousPage = _queryTabs.SelectedTab;
            TabPage page = null;
            SqlEditorDocument document = new SqlEditorDocument { Text = sql ?? string.Empty };
            try
            {
                QueryTab tab = new QueryTab(document)
                {
                    EditOrder = ++_editSequence,
                    Id = id,
                    Name = name,
                    CreatedUtc = createdUtc,
                    CreatedBy = createdBy,
                    SavedUtc = savedUtc,
                    SavedSql = (queryTarget == null && !markDirty) ? SqlEditorControl.ToExternalNewlines(document.Text) : string.Empty,
                    IsPersisted = persisted,
                    StructureTarget = structureTarget,
                    QueryTarget = queryTarget,
                    Preview = structurePreview,
                    HasPreview = structurePreview != null
                };

                DatabaseObjectEventArgs source = structureTarget ?? queryTarget;
                page = new TabPage
                {
                    Tag = tab,
                    Padding = Padding.Empty,
                    UseVisualStyleBackColor = true,
                    ImageIndex = tab.IsStructure ? 1 : 0,
                    ToolTipText = source == null ? string.Empty
                        : source.Connection.Name + " / " + source.DatabaseName + " / "
                            + source.DatabaseObject.SchemaName + "." + source.DatabaseObject.Name
                };
                tab.Page = page;
                RefreshTabTitle(tab);

                _adjustingTabs = true;
                try
                {
                    _queryTabs.TabPages.Add(page);
                    _queryTabs.SelectedTab = page;
                }
                finally
                {
                    _adjustingTabs = false;
                }

                ShowActiveTab();
                if (tab.IsStructure) _preview.Focus();
                else _sharedEditor.FocusEditor();
                return tab;
            }
            catch (Exception publicationError)
            {
                List<Exception> errors = new List<Exception> { publicationError };
                _adjustingTabs = true;
                try
                {
                    if (page != null) _queryTabs.TabPages.Remove(page);
                    if (previousPage != null && _queryTabs.TabPages.Contains(previousPage))
                        _queryTabs.SelectedTab = previousPage;
                }
                catch (Exception cleanupError) { errors.Add(cleanupError); }
                finally
                {
                    _adjustingTabs = false;
                    try { if (page != null) page.Dispose(); }
                    catch (Exception cleanupError) { errors.Add(cleanupError); }
                }
                try { ShowActiveTab(); }
                catch (Exception restoreError)
                {
                    errors.Add(restoreError);
                }
                if (errors.Count > 1)
                    throw new AggregateException("查询页签发布失败，清理或恢复原界面时也发生错误。", errors);
                throw;
            }
        }

        /// <summary>切换到指定页签。已经是当前页时只同步预览和方案信息。</summary>
        /// <param name="tab">要显示的页签。</param>
        private void SelectTab(QueryTab tab)
        {
            if (tab == null || tab.Page == null) return;
            if (_queryTabs.SelectedTab == tab.Page)
            {
                ShowActiveTab();
                return;
            }

            _queryTabs.SelectedTab = tab.Page;
        }

        /// <summary>关掉同一方案标识的页签。覆盖或删除时不再询问未保存修改。</summary>
        /// <param name="id">方案标识。</param>
        /// <param name="prompt">有未保存修改时是否询问。</param>
        /// <param name="except">不关闭的页签。没有时为空。</param>
        private bool CloseTabs(string id, bool prompt, QueryTab except)
        {
            foreach (QueryTab tab in Tabs())
            {
                if (tab == except) continue;
                if (!string.Equals(tab.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                if (!TryCloseTab(tab, prompt)) return false;
            }
            return true;
        }

        /// <summary>关闭一个页签。有修改且需要询问时，保存失败或取消则留下该页。</summary>
        /// <param name="tab">要关闭的页签。</param>
        /// <param name="prompt">为 true 时，SQL 与上次保存不一致才询问。</param>
        /// <returns>页签已关闭时为 true。</returns>
        private bool TryCloseTab(QueryTab tab, bool prompt)
        {
            if (tab == null) return true;
            if (prompt && tab.IsDirty)
            {
                if (ActiveTab != tab)
                    SelectTab(tab);
                DialogResult answer = MessageDialog.Ask(
                    this,
                    string.Format(AppPresentation.CloseQueryPrompt, tab.Name),
                    AppPresentation.SqlEditorTitle,
                    MessageKind.Question,
                    MessageButton.YesNoCancel(),
                    2);
                if (answer == DialogResult.Cancel) return false;
                if (answer == DialogResult.Yes && !SaveTab(tab)) return false;
            }

            if (!CommitClosingDrafts(new[] { tab })) return false;
            RemoveTab(tab);
            if (_queryTabs.TabCount > 0)
                _status.Text = "已关闭查询。";
            return true;
        }

        /// <summary>从页签条移除并释放页签页体，共享编辑器留给其他页或首页复用。</summary>
        private void RemoveTab(QueryTab tab)
        {
            if (tab == null || tab.Page == null) return;
            tab.CancelTotalRowCount();
            TabPage page = tab.Page;
            tab.Page = null;
            _adjustingTabs = true;
            try
            {
                _queryTabs.TabPages.Remove(page);
            }
            finally
            {
                _adjustingTabs = false;
            }

            page.Dispose();
            if (_queryTabs.TabCount == 0) ShowEmptyEditor();
            else ShowActiveTab();
        }

        /// <summary>按当前页签重画预览并同步左侧选中。没有页签时改为空状态。</summary>
        private void ShowActiveTab()
        {
            QueryTab tab = ActiveTab;
            if (tab == null)
            {
                ShowEmptyEditor();
                return;
            }

            _queryTabBar.Visible = true;
            _sqlHomeHeader.Visible = false;
            _queryTabs.Visible = true;
            _sqlTopFrame.Padding = new Padding(1, 1, 1, tab.IsStructure ? 1 : 0);
            MeasureQueryTabBar();
            ShowOnly(tab);
            if (tab.IsStructure) _resultsSplit.Panel2Collapsed = false;
            _resultsSplit.Panel1Collapsed = tab.IsStructure;
            if (tab.HasPreview && tab.Preview != null)
            {
                BindPreview(tab.Preview);
                if (!_resultsSplit.Panel1Collapsed)
                    EnsurePreviewVisible();
            }
            else
            {
                ClearPreviewGrid();
                _resultsSplit.Panel2Collapsed = true;
            }

            SyncProfileSelection(tab);
            RefreshAiReference();
            UpdateCommandAvailability();
            RefreshTotalRowCountStatus();
        }

        /// <summary>将共享编辑器挂载到当前页签文档，没有页签时显示最近查询首页。</summary>
        /// <param name="tab">要显示的页。为空表示编辑区是空的。</param>
        private void ShowOnly(QueryTab tab)
        {
            if (tab == null)
            {
                _sharedEditor.Visible = false;
                _queryHistory.Visible = true;
                _queryHistory.BringToFront();
                RefreshQueryHistory();
                return;
            }

            _queryHistory.Visible = false;
            _sharedEditor.BindDocument(tab.Document, tab.IsStructure);
            _sharedEditor.Visible = true;
            _sharedEditor.BringToFront();
        }

        /// <summary>藏起页签条，显示最近查询首页并折叠预览，新建命令仍可用。</summary>
        private void ShowEmptyEditor()
        {
            _resultsSplit.Panel1Collapsed = false;
            _queryTabs.Visible = false;
            _queryTabBar.Visible = false;
            _sqlHomeHeader.Visible = true;
            _sqlTopFrame.Padding = new Padding(1, 1, 1, 0);
            MeasureQueryTabBar();
            ShowOnly(null);
            ClearPreviewGrid();
            _resultsSplit.Panel2Collapsed = true;
            SyncProfileSelection(null);
            _status.Text = "恢复最近关闭的未保存查询，或新建查询。";
            RefreshAiReference();
            UpdateCommandAvailability();
            RefreshTotalRowCountStatus();
        }

        /// <summary>把方案名、未保存标记和关闭空位写进页签文字。系统按这段文字计算宽度，标记另画。</summary>
        /// <param name="tab">要更新标题的页签。</param>
        private void RefreshTabTitle(QueryTab tab)
        {
            if (tab == null || tab.Page == null || tab.Page.IsDisposed) return;
            string caption = CloseMark.Caption(tab.TabTitle, _queryTabs.Font);
            if (string.Equals(tab.Page.Text, caption, StringComparison.Ordinal)) return;
            tab.Page.Text = caption;
        }

        /// <summary>共享编辑器文本变化时刷新当前页签的未保存标记与编辑顺序。</summary>
        private void DocumentSqlTextChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing) return;
            QueryTab tab = ActiveTab;
            if (tab == null) return;
            tab.EditOrder = ++_editSequence;
            RefreshTabTitle(tab);
            RefreshAiReference();
            UpdateCommandAvailability();
        }

        private void SharedEditorExecutionContextChanged(object sender, EventArgs e)
        {
            if (ActiveTab != null)
                RefreshExecuteCaption();
        }

        /// <summary>只对当前页签响应选区预览。</summary>
        private void DocumentExecuteSelectionRequested(object sender, EventArgs e)
        {
            QueryTab tab = ActiveTab;
            if (tab != null && !tab.IsStructure)
                ExecuteActiveQueryToPreview();
        }

        /// <summary>打开当前普通 SQL 页的查找栏。没有页签时提示新建，结构页签不打开。</summary>
        private void ShowActiveFind(bool replace)
        {
            QueryTab tab = ActiveTab;
            if (tab != null && tab.IsStructure) return;
            if (tab == null)
            {
                PromptNewQuery();
                return;
            }

            _sharedEditor.ShowFind(replace);
        }

        /// <summary>格式化当前页签的 SQL。没有页签时提示新建。</summary>
        /// <param name="compact">为 true 时字段尽量放在一行。为 false 时一行一个字段。</param>
        private void FormatActiveSql(bool compact)
        {
            QueryTab tab = ActiveTab;
            if (tab != null && tab.IsStructure) return;
            if (tab == null)
            {
                PromptNewQuery();
                return;
            }

            _sharedEditor.FormatSql(compact);
        }

        /// <summary>注释或取消注释当前页签的 SQL。没有页签时提示新建。</summary>
        private void ToggleActiveComment()
        {
            QueryTab tab = ActiveTab;
            if (tab != null && tab.IsStructure) return;
            if (tab == null)
            {
                PromptNewQuery();
                return;
            }

            _sharedEditor.ToggleComment();
        }

        /// <summary>提示用户先新建查询。</summary>
        private void PromptNewQuery()
        {
            MessageDialog.Warn(this, "请新建查询。", AppPresentation.SqlEditorTitle);
        }

        /// <summary>关闭窗体前逐个询问未保存的页签。任一次取消或保存失败则不关窗。</summary>
        /// <param name="sender">窗体。</param>
        /// <param name="e">关闭参数。取消时窗体保持打开。</param>
        private void QueryEditorFormFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.Cancel) return;
            if (_closePromptActive) { e.Cancel = true; return; }
            _closePromptActive = true;
            try
            {
                foreach (QueryTab tab in Tabs())
                {
                    if (tab.Page == null || !tab.IsDirty) continue;
                    if (ActiveTab != tab)
                        SelectTab(tab);
                    DialogResult answer = MessageDialog.Ask(
                        this,
                        string.Format(AppPresentation.CloseQueryPrompt, tab.Name),
                        AppPresentation.SqlEditorTitle,
                        MessageKind.Question,
                        MessageButton.YesNoCancel(),
                        2);
                    if (answer == DialogResult.Cancel || (answer == DialogResult.Yes && !SaveTab(tab)))
                    {
                        e.Cancel = true;
                        return;
                    }
                }
                if (!CommitClosingDrafts(Tabs()))
                {
                    e.Cancel = true;
                    return;
                }

                if (_residentShellEnabled && !_forceShutdownClose)
                {
                    EndQueryAiSession();
                    ResetForResidentHide();
                    e.Cancel = true;
                    Hide();
                }
            }
            finally
            {
                _closePromptActive = false;
            }
        }

        /// <summary>清理当前会话状态以供常驻隐藏复用，释放借用工作簿引用并重置连接树为折叠根。</summary>
        private void ResetForResidentHide()
        {
            _workspaceNotice.Dismiss();
            _adjustingTabs = true;
            try
            {
                foreach (TabPage page in _queryTabs.TabPages)
                {
                    QueryTab item = page.Tag as QueryTab;
                    if (item != null)
                    {
                        item.CancelTotalRowCount();
                        item.Page = null;
                    }
                    page.Dispose();
                }
                _queryTabs.TabPages.Clear();
            }
            finally
            {
                _adjustingTabs = false;
            }

            _sharedEditor.BindDocument(new SqlEditorDocument(), false);
            _sharedEditor.Visible = false;
            ClearPreviewGrid();
            _previewVisibleNumbers = new int[0];
            _previewKeyword = string.Empty;
            _resultsSplit.Panel2Collapsed = true;
            _resultsSplit.Panel1Collapsed = false;
            _schemeFilter.ClearText();
            _previewFilter.ClearText();
            _connectionTree.ResetToFoldedRoots();
            _completionCatalog.Reset();
            _backgroundKey = string.Empty;
            _editSequence = 0;
            _workbook = null;
            _status.Text = "就绪。";
        }

        /// <summary>在按下页签文字里的叉时关掉该页。关闭推迟到鼠标消息结束，避免拆页签时打断页签控件自己的按下处理。</summary>
        private void QueryTabsMouseDown(object sender, MouseEventArgs e)
        {
            ClearActiveExecutionMark();
            if (e.Button != MouseButtons.Left) return;
            int index = CloseMark.TabIndexAt(_queryTabs, e.Location);
            if (index < 0) return;
            if (!CloseMark.Hit(_queryTabs.GetTabRect(index), e.Location, _queryTabs.Font)) return;
            QueryTab tab = _queryTabs.TabPages[index].Tag as QueryTab;
            if (tab == null) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || tab.Page == null) return;
                TryCloseTab(tab, true);
            }));
        }

        /// <summary>在页签上右键时先激活该页，再显示新建查询、保存文件、重命名。点在页签空白处时只有新建查询可用。</summary>
        private void QueryTabsMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            int index = CloseMark.TabIndexAt(_queryTabs, e.Location);
            if (index >= 0 && _queryTabs.SelectedIndex != index)
                _queryTabs.SelectedIndex = index;
            _tabSaveMenuItem.Enabled = index >= 0 && ActiveTab != null && !ActiveTab.IsStructure
                && !QuerySchemeNote.LacksStatement(ActiveTab.SqlText);
            _tabRenameMenuItem.Enabled = index >= 0;
            _queryTabMenu.Show(_queryTabs, e.Location);
        }

        /// <summary>没有页签时，在历史首页上右键仍可新建查询。</summary>
        private void EmptyEditorMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            _tabSaveMenuItem.Enabled = false;
            _tabRenameMenuItem.Enabled = false;
            Control source = sender as Control ?? _editorSurface;
            _queryTabMenu.Show(source, e.Location);
        }

        /// <summary>页签切换后恢复该页自己的预览，或在没有预览时折叠预览区。</summary>
        private void QueryTabsSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_adjustingTabs) return;
            ShowActiveTab();
            RefreshExecuteCaption();
            string previousBackground = _backgroundKey;
            AdoptBackground(false);
            if (!string.Equals(previousBackground, _backgroundKey, StringComparison.OrdinalIgnoreCase))
                RefreshOpenCompletion();
        }

        /// <summary>取得当前页签。没有选中页时为空。</summary>
        private QueryTab ActiveTab
        {
            get { return _queryTabs.SelectedTab == null ? null : _queryTabs.SelectedTab.Tag as QueryTab; }
        }

        /// <summary>复制当前打开的页签。调用方可以随后关闭其中某一页。</summary>
        private List<QueryTab> Tabs()
        {
            List<QueryTab> tabs = new List<QueryTab>();
            foreach (TabPage page in _queryTabs.TabPages)
            {
                QueryTab tab = page.Tag as QueryTab;
                if (tab != null) tabs.Add(tab);
            }

            return tabs;
        }

        /// <summary>按方案标识查找已经打开的页签。</summary>
        /// <param name="id">方案标识。</param>
        /// <returns>找到的页签。没有时为空。</returns>
        private QueryTab FindTab(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            foreach (QueryTab tab in Tabs())
            {
                if (string.Equals(tab.Id, id, StringComparison.OrdinalIgnoreCase))
                    return tab;
            }

            return null;
        }

        /// <summary>取「新建查询」后尚未被打开页签或已保存方案占用的最小正整数名称。</summary>
        private string NextNewQueryName()
        {
            HashSet<string> used = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (QueryTab tab in Tabs())
            {
                if (!string.IsNullOrWhiteSpace(tab.Name))
                    used.Add(tab.Name);
            }

            foreach (string loaded in _schemeTree.LoadedFileNames())
            {
                if (!string.IsNullOrWhiteSpace(loaded))
                    used.Add(loaded);
                if (loaded.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                    used.Add(loaded.Substring(0, loaded.Length - 4));
            }

            int number = 1;
            string name = "新建查询" + number;
            while (used.Contains(name))
            {
                number++;
                name = "新建查询" + number;
            }

            return name;
        }

        /// <summary>一份打开的 SQL 查询或只承载内存快照的结构页签，共享同一个预览表格。</summary>
        /// <remarks>
        /// <see cref="SavedSql"/> 是载入或上次保存后的编辑器文本。与当前文本不一致时标题加 *。
        /// <see cref="IsPersisted"/> 为 false 时，重命名只改标题，不写仓储。
        /// 结构页签保留禁用的编辑器以复用现有页签生命周期，但不将其视为可保存或执行的 SQL。
        /// </remarks>
        private sealed class QueryTab
        {
            /// <summary>创建页签状态并持有纯内存 SQL 文档模型。</summary>
            /// <param name="document">该页的纯内存 SQL 文档。</param>
            public QueryTab(SqlEditorDocument document)
            {
                Document = document ?? throw new ArgumentNullException(nameof(document));
                SavedSql = string.Empty;
            }

            /// <summary>与文件名、路径和正文无关的本次页面标识。</summary>
            public string PageId { get; set; } = Guid.NewGuid().ToString("N");

            /// <summary>该页是否有待覆盖或清理的本地快照。</summary>
            public bool HasDraft { get; set; }

            /// <summary>恢复时保留原始指纹，写回前检测外部修改。</summary>
            public string DraftBaseline { get; set; }

            /// <summary>窗内单调递增，整窗关闭时不受切页询问影响。</summary>
            public long EditOrder { get; set; }

            /// <summary>该页持有的纯内存 SQL 文档模型。</summary>
            public SqlEditorDocument Document { get; }

            /// <summary>获取或设置该页签的外部 CRLF SQL 文本。</summary>
            public string SqlText
            {
                get => SqlEditorControl.ToExternalNewlines(Document.Text);
                set => Document.Text = value ?? string.Empty;
            }

            /// <summary>页签条上的那一页。编辑器放在页签条下面，不放在这一页里。移除页签后置空，避免再改已释放的标题。</summary>
            public TabPage Page { get; set; }

            /// <summary>方案标识。新建时尚未落盘，保存后与仓储一致。</summary>
            public string Id { get; set; }

            /// <summary>页签上显示的方案名称，不含未保存标记。</summary>
            public string Name { get; set; }

            /// <summary>方案创建时间（UTC）。</summary>
            public DateTime CreatedUtc { get; set; }

            /// <summary>创建人。第一次落盘前为空；旧方案没有记录时保持为空。</summary>
            public string CreatedBy { get; set; }

            /// <summary>上次保存时间（UTC）。尚未保存时为空。</summary>
            public DateTime? SavedUtc { get; set; }

            /// <summary>载入或上次保存后的编辑器文本，用来判断有没有未保存修改。</summary>
            public string SavedSql { get; set; }

            /// <summary>方案已经写入仓储时为 true。</summary>
            public bool IsPersisted { get; set; }

            /// <summary>该页上次预览的缓冲结果。没有预览过时为空。</summary>
            public BufferedQueryResult Preview { get; set; }

            /// <summary>生成当前成功预览的原始 SQL 片段；编辑、切换连接及执行失败不改变它，结构页为空。</summary>
            public string PreviewSql { get; set; }

            /// <summary>生成当前成功预览时使用的连接快照，供原地统计总行数复用。</summary>
            public ConnectionProfileSnapshot PreviewConnection { get; set; }

            /// <summary>当前预览对应的完整查询总行数；尚未统计或统计失败时为空。</summary>
            public long? PreviewTotalRows { get; set; }

            /// <summary>后台统计总行数失败时的原因说明。</summary>
            public string PreviewTotalRowsError { get; set; }

            /// <summary>当前页签是否正在后台统计总行数。</summary>
            public bool IsCountingTotalRows { get; set; }

            /// <summary>当前页签正在进行的后台总行数统计取消源。</summary>
            public CancellationTokenSource TotalRowCountCts { get; set; }

            /// <summary>取消并释放当前页签的后台总行数统计任务。</summary>
            public void CancelTotalRowCount()
            {
                CancellationTokenSource cts = TotalRowCountCts;
                TotalRowCountCts = null;
                IsCountingTotalRows = false;
                if (cts == null) return;
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { /* 已结束释放。 */ }
                cts.Dispose();
            }

            /// <summary>该页是否有可恢复的预览。取消首次预览后为 false。</summary>
            public bool HasPreview { get; set; }

            /// <summary>获取结构页签的来源身份；普通查询为 null，不按可重命名标题识别对象。</summary>
            public DatabaseObjectEventArgs StructureTarget { get; set; }

            /// <summary>生成 SQL 查询时绑定的来源及已限定数据库的连接快照，不随全局选择改变。</summary>
            public DatabaseObjectEventArgs QueryTarget { get; set; }

            /// <summary>获取该页是否只承载结构快照而不是 SQL。</summary>
            public bool IsStructure => StructureTarget != null;

            /// <summary>精确匹配连接、库、架构和对象种类，避免同名对象互相覆盖。</summary>
            public bool MatchesStructure(DatabaseObjectEventArgs target)
            {
                return IsStructure
                    && string.Equals(StructureTarget.Connection.Id, target.Connection.Id, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(StructureTarget.DatabaseName, target.DatabaseName, StringComparison.Ordinal)
                    && string.Equals(StructureTarget.DatabaseObject.SchemaName, target.DatabaseObject.SchemaName, StringComparison.Ordinal)
                    && string.Equals(StructureTarget.DatabaseObject.Name, target.DatabaseObject.Name, StringComparison.Ordinal)
                    && StructureTarget.DatabaseObject.Kind == target.DatabaseObject.Kind;
            }

            /// <summary>编辑器文本与 <see cref="SavedSql"/> 不一致时为 true。空的新建查询为 false。</summary>
            public bool IsDirty
            {
                get { return !IsStructure && !string.Equals(SqlText ?? string.Empty, SavedSql ?? string.Empty, StringComparison.Ordinal); }
            }

            /// <summary>页签标题。有未保存修改时在名称末尾加 *。</summary>
            public string TabTitle
            {
                get { return (string.IsNullOrWhiteSpace(Name) ? "未保存" : Name) + (IsDirty ? "*" : string.Empty); }
            }
        }

    }
}
