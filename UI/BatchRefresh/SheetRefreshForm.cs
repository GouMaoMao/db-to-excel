using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using CheckBoxState = System.Windows.Forms.VisualStyles.CheckBoxState;
using DB2Sheet.Contracts;
using DB2Sheet.Excel;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using ExcelInterop = Microsoft.Office.Interop.Excel;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.BatchRefresh
{
    /// <summary>扫描当前工作簿的 SQL 页，勾选任务后批量刷新目标工作表。</summary>
    /// <remarks>
    /// 左栏与 SQL 编辑窗体共用连接树和当前连接。右栏列出任务。
    /// 特殊参数按键分列，改完后写回 SQL 页首行，不改 SQL 正文。
    /// 点击摘要跳到 SQL 命令首行，点击目标表名打开该表。任务行右键可复制该行结果说明。
    /// 单击勾选框切换该行并记为连续勾选的起点。按住 Shift 点击时，把起点那次的勾选结果写到起点与该行之间，且不跳转。
    /// 「美化格式」按钮只美化已勾选任务对应的 SQL 列。美化走进度窗，按列推进，可取消。刷新结束不自动美化。
    /// 窗体尺寸沿用会话记忆；左右比例只在用户拖动分割条时写入。
    /// 第一次显示保持透明，任务在这时读完。重名和读取错误等窗体显示后再提示。
    /// </remarks>
    public sealed class SheetRefreshForm : AppForm
    {
        private const int LeftMinWidth = 160;
        private const int RightMinWidth = 480;
        /// <summary>已勾选行的极浅底色，弱于浅蓝选中色，避免两种状态混淆；高对比度下只靠勾选框表达。</summary>
        private static Color CheckedRowBackColor => SystemInformation.HighContrast
            ? SystemColors.Window
            : Color.FromArgb(245, 250, 253);

        private readonly IOperationRunner _operationRunner;
        private readonly ISettingsStore _settings;
        private readonly ISqlSheetTaskReader _taskReader;
        private readonly IBatchRefreshService _refreshService;
        private readonly ExcelInterop.Workbook _workbook;
        private readonly DatabaseConnectionTree _connectionTree;
        private readonly SplitContainer _workspace;
        private readonly SheetRefreshOptionsGrid _tasks;
        private readonly LinkLabel _hint;
        private readonly LinkLabel _logHint;
        private readonly Label _hintBullet;
        private readonly Label _logBullet;
        private readonly RefreshHeaderTip _headerTip;
        private readonly WorkspaceNoticePopup _workspaceNotice = new WorkspaceNoticePopup();
        private readonly Panel _hintBar;
        private bool _layingOutHeader;
        private bool _layingOutActions;
        private readonly ToolTip _hintTip = new ToolTip();
        private readonly Action<IWin32Window, string> _openSetting;
        private readonly Label _status;
        private readonly Font _linkFont;
        private readonly Font _hintFont;
        private readonly Font _commandFont;
        private readonly FilterBox _taskFilter;
        private string _taskKeyword = string.Empty;
        private readonly List<Image> _actionIcons = new List<Image>();
        private readonly List<string> _optionKeys = new List<string>();
        private readonly int _checkColumn;
        private readonly int _targetColumn;
        private readonly int _summaryColumn;
        private readonly int _statusColumn;
        private readonly int _optionColumnStart;
        private readonly List<TaskRow> _rows = new List<TaskRow>();
        private readonly OptionEditUndoStack _undoStack = new OptionEditUndoStack();
        private readonly ContextMenuStrip _taskMenu;
        private readonly ToolStripMenuItem _undoOptionItem;
        private readonly ToolStripSeparator _menuSepAfterUndo;
        private readonly ToolStripMenuItem _copyResultItem;
        private Button _refreshButton;
        private Button _formatButton;
        private Button _batchOptionsButton;
        private TaskRow _contextRow;
        private bool _applyingSplit;
        private bool _userDraggingSplit;
        /// <summary>激活后重扫的抑制层数。对话框和批量写入可以嵌套，减到 0 才允许重扫。</summary>
        private int _activateSuppressDepth;
        private bool _scanning;
        private bool _binding;
        private bool _resourcesDisposed;

        /// <summary>上一次单击勾选框的行。按住 Shift 时从这里延续到所点的行。重新绑表后作废。</summary>
        private int _rangeAnchor = -1;

        /// <summary>起点那次点击之后的勾选结果。Shift 范围整段都写成这个值。</summary>
        private bool _rangeAnchorChecked;

        /// <summary>参数编辑开始时的单元格和原值；结束时仅提交确实改变的草稿，装饰行时保留活动草稿。</summary>
        private DataGridViewCell _editingOptionCell;
        private object _editingOptionValue;

        /// <summary>首次显示还没画出来。这段时间的激活不读 SQL 页。</summary>
        private bool _opening;

        /// <summary>首次读取正在把重名和错误留到窗体显示之后。</summary>
        private bool _deferScanNotices;

        /// <summary>首次读取时延后的重名警告和错误详情，窗体显示后再按原顺序弹出。</summary>
        private readonly List<Action> _deferredScanNotices = new List<Action>();

        /// <summary>显示后紧接着的那次激活不再重扫，避免同一次打开读两遍 SQL 页。若没有这次激活，下一条界面消息会清掉标记。</summary>
        private bool _skipActivateScan;
        private string _scanSummary = "正在读取 SQL 页。";

        /// <summary>创建 Sheet 批量刷新窗体。</summary>
        /// <param name="connections">连接方案仓储。</param>
        /// <param name="providers">数据源提供程序注册表。</param>
        /// <param name="executionService">连接测试和查询执行服务。</param>
        /// <param name="operationRunner">批次进度窗体运行器。</param>
        /// <param name="settings">批次模式、并发数、分栏比例和窗体尺寸。</param>
        /// <param name="taskReader">SQL 页任务读取、首行写回和跳转。</param>
        /// <param name="refreshService">批量刷新编排服务。</param>
        /// <param name="workbook">当前操作的 Excel 工作簿。</param>
        /// <param name="jdbcEnvironment">本机 Java 路径，传给连接树里的编辑窗。</param>
        /// <param name="openSettings">以当前窗为所有者导航统一设置中心，连接编辑退出后定位 JDBC 环境。</param>
        /// <param name="openSetting">打开参数设置并聚焦到指定键。为空时说明里的参数值不可点。</param>
        /// <param name="treeCatalogCache">共享的连接树目录缓存；为空时仅在当前树实例内存缓存。</param>
        public SheetRefreshForm(
            IConnectionProfileRepository connections,
            IProviderRegistry providers,
            IDataSourceExecutionService executionService,
            IOperationRunner operationRunner,
            ISettingsStore settings,
            ISqlSheetTaskReader taskReader,
            IBatchRefreshService refreshService,
            ExcelInterop.Workbook workbook,
            IJdbcEnvironmentStore jdbcEnvironment,
            Action<IWin32Window, string> openSettings = null,
            Action<IWin32Window, string> openSetting = null,
            DatabaseTreeCatalogCache treeCatalogCache = null)
        {
            if (executionService == null) throw new ArgumentNullException(nameof(executionService));
            if (jdbcEnvironment == null) throw new ArgumentNullException(nameof(jdbcEnvironment));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _taskReader = taskReader ?? throw new ArgumentNullException(nameof(taskReader));
            _refreshService = refreshService ?? throw new ArgumentNullException(nameof(refreshService));
            _workbook = workbook ?? throw new ArgumentNullException(nameof(workbook));
            _openSetting = openSetting;

            InitializeWindow(
                "Sheet 批量刷新",
                1100,
                680,
                new Size(900, 520),
                _settings,
                "SheetRefresh");

            _connectionTree = new DatabaseConnectionTree(
                connections, providers, executionService, _operationRunner, _settings, jdbcEnvironment,
                () =>
                {
                    PushActivateSuppress();
                    try { openSettings?.Invoke(this, "JdbcEnvironment"); }
                    finally { PopActivateSuppress(); }
                    UpdateModeLabel();
                    if (!_tasks.IsDisposed) _tasks.InvalidateColumn(_statusColumn);
                },
                CoreSettings.RefreshConnectionTreeExpanded,
                treeCatalogCache);
            _commandFont = AppPresentation.CreateUiFont(AppPresentation.CommandButtonFontSize);
            _linkFont = AppPresentation.CreateUiFont(AppPresentation.DefaultFontSize, FontStyle.Underline);
            _hintFont = AppPresentation.CreateUiFont(8.25f);
            _hint = CreateHintLabel();
            _logHint = CreateHintLabel();
            _hintBullet = CreateHintBullet();
            _logBullet = CreateHintBullet();
            _hintTip.SetToolTip(_hint, AppPresentation.SettingValueLinkTip);
            _status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 28,
                Padding = new Padding(8, 6, 8, 0),
                ForeColor = SystemColors.GrayText,
                Text = _scanSummary
            };
            _refreshButton = IconTextButton.Create("批量刷新", "icon_fresh_excel.png", _actionIcons, _commandFont, true);
            _formatButton = IconTextButton.Create("美化格式", "icon_format.png", _actionIcons, _commandFont);
            _batchOptionsButton = IconTextButton.Create(AppPresentation.RefreshBatchOptionsText, "icon_nav_param.png", _actionIcons, _commandFont);
            _hintTip.SetToolTip(_refreshButton, AppPresentation.RefreshTasksTip);
            _hintTip.SetToolTip(_batchOptionsButton, AppPresentation.RefreshBatchOptionsTip);
            IconTextButton.AttachImageTip(
                _formatButton,
                this,
                _formatButton.Text,
                AppPresentation.RefreshFormatTip,
                "DB2Sheet.Resources.Snipaste_sql_sheet_format.png",
                ShowOwnedError);
            _taskFilter = new FilterBox { Dock = DockStyle.Fill };
            _taskFilter.SetPlaceholder(AppPresentation.TaskFilterCue);
            _taskFilter.SetTip(_hintTip, AppPresentation.TaskFilterTip);
            _taskFilter.ApplyRequested += (sender, args) => ApplyTaskFilter();

            _tasks = new SheetRefreshOptionsGrid
            {
                Dock = DockStyle.Fill,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                BackgroundColor = SystemColors.Window,
                BorderStyle = BorderStyle.None,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2,
                EnableHeadersVisualStyles = false,
                GridColor = AppPresentation.SoftBorderColor,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                ShowCellToolTips = true,
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = AppPresentation.WorkspaceBackColor,
                    ForeColor = SystemColors.ControlText,
                    SelectionBackColor = AppPresentation.WorkspaceBackColor,
                    SelectionForeColor = SystemColors.ControlText
                },
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = SystemColors.Window,
                    SelectionBackColor = AppPresentation.SelectionBackColor,
                    SelectionForeColor = AppPresentation.SelectionForeColor
                }
            };
            _checkColumn = _tasks.Columns.Add(new DataGridViewCheckBoxColumn
            {
                HeaderText = string.Empty,
                Width = 36,
                ToolTipText = AppPresentation.RefreshSelectAllTip
            });
            _targetColumn = _tasks.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "目标表", Width = 180, ReadOnly = true });
            _summaryColumn = _tasks.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "SQL 摘要", Width = 280, ReadOnly = true });
            _statusColumn = _tasks.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "状态", Width = 48, ReadOnly = true });
            _tasks.Columns[_summaryColumn].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            _optionColumnStart = _tasks.Columns.Count;
            AddOptionColumn(SqlSheetHeader.IncludeCommentsKey);
            AddOptionColumn(SqlSheetHeader.IncludeDataTypesKey);
            AddOptionColumn(SqlSheetHeader.StartCellKey);
            AddOptionColumn(SqlSheetHeader.ClearExtraColumnsKey);
            foreach (DataGridViewColumn column in _tasks.Columns)
                column.SortMode = DataGridViewColumnSortMode.NotSortable;
            _undoOptionItem = new ToolStripMenuItem(AppPresentation.RefreshUndoOptionMenu) { ShortcutKeyDisplayString = "Ctrl+Z" };
            _menuSepAfterUndo = new ToolStripSeparator();
            _copyResultItem = new ToolStripMenuItem(AppPresentation.RefreshCopyResultMenu);
            _taskMenu = new ContextMenuStrip { ShowImageMargin = false };
            _taskMenu.Items.AddRange(new ToolStripItem[]
            {
                _undoOptionItem,
                _menuSepAfterUndo,
                _copyResultItem
            });
            _tasks.ContextMenuStrip = _taskMenu;

            FlowLayoutPanel actions = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = AppPresentation.WorkspaceAccentColor,
                Margin = Padding.Empty
            };
            _refreshButton.Margin = new Padding(0, 0, 6, 0);
            _formatButton.Margin = new Padding(0, 0, 6, 0);
            _batchOptionsButton.Margin = Padding.Empty;
            actions.Controls.Add(_refreshButton);
            actions.Controls.Add(_formatButton);
            actions.Controls.Add(_batchOptionsButton);
            Panel filterSlot = new Panel
            {
                Width = 248,
                MaximumSize = new Size(248, 0),
                Padding = new Padding(0, 4, 8, 4),
                BackColor = AppPresentation.WorkspaceAccentColor
            };
            filterSlot.Controls.Add(_taskFilter);
            Panel actionRow = new Panel
            {
                Dock = DockStyle.Top,
                Height = 36,
                MinimumSize = new Size(0, 36),
                Padding = new Padding(8, 0, 0, 0),
                BackColor = AppPresentation.WorkspaceAccentColor
            };
            actionRow.Controls.Add(actions);
            actionRow.Controls.Add(filterSlot);
            actionRow.Layout += (sender, args) => LayoutActions(actionRow, actions, filterSlot);
            _hintBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 72,
                MinimumSize = new Size(0, 72),
                Padding = new Padding(8, 4, 8, 4)
            };
            _hintBar.Controls.Add(_hint);
            _hintBar.Controls.Add(_logHint);
            _hintBar.Controls.Add(_hintBullet);
            _hintBar.Controls.Add(_logBullet);
            _hintBar.Layout += (sender, args) => LayoutHints();

            Panel right = new Panel { Dock = DockStyle.Fill };
            // 工具行与任务表之间保留独立留白，不延伸强调底色。
            Panel actionGap = new Panel { Dock = DockStyle.Top, Height = 8 };
            right.Controls.Add(_tasks);
            right.Controls.Add(_status);
            right.Controls.Add(actionGap);
            right.Controls.Add(actionRow);
            right.Controls.Add(_hintBar);

            _workspace = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 6
            };
            _workspace.Panel1.Controls.Add(SectionHeader.CreateSection("数据库连接", _connectionTree));
            _workspace.Panel2.Controls.Add(SectionHeader.CreateSection("刷新任务", right));
            Controls.Add(_workspace);
            _headerTip = new RefreshHeaderTip(_tasks, this, OptionTooltip, ShowOwnedError);

            _refreshButton.Click += (sender, args) => RefreshTasks();
            _formatButton.Click += (sender, args) => BeautifySqlSheet();
            _batchOptionsButton.Click += (sender, args) => BatchEditOptions();
            _connectionTree.NoticeChanged += (sender, args) => _status.Text = _connectionTree.Notice;
            _connectionTree.ActionNoticeRequested += OnWorkspaceActionNotice;
            _tasks.CurrentCellDirtyStateChanged += TasksCurrentCellDirtyStateChanged;
            _tasks.CellValueChanged += TasksCellValueChanged;
            _tasks.CellEndEdit += TasksCellEndEdit;
            _tasks.CellBeginEdit += TasksCellBeginEdit;
            _tasks.CellPainting += TasksCellPainting;
            _tasks.ColumnHeaderMouseClick += TasksColumnHeaderMouseClick;
            _tasks.CellClick += TasksCellClick;
            _tasks.CellMouseDown += TasksCellMouseDown;
            _tasks.CellMouseMove += TasksCellMouseMove;
            _tasks.ShiftRangeCheckRequested += rowIndex => BeginInvoke(new Action(() => ApplyShiftRange(rowIndex)));
            _tasks.UndoRequested += UndoLastOptionEdit;
            _taskMenu.Opening += TaskMenuOpening;
            _undoOptionItem.Click += (sender, args) => UndoLastOptionEdit();
            _copyResultItem.Click += CopyResultMessage;
            _tasks.MouseLeave += (sender, args) => _tasks.Cursor = Cursors.Default;
            _tasks.SelectionChanged += TasksSelectionChanged;
            Activated += SheetRefreshFormActivated;
            _workspace.SizeChanged += WorkspaceSizeChanged;
            _workspace.SplitterMoving += (sender, args) => _userDraggingSplit = true;
            _workspace.SplitterMoved += (sender, args) => RememberSplit();
            UpdateModeLabel();
            UpdateActionButtons();
        }

        /// <summary>首次显示在最终布局完成前保持完全透明。</summary>
        protected override bool DeferFirstShow
        {
            get { return true; }
        }

        /// <summary>透明显示之前挡住激活，避免和准备阶段各读一遍 SQL 页。</summary>
        protected override void OnFirstShowOpening()
        {
            _opening = true;
        }

        /// <summary>窗体已经画出来之后，再弹出首次读取留下的重名警告和错误详情。</summary>
        /// <remarks>提示会进入自己的消息循环。打开标记保持到提示结束，避免对话框关掉时重扫。</remarks>
        protected override void OnFirstShowRevealed()
        {
            try
            {
                ShowDeferredFirstScanNotices();
            }
            finally
            {
                _opening = false;
                _skipActivateScan = true;
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(new Action(ReleaseSkippedActivateScan));
                    BeginInvoke(new Action(RestoreConnectionTree));
                }
            }
        }

        /// <summary>
        /// 窗口已经按最终宽度显示，但仍然完全透明。
        /// 在这里摆分栏并读完 SQL 页任务。显示之后再改分割条或逐行填表，会把上一帧留在屏幕上。
        /// </summary>
        protected override void PrepareFirstShow()
        {
            ApplySplit();
            _deferScanNotices = true;
            try
            {
                ScanTasks();
            }
            finally
            {
                _deferScanNotices = false;
            }
        }

        private void SheetRefreshFormActivated(object sender, EventArgs e)
        {
            if (_opening) return;
            if (_skipActivateScan)
            {
                _skipActivateScan = false;
                return;
            }
            if (_activateSuppressDepth > 0 || _scanning || IsDisposed) return;
            if (_tasks.IsCurrentCellInEditMode) return;
            UpdateModeLabel();
            ScanTasks();
        }

        private void ScanTasks()
        {
            if (_scanning) return;
            _scanning = true;
            try
            {
                ScanTasksCore();
            }
            finally
            {
                _scanning = false;
            }
        }

        private void ScanTasksCore()
        {
            _undoStack.Clear();
            Dictionary<int, bool> checks = new Dictionary<int, bool>();
            foreach (TaskRow row in _rows)
                checks[row.Task.SourceColumn] = row.Checked;

            try
            {
                IReadOnlyList<RefreshTaskDefinition> tasks = _taskReader.ReadTasks(_workbook);
                NormalizeHeaders(tasks);
                _rows.Clear();
                foreach (RefreshTaskDefinition task in tasks)
                {
                    bool isChecked = checks.TryGetValue(task.SourceColumn, out bool saved) && saved;
                    _rows.Add(new TaskRow(task, isChecked));
                }
                ApplyRowStates();
                BindRows();
                _scanSummary = _rows.Count == 0
                    ? "SQL 页中未发现有效任务。"
                    : string.Format("发现 {0} 个刷新任务。", _rows.Count);
                if (_tasks.SelectedCells.Count == 0) _status.Text = _scanSummary;
                if (_opening) ShowDuplicateWarning();
                UpdateActionButtons();
            }
            catch (Exception exception)
            {
                _rows.Clear();
                BindRows();
                UpdateActionButtons();
                _scanSummary = exception.Message;
                _status.Text = exception.Message;
                ShowOwnedError(exception);
            }
        }

        /// <summary>把解析时规范过的特殊参数写回首行，避免下次再读到旧写法。</summary>
        private void NormalizeHeaders(IReadOnlyList<RefreshTaskDefinition> tasks)
        {
            foreach (RefreshTaskDefinition task in tasks)
            {
                if (!task.OptionsNormalized || !string.IsNullOrEmpty(task.OptionsError)) continue;
                try
                {
                    _taskReader.WriteColumnHeader(_workbook, task.SourceColumn, HeaderText(task));
                }
                catch (Exception exception)
                {
                    ShowOwnedError(exception);
                    return;
                }
            }
        }

        /// <summary>弹出错误详情时先挡住激活事件，避免对话框关闭后立刻重扫并打断当前编辑。</summary>
        /// <remarks>首次读取时窗体还是透明的，只记下异常，等窗体显示后再弹。</remarks>
        private void ShowOwnedError(Exception exception)
        {
            if (_deferScanNotices)
            {
                Exception captured = exception;
                _deferredScanNotices.Add(() => ShowOwnedError(captured));
                return;
            }

            PushActivateSuppress();
            try
            {
                MessageDialog.Error(this, exception);
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        /// <summary>增加一层激活重扫抑制。与 <see cref="PopActivateSuppress"/> 成对使用。</summary>
        private void PushActivateSuppress()
        {
            _activateSuppressDepth++;
        }

        /// <summary>去掉一层激活重扫抑制。层数已经为 0 时不再减少。</summary>
        private void PopActivateSuppress()
        {
            if (_activateSuppressDepth > 0) _activateSuppressDepth--;
        }

        /// <summary>清掉“显示后跳过一次激活重扫”的标记。窗体已经释放时什么也不做。</summary>
        private void ReleaseSkippedActivateScan()
        {
            if (IsDisposed) return;
            _skipActivateScan = false;
        }

        /// <summary>按首次读取时的顺序弹出延后的重名警告和错误详情。</summary>
        private void ShowDeferredFirstScanNotices()
        {
            if (_deferredScanNotices.Count == 0) return;
            Action[] notices = _deferredScanNotices.ToArray();
            _deferredScanNotices.Clear();
            foreach (Action notice in notices)
                notice();
        }

        /// <summary>目标表重名时提示。首次读取先记下，等窗体显示后再弹。</summary>
        private void ShowDuplicateWarning()
        {
            string message = SqlSheetHeader.DescribeDuplicateTargets(_rows.Select(item => item.Task).ToList());
            if (string.IsNullOrEmpty(message)) return;
            if (_deferScanNotices)
            {
                _deferredScanNotices.Add(ShowDuplicateWarning);
                return;
            }

            PushActivateSuppress();
            try
            {
                MessageDialog.Warn(this, message, "批量刷新");
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        private void ApplyRowStates()
        {
            Dictionary<string, string> duplicateMessages = DuplicateMessages();
            foreach (TaskRow row in _rows)
            {
                row.DuplicateMessage = duplicateMessages.TryGetValue(row.Task.TargetSheetName ?? string.Empty, out string message)
                    ? message
                    : string.Empty;
                ApplyCheckState(row);
            }
        }

        private Dictionary<string, string> DuplicateMessages()
        {
            Dictionary<string, string> messages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string text = SqlSheetHeader.DescribeDuplicateTargets(_rows.Select(item => item.Task).ToList());
            if (string.IsNullOrEmpty(text)) return messages;
            foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (TaskRow row in _rows)
                {
                    if (line.IndexOf("“" + row.Task.TargetSheetName + "”", StringComparison.OrdinalIgnoreCase) >= 0)
                        messages[row.Task.TargetSheetName] = line;
                }
            }
            return messages;
        }

        private static void ApplyCheckState(TaskRow row)
        {
            if (!string.IsNullOrEmpty(row.DuplicateMessage))
            {
                row.State = TaskVisualState.Error;
                row.Message = row.DuplicateMessage;
                return;
            }
            if (!string.IsNullOrEmpty(row.Task.OptionsError))
            {
                row.State = TaskVisualState.Error;
                row.Message = row.Task.OptionsError;
                return;
            }
            if (!row.Checked)
            {
                row.State = TaskVisualState.None;
                row.Message = "未选择";
                return;
            }
            if (row.State == TaskVisualState.Success || row.State == TaskVisualState.Truncated) return;
            row.State = TaskVisualState.Pending;
            row.Message = "待刷新";
        }

        private void BindRows()
        {
            _rangeAnchor = -1;
            _binding = true;
            try
            {
                _tasks.Rows.Clear();
                EnsureOptionColumns();
                foreach (TaskRow row in _rows)
                {
                    int index = _tasks.Rows.Add();
                    DataGridViewRow gridRow = _tasks.Rows[index];
                    gridRow.Tag = row;
                    gridRow.Cells[_checkColumn].Value = row.Checked;
                    DecorateRow(gridRow, row);
                }
            }
            finally
            {
                _binding = false;
            }

            ApplyTaskFilter();
            _tasks.InvalidateColumn(_statusColumn);
        }

        /// <summary>保证已知参数两列始终存在，其他键按第一次出现的顺序各占一列。</summary>
        private void EnsureOptionColumns()
        {
            List<string> keys = new List<string>
            {
                SqlSheetHeader.IncludeCommentsKey,
                SqlSheetHeader.IncludeDataTypesKey,
                SqlSheetHeader.StartCellKey,
                SqlSheetHeader.ClearExtraColumnsKey
            };
            foreach (TaskRow row in _rows)
            {
                foreach (SqlSheetOption option in SqlSheetHeader.SplitOptions(row.Task.OptionsText))
                {
                    if (option.Key.Length == 0 || ContainsKey(keys, option.Key)) continue;
                    keys.Add(option.Key);
                }
            }

            if (SameOptionKeys(keys)) return;
            while (_tasks.Columns.Count > _optionColumnStart)
                _tasks.Columns.RemoveAt(_tasks.Columns.Count - 1);
            _optionKeys.Clear();
            foreach (string key in keys)
                AddOptionColumn(key);
        }

        /// <summary>在界面线程为任务参数添加可编辑列，并用参数名称组成表头说明。</summary>
        private void AddOptionColumn(string key)
        {
            DataGridViewColumn column = IsBooleanOption(key)
                ? (DataGridViewColumn)new DataGridViewComboBoxColumn { CellTemplate = new SheetRefreshBooleanCell() }
                : new DataGridViewTextBoxColumn();
            DataGridViewComboBoxColumn booleanColumn = column as DataGridViewComboBoxColumn;
            if (booleanColumn != null && booleanColumn.Items.Count == 0)
                booleanColumn.Items.AddRange("是", "否");
            column.HeaderText = key;
            column.Width = 120;
            column.ReadOnly = false;
            column.SortMode = DataGridViewColumnSortMode.NotSortable;
            column.HeaderCell.ToolTipText = IsBooleanOption(key) || key == SqlSheetHeader.StartCellKey
                ? string.Empty : key + "\r\n" + OptionTooltip(key);
            _tasks.Columns.Add(column);
            _optionKeys.Add(key);
        }

        /// <summary>仅三个已知布尔参数限制为是、否；起始位置及未知参数保持文本编辑。</summary>
        private static bool IsBooleanOption(string key)
        {
            return SheetRefreshOptionBatch.IsBooleanOption(key);
        }

        private bool SameOptionKeys(IReadOnlyList<string> keys)
        {
            if (keys.Count != _optionKeys.Count) return false;
            for (int i = 0; i < keys.Count; i++)
            {
                if (!string.Equals(keys[i], _optionKeys[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private static bool ContainsKey(IReadOnlyList<string> keys, string key)
        {
            foreach (string item in keys)
            {
                if (string.Equals(item, key, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>按 SQL 页参数选择固定说明，未知参数仍保留原键名。</summary>
        private static string OptionTooltip(string key)
        {
            if (key == SqlSheetHeader.StartCellKey)
                return AppPresentation.RefreshStartCellTip;
            if (key == SqlSheetHeader.ClearExtraColumnsKey)
                return AppPresentation.RefreshClearColumnsTip;
            if (key == SqlSheetHeader.IncludeCommentsKey)
                return AppPresentation.RefreshIncludeCommentsTip;
            if (key == SqlSheetHeader.IncludeDataTypesKey)
                return AppPresentation.RefreshIncludeTypesTip;
            return AppPresentation.RefreshOtherOptionTip;
        }

        private static string OptionDisplay(RefreshTaskDefinition task, string key)
        {
            return SheetRefreshOptionBatch.OptionDisplay(task, key);
        }

        /// <summary>按勾选任务批量刷新。没有当前连接时先说明如何设置，不开始刷新。</summary>
        /// <remarks>没有连接方案时指向连接管理新建；有方案但未设当前连接时指向左侧列表右键。批次退出后重新检查日志入口，失败或取消时创建的日志也可查看。</remarks>
        private void RefreshTasks()
        {
            if (!_tasks.EndEdit()) return;
            ConnectionProfileSnapshot connection = _connectionTree.ExecutionConnection();
            if (connection == null)
            {
                MessageDialog.Warn(
                    this,
                    _connectionTree.HasConnectionProfiles
                        ? AppPresentation.SetCurrentConnectionPrompt
                        : AppPresentation.NoConnectionPrompt,
                    "批量刷新");
                return;
            }

            string duplicateMessage = SqlSheetHeader.DescribeDuplicateTargets(_rows.Select(item => item.Task).ToList());
            if (!string.IsNullOrEmpty(duplicateMessage))
            {
                MessageDialog.Warn(this, duplicateMessage, "批量刷新");
                return;
            }

            List<TaskRow> selected = _rows.Where(item => item.Checked).ToList();
            if (selected.Count == 0)
            {
                MessageDialog.Info(this, "请选择要刷新的任务。", "批量刷新");
                return;
            }

            List<RefreshTaskDefinition> executable = selected
                .Where(item => string.IsNullOrEmpty(item.Task.OptionsError))
                .Select(item => item.Task)
                .ToList();
            string optionErrors = DescribeOptionErrors(selected);
            if (executable.Count == 0)
            {
                MessageDialog.Warn(
                    this,
                    "已勾选的任务参数有误，不能刷新。" + Environment.NewLine + Environment.NewLine + optionErrors,
                    "批量刷新");
                return;
            }

            if (!ConfirmRefresh(executable.Count, optionErrors)) return;

            // 写入会激活目标表。抑制到结果和结束说明都结束，避免内层对话框提前放开重扫。
            PushActivateSuppress();
            try
            {
                BatchRefreshResult result = _operationRunner.Run(
                    this,
                    "批量刷新 Sheet",
                    true,
                    (progress, token) => _refreshService.RefreshAsync(
                        _workbook,
                        connection,
                        executable,
                        _settings.Get(CoreSettings.BatchMode),
                        _settings.Get(CoreSettings.MaxParallelism),
                        _settings.Get(CoreSettings.MaxExportRows),
                        _settings.Get(CoreSettings.ResultBlockSize),
                        _settings.Get(CoreSettings.QueryTimeoutSeconds),
                        Guid.NewGuid().ToString("N"),
                        progress,
                        token));
                ApplyResults(result);
            }
            catch (OperationCanceledException)
            {
                _status.Text = "批量刷新已取消。";
            }
            catch (Exception exception)
            {
                _status.Text = exception.Message;
                ShowOwnedError(exception);
            }
            finally
            {
                PopActivateSuppress();
                try { UpdateModeLabel(); }
                catch (Exception exception) { ShowOwnedError(exception); }
            }
        }

        /// <summary>列出已勾选且参数有误的任务。没有这类任务时为空。</summary>
        /// <param name="selected">当前勾选的任务行。</param>
        /// <returns>每个错误一行。句式与重名提示一致。没有错误时为空。</returns>
        private static string DescribeOptionErrors(IReadOnlyList<TaskRow> selected)
        {
            StringBuilder message = new StringBuilder();
            foreach (TaskRow row in selected)
            {
                string error = row.Task.OptionsError;
                if (string.IsNullOrEmpty(error)) continue;
                if (message.Length > 0) message.AppendLine();
                message.Append("目标表“");
                message.Append(row.Task.TargetSheetName);
                message.Append("”：");
                message.Append(error);
                if (!error.EndsWith("。", StringComparison.Ordinal)) message.Append("。");
            }

            return message.ToString();
        }

        /// <summary>执行前让用户确认。取消则不开始刷新。</summary>
        /// <param name="executableCount">参数有效、实际会执行的任务数。</param>
        /// <param name="optionErrors">已勾选但参数有误、将跳过的说明。没有时为空。</param>
        /// <returns>用户选择「是」时为 true。</returns>
        private bool ConfirmRefresh(int executableCount, string optionErrors)
        {
            string message = "确定刷新已勾选的 " + executableCount.ToString() + " 个任务吗？";
            if (!string.IsNullOrEmpty(optionErrors))
                message += Environment.NewLine + optionErrors;

            PushActivateSuppress();
            try
            {
                return MessageDialog.Confirm(this, message, "批量刷新");
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        private void ApplyResults(BatchRefreshResult result)
        {
            Dictionary<string, RefreshTaskResult> byId = result.Tasks.ToDictionary(item => item.Task.Id, StringComparer.OrdinalIgnoreCase);
            foreach (TaskRow row in _rows)
            {
                if (!row.Checked || !string.IsNullOrEmpty(row.Task.OptionsError)) continue;
                if (!byId.TryGetValue(row.Task.Id, out RefreshTaskResult taskResult)) continue;
                if (taskResult.Succeeded && taskResult.IsTruncated)
                {
                    row.State = TaskVisualState.Truncated;
                    row.Message = taskResult.Message;
                }
                else if (taskResult.Succeeded)
                {
                    row.State = TaskVisualState.Success;
                    row.Message = taskResult.Message;
                }
                else
                {
                    row.State = TaskVisualState.Error;
                    row.Message = taskResult.Message;
                }
            }

            int succeeded = result.Tasks.Count(item => item.Succeeded && !item.IsTruncated);
            int truncated = result.Tasks.Count(item => item.Succeeded && item.IsTruncated);
            int failed = result.Tasks.Count(item => !item.Succeeded && !item.Skipped);
            _scanSummary = string.Format("刷新完成：成功 {0}，失败 {1}，截断 {2}。", succeeded, failed, truncated);
            _status.Text = _scanSummary;
            foreach (DataGridViewRow gridRow in _tasks.Rows)
            {
                TaskRow row = gridRow.Tag as TaskRow;
                if (row != null) DecorateRow(gridRow, row);
            }
            _tasks.InvalidateColumn(_statusColumn);
            ShowRefreshSummary(result);
        }

        /// <summary>刷新正常结束后按失败、截断、成功列出每张表。取消或异常不走这里。</summary>
        /// <param name="result">本次各任务的结果。跳过的任务不列入。</param>
        /// <remarks>有失败或截断时用警告图标，否则用成功图标。</remarks>
        private void ShowRefreshSummary(BatchRefreshResult result)
        {
            List<RefreshTaskResult> failed = result.Tasks.Where(item => !item.Succeeded && !item.Skipped).ToList();
            List<RefreshTaskResult> truncated = result.Tasks.Where(item => item.Succeeded && item.IsTruncated).ToList();
            List<RefreshTaskResult> succeeded = result.Tasks.Where(item => item.Succeeded && !item.IsTruncated).ToList();

            MessageTable table = new MessageTable
            {
                Columns = new[] { "状态", "目标表", "说明" }
            };
            AddSummaryRows(table, "失败", failed, item => SingleLine(item.Message));
            AddSummaryRows(table, "截断", truncated, item => SingleLine(item.Message));
            AddSummaryRows(table, "成功", succeeded, item => string.Format("{0:N0} 行", item.RowsWritten));

            PushActivateSuppress();
            try
            {
                MessageDialog.Show(this, new MessageOptions
                {
                    Kind = failed.Count > 0 || truncated.Count > 0 ? MessageKind.Warning : MessageKind.Success,
                    Title = "批量刷新",
                    Body = string.Format("刷新完成：失败 {0}，截断 {1}，成功 {2}。", failed.Count, truncated.Count, succeeded.Count),
                    Table = table
                });
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        /// <summary>把一类任务追加成表格行。说明里的换行收成空格，保证一行一条。</summary>
        private static void AddSummaryRows(
            MessageTable table,
            string status,
            IEnumerable<RefreshTaskResult> items,
            Func<RefreshTaskResult, string> detail)
        {
            foreach (RefreshTaskResult item in items)
            {
                string name = item.Task == null ? string.Empty : item.Task.TargetSheetName ?? string.Empty;
                table.Rows.Add(new MessageTableRow(Color.Empty, status, name, detail(item) ?? string.Empty));
            }
        }

        private static string SingleLine(string text)
        {
            return string.IsNullOrEmpty(text)
                ? string.Empty
                : text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        /// <summary>表头复选框：未全选时全选，已全选时全不选。没有任务时不改变勾选。</summary>
        /// <remarks>在绑定期间写入勾选值，并刷新当前单元格，避免它把点击前的未勾写回去。</remarks>
        private void ToggleSelection()
        {
            if (_tasks.IsDisposed) return;
            int visible;
            int checkedVisible;
            CountVisibleChecks(out visible, out checkedVisible);
            if (visible == 0) return;
            bool select = checkedVisible < visible;
            _tasks.EndEdit();
            _binding = true;
            try
            {
                foreach (DataGridViewRow gridRow in _tasks.Rows)
                {
                    if (!gridRow.Visible) continue;
                    WriteChecked(gridRow, select);
                }
            }
            finally
            {
                _binding = false;
            }

            _tasks.RefreshEdit();
            InvalidateHeaderCheck();
            _status.Text = _scanSummary;
            UpdateActionButtons();
        }

        /// <summary>行勾选变化后重画表头复选框。</summary>
        private void InvalidateHeaderCheck()
        {
            if (_tasks.IsDisposed) return;
            _tasks.InvalidateCell(_checkColumn, -1);
        }

        /// <summary>创建独立的说明段落，复用链接分派；控件随窗体释放。</summary>
        /// <returns>须在 UI 线程布局的链接标签。</returns>
        private LinkLabel CreateHintLabel()
        {
            LinkLabel label = new LinkLabel
            {
                ForeColor = SystemColors.GrayText,
                Font = _hintFont,
                TextAlign = ContentAlignment.TopLeft,
                LinkBehavior = LinkBehavior.AlwaysUnderline,
                LinkColor = AppPresentation.LinkColor,
                ActiveLinkColor = AppPresentation.LinkColor,
                VisitedLinkColor = AppPresentation.LinkColor,
                UseMnemonic = false,
                TabStop = false,
                Margin = Padding.Empty
            };
            label.LinkClicked += HintLinkClicked;
            return label;
        }

        /// <summary>创建独立列表圆点，不改变正文链接的字符索引；随窗体释放。</summary>
        private Label CreateHintBullet()
        {
            return new Label { Text = "\u2022", Font = _hintFont, ForeColor = SystemColors.GrayText,
                TextAlign = ContentAlignment.TopLeft, Margin = Padding.Empty, AutoSize = false };
        }

        /// <summary>在 UI 线程按段落实测高度均分留白；折行时增高说明区，不读取工作簿。</summary>
        private void LayoutHints()
        {
            if (_layingOutHeader || _hintBar.IsDisposed) return;
            _layingOutHeader = true;
            try
            {
                int indent = ScaleLogical(_hintBar, 14);
                int left = ScaleLogical(_hintBar, 8);
                int width = Math.Max(1, _hintBar.ClientSize.Width - left * 2 - indent);
                int hintHeight = _hint.GetPreferredSize(new Size(width, 0)).Height;
                bool hasLog = !string.IsNullOrEmpty(_logHint.Text);
                int logHeight = hasLog ? _logHint.GetPreferredSize(new Size(width, 0)).Height : 0;
                int gaps = hasLog ? 3 : 2;
                int minimumGap = ScaleLogical(_hintBar, 8);
                int height = Math.Max(ScaleLogical(_hintBar, 72),
                    hintHeight + logHeight + minimumGap * gaps);
                if (_hintBar.Height != height) _hintBar.Height = height;
                int spare = height - hintHeight - logHeight;
                int top = spare / gaps;
                _hint.SetBounds(left + indent, top, width, hintHeight);
                _hintBullet.SetBounds(left, top, indent, hintHeight);
                _logHint.Visible = hasLog;
                _logBullet.Visible = hasLog;
                if (hasLog)
                {
                    int logTop = hintHeight + spare * 2 / gaps;
                    _logHint.SetBounds(left + indent, logTop, width, logHeight);
                    _logBullet.SetBounds(left, logTop, indent, logHeight);
                }
            }
            finally { _layingOutHeader = false; }
        }

        /// <summary>在 UI 线程优先保留完整按钮，搜索框按剩余宽度缩窄；不改变筛选状态。</summary>
        /// <param name="row">工具行，最小高度随宿主缩放。</param>
        /// <param name="actions">沿用的按钮流容器。</param>
        /// <param name="filterSlot">带搜索框的右侧容器，最大宽度随宿主缩放。</param>
        private void LayoutActions(Panel row, FlowLayoutPanel actions, Panel filterSlot)
        {
            if (_layingOutActions || row.IsDisposed) return;
            _layingOutActions = true;
            try
            {
                Size refresh = _refreshButton.GetPreferredSize(Size.Empty);
                Size format = _formatButton.GetPreferredSize(Size.Empty);
                Size batch = _batchOptionsButton.GetPreferredSize(Size.Empty);
                row.Padding = new Padding(ScaleLogical(row, 8), 0, 0, 0);
                filterSlot.Padding = new Padding(0, ScaleLogical(row, 4), ScaleLogical(row, 8), ScaleLogical(row, 4));
                int buttonHeight = Math.Max(refresh.Height, Math.Max(format.Height, batch.Height));
                int buttonWidth = refresh.Width + _refreshButton.Margin.Horizontal
                    + format.Width + _formatButton.Margin.Horizontal
                    + batch.Width + _batchOptionsButton.Margin.Horizontal;
                int height = Math.Max(ScaleLogical(row, 36),
                    Math.Max(buttonHeight, _taskFilter.GetPreferredSize(Size.Empty).Height) + filterSlot.Padding.Vertical);
                if (row.Height != height) row.Height = height;
                actions.Padding = new Padding(0, (height - buttonHeight) / 2, 0, 0);
                actions.SetBounds(row.Padding.Left, 0, buttonWidth, height);
                int left = actions.Right + row.Padding.Left;
                filterSlot.MaximumSize = new Size(ScaleLogical(row, 248), 0);
                int filterWidth = Math.Min(filterSlot.MaximumSize.Width, Math.Max(0, row.ClientSize.Width - left));
                filterSlot.SetBounds(row.ClientSize.Width - filterWidth, 0, filterWidth, height);
            }
            finally { _layingOutActions = false; }
        }

        /// <summary>重写执行参数，并在独立段落显示绑定工作簿已有的日志入口。</summary>
        /// <remarks>只在界面线程调用。激活重扫前、刷新结束及从参数设置返回后重写；检查日志不创建工作表。</remarks>
        private void UpdateModeLabel()
        {
            List<Tuple<int, int, string>> links = new List<Tuple<int, int, string>>();
            StringBuilder text = new StringBuilder();
            text.Append("执行方式：");
            BatchExecutionMode mode = _settings.Get(CoreSettings.BatchMode);
            if (mode == BatchExecutionMode.Parallel)
            {
                AppendSettingValue(text, links, "并行", CoreSettings.BatchMode.Key);
                text.Append("，最大并发 ");
                AppendSettingValue(text, links, _settings.Get(CoreSettings.MaxParallelism).ToString(), CoreSettings.MaxParallelism.Key);
                text.Append("。");
            }
            else
            {
                AppendSettingValue(text, links, "串行", CoreSettings.BatchMode.Key);
                text.Append("。");
            }

            text.Append("导入Excel最大行数：");
            AppendSettingValue(text, links, _settings.Get(CoreSettings.MaxExportRows).ToString(), CoreSettings.MaxExportRows.Key);
            text.Append("。查询超时：");
            AppendSettingValue(text, links, _settings.Get(CoreSettings.QueryTimeoutSeconds).ToString(), CoreSettings.QueryTimeoutSeconds.Key);
            text.Append(" 秒。");
            bool hasLog = BatchRefreshAudit.Exists(_workbook);
            ApplySettingLinks(_hint, text.ToString(), links);
            _logHint.Links.Clear();
            _logHint.Text = hasLog ? AppPresentation.RefreshLogHintPrefix + BatchRefreshAudit.SheetName : string.Empty;
            if (hasLog)
                _logHint.Links.Add(AppPresentation.RefreshLogHintPrefix.Length,
                    BatchRefreshAudit.SheetName.Length, BatchRefreshAudit.SheetName);
            _hintTip.SetToolTip(_logHint, AppPresentation.RefreshLogTip);
            LayoutHints();
        }

        /// <summary>分派参数链接和日志链接；日志显示跳转成功后关闭刷新窗体，失败时保留窗体。</summary>
        /// <param name="sender">说明标签。</param>
        /// <param name="e">被点的链接。链接数据为设置键或日志入口标识。</param>
        /// <remarks>只在界面线程调用，打开期间抑制激活重扫。参数设置关闭后重写说明及状态圆点，不重新读取 SQL 页；日志跳转失败不关闭窗体。</remarks>
        private void HintLinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (e.Link != null)
                e.Link.Visited = false;
            string key = e.Link == null ? null : e.Link.LinkData as string;
            if (key == BatchRefreshAudit.SheetName)
            {
                bool shown = false;
                PushActivateSuppress();
                try
                {
                    shown = BatchRefreshAudit.Show(_workbook);
                    if (!shown)
                    {
                        MessageDialog.Info(this, AppPresentation.RefreshLogEmpty, "刷新日志");
                        UpdateModeLabel();
                    }
                }
                catch (Exception exception) { ShowOwnedError(exception); }
                finally { PopActivateSuppress(); }
                if (shown) Close();
                return;
            }
            if (string.IsNullOrEmpty(key) || _openSetting == null) return;
            PushActivateSuppress();
            try
            {
                _openSetting(this, key);
            }
            finally
            {
                PopActivateSuppress();
            }

            UpdateModeLabel();
            if (!_tasks.IsDisposed)
                _tasks.InvalidateColumn(_statusColumn);
        }

        private void TasksCurrentCellDirtyStateChanged(object sender, EventArgs e)
        {
            if (_tasks.IsCurrentCellDirty && _tasks.CurrentCell is DataGridViewCheckBoxCell)
                _tasks.CommitEdit(DataGridViewDataErrorContexts.Commit);
        }

        private void TasksCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_binding || e.RowIndex < 0 || e.ColumnIndex != _checkColumn) return;
            TaskRow row = _tasks.Rows[e.RowIndex].Tag as TaskRow;
            if (row == null) return;
            object checkValue = _tasks.Rows[e.RowIndex].Cells[_checkColumn].Value;
            row.Checked = checkValue is bool && (bool)checkValue;
            ApplyCheckState(row);
            InvalidateHeaderCheck();
            DecorateRow(_tasks.Rows[e.RowIndex], row);
            _tasks.InvalidateRow(e.RowIndex);
            _rangeAnchor = e.RowIndex;
            _rangeAnchorChecked = row.Checked;
            TasksSelectionChanged(this, EventArgs.Empty);
            UpdateActionButtons();
        }

        /// <summary>在 UI 线程记录原始草稿边界；不在原生 BeginEdit 回调内替换当前单元格。</summary>
        private void TasksCellBeginEdit(object sender, DataGridViewCellCancelEventArgs e)
        {
            if (e.ColumnIndex >= _optionColumnStart && e.RowIndex >= 0)
            {
                _editingOptionCell = _tasks.Rows[e.RowIndex].Cells[e.ColumnIndex];
                _editingOptionValue = _editingOptionCell.Value;
                return;
            }
            if (e.ColumnIndex == _checkColumn) return;
            e.Cancel = true;
        }

        /// <summary>参数唯一的工作簿回写入口：取消、未改动和未选择合法值均恢复原值，失败也恢复任务原文。</summary>
        /// <remarks>由宿主 UI 线程同步执行 Excel COM 写入；先清编辑边界以免状态装饰覆盖下一次编辑草稿。</remarks>
        private void TasksCellEndEdit(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < _optionColumnStart) return;
            DataGridViewRow gridRow = _tasks.Rows[e.RowIndex];
            DataGridViewCell cell = gridRow.Cells[e.ColumnIndex];
            if (!ReferenceEquals(cell, _editingOptionCell)) return;
            object original = _editingOptionValue;
            _editingOptionCell = null;
            _editingOptionValue = null;
            if (_binding || _tasks.CancellingOptionEdit
                || (cell is SheetRefreshBooleanCell && !SheetRefreshBooleanCell.IsValid(cell.Value)))
            {
                cell.Value = original;
                return;
            }
            if (Equals(cell.Value, original)) return;
            TaskRow row = gridRow.Tag as TaskRow;
            if (row == null) return;
            string previousHeader = HeaderText(row.Task);
            string edited = CollectOptions(gridRow);
            SqlSheetHeader header = SqlSheetHeader.ParseOptions(row.Task.TargetSheetName, edited);
            try
            {
                _taskReader.WriteColumnHeader(_workbook, row.Task.SourceColumn, header.HeaderText);
            }
            catch (Exception exception)
            {
                DecorateRow(gridRow, row);
                _status.Text = exception.Message;
                ShowOwnedError(exception);
                return;
            }

            if (!string.Equals(previousHeader, header.HeaderText, StringComparison.Ordinal))
            {
                _undoStack.Push(new OptionUndoEntry(
                    "编辑参数",
                    new[] { new OptionUndoItem(row.Task.SourceColumn, row.Task.TargetSheetName, previousHeader) }));
            }

            row.Task = ReplaceOptions(row.Task, header);
            RefreshAllOptionRowsAfterWrite();
        }

        /// <summary>右键点击任务行时选中该行，供后续右键菜单操作使用。</summary>
        private void TasksCellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0 || e.ColumnIndex < 0) return;
            DataGridViewCell cell = _tasks.Rows[e.RowIndex].Cells[e.ColumnIndex];
            _tasks.ClearSelection();
            _tasks.CurrentCell = cell;
            _tasks.Rows[e.RowIndex].Selected = true;
        }

        /// <summary>
        /// 把起点那次的勾选结果写到起点与所点行之间（跳过筛选隐藏行）。没有可用起点时切换所点行并记为起点。
        /// </summary>
        /// <param name="rowIndex">这次 Shift 点击的任务行。</param>
        private void ApplyShiftRange(int rowIndex)
        {
            if (!_tasks.IsDisposed && _tasks.IsCurrentCellInEditMode)
            {
                if (_tasks.CurrentCell is DataGridViewCheckBoxCell)
                    _tasks.EndEdit();
                else
                    _tasks.CancelOptionEdit();
            }

            if (_tasks.IsDisposed || rowIndex < 0 || rowIndex >= _tasks.Rows.Count) return;
            if (!_tasks.Rows[rowIndex].Visible) return;

            if (_rangeAnchor < 0 || _rangeAnchor >= _tasks.Rows.Count || !_tasks.Rows[_rangeAnchor].Visible)
            {
                TaskRow row = _tasks.Rows[rowIndex].Tag as TaskRow;
                if (row == null) return;
                _binding = true;
                try
                {
                    WriteChecked(_tasks.Rows[rowIndex], !row.Checked);
                }
                finally
                {
                    _binding = false;
                }
                _tasks.RefreshEdit();
                InvalidateHeaderCheck();
                _tasks.InvalidateColumn(_statusColumn);
                _rangeAnchor = rowIndex;
                _rangeAnchorChecked = row.Checked;
                TasksSelectionChanged(this, EventArgs.Empty);
                UpdateActionButtons();
                return;
            }

            int start = Math.Min(_rangeAnchor, rowIndex);
            int end = Math.Max(_rangeAnchor, rowIndex);
            bool select = _rangeAnchorChecked;
            _binding = true;
            try
            {
                for (int i = start; i <= end; i++)
                {
                    if (_tasks.Rows[i].Visible)
                        WriteChecked(_tasks.Rows[i], select);
                }
            }
            finally
            {
                _binding = false;
            }

            _tasks.RefreshEdit();
            InvalidateHeaderCheck();
            _tasks.InvalidateColumn(_statusColumn);
            TasksSelectionChanged(this, EventArgs.Empty);
            UpdateActionButtons();
        }

        /// <summary>把一行的勾选结果写进任务和勾选框，并刷新该行颜色。</summary>
        /// <param name="gridRow">任务列表中的一行。</param>
        /// <param name="select">这一行要变成的勾选结果。</param>
        /// <remarks>调用方在绑定期间调用，避免勾选框把这次写入再报一遍。</remarks>
        private void WriteChecked(DataGridViewRow gridRow, bool select)
        {
            TaskRow row = gridRow.Tag as TaskRow;
            if (row == null) return;
            row.Checked = select;
            ApplyCheckState(row);
            gridRow.Cells[_checkColumn].Value = select;
            DecorateRow(gridRow, row);
            if (gridRow.DataGridView != null)
                gridRow.DataGridView.InvalidateRow(gridRow.Index);
        }

        /// <summary>只有点在任务单元格上才弹出菜单，并按当前状态刷新撤销与复制动作。</summary>
        private void TaskMenuOpening(object sender, CancelEventArgs e)
        {
            Point point = _tasks.PointToClient(Cursor.Position);
            DataGridView.HitTestInfo hit = _tasks.HitTest(point.X, point.Y);
            if (hit.Type != DataGridViewHitTestType.Cell || hit.RowIndex < 0 || hit.ColumnIndex < 0)
            {
                _contextRow = null;
                e.Cancel = true;
                return;
            }

            _contextRow = _tasks.Rows[hit.RowIndex].Tag as TaskRow;
            if (_contextRow == null)
            {
                e.Cancel = true;
                return;
            }

            _undoOptionItem.Enabled = _undoStack.Count > 0;
            _copyResultItem.Enabled = !string.IsNullOrEmpty(_contextRow.Message);
        }

        /// <summary>把右键所在任务行的结果说明写入剪贴板。</summary>
        /// <remarks>剪贴板偶发占用时不打断操作。</remarks>
        private void CopyResultMessage(object sender, EventArgs e)
        {
            TaskRow row = _contextRow;
            if (row == null || string.IsNullOrEmpty(row.Message)) return;
            try
            {
                Clipboard.SetText(row.Message);
                ShowWorkspaceNotice("已复制结果信息");
            }
            catch (Exception)
            {
                // 剪贴板偶发占用；复制失败不打断操作。
            }
        }

        private void TasksCellClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0) return;
            if ((Control.ModifierKeys & (Keys.Shift | Keys.Control | Keys.Alt)) != Keys.None) return;

            TaskRow row = _tasks.Rows[e.RowIndex].Tag as TaskRow;
            if (row == null) return;
            if (e.ColumnIndex == _targetColumn) JumpToTarget(row);
            else if (e.ColumnIndex == _summaryColumn) JumpToSql(row);
        }

        private void TasksCellMouseMove(object sender, DataGridViewCellMouseEventArgs e)
        {
            bool link = e.RowIndex >= 0 && (e.ColumnIndex == _targetColumn || e.ColumnIndex == _summaryColumn);
            Cursor next = link ? Cursors.Hand : Cursors.Default;
            if (_tasks.Cursor != next) _tasks.Cursor = next;
        }

        /// <summary>激活 SQL 页并选中该任务命令开始的单元格。</summary>
        private void JumpToSql(TaskRow row)
        {
            int excelRow = row.Task.SqlCommandRow < 2 ? 2 : row.Task.SqlCommandRow;
            try
            {
                _taskReader.ActivateSqlCell(_workbook, row.Task.SourceColumn, excelRow);
            }
            catch (Exception exception)
            {
                ShowOwnedError(exception);
            }
        }

        /// <summary>激活目标工作表。表还不存在时只提示，不创建。</summary>
        private void JumpToTarget(TaskRow row)
        {
            try
            {
                if (_taskReader.TryActivateWorksheet(_workbook, row.Task.TargetSheetName)) return;
                PushActivateSuppress();
                try
                {
                    MessageDialog.Info(
                        this,
                        "目标表“" + row.Task.TargetSheetName + "”还不存在，刷新时会创建。",
                        "批量刷新");
                }
                finally
                {
                    PopActivateSuppress();
                }
            }
            catch (Exception exception)
            {
                ShowOwnedError(exception);
            }
        }

        /// <summary>点击勾选列表头时全选或全不选。</summary>
        /// <remarks>延后到这次点击处理完再改勾选。否则当前行的复选框会在全选之后被拨回去。</remarks>
        private void TasksColumnHeaderMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex != _checkColumn || e.Button != MouseButtons.Left) return;
            BeginInvoke(new Action(ToggleSelection));
        }

        private void TasksCellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0)
            {
                if (e.ColumnIndex == _checkColumn) PaintHeaderCheck(e);
                return;
            }
            if (e.ColumnIndex == _targetColumn || e.ColumnIndex == _summaryColumn)
            {
                PaintTaskMatch(e);
                return;
            }

            if (e.ColumnIndex != _statusColumn) return;
            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            TaskRow row = _tasks.Rows[e.RowIndex].Tag as TaskRow;
            Color? color = StatusColor(row);
            if (color.HasValue)
            {
                int size = Math.Min(14, Math.Max(8, e.CellBounds.Height - 10));
                Rectangle box = new Rectangle(
                    e.CellBounds.X + (e.CellBounds.Width - size) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - size) / 2,
                    size,
                    size);
                SmoothingMode smoothing = e.Graphics.SmoothingMode;
                using (Region previousClip = e.Graphics.Clip)
                {
                    e.Graphics.SetClip(e.CellBounds, CombineMode.Intersect);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (SolidBrush brush = new SolidBrush(color.Value))
                    {
                        e.Graphics.FillEllipse(brush, box);
                    }
                    e.Graphics.SmoothingMode = smoothing;
                    e.Graphics.Clip = previousClip;
                }
            }
            e.Handled = true;
        }

        /// <summary>在勾选列表头绘制全选框。全部勾选为勾选，只勾一部分为半选。</summary>
        private void PaintHeaderCheck(DataGridViewCellPaintingEventArgs e)
        {
            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            int visible;
            int checkedCount;
            CountVisibleChecks(out visible, out checkedCount);
            bool all = visible > 0 && checkedCount == visible;
            bool partial = checkedCount > 0 && !all;
            if (Application.RenderWithVisualStyles)
            {
                CheckBoxState state = all
                    ? CheckBoxState.CheckedNormal
                    : partial ? CheckBoxState.MixedNormal : CheckBoxState.UncheckedNormal;
                Size glyph = CheckBoxRenderer.GetGlyphSize(e.Graphics, state);
                Point origin = new Point(
                    e.CellBounds.X + (e.CellBounds.Width - glyph.Width) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - glyph.Height) / 2);
                CheckBoxRenderer.DrawCheckBox(e.Graphics, origin, state);
            }
            else
            {
                ButtonState state = all
                    ? ButtonState.Checked
                    : partial ? ButtonState.Checked | ButtonState.Inactive : ButtonState.Normal;
                const int size = 13;
                Rectangle box = new Rectangle(
                    e.CellBounds.X + (e.CellBounds.Width - size) / 2,
                    e.CellBounds.Y + (e.CellBounds.Height - size) / 2,
                    size,
                    size);
                ControlPaint.DrawCheckBox(e.Graphics, box, state);
            }

            e.Handled = true;
        }

        private void DecorateRow(DataGridViewRow gridRow, TaskRow row)
        {
            gridRow.DefaultCellStyle.BackColor = row.Checked ? CheckedRowBackColor : SystemColors.Window;
            gridRow.DefaultCellStyle.SelectionBackColor = AppPresentation.SelectionBackColor;
            gridRow.DefaultCellStyle.SelectionForeColor = AppPresentation.SelectionForeColor;

            DataGridViewCell target = gridRow.Cells[_targetColumn];
            target.Value = row.Task.TargetSheetName;
            target.ToolTipText = AppPresentation.RefreshTargetTip;
            ApplyLinkStyle(target);

            DataGridViewCell summary = gridRow.Cells[_summaryColumn];
            bool hasSummary = !string.IsNullOrEmpty(row.Task.Summary);
            summary.Value = hasSummary ? row.Task.Summary : "无";
            summary.ToolTipText = hasSummary ? row.Task.Summary : AppPresentation.RefreshSqlTip;
            ApplyLinkStyle(summary);

            gridRow.Cells[_statusColumn].ToolTipText = row.Message ?? string.Empty;
            for (int i = 0; i < _optionKeys.Count; i++)
            {
                DataGridViewCell cell = gridRow.Cells[_optionColumnStart + i];
                if (ReferenceEquals(cell, _editingOptionCell)) continue;
                cell.Value = OptionDisplay(row.Task, _optionKeys[i]);
            }
        }

        private void ApplyLinkStyle(DataGridViewCell cell)
        {
            cell.Style.ForeColor = AppPresentation.LinkColor;
            cell.Style.Font = _linkFont;
            cell.Style.SelectionForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : AppPresentation.LinkColor;
        }

        private void TasksSelectionChanged(object sender, EventArgs e)
        {
            DataGridViewRow selected = _tasks.SelectedRows.Count > 0 ? _tasks.SelectedRows[0] : _tasks.CurrentRow;
            if (selected == null)
            {
                _status.Text = _scanSummary;
                return;
            }

            TaskRow row = selected.Tag as TaskRow;
            _status.Text = row == null || string.IsNullOrEmpty(row.Message) ? _scanSummary : row.Message;
        }

        private void WorkspaceSizeChanged(object sender, EventArgs e)
        {
            _userDraggingSplit = false;
            _applyingSplit = true;
            try
            {
                ApplySplit();
            }
            finally
            {
                _applyingSplit = false;
            }
        }

        /// <summary>显示环境改变时重测参数与工具行并收敛分栏，不读取工作簿或写入设置。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            if (_workspace == null || _hintBar == null) return;
            LayoutHints();
            _hintBar.Parent.PerformLayout();
            WorkspaceSizeChanged(this, EventArgs.Empty);
        }

        /// <summary>按当前有效分栏最小值恢复比例，不写入用户设置。</summary>
        private void ApplySplit()
        {
            WorkspaceLayout.ApplyMinimums(_workspace, LeftMinWidth, RightMinWidth);
            int available = _workspace.Width - _workspace.SplitterWidth;
            if (available <= 0) return;
            int ratio = _settings.Get(CoreSettings.RefreshSplitRatio);
            int distance = ratio > 0 ? available * ratio / 1000 : available / 5;
            WorkspaceLayout.SetDistanceClamped(_workspace, distance);
        }

        private void RememberSplit()
        {
            if (!_userDraggingSplit) return;
            _userDraggingSplit = false;
            if (_applyingSplit || _workspace.IsDisposed) return;
            int available = _workspace.Width - _workspace.SplitterWidth;
            if (available <= 0) return;
            int ratio = (int)Math.Round(_workspace.SplitterDistance * 1000d / available);
            ratio = Math.Max(1, Math.Min(999, ratio));
            if (ratio == _settings.Get(CoreSettings.RefreshSplitRatio)) return;
            _settings.Set(CoreSettings.RefreshSplitRatio, ratio);
        }

        private string CollectOptions(DataGridViewRow gridRow)
        {
            return SheetRefreshOptionBatch.BuildOptionsText(_optionKeys, key =>
            {
                int index = _optionKeys.IndexOf(key);
                if (index < 0) return string.Empty;
                return Convert.ToString(gridRow.Cells[_optionColumnStart + index].Value) ?? string.Empty;
            });
        }

        private static string HeaderText(RefreshTaskDefinition task)
        {
            return SheetRefreshOptionBatch.FormatHeaderText(task.TargetSheetName, task.OptionsText);
        }

        private static RefreshTaskDefinition ReplaceOptions(RefreshTaskDefinition task, SqlSheetHeader header)
        {
            return new RefreshTaskDefinition(
                task.Id,
                task.TargetSheetName,
                task.QueryText,
                task.SourceColumn,
                header.OptionsText,
                header.StartCell,
                header.StartRow,
                header.StartColumn,
                header.ClearExtraColumns,
                header.Error,
                task.Summary,
                false,
                task.SqlCommandRow,
                header.IncludeComments,
                header.IncludeDataTypes);
        }

        /// <summary>在 UI 线程先停止提示和子控件使用，再释放窗体拥有的图像与字体；也支持未显示即释放。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_connectionTree != null)
                    _connectionTree.ActionNoticeRequested -= OnWorkspaceActionNotice;
                _headerTip?.Dispose();
                _workspaceNotice?.Dispose();
            }
            base.Dispose(disposing);
            if (!disposing || _resourcesDisposed) return;
            _resourcesDisposed = true;
            _commandFont?.Dispose();
            _taskMenu?.Dispose();
            foreach (Image icon in _actionIcons)
                icon.Dispose();
            _actionIcons.Clear();
            _linkFont?.Dispose();
            _hintFont?.Dispose();
            _hintTip.Dispose();
        }

        /// <summary>按固定结果色给出该行状态圆点的颜色。未勾选时不着色。</summary>
        /// <param name="row">任务行。为空时不着色。</param>
        /// <returns>圆点颜色。不着色时为空。</returns>
        private static Color? StatusColor(TaskRow row)
        {
            if (row == null) return null;
            if (row.State == TaskVisualState.Error) return ExcelResultWriter.ErrorColor;
            if (!row.Checked) return null;
            if (row.State == TaskVisualState.Pending) return ExcelResultWriter.PendingColor;
            if (row.State == TaskVisualState.Success) return ExcelResultWriter.SuccessColor;
            if (row.State == TaskVisualState.Truncated) return ExcelResultWriter.TruncatedColor;
            return null;
        }

        /// <summary>用进度窗美化已勾选任务对应的列。没有可美化的列时不打开进度窗。</summary>
        /// <remarks>实际美化前隐藏已有日志表，不创建日志。取消只改状态栏。失败弹出错误详情。确定框留在激活抑制之内。</remarks>
        private void BeautifySqlSheet()
        {
            if (!_tasks.EndEdit()) return;
            List<int> selected = new List<int>();
            foreach (TaskRow row in _rows)
            {
                if (row != null && row.Checked) selected.Add(row.Task.SourceColumn);
            }

            if (selected.Count == 0)
            {
                const string message = "请先勾选要美化的任务。";
                _status.Text = message;
                MessageDialog.Info(this, message, "美化格式");
                return;
            }

            ICollection<int> columns = selected;
            int count;
            try
            {
                count = _taskReader.CountStyleColumns(_workbook, columns);
            }
            catch (Exception exception)
            {
                _status.Text = exception.Message;
                ShowOwnedError(exception);
                return;
            }

            if (count == 0)
            {
                const string message = "没有可美化的列。";
                _status.Text = message;
                MessageDialog.Info(this, message, "美化格式");
                return;
            }

            PushActivateSuppress();
            try
            {
                BatchRefreshAudit.Hide(_workbook);
                int styled = _operationRunner.Run(
                    this,
                    "美化格式",
                    true,
                    (progress, token) => _taskReader.FormatSqlSheet(_workbook, progress, token, columns));
                string message = string.Format("已美化 {0} 列。", styled);
                _status.Text = message;
                ShowWorkspaceNotice(message);
            }
            catch (OperationCanceledException)
            {
                _status.Text = "美化已取消。";
            }
            catch (Exception exception)
            {
                _status.Text = exception.Message;
                ShowOwnedError(exception);
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        /// <summary>没有勾选任务时禁用批量刷新和美化格式。被筛选藏起的勾选仍算已选。</summary>
        /// <remarks>只在界面线程调用。没有当前连接、参数写错或没有可美化的列时仍保持可点，点下去用原来的说明。</remarks>
        private void UpdateActionButtons()
        {
            bool anyChecked = false;
            foreach (TaskRow row in _rows)
            {
                if (row != null && row.Checked)
                {
                    anyChecked = true;
                    break;
                }
            }

            if (_refreshButton != null) _refreshButton.Enabled = anyChecked;
            if (_formatButton != null) _formatButton.Enabled = anyChecked;
            if (_batchOptionsButton != null) _batchOptionsButton.Enabled = anyChecked;
        }

        /// <summary>打开批量设置弹窗并将修改的参数写回全部已勾选任务（含筛选隐藏任务）。</summary>
        private void BatchEditOptions()
        {
            if (!_tasks.EndEdit()) return;
            List<DataGridViewRow> checkedGridRows = CollectCheckedGridRows(out int hiddenCheckedCount);
            if (checkedGridRows.Count == 0)
            {
                MessageDialog.Info(this, "请先勾选要设置参数的任务。", AppPresentation.RefreshBatchOptionsDialogTitle);
                return;
            }

            IReadOnlyDictionary<string, string> changes;
            PushActivateSuppress();
            try
            {
                using (BatchOptionsDialog dialog = new BatchOptionsDialog(checkedGridRows.Count, hiddenCheckedCount))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    changes = dialog.Changes;
                }
            }
            finally
            {
                PopActivateSuppress();
            }

            List<OptionRowSnapshot> targets = BuildOptionRowSnapshots(checkedGridRows);
            OptionPlanResult plan = SheetRefreshOptionBatch.PlanBatchChange(targets, _optionKeys, changes);
            if (!plan.Succeeded)
            {
                ShowBatchWarning(AppPresentation.RefreshBatchOptionsDialogTitle, plan.ErrorMessage);
                return;
            }

            ApplyBatchOptionChanges(plan.Changes, AppPresentation.RefreshBatchOptionsText);
        }

        /// <summary>在任务区顶部显示非阻塞自动淡出提示。</summary>
        private void ShowWorkspaceNotice(string message)
        {
            if (IsDisposed || !Visible || string.IsNullOrWhiteSpace(message)) return;
            Control anchor = _tasks != null && _tasks.Visible ? (Control)_tasks : _workspace.Panel2;
            _workspaceNotice.ShowNotice(anchor, message, this);
        }

        /// <summary>转发连接树发出的操作完成轻提示。</summary>
        private void OnWorkspaceActionNotice(object sender, string message)
        {
            ShowWorkspaceNotice(message);
        }

        /// <summary>在宿主 UI 线程依次将已校验的参数变更写回 SQL 页并入撤销栈。</summary>
        private void ApplyBatchOptionChanges(IReadOnlyList<OptionRowChange> changes, string description)
        {
            if (changes == null || changes.Count == 0)
            {
                _status.Text = "参数未变化，无需写入。";
                ShowWorkspaceNotice("参数未变化，无需写入");
                return;
            }

            List<OptionUndoItem> succeeded = new List<OptionUndoItem>();
            Exception failure = null;
            for (int i = 0; i < changes.Count; i++)
            {
                OptionRowChange change = changes[i];
                if (change.RowIndex < 0 || change.RowIndex >= _tasks.Rows.Count) continue;
                DataGridViewRow gridRow = _tasks.Rows[change.RowIndex];
                TaskRow row = gridRow.Tag as TaskRow;
                if (row == null) continue;

                try
                {
                    _taskReader.WriteColumnHeader(_workbook, change.SourceColumn, change.NewHeaderText);
                }
                catch (Exception exception)
                {
                    failure = exception;
                    break;
                }

                row.Task = ReplaceOptions(row.Task, change.NewHeader);
                succeeded.Add(new OptionUndoItem(change.SourceColumn, change.TargetSheetName, change.PreviousHeaderText));
            }

            if (succeeded.Count > 0)
                _undoStack.Push(new OptionUndoEntry(description, succeeded));

            RefreshAllOptionRowsAfterWrite();
            if (failure != null)
            {
                _status.Text = string.Format("已更新 {0}/{1} 个任务后失败：{2}", succeeded.Count, changes.Count, failure.Message);
                ShowOwnedError(failure);
                return;
            }

            _status.Text = string.Format("已更新 {0} 个任务的参数（按 Ctrl+Z 可撤销）。", succeeded.Count);
            ShowWorkspaceNotice(string.Format("已更新 {0} 个任务参数（可按 Ctrl+Z 撤销）", succeeded.Count));
        }

        /// <summary>撤销最近一次窗体内参数修改并写回 SQL 页首行。</summary>
        private void UndoLastOptionEdit()
        {
            if (!_tasks.EndEdit()) return;
            if (!_undoStack.TryPop(out OptionUndoEntry entry)) return;

            Dictionary<int, DataGridViewRow> byColumn = new Dictionary<int, DataGridViewRow>();
            foreach (DataGridViewRow gridRow in _tasks.Rows)
            {
                TaskRow row = gridRow.Tag as TaskRow;
                if (row != null) byColumn[row.Task.SourceColumn] = gridRow;
            }

            for (int i = 0; i < entry.Items.Count; i++)
            {
                OptionUndoItem item = entry.Items[i];
                if (!byColumn.TryGetValue(item.SourceColumn, out DataGridViewRow gridRow)
                    || !(gridRow.Tag is TaskRow row)
                    || !string.Equals(row.Task.TargetSheetName, item.TargetSheetName, StringComparison.OrdinalIgnoreCase))
                {
                    ShowBatchWarning(AppPresentation.RefreshUndoOptionMenu, "SQL 页任务列已变化，无法撤销此前的修改。");
                    return;
                }
            }

            int restored = 0;
            Exception failure = null;
            for (int i = 0; i < entry.Items.Count; i++)
            {
                OptionUndoItem item = entry.Items[i];
                DataGridViewRow gridRow = byColumn[item.SourceColumn];
                TaskRow row = (TaskRow)gridRow.Tag;
                try
                {
                    _taskReader.WriteColumnHeader(_workbook, item.SourceColumn, item.PreviousHeaderText);
                }
                catch (Exception exception)
                {
                    failure = exception;
                    break;
                }

                SqlSheetHeader parsed = SqlSheetHeader.Parse(item.PreviousHeaderText);
                row.Task = ReplaceOptions(row.Task, parsed);
                restored++;
            }

            RefreshAllOptionRowsAfterWrite();
            if (failure != null)
            {
                _status.Text = string.Format("撤销恢复 {0}/{1} 个任务后失败：{2}", restored, entry.Items.Count, failure.Message);
                ShowOwnedError(failure);
                return;
            }

            _status.Text = string.Format("已撤销上次参数修改（恢复 {0} 个任务）。", restored);
            ShowWorkspaceNotice(string.Format("已撤销参数修改（恢复 {0} 个任务）", restored));
        }

        private void RefreshAllOptionRowsAfterWrite()
        {
            ApplyRowStates();
            foreach (DataGridViewRow itemRow in _tasks.Rows)
            {
                TaskRow item = itemRow.Tag as TaskRow;
                if (item != null) DecorateRow(itemRow, item);
            }
            _tasks.InvalidateColumn(_statusColumn);
            TasksSelectionChanged(this, EventArgs.Empty);
        }

        private void ShowBatchWarning(string title, string message)
        {
            PushActivateSuppress();
            try
            {
                MessageDialog.Warn(this, message, title);
            }
            finally
            {
                PopActivateSuppress();
            }
        }

        private List<DataGridViewRow> CollectCheckedGridRows(out int hiddenCheckedCount)
        {
            List<DataGridViewRow> list = new List<DataGridViewRow>();
            hiddenCheckedCount = 0;
            foreach (DataGridViewRow gridRow in _tasks.Rows)
            {
                TaskRow row = gridRow.Tag as TaskRow;
                if (row == null || !row.Checked) continue;
                list.Add(gridRow);
                if (!gridRow.Visible) hiddenCheckedCount++;
            }
            return list;
        }

        private List<OptionRowSnapshot> BuildOptionRowSnapshots(IEnumerable<DataGridViewRow> gridRows)
        {
            List<OptionRowSnapshot> list = new List<OptionRowSnapshot>();
            foreach (DataGridViewRow gridRow in gridRows)
            {
                TaskRow row = gridRow.Tag as TaskRow;
                if (row == null) continue;
                string[] values = new string[_optionKeys.Count];
                for (int i = 0; i < _optionKeys.Count; i++)
                    values[i] = (Convert.ToString(gridRow.Cells[_optionColumnStart + i].Value) ?? string.Empty).Trim();
                list.Add(new OptionRowSnapshot(gridRow.Index, row.Task, values));
            }
            return list;
        }

        /// <summary>窗体画出来之后恢复这扇批量刷新上次展开的连接树。</summary>
        private void RestoreConnectionTree()
        {
            if (IsDisposed) return;
            _connectionTree.RestoreRememberedExpansion();
        }

        /// <summary>按目标表名和 SQL 摘要隐藏不匹配的行。空白关键字显示全部。</summary>
        /// <remarks>必须在界面线程调用。被藏起的勾选保持原样。当前行会被藏起时先移到仍可见的一行。</remarks>
        private void ApplyTaskFilter()
        {
            _taskKeyword = _taskFilter == null ? string.Empty : _taskFilter.Keyword;
            int keep = -1;
            for (int index = 0; index < _tasks.Rows.Count; index++)
            {
                if (TaskRowMatches(_tasks.Rows[index], _taskKeyword) && keep < 0)
                    keep = index;
            }

            if (_tasks.CurrentCell != null)
            {
                int current = _tasks.CurrentCell.RowIndex;
                bool currentVisible = current >= 0 && TaskRowMatches(_tasks.Rows[current], _taskKeyword);
                if (!currentVisible)
                {
                    if (keep >= 0)
                        _tasks.CurrentCell = _tasks.Rows[keep].Cells[Math.Max(0, _tasks.CurrentCell.ColumnIndex)];
                    else
                        _tasks.CurrentCell = null;
                }
            }

            for (int index = 0; index < _tasks.Rows.Count; index++)
                _tasks.Rows[index].Visible = TaskRowMatches(_tasks.Rows[index], _taskKeyword);
            InvalidateHeaderCheck();
            _tasks.Invalidate();
        }

        /// <summary>目标表名或摘要的显示文字包含关键字时留下这一行。没有关键字时全部留下。</summary>
        private bool TaskRowMatches(DataGridViewRow gridRow, string keyword)
        {
            if (keyword.Length == 0) return true;
            string target = Convert.ToString(gridRow.Cells[_targetColumn].Value ?? string.Empty);
            string summary = Convert.ToString(gridRow.Cells[_summaryColumn].Value ?? string.Empty);
            return MatchHighlight.Contains(target, keyword) || MatchHighlight.Contains(summary, keyword);
        }

        /// <summary>统计当前可见行里的勾选数。被筛选藏起的行不计入表头全选。</summary>
        private void CountVisibleChecks(out int visible, out int checkedVisible)
        {
            visible = 0;
            checkedVisible = 0;
            foreach (DataGridViewRow gridRow in _tasks.Rows)
            {
                if (!gridRow.Visible) continue;
                visible++;
                TaskRow row = gridRow.Tag as TaskRow;
                if (row != null && row.Checked) checkedVisible++;
            }
        }

        /// <summary>未选中的命中格子铺黄底，并保持链接色。选中行保持统一选中色。</summary>
        private void PaintTaskMatch(DataGridViewCellPaintingEventArgs e)
        {
            if (_taskKeyword.Length == 0) return;
            if ((e.State & DataGridViewElementStates.Selected) != 0) return;
            string text = Convert.ToString(e.FormattedValue ?? e.Value ?? string.Empty);
            if (!MatchHighlight.Contains(text, _taskKeyword)) return;
            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            Rectangle bounds = e.CellBounds;
            bounds.Inflate(-2, 0);
            MatchHighlight.DrawText(
                e.Graphics,
                text,
                e.CellStyle.Font ?? _linkFont,
                bounds,
                e.CellStyle.ForeColor.IsEmpty ? AppPresentation.LinkColor : e.CellStyle.ForeColor,
                e.CellStyle.BackColor,
                _taskKeyword,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            e.Handled = true;
        }

        /// <summary>列表中的一行任务，以及当次刷新的颜色状态。</summary>
        private sealed class TaskRow
        {
            public TaskRow(RefreshTaskDefinition task, bool isChecked)
            {
                Task = task;
                Checked = isChecked;
            }

            public RefreshTaskDefinition Task { get; set; }
            public bool Checked { get; set; }
            public TaskVisualState State { get; set; }
            public string Message { get; set; }
            public string DuplicateMessage { get; set; }
        }

        /// <summary>任务行的颜色状态。未勾选时状态列不着色，行底色仍表示是否勾选。</summary>
        private enum TaskVisualState
        {
            None,
            Pending,
            Success,
            Truncated,
            Error
        }
    }
}
