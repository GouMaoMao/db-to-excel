using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Ai;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>创建查询工作区控件与菜单，收敛分栏布局并提供 AI 引用快照。</summary>
    public sealed partial class QueryEditorForm
    {
        /// <summary>在 UI 线程创建只读预览表；字体由窗体持有并在控件销毁后释放，事件由调用方绑定。</summary>
        private static DataGridView CreatePreviewGrid(Font font, Font headerFont)
        {
            return new DataGridView
            {
                Dock = DockStyle.Fill, ReadOnly = true, AutoGenerateColumns = false,
                AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ColumnHeadersHeight = 48, Font = font, RowTemplate = { Height = 22 },
                RowHeadersVisible = true, RowHeadersWidth = 56, ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable,
                BackgroundColor = AppPresentation.WorkspaceBackColor, EnableHeadersVisualStyles = false,
                BorderStyle = BorderStyle.None, GridColor = AppPresentation.SoftBorderColor,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                RowHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    SelectionBackColor = AppPresentation.SelectionBackColor,
                    SelectionForeColor = AppPresentation.SelectionForeColor
                },
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = AppPresentation.WorkspaceBackColor, ForeColor = SystemColors.ControlText,
                    Font = headerFont, WrapMode = DataGridViewTriState.True
                },
                RowHeadersDefaultCellStyle = new DataGridViewCellStyle
                    { BackColor = AppPresentation.WorkspaceBackColor, ForeColor = SystemColors.ControlText }
            };
        }

        /// <summary>在 UI 线程创建限制说明的链接样式；字体由窗体释放，文字、链接及事件由调用方设置。</summary>
        private static LinkLabel CreateSqlLimitHint(Font font)
        {
            return new LinkLabel
            {
                Dock = DockStyle.Fill, AutoSize = false, ForeColor = SystemColors.GrayText, Font = font,
                Padding = new Padding(8, 6, 8, 0), TextAlign = ContentAlignment.MiddleLeft,
                LinkBehavior = LinkBehavior.AlwaysUnderline, LinkColor = AppPresentation.LinkColor,
                ActiveLinkColor = AppPresentation.LinkColor, VisitedLinkColor = AppPresentation.LinkColor,
                UseMnemonic = false, TabStop = false
            };
        }

        /// <summary>在 UI 线程按树、可选空白区及可选筛选框的顺序组装宿主；返回面板拥有传入控件。</summary>
        private static Panel CreateTreeHost(Control tree, Control filter, Control empty = null)
        {
            Panel host = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Control };
            host.Controls.Add(tree);
            if (empty != null) host.Controls.Add(empty);
            if (filter != null) host.Controls.Add(filter);
            return host;
        }

        /// <summary>在 UI 线程组装初始隐藏的文件空白区并绑定布局和右键事件；面板拥有两个按钮。</summary>
        private Panel CreateSchemeEmptyHost(Button newButton, Button importButton)
        {
            Panel host = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Control, Visible = false };
            host.Controls.AddRange(new Control[] { newButton, importButton });
            host.Resize += (sender, args) => PlaceSchemeEmptyButtons();
            host.MouseUp += SchemeTreeMouseUp;
            newButton.MouseUp += SchemeTreeMouseUp;
            importButton.MouseUp += SchemeTreeMouseUp;
            return host;
        }

        /// <summary>按当前页签的选区改写执行与格式化文字，并按光标所在语句同步按钮和菜单状态。</summary>
        private void RefreshExecuteCaption()
        {
            bool hasSelection = ActiveTab != null && !ActiveTab.IsStructure && _sharedEditor.HasTextSelection;
            string executeText = hasSelection ? "执行已选择的" : "执行";
            if (_executeButton != null) _executeButton.Text = executeText;

            string primaryFormatText = hasSelection ? AppPresentation.ExpandByCommaAction : AppPresentation.FormatSqlAction;
            string primaryFormatTip = hasSelection ? AppPresentation.ExpandByCommaTip : AppPresentation.FormatSqlTip;
            string secondaryPopupText = hasSelection ? AppPresentation.FoldToSingleLineAction : AppPresentation.FormatSqlCompactAction;
            string secondaryFormatTip = hasSelection ? AppPresentation.FoldToSingleLineTip : AppPresentation.FormatSqlCompactTip;

            if (_formatButton != null)
            {
                _formatButton.Text = primaryFormatText;
                _profileTip.SetToolTip(_formatButton, primaryFormatTip);
            }
            if (_formatArrow != null)
                _profileTip.SetToolTip(_formatArrow, secondaryFormatTip);
            if (_formatCompactPopupItem != null)
            {
                _formatCompactPopupItem.Text = secondaryPopupText;
                _formatCompactPopupItem.ToolTipText = secondaryFormatTip;
            }

            UpdateCommandAvailability();
        }

        /// <summary>没有页签或没有可执行语句时禁用对应按钮和菜单。「新建查询」与「AI」始终可点。</summary>
        private void UpdateCommandAvailability()
        {
            QueryTab tab = ActiveTab;
            bool hasTab = tab != null && tab.Document != null;
            bool sqlTab = hasTab && !tab.IsStructure;
            bool hasStatement = sqlTab && !QuerySchemeNote.LacksStatement(tab.SqlText);
            bool hasSelection = sqlTab && _sharedEditor.HasTextSelection;
            bool canFormat = sqlTab && (hasSelection ? _sharedEditor.HasNonBlankSelection : hasStatement);
            string slice;
            int start;
            int length;
            bool canExecute = sqlTab && SqlEditorControl.TryGetExecutionSlice(tab.Document, out slice, out start, out length);

            if (_executeButton != null) _executeButton.Enabled = canExecute;
            if (_executeArrow != null) _executeArrow.Enabled = canExecute;
            if (_executeImportPopupItem != null) _executeImportPopupItem.Enabled = canExecute;
            bool canImport = tab != null && tab.HasPreview && tab.Preview != null && tab.Preview.Columns.Count > 0;
            if (_importPreviewButton != null) _importPreviewButton.Enabled = canImport;
            if (_previewImportItem != null) _previewImportItem.Enabled = canImport;
            if (_formatButton != null) _formatButton.Enabled = canFormat;
            if (_formatArrow != null) _formatArrow.Enabled = canFormat;
            if (_formatCompactPopupItem != null) _formatCompactPopupItem.Enabled = canFormat;
            if (_saveButton != null) _saveButton.Enabled = hasStatement;
            if (_moreButton != null) _moreButton.Enabled = sqlTab;
            if (_moreFindItem != null) _moreFindItem.Enabled = sqlTab;
            if (_moreReplaceItem != null) _moreReplaceItem.Enabled = sqlTab;
            if (_moreCommentItem != null) _moreCommentItem.Enabled = sqlTab;
            if (_moreRowCountItem != null) _moreRowCountItem.Enabled = canExecute;
            if (_tabSaveMenuItem != null) _tabSaveMenuItem.Enabled = hasStatement;
        }

        /// <summary>把新建和导入按钮在空白区里上下居中。</summary>
        private void PlaceSchemeEmptyButtons()
        {
            if (_schemeEmpty == null || _schemeNewButton == null || _schemeImportButton == null) return;
            const int gap = 12;
            Size first = _schemeNewButton.PreferredSize;
            Size second = _schemeImportButton.PreferredSize;
            int top = Math.Max(0, (_schemeEmpty.ClientSize.Height - first.Height - gap - second.Height) / 2);
            _schemeNewButton.Location = new Point(Math.Max(0, (_schemeEmpty.ClientSize.Width - first.Width) / 2), top);
            _schemeImportButton.Location = new Point(
                Math.Max(0, (_schemeEmpty.ClientSize.Width - second.Width) / 2),
                top + first.Height + gap);
        }

        /// <summary>空白处右键：新建文件夹、导入和刷新。</summary>
        private ContextMenuStrip BuildSchemeBlankMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(MenuItem("新建文件夹", (sender, args) => CreateRootFolder()));
            menu.Items.Add(MenuItem("导入SQL查询目录（文件夹）", (sender, args) => ImportRootFolder()));
            menu.Items.Add(MenuItem("刷新", (sender, args) => ReloadSchemeTree()));
            return menu;
        }

        /// <summary>文件夹右键：新建子文件夹、打开所在位置、刷新。根上另有移除。</summary>
        /// <param name="removeItem">只在根文件夹上显示的移除项。</param>
        private ContextMenuStrip BuildSchemeFolderMenu(out ToolStripMenuItem removeItem)
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(MenuItem("新建子文件夹", (sender, args) => CreateChildFolder()));
            menu.Items.Add(MenuItem("打开所在位置", (sender, args) => RevealSchemeNode()));
            menu.Items.Add(MenuItem("刷新", (sender, args) => _schemeTree.RefreshDirectory(_schemeTree.MenuNode)));
            removeItem = MenuItem("移除", (sender, args) => RemoveRootFolder());
            menu.Items.Add(removeItem);
            return menu;
        }

        /// <summary>文件操作仅用于 SQL 文件树，不作用于查询快照。</summary>
        private ContextMenuStrip BuildSchemeFileMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(MenuItem("打开", (sender, args) => OpenMenuFile()));
            menu.Items.Add(MenuItem("重命名", (sender, args) => RenameMenuFile()));
            menu.Items.Add(MenuItem("打开所在位置", (sender, args) => RevealSchemeNode()));
            menu.Items.Add(MenuItem("删除", (sender, args) => DeleteMenuFile()));
            return menu;
        }

        /// <summary>无查询页签时的标题行，与页签占用同一层顶部区域。</summary>
        /// <returns>已排好的标题行面板。</returns>
        private Panel BuildSqlHeader()
        {
            return new SectionHeader(AppPresentation.SqlHomeTitle, AppPresentation.WorkspaceAccentColor);
        }

        /// <summary>让空标题、原生页签及其单线外框读取同一次测量结果；仅更新发生变化的尺寸。</summary>
        private void MeasureQueryTabBar()
        {
            if (_sqlTopFrame == null || _sqlHomeHeader == null || _queryTabBar == null || IsDisposed) return;
            MeasureSidebarButton();
            int height = CloseMark.MeasureTabBarHeight(_queryTabs, _sqlHomeHeader, _sidebarButton);
            if (_queryTabBar.Height != height) _queryTabBar.Height = height;
            if (_sqlHomeHeader.MinimumSize.Height != height) _sqlHomeHeader.MinimumSize = new Size(0, height);
            if (_sqlHomeHeader.Height != height) _sqlHomeHeader.Height = height;
            int frameHeight = height + _sqlTopFrame.Padding.Vertical;
            if (_sqlTopFrame.Height != frameHeight) _sqlTopFrame.Height = frameHeight;
        }

        /// <summary>在 UI 线程按说明折行及命令首选尺寸排布工具栏：左侧命令流式换行，「更多」与「AI」右对齐成组。</summary>
        private void LayoutSqlCommands(Panel commands, Panel hintRow, Control[] leftItems, Button moreButton, Button aiButton)
        {
            int hint = _sqlLimitHint.GetPreferredSize(new Size(Math.Max(1, hintRow.ClientSize.Width), 0)).Height;
            hint = Math.Max(ScaleLogical(hintRow, 44), hint + ScaleLogical(hintRow, 6));
            if (hintRow.Height != hint) hintRow.Height = hint;
            int buttonHeight = _saveButton.GetPreferredSize(Size.Empty).Height;
            Size arrowSize = new Size(ScaleLogical(_formatArrow, 22), _formatButton.GetPreferredSize(Size.Empty).Height);
            if (_formatArrow.Size != arrowSize) _formatArrow.Size = arrowSize;
            Size executeArrowSize = new Size(ScaleLogical(_executeArrow, 22), _executeButton.GetPreferredSize(Size.Empty).Height);
            if (_executeArrow.Size != executeArrowSize) _executeArrow.Size = executeArrowSize;

            Size morePreferred = moreButton.GetPreferredSize(Size.Empty);
            Size moreSize = new Size(morePreferred.Width, buttonHeight);
            if (moreButton.Size != moreSize) moreButton.Size = moreSize;
            Size aiPreferred = aiButton.GetPreferredSize(Size.Empty);
            Size aiSize = new Size(aiPreferred.Width, buttonHeight);
            if (aiButton.Size != aiSize) aiButton.Size = aiSize;

            int padLeft = commands.Padding.Left;
            int padTop = commands.Padding.Top;
            int padRight = commands.Padding.Right;
            int padBottom = commands.Padding.Bottom;
            int contentRight = Math.Max(padLeft, commands.ClientSize.Width - padRight);
            int x = padLeft;
            int y = padTop;
            int rowHeight = 0;

            foreach (Control item in leftItems)
            {
                Size size = item.AutoSize ? item.GetPreferredSize(Size.Empty) : item.Size;
                int itemWidth = size.Width + item.Margin.Horizontal;
                int itemHeight = size.Height + item.Margin.Vertical;
                if (x > padLeft && x + itemWidth > contentRight)
                {
                    y += rowHeight;
                    x = padLeft;
                    rowHeight = 0;
                }

                Point loc = new Point(x + item.Margin.Left, y + item.Margin.Top);
                if (item.Location != loc) item.Location = loc;
                x += itemWidth;
                rowHeight = Math.Max(rowHeight, itemHeight);
            }

            int minGap = ScaleLogical(commands, 8);
            int rightGap = ScaleLogical(commands, 6);
            int rightWidth = moreSize.Width + rightGap + aiSize.Width;
            int rightHeight = Math.Max(moreSize.Height + moreButton.Margin.Vertical, aiSize.Height + aiButton.Margin.Vertical);
            int moreX;
            int moreY;
            int aiY;
            if (x > padLeft && x + minGap + rightWidth <= contentRight)
            {
                moreX = contentRight - rightWidth;
                moreY = y + Math.Max(0, (rowHeight - moreSize.Height) / 2);
                aiY = y + Math.Max(0, (rowHeight - aiSize.Height) / 2);
                rowHeight = Math.Max(rowHeight, rightHeight);
            }
            else
            {
                y += rowHeight;
                rowHeight = rightHeight;
                moreX = Math.Max(padLeft, contentRight - rightWidth);
                moreY = y + Math.Max(0, (rightHeight - moreSize.Height) / 2);
                aiY = y + Math.Max(0, (rightHeight - aiSize.Height) / 2);
            }

            Point moreLoc = new Point(moreX, moreY);
            if (moreButton.Location != moreLoc) moreButton.Location = moreLoc;
            Point aiLoc = new Point(moreX + moreSize.Width + rightGap, aiY);
            if (aiButton.Location != aiLoc) aiButton.Location = aiLoc;

            int totalHeight = Math.Max(ScaleLogical(commands, 42), y + rowHeight + padBottom);
            if (commands.Height != totalHeight) commands.Height = totalHeight;
        }

        private void EnsurePreviewVisible()
        {
            if (_resultsSplit.Panel2Collapsed)
                _resultsSplit.Panel2Collapsed = false;
            ApplyResultSplit();
        }

        /// <summary>按已记住的千分比摆编辑区和预览区。还没拖过时用 1:1。预览折起来时不改距离。</summary>
        private void ApplyResultSplit()
        {
            if (_resultsSplit == null || _resultsSplit.IsDisposed || _resultsSplit.Panel2Collapsed || _resultsSplit.Panel1Collapsed) return;
            _userDraggingResultSplit = false;
            _applyingResultSplit = true;
            try
            {
                int available = _resultsSplit.ClientSize.Height - _resultsSplit.SplitterWidth;
                if (available <= 0) return;
                int ratio = _settings.Get(CoreSettings.QueryResultSplitRatio);
                int distance = ratio > 0 && ratio < 1000 ? available * ratio / 1000 : available / 2;
                WorkspaceLayout.SetDistanceClamped(_resultsSplit, distance);
            }
            finally
            {
                _applyingResultSplit = false;
            }
        }

        /// <summary>用户拖动预览分割条后，把编辑区高度写成千分比。</summary>
        private void RememberResultSplit()
        {
            if (!_userDraggingResultSplit) return;
            _userDraggingResultSplit = false;
            if (_applyingResultSplit || _resultsSplit == null || _resultsSplit.IsDisposed || _resultsSplit.Panel2Collapsed || _resultsSplit.Panel1Collapsed) return;
            int available = _resultsSplit.Height - _resultsSplit.SplitterWidth;
            if (available <= 0) return;
            int ratio = (int)Math.Round(_resultsSplit.SplitterDistance * 1000d / available);
            ratio = Math.Max(1, Math.Min(999, ratio));
            if (ratio == _settings.Get(CoreSettings.QueryResultSplitRatio)) return;
            _settings.Set(CoreSettings.QueryResultSplitRatio, ratio);
        }

        /// <summary>无尺寸记忆时按目标工作区保留查询窗原有的外围留白。</summary>
        protected override Size GetDefaultWindowSize(Rectangle area)
        {
            Size size = base.GetDefaultWindowSize(area);
            return new Size(Math.Min(size.Width, Math.Max(1, area.Width - 40)),
                Math.Min(size.Height, Math.Max(1, area.Height - 60)));
        }

        /// <summary>首次显示在最终布局完成前保持完全透明。</summary>
        protected override bool DeferFirstShow
        {
            get { return true; }
        }

        /// <summary>
        /// 窗口已经按最终尺寸显示，但仍然完全透明。
        /// 在这里摆左右分栏，并把左栏上下分成两半。显示之后再改分割条会把旧位置留在屏幕上。
        /// 同时开始这一轮 AI 会话：结束上次留下的未归档对话，首次发送时才新建。与 AI 栏是否展开无关。
        /// </summary>
        protected override void PrepareFirstShow()
        {
            ApplyWorkspaceSplit();
            WorkspaceLayout.SetDistanceClamped(_leftSplit, _leftSplit.Height / 2);
            // 此时左侧两棵树已有句柄。更早折叠会让树的展开恢复推迟到用户点开左栏时才触发，可能意外连库。
            if (!_settings.Get(CoreSettings.QuerySidebarVisible))
            {
                CollapseSidebar();
                RefreshSidebarTip();
            }
            ApplyAiSplit();
            _suppressNextActivatedAiReload = true;
            if (!_querySessionStarted)
                BeginQueryAiSession();
        }

        /// <summary>按需懒加载右侧 AI 对话控件；折叠态首屏不构造重型控件树。</summary>
        private AiChatControl EnsureAiChatControl()
        {
            if (_aiChat != null && !_aiChat.IsDisposed)
                return _aiChat;

            _aiChat = new AiChatControl(
                _assistant,
                _settings,
                ReadEditorForAi,
                ReadMentions,
                ToggleAiPanel,
                _openSettings,
                ReplaceActiveSqlFromAi);
            if (_querySessionStarted)
                _aiChat.MarkQuerySessionStarted();
            _editorSplit.Panel2.Controls.Clear();
            _editorSplit.Panel2.Controls.Add(LightBorder.Wrap(_aiChat));
            return _aiChat;
        }

        private bool _querySessionStarted;

        /// <summary>开始新一轮查询窗 AI 会话：已加载控件走控件入口，否则直接经无 UI 服务归档。</summary>
        private void BeginQueryAiSession()
        {
            _querySessionStarted = true;
            if (_aiChat != null && !_aiChat.IsDisposed)
            {
                _aiChat.RestartQuerySession();
                return;
            }

            try
            {
                _assistant.EndOpenConversations();
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>结束当前查询窗 AI 会话。</summary>
        private void EndQueryAiSession()
        {
            _querySessionStarted = false;
            try
            {
                if (_aiChat != null && !_aiChat.IsDisposed)
                    _aiChat.EndQuerySession();
                else
                    _assistant.EndOpenConversations();
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>在显示环境合并通知中重测标题、预览和分栏，不连库、不保存分栏比例。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            if (_workspace == null || _preview == null) return;
            MeasureQueryTabBar();
            MeasurePreviewRows();
            ApplyWorkspaceSplit();
            ApplyAiSplit();
            ApplyResultSplit();
            PerformLayout();
        }

        /// <summary>按已记住的千分比摆左右分栏。容器还没有宽度时不改距离；左栏收起时只作废旧像素宽度。</summary>
        private void ApplyWorkspaceSplit()
        {
            _userDraggingWorkspaceSplit = false;
            if (_workspace.Panel1Collapsed)
            {
                _sidebarWidth = -1;
                return;
            }
            _applyingWorkspaceSplit = true;
            try
            {
                WorkspaceLayout.ApplyMinimums(_workspace, 140, 420);
                WorkspaceLayout.SetDistanceClamped(_workspace, WorkspaceSplitDistance(_workspace));
            }
            finally
            {
                _applyingWorkspaceSplit = false;
            }
        }

        private int WorkspaceSplitDistance(SplitContainer workspace)
        {
            int available = workspace.Width - workspace.SplitterWidth;
            if (available <= 0) return 0;
            int ratio = _settings.Get(CoreSettings.WorkspaceSplitRatio);
            return ratio > 0 ? available * ratio / 1000 : available / 6;
        }

        private void RememberWorkspaceSplit(SplitContainer workspace)
        {
            if (!_userDraggingWorkspaceSplit) return;
            _userDraggingWorkspaceSplit = false;
            if (_applyingWorkspaceSplit || workspace == null || workspace.IsDisposed || workspace.Panel1Collapsed) return;
            int available = workspace.Width - workspace.SplitterWidth;
            if (available <= 0) return;
            int ratio = (int)Math.Round(workspace.SplitterDistance * 1000d / available);
            ratio = Math.Max(1, Math.Min(999, ratio));
            if (ratio == _settings.Get(CoreSettings.WorkspaceSplitRatio)) return;
            _settings.Set(CoreSettings.WorkspaceSplitRatio, ratio);
        }

        private const int WmSetRedraw = 0x000B;
        private const uint RdwInvalidate = 0x0001;
        private const uint RdwErase = 0x0004;
        private const uint RdwAllChildren = 0x0080;
        private const uint RdwUpdateNow = 0x0100;
        private const uint RdwFrame = 0x0400;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

        /// <summary>在程序性展开或收起左栏、AI 栏期间暂停显示环境异步重排，避免释放绘制冻结后再次触发分栏重算。</summary>
        protected override bool IsDisplayPreparation
        {
            get { return _adjustingAiFrame; }
        }

        /// <summary>确保右侧 AI 对话栏已展开并初始化；已展开时直接返回控件实例。</summary>
        /// <returns>可用的 AI 对话控件。</returns>
        private AiChatControl EnsureAiPanelExpanded()
        {
            if (!_settings.Get(CoreSettings.AiChatVisible))
                SetAiPanelVisible(true);
            return EnsureAiChatControl();
        }

        /// <summary>展开或收起右侧 AI 对话。展开时加宽窗体，收起时收回；宽度只有拖动分割条才记住。</summary>
        /// <remarks>只改可见性。不新建对话，也不归档。对话在打开和关闭查询窗时开始、结束。</remarks>
        private void ToggleAiPanel()
        {
            SetAiPanelVisible(!_settings.Get(CoreSettings.AiChatVisible));
        }

        /// <summary>
        /// 在 UI 线程原子切换 AI 对话栏显隐：经 <see cref="RunFrozenLayout"/>
        /// 一次性完成外框伸缩、分栏展开/折叠与最终距离设置，消除中间布局错乱。
        /// </summary>
        /// <param name="visible">为 true 时展开 AI 栏，为 false 时收起。</param>
        /// <remarks>
        /// 展开时先在折叠态完成 <see cref="EnsureAiChatControl"/> 构造，避免窗口先拉宽等待且构造失败时不改设置或窗宽。
        /// </remarks>
        private void SetAiPanelVisible(bool visible)
        {
            if (visible)
                EnsureAiChatControl();

            _settings.Set(CoreSettings.AiChatVisible, visible);
            RunFrozenLayout(() =>
            {
                if (visible)
                    _toggleChatWidth = WidenForAiPanel();
                else
                    NarrowAfterAiPanel();
                ApplyAiSplit();
            });
        }

        /// <summary>按左栏当前状态切换展开或收起，供页签条按钮和 Ctrl+B 共用。</summary>
        private void ToggleSidebar()
        {
            SetSidebarVisible(_workspace.Panel1Collapsed);
        }

        /// <summary>在 UI 线程展开或收起整个左栏并记住状态；外框不变，宽度由 SQL 列让出或收回。</summary>
        /// <param name="visible">为 true 时展开，为 false 时收起；与当前状态相同时不操作。</param>
        /// <remarks>
        /// 不写任何分栏比例，已展开的 AI 栏保持像素宽度。左栏里的树只是隐藏，不重建、不连库。
        /// 焦点在左栏时先移出，避免隐藏后由系统任意挑选下一个控件。
        /// </remarks>
        private void SetSidebarVisible(bool visible)
        {
            if (_workspace.Panel1Collapsed != visible) return;
            _settings.Set(CoreSettings.QuerySidebarVisible, visible);
            // 编辑器即将平移，补全窗按旧光标位置停留会错位。
            _sharedEditor.CloseCompletion();
            if (!visible && _workspace.Panel1.ContainsFocus)
                FocusBesideSidebar();

            RunFrozenLayout(() =>
            {
                int chatWidth = _editorSplit.Panel2Collapsed
                    ? -1
                    : _editorSplit.Width - _editorSplit.SplitterWidth - _editorSplit.SplitterDistance;
                if (visible)
                {
                    _workspace.Panel1Collapsed = false;
                    ApplyWorkspaceSplit();
                    if (_sidebarWidth > 0)
                        WorkspaceLayout.SetDistanceClamped(_workspace, _sidebarWidth);
                }
                else
                {
                    CollapseSidebar();
                }

                _toggleChatWidth = chatWidth;
                ApplyAiSplit();
                RefreshSidebarTip();
            });
        }

        /// <summary>记下左栏像素宽度后折叠，不写设置。</summary>
        private void CollapseSidebar()
        {
            _sidebarWidth = _workspace.SplitterDistance;
            _workspace.Panel1Collapsed = true;
        }

        /// <summary>把焦点交给当前页正在使用的区域；首页没有编辑器，停在左栏按钮上以便再次展开。</summary>
        private void FocusBesideSidebar()
        {
            QueryTab tab = ActiveTab;
            if (tab == null) _sidebarButton.Focus();
            else if (tab.IsStructure) _preview.Focus();
            else _sharedEditor.FocusEditor();
        }

        /// <summary>在 UI 线程同步左栏图标、悬浮提示与窗体标题栏的当前连接文字；只读取连接树快照，不连接数据库。</summary>
        private void RefreshSidebarTip()
        {
            if (_sidebarButton == null) return;
            bool collapsed = _workspace != null && _workspace.Panel1Collapsed;
            string connection = AppPresentation.SidebarCurrentConnection(
                _connectionTree.ActiveConnection?.Name, _connectionTree.ActiveDatabaseName);
            string tip = collapsed
                ? string.Format(AppPresentation.ExpandSidebarTip, connection)
                : AppPresentation.CollapseSidebarTip;
            if (_profileTip.GetToolTip(_sidebarButton) != tip)
                _profileTip.SetToolTip(_sidebarButton, tip);
            _sidebarButton.AccessibleName = collapsed ? "展开左栏" : "收起左栏";
            string title = collapsed
                ? AppPresentation.SqlEditorCollapsedTitle(connection)
                : AppPresentation.SqlEditorTitle;
            if (Text != title) Text = title;
            MeasureSidebarButton();
        }

        /// <summary>按状态、系统前景色及实际 DPI 准备左栏图标；先替换引用再释放旧图，当前图随窗体释放。</summary>
        private void MeasureSidebarButton()
        {
            if (_sidebarButton == null || _sidebarButton.IsDisposed) return;
            int size = ScaleLogical(_sidebarButton, IconTextButton.IconSize);
            bool collapsed = _workspace != null && _workspace.Panel1Collapsed;
            string file = collapsed ? "icon_sidebar_expand.png" : "icon_sidebar_collapse.png";
            Color color = SystemColors.ControlText;
            if (_sidebarIcon == null || _sidebarIcon.Width != size || _sidebarIconFile != file || _sidebarIconColor != color)
            {
                Image previous = _sidebarIcon;
                _sidebarIcon = DatabaseTreeImageCatalog.LoadSilhouetteIcon(file, size, color);
                _sidebarIconFile = file;
                _sidebarIconColor = color;
                _actionIcons.Add(_sidebarIcon);
                _sidebarButton.Image = _sidebarIcon;
                if (previous != null)
                {
                    _actionIcons.Remove(previous);
                    previous.Dispose();
                }
            }

            int width = _sidebarButton.GetPreferredSize(Size.Empty).Width;
            if (_sidebarButton.Width != width) _sidebarButton.Width = width;
        }

        /// <summary>冻结窗体绘制并挂起叶级面板布局，执行一次分栏切换后单帧刷新；左栏与 AI 栏共用。</summary>
        /// <param name="change">在 UI 线程同步执行的分栏调整。</param>
        /// <remarks>
        /// 仅挂起叶级面板而不挂起分割容器自身，确保调整后 <see cref="ApplyAiSplit"/> 能读取最新容器宽度。
        /// 无论是否抛出异常，均在 finally 中恢复布局挂起、显示重排标志与 Win32 重绘开关。
        /// </remarks>
        private void RunFrozenLayout(Action change)
        {
            bool freeze = IsHandleCreated && Visible;
            bool previousAdjusting = _adjustingAiFrame;
            _adjustingAiFrame = true;
            _workspace.Panel1.SuspendLayout();
            _editorSplit.Panel1.SuspendLayout();
            _editorSplit.Panel2.SuspendLayout();
            if (freeze)
                SendMessage(Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);

            try
            {
                change();
            }
            finally
            {
                _toggleChatWidth = -1;
                _editorSplit.Panel2.ResumeLayout(true);
                _editorSplit.Panel1.ResumeLayout(true);
                _workspace.Panel1.ResumeLayout(true);
                _adjustingAiFrame = previousAdjusting;
                if (freeze && !IsDisposed && IsHandleCreated)
                {
                    SendMessage(Handle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
                    RedrawWindow(
                        Handle,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        RdwErase | RdwFrame | RdwInvalidate | RdwAllChildren | RdwUpdateNow);
                }
            }
        }

        /// <summary>
        /// 按当前 SQL 列宽度算出对话栏，并把窗体向右加宽。
        /// 左栏像素宽度保持不变。最大化或右侧没有余地时不加宽，多出来的宽度由 SQL 列让出。
        /// </summary>
        /// <returns>希望的对话栏像素宽度。SQL 列还没有宽度时为 -1。</returns>
        private int WidenForAiPanel()
        {
            if (_editorSplit == null || _editorSplit.IsDisposed || !_editorSplit.Panel2Collapsed) return -1;
            int sqlWidth = _editorSplit.Width;
            if (sqlWidth <= 0) return -1;
            int chatWidth = ChatWidthBesideSql(sqlWidth);
            if (WindowState == FormWindowState.Maximized) return chatWidth;

            int growth = chatWidth + _editorSplit.SplitterWidth;
            Rectangle area = Screen.FromControl(this).WorkingArea;
            int room = Math.Max(0, area.Right - Bounds.Right);
            int applied = Math.Min(growth, room);
            if (applied <= 0) return chatWidth;

            int left = _workspace.SplitterDistance;
            bool previousAdjusting = _adjustingAiFrame;
            _adjustingAiFrame = true;
            try
            {
                Width += applied;
                if (!_workspace.Panel1Collapsed)
                    WorkspaceLayout.SetDistanceClamped(_workspace, left);
            }
            finally
            {
                _adjustingAiFrame = previousAdjusting;
            }

            return chatWidth;
        }

        /// <summary>收起对话栏时把窗体收回对话栏和分割条所占的宽度，SQL 列像素宽度保持不变。</summary>
        private void NarrowAfterAiPanel()
        {
            if (WindowState == FormWindowState.Maximized) return;
            if (_editorSplit == null || _editorSplit.IsDisposed || _editorSplit.Panel2Collapsed) return;
            int remove = _editorSplit.Width - _editorSplit.SplitterDistance;
            if (remove <= 0) return;
            int left = _workspace.SplitterDistance;
            int floor = Math.Max(MinimumSize.Width, 200);
            bool previousAdjusting = _adjustingAiFrame;
            _adjustingAiFrame = true;
            try
            {
                Width = Math.Max(floor, Width - remove);
                if (!_workspace.Panel1Collapsed)
                    WorkspaceLayout.SetDistanceClamped(_workspace, left);
            }
            finally
            {
                _adjustingAiFrame = previousAdjusting;
            }
        }

        /// <summary>由 SQL 列宽度反推对话栏宽度。还没拖过时为 SQL 列的 2/3。</summary>
        /// <param name="sqlWidth">对话栏收起时的 SQL 列宽度。</param>
        /// <returns>对话栏像素宽度。</returns>
        private int ChatWidthBesideSql(int sqlWidth)
        {
            int ratio = _settings.Get(CoreSettings.AiChatSplitRatio);
            if (ratio > 0 && ratio < 1000)
                return Math.Max(1, sqlWidth * ratio / (1000 - ratio));
            return Math.Max(1, sqlWidth * 2 / 3);
        }

        /// <summary>按已记住的千分比摆右侧对话栏。还没记住时，对话栏占 SQL 列与对话栏合计宽度的 2/5，即 SQL 列的 2/3。</summary>
        private void ApplyAiSplit()
        {
            if (_applyingAiSplit || _editorSplit == null || _editorSplit.IsDisposed) return;
            _applyingAiSplit = true;
            try
            {
                bool visible = _settings.Get(CoreSettings.AiChatVisible);
                if (visible)
                    EnsureAiChatControl();
                if (_editorSplit.Panel2Collapsed == visible)
                    _editorSplit.Panel2Collapsed = !visible;
                if (!visible) return;

                _userDraggingAiSplit = false;
                WorkspaceLayout.ApplyMinimums(_editorSplit, 420, 280);
                int available = _editorSplit.Width - _editorSplit.SplitterWidth;
                if (available <= 0) return;
                int chatWidth = _toggleChatWidth;
                if (chatWidth < 0)
                {
                    int ratio = _settings.Get(CoreSettings.AiChatSplitRatio);
                    chatWidth = ratio > 0 ? available * ratio / 1000 : available * 2 / 5;
                }

                WorkspaceLayout.SetDistanceClamped(_editorSplit, available - chatWidth);
            }
            finally
            {
                _applyingAiSplit = false;
            }
        }

        /// <summary>用户拖动右侧分割条后，把对话栏宽度写成千分比。</summary>
        private void RememberAiSplit()
        {
            if (!_userDraggingAiSplit) return;
            _userDraggingAiSplit = false;
            if (_applyingAiSplit || _editorSplit == null || _editorSplit.IsDisposed || _editorSplit.Panel2Collapsed) return;
            int available = _editorSplit.Width - _editorSplit.SplitterWidth;
            if (available <= 0) return;
            int chatWidth = available - _editorSplit.SplitterDistance;
            int ratio = (int)Math.Round(chatWidth * 1000d / available);
            ratio = Math.Max(1, Math.Min(999, ratio));
            if (ratio == _settings.Get(CoreSettings.AiChatSplitRatio)) return;
            _settings.Set(CoreSettings.AiChatSplitRatio, ratio);
        }

        /// <summary>让对话控件刷新输入框上方的当前页签引用。</summary>
        private void RefreshAiReference()
        {
            if (_aiChat != null && !_aiChat.IsDisposed)
                _aiChat.NotifyEditorChanged();
        }

        /// <summary>读取当前页签全文和有效连接的数据库类型；对象查询优先使用自身绑定的连接。</summary>
        /// <returns>发送当时的编辑器快照。</returns>
        private AiEditorSnapshot ReadEditorForAi()
        {
            QueryTab tab = ActiveTab;
            ConnectionProfileSnapshot connection = QueryConnection();
            return new AiEditorSnapshot
            {
                HasTab = tab != null,
                IsStructure = tab != null && tab.IsStructure,
                TabName = tab == null ? string.Empty : tab.TabTitle,
                Sql = tab == null ? string.Empty : tab.SqlText,
                ProviderId = connection == null ? string.Empty : connection.ProviderId
            };
        }

        /// <summary>在 UI 线程以单步可撤销编辑替换当前 SQL 页签全文，不自动执行。</summary>
        /// <param name="sql">经用户对比确认的 AI 建议 SQL。</param>
        private void ReplaceActiveSqlFromAi(string sql)
        {
            QueryTab tab = ActiveTab;
            if (tab == null || tab.IsStructure) return;
            _sharedEditor.ReplaceSql(sql ?? string.Empty);
            _sharedEditor.FocusEditor();
            _status.Text = AppPresentation.AiSqlReplacedStatus;
            ShowWorkspaceNotice("已替换当前页签 SQL（可按 Ctrl+Z 撤销）");
        }

        /// <summary>列出已保存方案，并带上当前页已经有的预览。供输入 @ 时选用。</summary>
        /// <returns>方案和预览快照。预览按行截断，不重新查询。</returns>
        private AiMentionSource ReadMentions()
        {
            List<AiSavedQuery> queries = new List<AiSavedQuery>();
            foreach (QueryProfile profile in _queries.GetAll())
            {
                if (profile == null) continue;
                queries.Add(new AiSavedQuery { Name = profile.Name, Sql = profile.QueryText });
            }

            QueryTab tab = ActiveTab;
            bool hasPreview = tab != null && tab.HasPreview && tab.Preview != null;
            return new AiMentionSource
            {
                Queries = queries,
                HasPreview = hasPreview,
                PreviewLabel = tab == null ? string.Empty : tab.TabTitle,
                PreviewText = hasPreview ? FormatPreviewForAi(tab.Preview) : string.Empty
            };
        }

        /// <summary>把预览收成制表符分隔的文本。最多 30 行、约 16KB。</summary>
        /// <param name="result">当前页已有的预览。</param>
        /// <returns>可放进引用的文本。没有列时为空。</returns>
        private static string FormatPreviewForAi(BufferedQueryResult result)
        {
            const int maxRows = 30;
            const int maxChars = 16 * 1024;
            if (result == null || result.Columns.Count == 0) return string.Empty;
            StringBuilder builder = new StringBuilder();
            for (int index = 0; index < result.Columns.Count; index++)
            {
                if (index > 0)
                    builder.Append('\t');
                builder.Append(result.Columns[index].Name ?? string.Empty);
            }

            builder.AppendLine();
            int written = 0;
            foreach (object[,] block in result.Blocks)
            {
                int rows = block.GetLength(0);
                int columns = block.GetLength(1);
                for (int row = 0; row < rows && written < maxRows && builder.Length < maxChars; row++)
                {
                    for (int column = 0; column < columns; column++)
                    {
                        if (column > 0)
                            builder.Append('\t');
                        object value = block[row, column];
                        builder.Append(value == null || value is DBNull ? string.Empty : Convert.ToString(value));
                    }

                    builder.AppendLine();
                    written++;
                }
            }

            if (written < result.RowCount || result.IsTruncated || builder.Length >= maxChars)
                builder.Append("（预览已截断，以上为前 ").Append(written.ToString()).Append(" 行。）");
            if (builder.Length <= maxChars)
                return builder.ToString();
            return builder.ToString(0, maxChars) + Environment.NewLine + "（预览已截断。）";
        }

        /// <summary>在 SQL 标题下说明预览、导出和超时限制。三个数值是链接，点开参数设置里的对应项。</summary>
        /// <remarks>只在界面线程调用。激活时，以及设置窗关闭后，按当前设置重写。</remarks>
        private void UpdateSqlLimitHint()
        {
            List<Tuple<int, int, string>> links = new List<Tuple<int, int, string>>();
            StringBuilder text = new StringBuilder();
            text.Append("预览最大行数：");
            AppendSettingValue(text, links, _settings.Get(CoreSettings.MaxPreviewRows).ToString(), CoreSettings.MaxPreviewRows.Key);
            text.Append("。导入Excel最大行数：");
            AppendSettingValue(text, links, _settings.Get(CoreSettings.MaxExportRows).ToString(), CoreSettings.MaxExportRows.Key);
            text.Append("。查询超时：");
            AppendSettingValue(text, links, _settings.Get(CoreSettings.QueryTimeoutSeconds).ToString(), CoreSettings.QueryTimeoutSeconds.Key);
            text.Append(" 秒。");
            ApplySettingLinks(_sqlLimitHint, text.ToString(), links);
        }

        /// <summary>点击说明里的参数值，打开参数设置并停在该项。关闭后重写说明。</summary>
        /// <param name="sender">说明标签。</param>
        /// <param name="e">被点的链接。链接数据是设置键。</param>
        /// <remarks>只在界面线程调用。设置窗模态显示在本窗之上。没有打开入口时什么也不做。</remarks>
        private void SqlLimitHintLinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (e.Link != null)
                e.Link.Visited = false;
            string key = e.Link == null ? null : e.Link.LinkData as string;
            if (string.IsNullOrEmpty(key) || _openSetting == null) return;
            _openSetting(this, key);
            UpdateSqlLimitHint();
        }

        /// <summary>创建不带图标的菜单项。</summary>
        /// <param name="text">菜单文字。</param>
        /// <param name="click">点击时在界面线程执行的动作。</param>
        /// <returns>尚未加入菜单的项。</returns>
        private static ToolStripMenuItem MenuItem(string text, EventHandler click)
        {
            return new ToolStripMenuItem(text, null, click);
        }

        /// <summary>在 UI 线程创建工具栏图文按钮，图标按实际 DPI 更新。图像和字体由窗体释放。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="iconFileName">Resources 目录下的图标。显示为 20 逻辑像素，图文间距为 8 逻辑像素。</param>
        /// <param name="tip">概述换行详述的悬浮说明。</param>
        /// <param name="isPrimary">是否为本窗主操作，使用主色底。</param>
        /// <returns>靠左排列、按内容自适应的按钮。</returns>
        private Button CommandButton(string text, string iconFileName, string tip, bool isPrimary = false)
        {
            Button button = IconTextButton.Create(text, iconFileName, _actionIcons, _commandFont, isPrimary);
            _profileTip.SetToolTip(button, tip);
            return button;
        }

        /// <summary>将主按钮与箭头作为一个自动测量的换行单元，避免窄窗口把箭头单独挤到下一行。</summary>
        /// <remarks>在 UI 线程创建，容器拥有按钮；按钮点击仍清除当前执行标记。</remarks>
        private FlowLayoutPanel CommandPair(Button main, Button arrow)
        {
            FlowLayoutPanel pair = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            pair.Controls.Add(main);
            pair.Controls.Add(arrow);
            main.MouseDown += (sender, args) => ClearActiveExecutionMark();
            arrow.MouseDown += (sender, args) => ClearActiveExecutionMark();
            return pair;
        }

        /// <summary>在 UI 线程创建系统主题动作菜单；独立图像登记到窗体列表，菜单、图像和共享字体由窗体释放。</summary>
        private ContextMenuStrip CreateCommandMenu(string text, string iconFileName, string tip, Action action, out ToolStripMenuItem item)
        {
            Image icon = DatabaseTreeImageCatalog.LoadActionIcon(iconFileName, IconTextButton.IconSize);
            _actionIcons.Add(icon);
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true, ShowItemToolTips = true, Font = _commandFont };
            item = new ToolStripMenuItem(text, icon) { ToolTipText = tip };
            item.Click += (sender, args) => { menu.Close(); action(); };
            menu.Items.Add(item);
            return menu;
        }

        /// <summary>在 UI 线程创建「更多」工具栏下拉菜单，集中承载查找、替换、注释及行数统计入口。</summary>
        /// <remarks>仅设置 ShortcutKeyDisplayString 供展示，快捷键由窗体 <c>ProcessCmdKey</c> 统一分发；独立图标交由窗体统一释放。</remarks>
        private ContextMenuStrip BuildMoreCommandMenu(
            out ToolStripMenuItem findItem,
            out ToolStripMenuItem replaceItem,
            out ToolStripMenuItem commentItem,
            out ToolStripMenuItem rowCountItem)
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true, ShowItemToolTips = true, Font = _commandFont };
            findItem = AddMoreMenuItem(menu, AppPresentation.SqlFindAction, "icon_search.png", "Ctrl+F", AppPresentation.SqlFindTip, () => ShowActiveFind(false));
            replaceItem = AddMoreMenuItem(menu, AppPresentation.SqlReplaceAction, "icon_edit.png", "Ctrl+H", AppPresentation.SqlReplaceTip, () => ShowActiveFind(true));
            menu.Items.Add(new ToolStripSeparator());
            commentItem = AddMoreMenuItem(menu, AppPresentation.SqlCommentAction, "icon_comment.png", "Ctrl+/", AppPresentation.SqlCommentTip, ToggleActiveComment);
            menu.Items.Add(new ToolStripSeparator());
            rowCountItem = AddMoreMenuItem(menu, AppPresentation.RowCountSqlAction, "icon_list.png", "Ctrl+Shift+R", AppPresentation.RowCountSqlTip, GenerateActiveRowCountSql);
            return menu;
        }

        /// <summary>向「更多」下拉菜单追加一项带图标与快捷键文字提示的动作项。</summary>
        private ToolStripMenuItem AddMoreMenuItem(
            ContextMenuStrip menu,
            string text,
            string iconFileName,
            string shortcutDisplay,
            string tip,
            Action action)
        {
            Image icon = DatabaseTreeImageCatalog.LoadActionIcon(iconFileName, IconTextButton.IconSize);
            _actionIcons.Add(icon);
            ToolStripMenuItem item = new ToolStripMenuItem(text, icon)
            {
                ToolTipText = tip,
                ShortcutKeyDisplayString = shortcutDisplay
            };
            item.Click += (sender, args) => { menu.Close(); action(); };
            menu.Items.Add(item);
            return item;
        }

        /// <summary>在 UI 线程按主按钮最终字体、高度和 DPI 同步条目，再从其左下方展开；字体和图像仍由窗体持有。</summary>
        /// <remarks>原生自动布局先确定完整图文宽度；只固定条目高度，屏幕边界、键盘及外部点击关闭仍由菜单处理。</remarks>
        private static void ShowCommandMenu(Button anchor, ContextMenuStrip menu)
        {
            if (!anchor.Enabled) return;
            CommandDropDown.Prepare(menu, anchor, IconTextButton.IconSize, true);
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        /// <summary>在 UI 线程从按钮右下角向左展开菜单，防止最右端「更多」菜单溢出到侧栏或屏幕外。</summary>
        private static void ShowCommandMenuRightAligned(Button anchor, ContextMenuStrip menu)
        {
            if (!anchor.Enabled) return;
            CommandDropDown.Prepare(menu, anchor, IconTextButton.IconSize, true);
            menu.Show(anchor, new Point(anchor.Width, anchor.Height), ToolStripDropDownDirection.BelowLeft);
        }

        /// <summary>按最终字体和 DPI 在标题右侧安置导入按钮；窄窗口先缩筛选区，控件高度取首选值。</summary>
        private Panel PreviewHeader()
        {
            SectionHeader header = new SectionHeader("结果预览", AppPresentation.WorkspaceAccentColor);
            Label title = header.TitleLabel;
            title.Dock = DockStyle.None;
            _importPreviewButton.AutoSize = false;
            _importPreviewButton.Margin = Padding.Empty;
            Panel slot = new Panel
            {
                Padding = new Padding(0, 4, 8, 4),
                BackColor = AppPresentation.WorkspaceAccentColor
            };
            slot.Controls.Add(_previewFilter);
            header.Controls.Add(_importPreviewButton);
            header.Controls.Add(slot);
            header.Layout += (sender, args) =>
            {
                int gap = ScaleLogical(header, 8);
                slot.Padding = new Padding(0, ScaleLogical(header, 4), gap, ScaleLogical(header, 4));
                Size button = _importPreviewButton.GetPreferredSize(Size.Empty);
                int titleWidth = TextRenderer.MeasureText(title.Text, title.Font).Width + gap * 2;
                title.SetBounds(0, 0, titleWidth, header.Height);
                _importPreviewButton.SetBounds(titleWidth, Math.Max(0, (header.Height - button.Height) / 2), button.Width, button.Height);
                int filterWidth = Math.Min(ScaleLogical(header, 228), Math.Max(0, header.ClientSize.Width - _importPreviewButton.Right - gap));
                slot.SetBounds(header.ClientSize.Width - filterWidth, 0, filterWidth, header.Height);
                int height = Math.Max(button.Height, _previewFilter.GetPreferredSize(Size.Empty).Height + slot.Padding.Vertical);
                if (header.MinimumSize.Height != height) header.MinimumSize = new Size(0, height);
            };
            return header;
        }

        /// <summary>创建结果预览区底部的紧凑状态栏，显示行数/筛选数/列数与截断后的总行数统计链接。</summary>
        private Panel PreviewFooter()
        {
            _previewSummary = new Label
            {
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Font = _sqlLimitHintFont,
                UseMnemonic = false
            };
            _previewRowCountLink = new LinkLabel
            {
                AutoSize = true,
                Visible = false,
                Font = _sqlLimitHintFont,
                LinkColor = AppPresentation.LinkColor,
                ActiveLinkColor = AppPresentation.LinkColor,
                VisitedLinkColor = AppPresentation.LinkColor,
                LinkBehavior = LinkBehavior.HoverUnderline,
                UseMnemonic = false,
                TabStop = false
            };
            _previewRowCountLink.LinkClicked += (sender, args) => RowCountLinkClick(sender, EventArgs.Empty);

            _previewFooter = new Panel
            {
                Dock = DockStyle.Bottom,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            _previewFooter.Controls.Add(new Panel
            {
                Dock = DockStyle.Top,
                Height = 1,
                BackColor = AppPresentation.SoftBorderColor
            });
            _previewFooter.Controls.Add(_previewSummary);
            _previewFooter.Controls.Add(_previewRowCountLink);
            _previewFooter.HandleCreated += (sender, args) => LayoutPreviewFooter();
            _previewFooter.FontChanged += (sender, args) => LayoutPreviewFooter();
            return _previewFooter;
        }

        private void LayoutPreviewFooter()
        {
            if (_previewFooter == null || _previewFooter.IsDisposed) return;
            int contentHeight = Math.Max(_previewSummary.PreferredHeight, _previewRowCountLink.PreferredHeight);
            int height = Math.Max(ScaleLogical(_previewFooter, 24), contentHeight + ScaleLogical(_previewFooter, 6) + 1);
            if (_previewFooter.Height != height) _previewFooter.Height = height;

            int pad = ScaleLogical(_previewFooter, 8);
            int gap = ScaleLogical(_previewFooter, 10);
            int innerHeight = height - 1;
            _previewSummary.Location = new Point(pad, 1 + Math.Max(0, (innerHeight - _previewSummary.Height) / 2));
            _previewRowCountLink.Location = new Point(
                _previewSummary.Right + gap,
                1 + Math.Max(0, (innerHeight - _previewRowCountLink.Height) / 2));
        }

        /// <summary>创建页签右键菜单。保存和重命名作用于右键时激活的那一页。</summary>
        /// <param name="saveItem">保存项，没有点中页签时禁用。</param>
        /// <param name="renameItem">重命名项，没有点中页签时禁用。</param>
        private ContextMenuStrip BuildQueryTabMenu(out ToolStripMenuItem saveItem, out ToolStripMenuItem renameItem)
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(MenuItem("新建查询", (sender, args) => NewQuery()));
            saveItem = MenuItem("保存", (sender, args) => SaveQuery());
            renameItem = MenuItem("重命名", (sender, args) => RenameQuery());
            menu.Items.Add(saveItem);
            menu.Items.Add(renameItem);
            return menu;
        }

    }
}
