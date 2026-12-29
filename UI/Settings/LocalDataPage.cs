using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;
using DB2Sheet.Providers;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>列出连接、查询、Skill 等本机文件的实际路径。</summary>
    /// <remarks>
    /// 只展示 <see cref="ApplicationPaths"/> 算出的位置，不搬文件，也不改保存目录。
    /// 在 UI 线程创建和释放，独立填充宿主内容区；表格负责滚动，不产生草稿或保存操作。
    /// </remarks>
    public sealed class LocalDataPage : SettingsPage
    {
        private readonly ToolTip _tips = new ToolTip();
        private readonly DataGridView _table;
        private readonly Button _copyButton;
        private readonly Button _openButton;
        private bool _fittingColumn;
        private bool _measurePending;
        private bool _measureDirty = true;
        private int _lastAvailableWidth = -1;
        private readonly int[] _contentWidths = new int[2];
        private LocalDataItem _tipItem;

        /// <summary>创建填充式本地路径卡片，按固定顺序填入路径，不创建文件。</summary>
        /// <param name="paths">当前用户的路径集合。为空时无法知道文件在哪。</param>
        /// <param name="queries">已加入的 SQL 文件夹。为空时这一项没有路径。</param>
        public LocalDataPage(ApplicationPaths paths, IQueryProfileRepository queries)
        {
            if (paths == null) throw new ArgumentNullException(nameof(paths));

            Dock = DockStyle.Fill;
            AutoScroll = false;

            MessageTable tableData = new MessageTable
            {
                Columns = new[] { "项目", "路径" },
                Weights = new[] { 140F, 520F }
            };
            List<LocalDataItem> items = new List<LocalDataItem>
            {
                AddItem(tableData, "数据目录", paths.RootDirectory, true, AppPresentation.LocalDataRootTip),
                AddItem(tableData, "连接方案", paths.ConnectionsFile, false, AppPresentation.LocalDataConnectionsTip),
                AddItem(tableData, "SQL 文件", SqlFolderPaths(queries), true, AppPresentation.LocalDataQueriesTip),
                AddItem(tableData, "最近查询", paths.QueryDraftsFile, false, AppPresentation.LocalDataDraftsTip),
                AddItem(tableData, "参数设置", paths.SettingsFile, false, AppPresentation.LocalDataSettingsTip),
                AddItem(tableData, "连接树缓存", paths.DatabaseTreeCacheFile, false, AppPresentation.LocalDataTreeCacheTip),
                AddItem(tableData, "JDBC 环境", paths.JdbcEnvironmentFile, false, AppPresentation.LocalDataJdbcTip),
                AddItem(tableData, "模型配置", paths.AiModelsFile, false, AppPresentation.LocalDataModelsTip),
                AddItem(tableData, "AI 思考强度映射", paths.AiThinkingMappingsFile, false, AppPresentation.LocalDataThinkingMappingsTip),
                AddItem(tableData, "Skill", paths.AiSkillsDirectory, true, AppPresentation.LocalDataSkillsTip),
                AddItem(tableData, "对话", paths.AiConversationsDirectory, true, AppPresentation.LocalDataConversationsTip),
                AddItem(tableData, "日志", paths.LogsDirectory, true, AppPresentation.LocalDataLogsTip),
                AddItem(tableData, "对话页缓存", paths.WebView2UserDataDirectory, true, AppPresentation.LocalDataWebViewTip),
                AddItem(
                    tableData,
                    "JDBC 转接程序",
                    Path.Combine(paths.RootDirectory, JdbcBridgeFiles.FileName),
                    false,
                    AppPresentation.LocalDataBridgeTip)
            };

            _table = SimpleTable.Create(tableData);
            _table.Tag = "SettingsDedicatedTip";
            _table.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            _table.ScrollBars = ScrollBars.Both;
            _table.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
            _table.Columns[0].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            _table.Columns[1].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            for (int index = 0; index < items.Count; index++)
            {
                _table.Rows[index].Tag = items[index];
            }
            if (_table.Rows.Count > 0)
                _table.Rows[0].Selected = true;

            _copyButton = CreateSecondaryButton(AppPresentation.LocalDataCopyText);
            _openButton = CreateSecondaryButton(AppPresentation.LocalDataOpenText);
            _tips.SetToolTip(_copyButton, AppPresentation.LocalDataCopyTip);
            _tips.SetToolTip(_openButton, AppPresentation.LocalDataOpenTip);
            _copyButton.Tag = _openButton.Tag = "SettingsDedicatedTip";

            TableLayoutPanel tableCard = CreateCard(null, _table);
            tableCard.Padding = new Padding(6, 4, 6, 6);

            TableLayoutPanel content = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100));
            FlowLayoutPanel toolbar = CreateToolbar(_copyButton, _openButton);
            toolbar.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);
            content.Controls.Add(toolbar, 0, 0);
            _table.Margin = new Padding(0);
            content.Controls.Add(tableCard, 0, 1);
            Controls.Add(content);

            _table.SelectionChanged += (sender, args) => UpdateActions();
            _table.Layout += (sender, args) => RequestTableMeasurement(false);
            _table.FontChanged += (sender, args) => RequestTableMeasurement(true);
            _table.DefaultCellStyleChanged += (sender, args) => RequestTableMeasurement(true);
            _table.ColumnHeadersDefaultCellStyleChanged += (sender, args) => RequestTableMeasurement(true);
            _table.DpiChangedAfterParent += (sender, args) => RequestTableMeasurement(true);
            _table.CellValueChanged += (sender, args) => RequestTableMeasurement(true);
            _table.RowsAdded += (sender, args) => RequestTableMeasurement(true);
            _table.RowsRemoved += (sender, args) => RequestTableMeasurement(true);
            _table.MouseMove += TableMouseMove;
            _table.CellPainting += PaintMultilinePath;
            _table.MouseLeave += (sender, args) => ShowRowTip(null);
            _copyButton.Click += CopySelected;
            _openButton.Click += OpenSelected;
            Load += (sender, args) => RequestTableMeasurement(true);
            VisibleChanged += (sender, args) => RequestTableMeasurement(false);
            UpdateActions();
        }

        /// <summary>释放悬浮提示。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _tips.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>把已加入的 SQL 文件夹拼成多行路径。还没有时为空。</summary>
        /// <param name="queries">SQL 文件仓储。</param>
        /// <returns>每个根一行。没有根时为空。</returns>
        private static string SqlFolderPaths(IQueryProfileRepository queries)
        {
            if (queries == null) return string.Empty;
            return string.Join(Environment.NewLine, queries.GetRoots());
        }

        /// <summary>将路径及其说明加入表格数据，并返回供行操作使用的项目。</summary>
        /// <param name="table">本地数据窗共用的表格数据。</param>
        /// <param name="name">列表里的项目名。</param>
        /// <param name="path">完整路径。文件尚未生成时仍然显示。</param>
        /// <param name="isDirectory">为 true 时按目录打开，否则在资源管理器中定位文件。</param>
        /// <param name="tip">悬浮说明。第一行是概述。</param>
        private static LocalDataItem AddItem(MessageTable table, string name, string path, bool isDirectory, string tip)
        {
            LocalDataItem item = new LocalDataItem(name, path, isDirectory, tip);
            table.Rows.Add(new MessageTableRow(Color.Empty, item.Name, item.Path));
            return item;
        }

        /// <summary>鼠标停在某一行时显示该项说明。路径列和名称列用同一段文字。</summary>
        /// <param name="sender">列表。</param>
        /// <param name="e">相对列表客户区的坐标。</param>
        private void TableMouseMove(object sender, MouseEventArgs e)
        {
            DataGridView.HitTestInfo hit = _table.HitTest(e.X, e.Y);
            ShowRowTip(hit.RowIndex < 0 ? null : _table.Rows[hit.RowIndex].Tag as LocalDataItem);
        }

        /// <summary>换行时才重设悬浮说明，避免每次移动都重置出现时间。</summary>
        /// <param name="item">当前行。空白处为空。</param>
        private void ShowRowTip(LocalDataItem item)
        {
            if (ReferenceEquals(item, _tipItem)) return;
            _tipItem = item;
            _tips.SetToolTip(_table, item == null ? string.Empty : item.Tip + Environment.NewLine + item.Path);
        }

        /// <summary>没有选中项时不能复制或打开。</summary>
        private void UpdateActions()
        {
            bool selected = SelectedItem() != null;
            _copyButton.Enabled = selected;
            _openButton.Enabled = selected;
        }

        /// <summary>把选中路径放入剪贴板。</summary>
        /// <remarks>剪贴板被其他程序占用时复制失败，窗口仍留着供查看。</remarks>
        private void CopySelected(object sender, EventArgs e)
        {
            LocalDataItem item = SelectedItem();
            if (item == null || item.Path.Length == 0) return;
            try
            {
                Clipboard.SetText(item.Path);
                NotifyAction("已复制路径");
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>在资源管理器中打开选中项。尚未生成时只说明，不创建文件或目录。</summary>
        /// <remarks>在界面线程启动资源管理器。启动失败时弹出错误详情，不改任何本地文件。</remarks>
        private void OpenSelected(object sender, EventArgs e)
        {
            LocalDataItem item = SelectedItem();
            if (item == null || item.Path.Length == 0) return;
            string openPath = item.Path;
            if (item.IsDirectory && openPath.IndexOfAny(new[] { '\r', '\n' }) >= 0)
            {
                openPath = string.Empty;
                foreach (string part in item.Path.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!Directory.Exists(part.Trim())) continue;
                    openPath = part.Trim();
                    break;
                }
            }

            bool exists = openPath.Length > 0 && (item.IsDirectory ? Directory.Exists(openPath) : File.Exists(openPath));
            if (!exists)
            {
                MessageDialog.Info(this, "「" + item.Name + "」还没有生成。路径仍可复制。", Text);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = item.IsDirectory
                        ? "\"" + openPath + "\""
                        : "/select,\"" + openPath + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>返回当前选中项。没有选中时为空。</summary>
        private LocalDataItem SelectedItem()
        {
            if (_table.SelectedRows.Count == 0) return null;
            return _table.SelectedRows[0].Tag as LocalDataItem;
        }

        /// <summary>合并字体、数据和布局通知，隐藏页保留待测状态但不提交无效布局。</summary>
        /// <param name="remeasure">字体、DPI 或数据改变时重新测量内容，而不只适配剩余宽度。</param>
        /// <remarks>仅在 UI 线程排队；回调执行前检查页面及表格生命周期，不访问文件或改变路径。</remarks>
        private void RequestTableMeasurement(bool remeasure)
        {
            _measureDirty |= remeasure;
            if (IsDisposed || Disposing || _table.IsDisposed || _table.Disposing
                || !Visible || !IsHandleCreated || _measurePending || _fittingColumn) return;
            if (!_measureDirty && _lastAvailableWidth == AvailableTableWidth()) return;
            _measurePending = true;
            BeginInvoke(new Action(() =>
            {
                _measurePending = false;
                if (IsDisposed || Disposing || _table.IsDisposed || _table.Disposing || !Visible) return;
                FitPathColumn();
            }));
        }

        /// <summary>从原生滚动条的实际可见状态取得可用宽度，不通过可见行数猜测。</summary>
        private int AvailableTableWidth()
        {
            int width = _table.ClientSize.Width;
            foreach (Control control in _table.Controls)
                if (control is VScrollBar && control.Visible) width -= control.Width;
            return Math.Max(0, width);
        }

        /// <summary>显式逐行测量正文和列标题，长路径不按列宽换行，行高包含内边距与底线。</summary>
        /// <remarks>内容仅在失效后重测；滚动条改变时再适配一次，宽度稳定后停止排队布局。</remarks>
        private void FitPathColumn()
        {
            if (_fittingColumn || _table.Columns.Count != 2 || _table.ClientSize.Width <= 0) return;
            _fittingColumn = true;
            try
            {
                if (_measureDirty)
                {
                    _measureDirty = false;
                    for (int column = 0; column < 2; column++)
                    {
                        DataGridViewCellStyle style = _table.Columns[column].HeaderCell.InheritedStyle;
                        _contentWidths[column] = MeasureLines(_table.Columns[column].HeaderText,
                            style.Font ?? _table.Font).Width + style.Padding.Horizontal + 1;
                    }
                    foreach (DataGridViewRow row in _table.Rows)
                    {
                        int height = row.MinimumHeight;
                        for (int column = 0; column < 2; column++)
                        {
                            DataGridViewCell cell = row.Cells[column];
                            DataGridViewCellStyle style = cell.InheritedStyle;
                            Size size = MeasureLines(Convert.ToString(cell.FormattedValue), style.Font ?? _table.Font);
                            _contentWidths[column] = Math.Max(_contentWidths[column],
                                size.Width + style.Padding.Horizontal + 1);
                            height = Math.Max(height, size.Height + style.Padding.Vertical + 1);
                        }
                        if (row.Height != height) row.Height = height;
                    }
                }
                int available = AvailableTableWidth();
                _lastAvailableWidth = available;
                int nameWidth = Math.Max(_table.Columns[0].MinimumWidth, _contentWidths[0]);
                int pathWidth = Math.Max(_table.Columns[1].MinimumWidth,
                    Math.Max(_contentWidths[1], available - nameWidth));
                if (_table.Columns[0].Width != nameWidth) _table.Columns[0].Width = nameWidth;
                if (_table.Columns[1].Width != pathWidth) _table.Columns[1].Width = pathWidth;
            }
            finally
            {
                _fittingColumn = false;
            }
            RequestTableMeasurement(false);
        }

        /// <summary>只保留数据中已有的换行，空行也占一行，避免原生不折行模式漏算多根路径。</summary>
        /// <param name="text">显示文本。</param>
        /// <param name="font">单元格最终继承字体，由控件拥有，本方法不释放。</param>
        /// <returns>最宽显式行的宽度与全部显式行的合计高度。</returns>
        private static Size MeasureLines(string text, Font font)
        {
            int width = 0;
            int height = 0;
            foreach (string line in (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                Size size = TextRenderer.MeasureText(line.Length == 0 ? " " : line, font,
                    Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                width = Math.Max(width, size.Width);
                height += size.Height;
            }
            return new Size(width, height);
        }

        /// <summary>保留原生背景、选中和边线，仅补画不折行模式下原生文字会忽略的显式多行路径。</summary>
        /// <remarks>在 UI 线程绘制；字体和画布均借用事件资源，不释放，也不改变复制或打开的数据。</remarks>
        private void PaintMultilinePath(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 1) return;
            string text = Convert.ToString(e.FormattedValue);
            if (text.IndexOfAny(new[] { '\r', '\n' }) < 0) return;
            e.Paint(e.ClipBounds, e.PaintParts & ~DataGridViewPaintParts.ContentForeground);
            Font font = e.CellStyle.Font ?? _table.Font;
            Padding padding = e.CellStyle.Padding;
            Size measured = MeasureLines(text, font);
            int top = e.CellBounds.Top + padding.Top
                + Math.Max(0, (e.CellBounds.Height - padding.Vertical - 1 - measured.Height) / 2);
            Color color = (e.State & DataGridViewElementStates.Selected) != 0
                ? e.CellStyle.SelectionForeColor : e.CellStyle.ForeColor;
            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                int height = TextRenderer.MeasureText(line.Length == 0 ? " " : line, font,
                    Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Height;
                TextRenderer.DrawText(e.Graphics, line, font,
                    new Rectangle(e.CellBounds.Left + padding.Left, top,
                        Math.Max(0, e.CellBounds.Width - padding.Horizontal - 1), height),
                    color, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
                        | TextFormatFlags.PreserveGraphicsClipping);
                top += height;
            }
            e.Handled = true;
        }

        /// <summary>表格中的一项：名称、路径、悬浮说明，以及应按文件还是目录打开。</summary>
        private sealed class LocalDataItem
        {
            /// <summary>记下这一行的展示内容和路径操作信息。</summary>
            /// <param name="name">用户可见名称。</param>
            /// <param name="path">完整路径。</param>
            /// <param name="isDirectory">为 true 时打开目录，否则定位文件。</param>
            /// <param name="tip">该行的悬浮说明。</param>
            public LocalDataItem(string name, string path, bool isDirectory, string tip)
            {
                Name = name ?? string.Empty;
                Path = path ?? string.Empty;
                IsDirectory = isDirectory;
                Tip = tip ?? string.Empty;
            }

            /// <summary>列表中的项目名。</summary>
            public string Name { get; }

            /// <summary>完整路径。文件可以尚未生成。</summary>
            public string Path { get; }

            /// <summary>为 true 时这是目录。</summary>
            public bool IsDirectory { get; }

            /// <summary>该行的悬浮说明。</summary>
            public string Tip { get; }
        }
    }
}
