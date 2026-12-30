using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>管理共享预览表的筛选、选区、复制与绘制；仅在 UI 线程访问控件和剪贴板。</summary>
    public sealed partial class QueryEditorForm
    {
        /// <summary>正文保持单行，三行元数据各用实际字体高度，不按固定表头高度均分。</summary>
        private void MeasurePreviewRows()
        {
            if (_preview == null || _preview.IsDisposed) return;
            int row = Math.Max(ScaleLogical(_preview, 22), _preview.Font.Height + ScaleLogical(_preview, 6));
            _preview.RowTemplate.Height = row;
            foreach (DataGridViewRow item in _preview.Rows)
                if (item.Height != row) item.Height = row;
            Font nameFont = _preview.ColumnHeadersDefaultCellStyle.Font ?? _preview.Font;
            int header = nameFont.Height + _previewFont.Height + _previewHeaderTypeFont.Height + ScaleLogical(_preview, 10);
            if (_preview.ColumnHeadersHeight != header) _preview.ColumnHeadersHeight = header;
        }

        private void ClearPreviewGrid()
        {
            _preview.Rows.Clear();
            _preview.Columns.Clear();
        }

        /// <summary>在 UI 线程重建共享预览；结构页为前三列预留宽度，普通查询仍按标题计算。</summary>
        /// <remarks>切换、筛选前重建列和值，不修改缓存列序、数据或用户的 SQL。</remarks>
        private void BindPreview(BufferedQueryResult result)
        {
            _preview.SuspendLayout();
            try
            {
                ClearPreviewGrid();
                if (result == null || result.Columns.Count == 0)
                    return;

                Font headerFont = _preview.ColumnHeadersDefaultCellStyle.Font ?? _preview.Font;
                for (int index = 0; index < result.Columns.Count; index++)
                {
                    ResultColumn column = result.Columns[index];
                    int textWidth = TextRenderer.MeasureText(column.Name ?? string.Empty, headerFont).Width + 24;
                    int width = Math.Max(72, Math.Min(280, textWidth));
                    if (ActiveTab != null && ActiveTab.IsStructure && index < 3)
                        width = index == 0 ? AppPresentation.TableStructureNameWidth
                            : index == 1 ? AppPresentation.TableStructureTypeWidth
                            : AppPresentation.TableStructureCommentWidth;
                    _preview.Columns.Add(new DataGridViewTextBoxColumn
                    {
                        HeaderText = column.Name,
                        Name = "c" + index,
                        Tag = column,
                        SortMode = DataGridViewColumnSortMode.Automatic,
                        Width = width
                    });
                }

                foreach (object[,] block in result.Blocks)
                {
                    int rowCount = block.GetLength(0);
                    int columnCount = block.GetLength(1);
                    for (int row = 0; row < rowCount; row++)
                    {
                        object[] values = new object[columnCount];
                        for (int column = 0; column < columnCount; column++)
                            values[column] = block[row, column];
                        _preview.Rows.Add(values);
                    }
                }
            }
            finally
            {
                _preview.ResumeLayout();
            }

            ApplyPreviewFilter();
        }

        /// <summary>按筛选框里的关键字隐藏不匹配的预览行。空白关键字显示全部。</summary>
        /// <remarks>必须在界面线程调用。当前格如果会被藏起，先移到仍可见的一行，否则表格不允许隐藏当前行。</remarks>
        private void ApplyPreviewFilter()
        {
            _previewKeyword = _previewFilter == null ? string.Empty : _previewFilter.Keyword;
            int keep = -1;
            for (int index = 0; index < _preview.Rows.Count; index++)
            {
                bool visible = _previewKeyword.Length == 0 || PreviewRowMatches(_preview.Rows[index], _previewKeyword);
                if (visible && keep < 0) keep = index;
            }

            if (_preview.CurrentCell != null)
            {
                int current = _preview.CurrentCell.RowIndex;
                bool currentVisible = current >= 0 && (_previewKeyword.Length == 0 || PreviewRowMatches(_preview.Rows[current], _previewKeyword));
                if (!currentVisible)
                {
                    if (keep >= 0)
                        _preview.CurrentCell = _preview.Rows[keep].Cells[Math.Max(0, _preview.CurrentCell.ColumnIndex)];
                    else
                        _preview.CurrentCell = null;
                }
            }

            for (int index = 0; index < _preview.Rows.Count; index++)
            {
                bool visible = _previewKeyword.Length == 0 || PreviewRowMatches(_preview.Rows[index], _previewKeyword);
                _preview.Rows[index].Visible = visible;
            }

            RebuildPreviewRowNumbers();
            RefreshPreviewStatus();
            _preview.Invalidate();
        }

        /// <summary>任一列的显示文字包含关键字时，这一行留下。</summary>
        private static bool PreviewRowMatches(DataGridViewRow row, string keyword)
        {
            foreach (DataGridViewCell cell in row.Cells)
            {
                if (MatchHighlight.Contains(PreviewCellText(cell), keyword)) return true;
            }

            return false;
        }

        /// <summary>按当前可见行重排行号。隐藏行记 0。</summary>
        private void RebuildPreviewRowNumbers()
        {
            int count = _preview.Rows.Count;
            int[] numbers = new int[count];
            int visible = 0;
            for (int index = 0; index < count; index++)
            {
                if (!_preview.Rows[index].Visible) continue;
                visible++;
                numbers[index] = visible;
            }

            _previewVisibleNumbers = numbers;
            _previewVisibleRowCount = visible;
        }


        private static string FormatPreviewTypeName(ResultColumn column)
        {
            return column == null ? string.Empty : column.DataTypeShortName;
        }

        private static string FormatPreviewComment(ResultColumn column)
        {
            if (column == null || !column.CommentMetadataAvailable) return string.Empty;
            return string.IsNullOrWhiteSpace(column.Comment)
                ? AppPresentation.NoColumnCommentText
                : column.Comment;
        }

        /// <summary>建立预览表右键菜单。点单元格和点列标题时显示的项不同，打开前再切换。</summary>
        /// <returns>挂到预览表上的菜单。窗体关闭时释放。</returns>
        private ContextMenuStrip BuildPreviewMenu()
        {
            _previewCopyItem = PreviewMenuItem("复制", "Ctrl+C", AppPresentation.PreviewCopyTip, (sender, args) => CopyPreview(false));
            _previewCopyHeadersItem = PreviewMenuItem("复制带标题", "Ctrl+Shift+C", AppPresentation.PreviewCopyHeadersTip, (sender, args) => CopyPreview(true));
            _previewImportItem = PreviewMenuItem(AppPresentation.PreviewImportAction, null, AppPresentation.PreviewImportTip, (sender, args) => ImportActivePreviewToExcel());
            _previewDrillDownSeparator = new ToolStripSeparator();
            _previewDrillDownItem = PreviewMenuItem(AppPresentation.DrillDownAction, null, AppPresentation.DrillDownPreviewTip, (sender, args) => DrillDownActivePreview());
            _previewCopyTitleItem = PreviewMenuItem("复制标题", null, AppPresentation.PreviewCopyTitleTip, (sender, args) => CopyPreviewTitle());
            ContextMenuStrip menu = new ContextMenuStrip { ShowItemToolTips = true, ShowImageMargin = false };
            menu.Items.AddRange(new ToolStripItem[]
            {
                _previewCopyItem,
                _previewCopyHeadersItem,
                _previewImportItem,
                _previewDrillDownSeparator,
                _previewDrillDownItem,
                _previewCopyTitleItem
            });
            return menu;
        }

        /// <summary>创建一项预览菜单。快捷键只显示，不注册到窗体，避免抢走 SQL 编辑器的按键。</summary>
        /// <param name="text">菜单文字。</param>
        /// <param name="shortcut">显示用的快捷键。没有时为空。</param>
        /// <param name="tip">悬浮说明。概述和详述用换行分开。</param>
        /// <param name="click">点击时在界面线程执行的动作。</param>
        /// <returns>尚未加入菜单的项。</returns>
        private ToolStripMenuItem PreviewMenuItem(string text, string shortcut, string tip, EventHandler click)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text, null, click);
            item.AutoToolTip = false;
            item.ToolTipText = tip;
            if (!string.IsNullOrEmpty(shortcut))
                item.ShortcutKeyDisplayString = shortcut;
            return item;
        }

        /// <summary>按右键落点调整选区，并记下这次要显示单元格菜单还是列标题菜单。</summary>
        /// <param name="sender">预览表。</param>
        /// <param name="e">鼠标事件。只处理右键。</param>
        /// <remarks>调整选区必须发生在菜单打开之前。滚动条和列宽拖动不弹出菜单。</remarks>
        private void PreviewMouseDown(object sender, MouseEventArgs e)
        {
            ClearActiveExecutionMark();
            if (e.Button != MouseButtons.Right) return;

            _previewMenuFromMouse = true;
            _previewMenuHeader = false;
            _suppressPreviewMenu = false;
            DataGridView.HitTestInfo hit = _preview.HitTest(e.X, e.Y);
            switch (hit.Type)
            {
                case DataGridViewHitTestType.Cell:
                    SelectPreviewCellIfNeeded(hit.RowIndex, hit.ColumnIndex);
                    break;
                case DataGridViewHitTestType.RowHeader:
                    SelectPreviewRowIfNeeded(hit.RowIndex);
                    break;
                case DataGridViewHitTestType.ColumnHeader:
                    _previewMenuHeader = true;
                    _previewHeaderColumn = hit.ColumnIndex;
                    SelectPreviewColumn(hit.ColumnIndex);
                    break;
                case DataGridViewHitTestType.None:
                case DataGridViewHitTestType.TopLeftHeader:
                    break;
                default:
                    _suppressPreviewMenu = true;
                    break;
            }
        }

        /// <summary>预览表有焦点时响应复制和全选。SQL 编辑器不经过这里。</summary>
        /// <param name="sender">预览表。</param>
        /// <param name="e">按键。处理过后不再交给表格自己的剪贴板。</param>
        private void PreviewGridKeyDown(object sender, KeyEventArgs e)
        {
            if (!e.Control || e.Alt) return;
            if (e.KeyCode == Keys.A && !e.Shift)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                SelectEntirePreview();
                return;
            }

            if (e.KeyCode != Keys.C) return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            CopyPreview(e.Shift);
        }

        /// <summary>打开菜单前按点击位置留下三项或只留「复制标题」，并按有没有数据行决定能否点。</summary>
        /// <param name="sender">预览菜单。</param>
        /// <param name="e">取消时这次不弹出。</param>
        /// <remarks>键盘弹出菜单时没有右键落点，按单元格菜单处理。</remarks>
        private void PreviewMenuOpening(object sender, CancelEventArgs e)
        {
            bool fromMouse = _previewMenuFromMouse;
            _previewMenuFromMouse = false;
            if (fromMouse && _suppressPreviewMenu)
            {
                e.Cancel = true;
                return;
            }

            bool header = fromMouse && _previewMenuHeader;
            _previewCopyItem.Visible = !header;
            _previewCopyHeadersItem.Visible = !header;
            _previewImportItem.Visible = !header;
            _previewDrillDownSeparator.Visible = !header;
            _previewDrillDownItem.Visible = !header;
            _previewCopyTitleItem.Visible = header;

            bool hasRows = VisiblePreviewRowCount() > 0;
            _previewCopyItem.Enabled = hasRows;
            _previewCopyHeadersItem.Enabled = hasRows;
            QueryTab tab = ActiveTab;
            bool hasPreviewColumns = tab != null && tab.HasPreview && tab.Preview != null && tab.Preview.Columns.Count > 0;
            _previewImportItem.Enabled = hasPreviewColumns;
            _previewDrillDownItem.Enabled = hasRows && hasPreviewColumns && !tab.IsStructure && !string.IsNullOrWhiteSpace(tab.PreviewSql);
            _previewCopyTitleItem.Enabled = _previewHeaderColumn >= 0 && _previewHeaderColumn < _preview.Columns.Count;
        }

        /// <summary>点在未选中的格子上时，改为只选中该格。已经在选区里则保留选区。</summary>
        /// <param name="rowIndex">行号，从 0 开始。</param>
        /// <param name="columnIndex">列号，从 0 开始。</param>
        private void SelectPreviewCellIfNeeded(int rowIndex, int columnIndex)
        {
            if (rowIndex < 0 || columnIndex < 0 || rowIndex >= _preview.Rows.Count || columnIndex >= _preview.Columns.Count) return;
            DataGridViewCell cell = _preview.Rows[rowIndex].Cells[columnIndex];
            if (cell.Selected) return;
            _preview.ClearSelection();
            _preview.CurrentCell = cell;
            cell.Selected = true;
        }

        /// <summary>点在行号上时，先定位当前格，再选中整行，避免定位操作清掉选区。</summary>
        /// <param name="rowIndex">行号，从 0 开始。</param>
        private void SelectPreviewRowIfNeeded(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _preview.Rows.Count) return;
            DataGridViewRow row = _preview.Rows[rowIndex];
            foreach (DataGridViewCell cell in row.Cells)
            {
                if (cell.Selected) continue;
                _preview.ClearSelection();
                if (row.Cells.Count > 0)
                    _preview.CurrentCell = row.Cells[0];
                row.Selected = true;
                return;
            }
        }

        /// <summary>点列标题时先定位首个可见格，再选中整列，供复制标题及保留列选区。</summary>
        /// <param name="columnIndex">列号，从 0 开始。</param>
        private void SelectPreviewColumn(int columnIndex)
        {
            if (columnIndex < 0 || columnIndex >= _preview.Columns.Count || VisiblePreviewRowCount() == 0) return;
            _preview.ClearSelection();
            DataGridViewRow first = null;
            foreach (DataGridViewRow row in _preview.Rows)
            {
                if (!row.Visible) continue;
                if (first == null)
                {
                    first = row;
                    _preview.CurrentCell = first.Cells[columnIndex];
                }
                row.Cells[columnIndex].Selected = true;
            }
        }

        /// <summary>选中全部数据行。没有数据行时不做。</summary>
        private void SelectEntirePreview()
        {
            if (VisiblePreviewRowCount() == 0) return;
            _preview.ClearSelection();
            foreach (DataGridViewRow row in _preview.Rows)
            {
                if (!row.Visible) continue;
                row.Selected = true;
            }
        }

        /// <summary>收集当前预览选区与原始 SQL 快照并发起 AI 钻取明细。</summary>
        private void DrillDownActivePreview()
        {
            QueryTab tab = ActiveTab;
            if (tab == null || tab.IsStructure || string.IsNullOrWhiteSpace(tab.PreviewSql)) return;
            DrillDownContext context = CollectPreviewDrillDownContext(tab);
            if (context == null) return;
            StartDrillDown(context, tab.QueryTarget);
        }

        /// <summary>从当前预览表提取可见列定义、所选可见行的完整整行数据与选区标注。</summary>
        /// <param name="tab">当前普通查询页签。</param>
        /// <returns>钻取上下文；没有可用数据时返回 null。</returns>
        private DrillDownContext CollectPreviewDrillDownContext(QueryTab tab)
        {
            List<DataGridViewColumn> visibleColumns = new List<DataGridViewColumn>();
            Dictionary<int, int> columnOrder = new Dictionary<int, int>();
            for (DataGridViewColumn column = _preview.Columns.GetFirstColumn(DataGridViewElementStates.Visible);
                column != null;
                column = _preview.Columns.GetNextColumn(column, DataGridViewElementStates.Visible, DataGridViewElementStates.None))
            {
                columnOrder[column.Index] = visibleColumns.Count;
                visibleColumns.Add(column);
            }
            if (visibleColumns.Count == 0) return null;

            SortedSet<int> selectedRowIndexes = new SortedSet<int>();
            foreach (DataGridViewCell cell in _preview.SelectedCells)
            {
                if (cell.RowIndex >= 0 && cell.RowIndex < _preview.Rows.Count && _preview.Rows[cell.RowIndex].Visible)
                    selectedRowIndexes.Add(cell.RowIndex);
            }
            if (selectedRowIndexes.Count == 0 && _preview.CurrentCell != null)
            {
                int currentRow = _preview.CurrentCell.RowIndex;
                if (currentRow >= 0 && currentRow < _preview.Rows.Count && _preview.Rows[currentRow].Visible)
                    selectedRowIndexes.Add(currentRow);
            }
            if (selectedRowIndexes.Count == 0) return null;

            List<DrillDownColumn> columns = new List<DrillDownColumn>(visibleColumns.Count);
            foreach (DataGridViewColumn column in visibleColumns)
            {
                ResultColumn definition = column.Tag as ResultColumn;
                columns.Add(new DrillDownColumn
                {
                    Name = definition == null ? (column.HeaderText ?? string.Empty) : (definition.Name ?? string.Empty),
                    Comment = definition != null && definition.CommentMetadataAvailable ? (definition.Comment ?? string.Empty) : string.Empty,
                    DataType = definition == null ? string.Empty : (definition.DataTypeShortName ?? string.Empty)
                });
            }

            List<DrillDownRow> rows = new List<DrillDownRow>();
            Dictionary<int, int> rowMap = new Dictionary<int, int>();
            foreach (int gridRowIndex in selectedRowIndexes)
            {
                if (rows.Count >= AiDrillDownService.MaxRows) break;
                DataGridViewRow gridRow = _preview.Rows[gridRowIndex];
                List<string> values = new List<string>(visibleColumns.Count);
                foreach (DataGridViewColumn column in visibleColumns)
                    values.Add(PreviewCellCopyText(gridRow.Cells[column.Index]));
                int visibleNumber = gridRowIndex >= 0 && gridRowIndex < _previewVisibleNumbers.Length
                    ? _previewVisibleNumbers[gridRowIndex]
                    : gridRowIndex + 1;
                rowMap[gridRowIndex] = rows.Count;
                rows.Add(new DrillDownRow
                {
                    RowLabel = visibleNumber > 0 ? visibleNumber.ToString(CultureInfo.InvariantCulture) : (gridRowIndex + 1).ToString(CultureInfo.InvariantCulture),
                    Values = values
                });
            }

            List<DrillDownSelectedCell> selectedCells = new List<DrillDownSelectedCell>();
            HashSet<int> distinctColumns = new HashSet<int>();
            int totalSelectedCells = 0;
            foreach (DataGridViewCell cell in _preview.SelectedCells)
            {
                int colOrder;
                if (!columnOrder.TryGetValue(cell.ColumnIndex, out colOrder)) continue;
                if (cell.RowIndex < 0 || cell.RowIndex >= _preview.Rows.Count || !_preview.Rows[cell.RowIndex].Visible) continue;
                totalSelectedCells++;
                distinctColumns.Add(colOrder);
                int mappedRow;
                if (!rowMap.TryGetValue(cell.RowIndex, out mappedRow)) continue;
                selectedCells.Add(new DrillDownSelectedCell
                {
                    RowIndex = mappedRow,
                    ColumnIndex = colOrder,
                    ColumnName = columns[colOrder].Name,
                    Value = PreviewCellCopyText(cell)
                });
            }

            DrillDownSelectedCell focused = null;
            if (_preview.CurrentCell != null)
            {
                int currentColOrder;
                int currentMappedRow;
                if (columnOrder.TryGetValue(_preview.CurrentCell.ColumnIndex, out currentColOrder)
                    && rowMap.TryGetValue(_preview.CurrentCell.RowIndex, out currentMappedRow))
                {
                    focused = new DrillDownSelectedCell
                    {
                        RowIndex = currentMappedRow,
                        ColumnIndex = currentColOrder,
                        ColumnName = columns[currentColOrder].Name,
                        Value = PreviewCellCopyText(_preview.CurrentCell)
                    };
                }
            }

            ConnectionProfileSnapshot connection = tab.QueryTarget != null
                ? tab.QueryTarget.Connection
                : _connectionTree.ExecutionConnection();

            return new DrillDownContext
            {
                SourceName = tab.Name,
                SourceSql = tab.PreviewSql,
                ProviderId = connection == null ? string.Empty : (connection.ProviderId ?? string.Empty),
                Columns = columns,
                Rows = rows,
                TotalSelectedRowCount = selectedRowIndexes.Count,
                SelectionMode = AiDrillDownService.DetermineSelectionMode(
                    visibleColumns.Count,
                    totalSelectedCells,
                    distinctColumns.Count),
                SelectedCells = selectedCells,
                FocusedCell = focused
            };
        }

        /// <summary>把选区或整张预览放进剪贴板。带标题时在数据前加上字段名、comment 和类型短名。</summary>
        /// <param name="withHeaders">为 true 时加三行列元数据。Ctrl+Shift+C 走这条。</param>
        /// <remarks>必须在界面线程调用。剪贴板被占用时弹出错误详情。没有数据行时直接返回。</remarks>
        private void CopyPreview(bool withHeaders)
        {
            if (VisiblePreviewRowCount() == 0) return;
            try
            {
                CopyPreviewTable(withHeaders);
            }
            catch (Exception exception)
            {
                ShowError(exception, "复制失败。");
            }
        }

        /// <summary>按当前选区或整张预览组制表符文本和 HTML。带标题时先写三行列元数据。</summary>
        /// <param name="withHeaders">为 true 时在数据前加三行列元数据。</param>
        /// <remarks>
        /// 不改选区。不使用表格自带的剪贴板内容：那份 HTML 没有字符集，Excel 会把中文读成乱码。
        /// 单元格里的换行写成 br，贴进 Excel 时仍留在同一格。
        /// </remarks>
        private void CopyPreviewTable(bool withHeaders)
        {
            List<int> rowIndexes;
            List<int> columnIndexes;
            bool entire;
            CollectCopyAxes(out rowIndexes, out columnIndexes, out entire);
            if (columnIndexes.Count == 0) return;

            StringBuilder text = new StringBuilder();
            StringBuilder html = new StringBuilder();
            html.Append("<table>");
            string[] names = new string[columnIndexes.Count];
            string[] comments = new string[columnIndexes.Count];
            string[] types = new string[columnIndexes.Count];
            for (int index = 0; index < columnIndexes.Count; index++)
            {
                DataGridViewColumn column = _preview.Columns[columnIndexes[index]];
                ResultColumn definition = column.Tag as ResultColumn;
                names[index] = definition == null ? (column.HeaderText ?? string.Empty) : (definition.Name ?? string.Empty);
                comments[index] = FormatPreviewComment(definition);
                types[index] = FormatPreviewTypeName(definition);
            }

            if (withHeaders)
            {
                AppendClipboardRow(text, html, names, true);
                AppendClipboardRow(text, html, comments, false);
                AppendClipboardRow(text, html, types, false);
            }

            string[] values = new string[columnIndexes.Count];
            bool firstDataRow = !withHeaders;
            foreach (int rowIndex in rowIndexes)
            {
                DataGridViewRow row = _preview.Rows[rowIndex];
                for (int index = 0; index < columnIndexes.Count; index++)
                {
                    DataGridViewCell cell = row.Cells[columnIndexes[index]];
                    values[index] = entire || cell.Selected ? PreviewCellCopyText(cell) : string.Empty;
                }

                AppendClipboardRow(text, html, values, firstDataRow);
                firstDataRow = false;
            }

            html.Append("</table>");
            SetPreviewClipboard(text.ToString(), html.ToString());
            _status.Text = entire ? (_previewKeyword.Length > 0 ? "已复制当前预览。" : "已复制全部预览。") : "已复制选区。";
            ShowWorkspaceNotice(entire ? (_previewKeyword.Length > 0 ? "已复制当前预览" : "已复制全部预览") : "已复制选区");
        }

        /// <summary>复制右键那一列的字段名、comment 和 CLR 类型短名。</summary>
        /// <remarks>必须在界面线程调用。剪贴板被占用时弹出错误详情。</remarks>
        private void CopyPreviewTitle()
        {
            if (_previewHeaderColumn < 0 || _previewHeaderColumn >= _preview.Columns.Count) return;
            try
            {
                DataGridViewColumn column = _preview.Columns[_previewHeaderColumn];
                ResultColumn definition = column.Tag as ResultColumn;
                string name = definition == null ? (column.HeaderText ?? string.Empty) : (definition.Name ?? string.Empty);
                string comment = FormatPreviewComment(definition);
                string typeName = FormatPreviewTypeName(definition);
                StringBuilder text = new StringBuilder();
                StringBuilder html = new StringBuilder();
                html.Append("<table>");
                AppendClipboardRow(text, html, new[] { name }, true);
                AppendClipboardRow(text, html, new[] { comment }, false);
                AppendClipboardRow(text, html, new[] { typeName }, false);
                html.Append("</table>");
                SetPreviewClipboard(text.ToString(), html.ToString());
                _status.Text = "已复制标题。";
                ShowWorkspaceNotice("已复制列标题");
            }
            catch (Exception exception)
            {
                ShowError(exception, "复制失败。");
            }
        }

        /// <summary>确定这次复制覆盖哪些行和列。没有选区时覆盖全部数据行，列按从左到右的显示顺序。</summary>
        /// <param name="rowIndexes">要复制的行号，从上到下。</param>
        /// <param name="columnIndexes">要复制的列号，从左到右。</param>
        /// <param name="entire">没有选区、因此复制整张预览时为 true。</param>
        private void CollectCopyAxes(out List<int> rowIndexes, out List<int> columnIndexes, out bool entire)
        {
            entire = _preview.SelectedCells.Count == 0;
            rowIndexes = new List<int>();
            columnIndexes = new List<int>();
            bool[] rowHit = entire ? null : new bool[_preview.Rows.Count];
            bool[] columnHit = entire ? null : new bool[_preview.Columns.Count];
            if (!entire)
            {
                foreach (DataGridViewCell cell in _preview.SelectedCells)
                {
                    if (cell.RowIndex >= 0 && cell.RowIndex < rowHit.Length)
                        rowHit[cell.RowIndex] = true;
                    if (cell.ColumnIndex >= 0 && cell.ColumnIndex < columnHit.Length)
                        columnHit[cell.ColumnIndex] = true;
                }
            }

            if (entire)
            {
                for (int row = 0; row < _preview.Rows.Count; row++)
                {
                    if (_preview.Rows[row].Visible)
                        rowIndexes.Add(row);
                }
            }
            else
            {
                for (int row = 0; row < rowHit.Length; row++)
                {
                    if (rowHit[row] && _preview.Rows[row].Visible)
                        rowIndexes.Add(row);
                }
            }

            for (DataGridViewColumn column = _preview.Columns.GetFirstColumn(DataGridViewElementStates.Visible);
                column != null;
                column = _preview.Columns.GetNextColumn(column, DataGridViewElementStates.Visible, DataGridViewElementStates.None))
            {
                if (entire || columnHit[column.Index])
                    columnIndexes.Add(column.Index);
            }
        }

        /// <summary>读取格子里用户看见的文字。空值是空串。</summary>
        /// <param name="cell">预览表中的格子。</param>
        /// <returns>显示文字。</returns>
        private static string PreviewCellText(DataGridViewCell cell)
        {
            object value = cell.FormattedValue;
            if (value == null || value is DBNull) return string.Empty;
            return Convert.ToString(value) ?? string.Empty;
        }

        /// <summary>读取原始单元格值用于复制，避免预览专用的数字格式改变复制内容。</summary>
        /// <param name="cell">预览表中的格子。</param>
        /// <returns>按当前区域性转换的原始值；空值返回空串。</returns>
        private static string PreviewCellCopyText(DataGridViewCell cell)
        {
            object value = cell.Value;
            if (value == null || value is DBNull) return string.Empty;
            return Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty;
        }

        /// <summary>向制表符文本和 HTML 表各追加一行。</summary>
        /// <param name="text">制表符文本。列之间是制表符，行之间是换行。</param>
        /// <param name="html">HTML 表身，不含 html 标记。</param>
        /// <param name="cells">这一行的各格文字。</param>
        /// <param name="first">为 true 时文本前面不加换行。</param>
        private static void AppendClipboardRow(StringBuilder text, StringBuilder html, string[] cells, bool first)
        {
            if (!first)
                text.Append("\r\n");
            html.Append("<tr>");
            for (int index = 0; index < cells.Length; index++)
            {
                if (index > 0)
                    text.Append('\t');
                string value = cells[index] ?? string.Empty;
                text.Append(EscapeTsv(value));
                html.Append("<td>");
                html.Append(EncodeHtmlCell(value));
                html.Append("</td>");
            }

            html.Append("</tr>");
        }

        /// <summary>把含制表符或换行的格子用引号包起来，供纯文本粘贴。</summary>
        /// <param name="value">格子文字。</param>
        /// <returns>可放进制表符行的文字。</returns>
        private static string EscapeTsv(string value)
        {
            if (value.IndexOfAny(new[] { '\t', '\r', '\n', '"' }) < 0)
                return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>把格子文字转成 HTML 单元格内容。换行变成 br，贴进 Excel 时仍在同一格。</summary>
        /// <param name="value">格子文字。</param>
        /// <returns>已编码的 HTML。</returns>
        private static string EncodeHtmlCell(string value)
        {
            return WebUtility.HtmlEncode(value).Replace("\r\n", "<br>").Replace("\n", "<br>").Replace("\r", "<br>");
        }

        /// <summary>同时放入 Unicode 文本和 UTF-8 的 HTML。Excel 优先用 HTML，才能按列分开并保留类型行。</summary>
        /// <param name="text">制表符文本。给不读 HTML 的程序用。</param>
        /// <param name="htmlFragment">table 片段，不含 CF_HTML 头。</param>
        /// <remarks>
        /// 必须在界面线程调用。剪贴板被占用时由调用方弹出错误详情。
        /// HTML 必须以 UTF-8 字节放入，并写明字符集。按字符串放入时会按系统 ANSI 编码，中文贴进 Excel 就是乱码。
        /// </remarks>
        private static void SetPreviewClipboard(string text, string htmlFragment)
        {
            DataObject data = new DataObject();
            data.SetData(DataFormats.UnicodeText, text);
            byte[] htmlBytes = new UTF8Encoding(false).GetBytes(BuildHtmlClipboard(htmlFragment));
            using (MemoryStream html = new MemoryStream(htmlBytes))
            {
                data.SetData(DataFormats.Html, false, html);
                Clipboard.SetDataObject(data, true);
            }
        }

        /// <summary>按 CF_HTML 拼出剪贴板需要的描述头。偏移按 UTF-8 字节计算。</summary>
        /// <param name="fragment">StartFragment 与 EndFragment 之间的 HTML。</param>
        /// <returns>带描述头的完整 HTML 剪贴板文本。正文声明字符集为 UTF-8。</returns>
        private static string BuildHtmlClipboard(string fragment)
        {
            const string header =
                "Version:0.9\r\nStartHTML:{0:0000000000}\r\nEndHTML:{1:0000000000}\r\nStartFragment:{2:0000000000}\r\nEndFragment:{3:0000000000}\r\n";
            string start = "<html><head><meta http-equiv=\"Content-Type\" content=\"text/html;charset=utf-8\"></head><body>\r\n<!--StartFragment-->";
            string end = "<!--EndFragment-->\r\n</body></html>";
            string prefix = string.Format(header, 0, 0, 0, 0);
            Encoding utf8 = new UTF8Encoding(false);
            int startHtml = utf8.GetByteCount(prefix);
            int startFragment = startHtml + utf8.GetByteCount(start);
            int endFragment = startFragment + utf8.GetByteCount(fragment ?? string.Empty);
            int endHtml = endFragment + utf8.GetByteCount(end);
            prefix = string.Format(header, startHtml, endHtml, startFragment, endFragment);
            return prefix + start + (fragment ?? string.Empty) + end;
        }

        /// <summary>未选中的命中格子铺黄底。选中格子保持系统选中色。</summary>
        private void PaintPreviewMatch(DataGridViewCellPaintingEventArgs e)
        {
            if (_previewKeyword.Length == 0) return;
            if ((e.State & DataGridViewElementStates.Selected) != 0) return;
            if (e.RowIndex < 0 || e.RowIndex >= _preview.Rows.Count) return;
            string text = PreviewCellText(_preview.Rows[e.RowIndex].Cells[e.ColumnIndex]);
            if (!MatchHighlight.Contains(text, _previewKeyword)) return;
            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            Rectangle bounds = e.CellBounds;
            bounds.Inflate(-2, 0);
            TextFormatFlags alignment = e.CellStyle.Alignment == DataGridViewContentAlignment.MiddleRight
                ? TextFormatFlags.Right
                : TextFormatFlags.Left;
            MatchHighlight.DrawText(
                e.Graphics,
                text,
                e.CellStyle.Font ?? _preview.Font,
                bounds,
                e.CellStyle.ForeColor,
                e.CellStyle.BackColor,
                _previewKeyword,
                alignment | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            e.Handled = true;
        }

        /// <summary>在表头右侧画排序三角。升序朝上，降序朝下。</summary>
        private static void DrawSortGlyph(Graphics graphics, Rectangle bounds, SortOrder sort)
        {
            int centerX = bounds.X + bounds.Width / 2;
            int centerY = bounds.Y + bounds.Height / 2;
            Point[] points = sort == SortOrder.Ascending
                ? new[] { new Point(centerX - 4, centerY + 2), new Point(centerX + 4, centerY + 2), new Point(centerX, centerY - 3) }
                : new[] { new Point(centerX - 4, centerY - 2), new Point(centerX + 4, centerY - 2), new Point(centerX, centerY + 3) };
            using (SolidBrush brush = new SolidBrush(SystemColors.GrayText))
                graphics.FillPolygon(brush, points);
        }

        /// <summary>空值最小。同类型用本身的比较，其余按文字比较。</summary>
        private void PreviewSortCompare(object sender, DataGridViewSortCompareEventArgs e)
        {
            e.SortResult = ComparePreviewValues(e.CellValue1, e.CellValue2);
            if (e.SortResult == 0)
                e.SortResult = e.RowIndex1.CompareTo(e.RowIndex2);
            e.Handled = true;
        }

        /// <summary>比较两个预览值。空值排在有值的前面。</summary>
        private static int ComparePreviewValues(object left, object right)
        {
            bool leftEmpty = left == null || left is DBNull;
            bool rightEmpty = right == null || right is DBNull;
            if (leftEmpty || rightEmpty)
                return leftEmpty == rightEmpty ? 0 : (leftEmpty ? -1 : 1);
            if (left.GetType() == right.GetType())
            {
                IComparable comparable = left as IComparable;
                if (comparable != null)
                {
                    try
                    {
                        return comparable.CompareTo(right);
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }

            return string.Compare(Convert.ToString(left), Convert.ToString(right), StringComparison.CurrentCultureIgnoreCase);
        }

        /// <summary>当前看得见的预览行数。</summary>
        private int VisiblePreviewRowCount()
        {
            int count = 0;
            foreach (DataGridViewRow row in _preview.Rows)
            {
                if (row.Visible) count++;
            }

            return count;
        }

        /// <summary>按可见排序复制原始值和列元数据；筛选不改变预览来源的截断标记。</summary>
        /// <param name="source">页签上的原始预览。列定义沿用这份。</param>
        private BufferedQueryResult VisiblePreviewResult(BufferedQueryResult source)
        {
            int columns = source.Columns.Count;
            List<DataGridViewRow> rows = new List<DataGridViewRow>();
            foreach (DataGridViewRow row in _preview.Rows)
            {
                if (row.Visible) rows.Add(row);
            }

            object[,] block = new object[rows.Count, Math.Max(1, columns)];
            for (int row = 0; row < rows.Count; row++)
            {
                for (int column = 0; column < columns && column < rows[row].Cells.Count; column++)
                {
                    object value = rows[row].Cells[column].Value;
                    block[row, column] = value == null ? DBNull.Value : value;
                }
            }

            return new BufferedQueryResult(source.Columns, new[] { block }, rows.Count, source.IsTruncated);
        }

        private void PreviewCellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.ColumnIndex < 0) return;
            if (e.RowIndex >= 0)
            {
                PaintPreviewMatch(e);
                return;
            }

            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            ResultColumn column = _preview.Columns[e.ColumnIndex].Tag as ResultColumn;
            string name = column == null ? _preview.Columns[e.ColumnIndex].HeaderText : column.Name;
            string typeName = FormatPreviewTypeName(column);
            Rectangle bounds = e.CellBounds;
            bounds.Inflate(-ScaleLogical(_preview, 4), -ScaleLogical(_preview, 2));
            SortOrder sort = _preview.Columns[e.ColumnIndex].HeaderCell.SortGlyphDirection;
            int glyphWidth = sort == SortOrder.None ? 0 : 12;
            int gap = ScaleLogical(_preview, 2);
            int nameHeight = (e.CellStyle.Font ?? _preview.Font).Height + gap;
            int commentHeight = _previewFont.Height + gap;
            Rectangle nameBounds = new Rectangle(bounds.X, bounds.Y, Math.Max(0, bounds.Width - glyphWidth), nameHeight);
            Rectangle commentBounds = new Rectangle(bounds.X, bounds.Y + nameHeight, bounds.Width, commentHeight);
            Rectangle typeBounds = new Rectangle(
                bounds.X,
                bounds.Y + nameHeight + commentHeight,
                bounds.Width,
                Math.Max(0, bounds.Height - nameHeight - commentHeight));
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(e.Graphics, name, e.CellStyle.Font, nameBounds, e.CellStyle.ForeColor, flags);
            if (sort != SortOrder.None)
                DrawSortGlyph(e.Graphics, new Rectangle(bounds.Right - glyphWidth, bounds.Y, glyphWidth, nameHeight), sort);
            TextRenderer.DrawText(
                e.Graphics,
                FormatPreviewComment(column),
                _previewFont,
                commentBounds,
                SystemColors.GrayText,
                flags);
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                TextRenderer.DrawText(e.Graphics, typeName, _previewHeaderTypeFont, typeBounds, SystemColors.GrayText, flags);
            }

            e.Handled = true;
        }

        /// <summary>只格式化预览格子的显示文本，不改动缓存值或单元格原值。</summary>
        /// <param name="sender">预览表。</param>
        /// <param name="e">当前单元格的格式化事件参数。</param>
        private void PreviewCellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 || e.Value == null || e.Value is DBNull) return;

            string format = PreviewNumberFormat(e.Value.GetType());
            if (format == null) return;

            IFormattable value = e.Value as IFormattable;
            if (value == null) return;

            e.CellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            e.Value = value.ToString(format, CultureInfo.CurrentCulture);
            e.FormattingApplied = true;
        }

        /// <summary>为 CLR 数值类型选择千分位格式，整数不添加小数位，小数固定两位。</summary>
        /// <param name="type">预览单元格原值的 CLR 类型。</param>
        /// <returns>对应的数字格式；非数值类型返回 null。</returns>
        private static string PreviewNumberFormat(Type type)
        {
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                    return "N0";
                case TypeCode.Decimal:
                case TypeCode.Single:
                case TypeCode.Double:
                    return "N2";
                default:
                    return null;
            }
        }

        private void PreviewRowPostPaint(object sender, DataGridViewRowPostPaintEventArgs e)
        {
            int rowNumberValue = e.RowIndex >= 0 && e.RowIndex < _previewVisibleNumbers.Length
                ? _previewVisibleNumbers[e.RowIndex]
                : e.RowIndex + 1;
            if (rowNumberValue <= 0) return;
            string rowNumber = rowNumberValue.ToString();
            Rectangle bounds = new Rectangle(
                e.RowBounds.Left,
                e.RowBounds.Top,
                _preview.RowHeadersWidth - 6,
                e.RowBounds.Height);
            TextRenderer.DrawText(
                e.Graphics,
                rowNumber,
                _preview.RowHeadersDefaultCellStyle.Font ?? _preview.Font,
                bounds,
                _preview.RowHeadersDefaultCellStyle.ForeColor,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }

    }
}
