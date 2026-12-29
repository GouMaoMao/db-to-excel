using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>只读表格的统一样式：窗体同色底、灰色行线及系统可读选中态。</summary>
    /// <remarks>
    /// 用于连接管理和本地数据列表，不用 DataGridView 的默认外观。
    /// 表格不自带外框，由卡片或独立调用方的 LightBorder 提供，避免重复描边。返回的控件由调用方加入窗体，
    /// 随窗体一起释放；创建和调整均须在界面线程进行。
    /// </remarks>
    internal static class SimpleTable
    {
        private static Color HeaderBack => AppPresentation.WorkspaceBackColor;
        private static Color HeaderLineColor => AppPresentation.SoftBorderColor;
        private static Color LineColor => AppPresentation.SubtleDividerColor;
        private static Color SelectionBack => AppPresentation.SelectionBackColor;
        private static Color SelectionText => SystemInformation.HighContrast
            ? SystemColors.HighlightText : SystemColors.WindowText;

        /// <summary>创建带统一外观的空表，供调用方添加原始类型数据和配置交互。</summary>
        /// <returns>只读、单元格多选的表格；点行号可选整行，默认不折行、不自动测量行高。</returns>
        /// <remarks>必须在 UI 线程调用；控件及其子资源由接收它的窗体负责释放。</remarks>
        public static DataGridView Create()
        {
            DataGridView grid = new StyledTable
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AutoGenerateColumns = false,
                RowHeadersVisible = false,
                MultiSelect = true,
                SelectionMode = DataGridViewSelectionMode.RowHeaderSelect,
                BorderStyle = BorderStyle.None,
                BackgroundColor = AppPresentation.WorkspaceBackColor,
                GridColor = LineColor,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                RowHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single,
                EnableHeadersVisualStyles = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
                ShowCellToolTips = false
            };
            grid.ColumnHeadersDefaultCellStyle.BackColor = HeaderBack;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.WindowText;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = HeaderBack;
            grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = SystemColors.WindowText;
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 0, 8, 0);
            grid.RowHeadersDefaultCellStyle.BackColor = HeaderBack;
            grid.RowHeadersDefaultCellStyle.ForeColor = SystemColors.WindowText;
            grid.RowHeadersDefaultCellStyle.SelectionBackColor = HeaderBack;
            grid.RowHeadersDefaultCellStyle.SelectionForeColor = SystemColors.WindowText;
            grid.DefaultCellStyle.BackColor = AppPresentation.WorkspaceBackColor;
            grid.DefaultCellStyle.ForeColor = SystemColors.WindowText;
            grid.DefaultCellStyle.SelectionBackColor = SelectionBack;
            grid.DefaultCellStyle.SelectionForeColor = SelectionText;
            grid.DefaultCellStyle.Padding = new Padding(8, 0, 8, 0);
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
            return grid;
        }

        /// <summary>保留原生表头文字与交互，仅统一字体、高度、柔和悬停行及贯穿空白区域的底线。</summary>
        /// <remarks>仅在 UI 线程使用；粗体字体由本控件创建，在替换或控件释放时释放。</remarks>
        private sealed class StyledTable : DataGridView
        {
            private Font _headerFont;
            private int _hoverRow = -1;

            /// <summary>建立首个字体资源，后续继承宿主字体时重新测量。</summary>
            public StyledTable()
            {
                UpdateHeaderMetrics();
            }

            /// <summary>字体改变后让表头采用相同字体族和字号的粗体。</summary>
            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                UpdateHeaderMetrics();
            }

            /// <summary>句柄建立后使用实际设备 DPI，而不是设计时的默认尺度。</summary>
            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                UpdateHeaderMetrics();
            }

            /// <summary>父容器完成 DPI 调整后重新计算表头下限和文字留白。</summary>
            protected override void OnDpiChangedAfterParent(EventArgs e)
            {
                base.OnDpiChangedAfterParent(e);
                UpdateHeaderMetrics();
            }

            /// <summary>鼠标移动时仅更新变更行的轻量悬停底色，不影响选中状态。</summary>
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (SystemInformation.HighContrast || SelectionMode != DataGridViewSelectionMode.FullRowSelect) return;
                HitTestInfo hit = HitTest(e.X, e.Y);
                int next = hit.Type == DataGridViewHitTestType.Cell ? hit.RowIndex : -1;
                SetHoverRow(next);
            }

            /// <summary>鼠标离开表格时清除行悬停反馈。</summary>
            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                SetHoverRow(-1);
            }

            /// <summary>整行悬停时绘制柔和强调灰，不覆盖选中行颜色。</summary>
            protected override void OnRowPrePaint(DataGridViewRowPrePaintEventArgs e)
            {
                if (!SystemInformation.HighContrast
                    && SelectionMode == DataGridViewSelectionMode.FullRowSelect
                    && e.RowIndex >= 0
                    && e.RowIndex < Rows.Count)
                {
                    DataGridViewRow row = Rows[e.RowIndex];
                    if (!row.Selected)
                    {
                        Color target = e.RowIndex == _hoverRow
                            ? AppPresentation.WorkspaceAccentColor
                            : AppPresentation.WorkspaceBackColor;
                        if (row.DefaultCellStyle.BackColor != target)
                            row.DefaultCellStyle.BackColor = target;
                    }
                }
                base.OnRowPrePaint(e);
            }

            private void SetHoverRow(int next)
            {
                if (_hoverRow == next) return;
                int previous = _hoverRow;
                _hoverRow = next;
                if (previous >= 0 && previous < Rows.Count) InvalidateRow(previous);
                if (next >= 0 && next < Rows.Count) InvalidateRow(next);
            }

            /// <summary>按最终字体、内边距与有效 DPI 确定表头高度与行高下限，避免固定高度裁字。</summary>
            private void UpdateHeaderMetrics()
            {
                Font previous = _headerFont;
                _headerFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
                ColumnHeadersDefaultCellStyle.Font = _headerFont;
                if (previous != null) previous.Dispose();
                int textHeight = TextRenderer.MeasureText("Ag", _headerFont).Height;
                int height = Math.Max((int)Math.Ceiling(34D * DeviceDpi / 96D),
                    textHeight + ColumnHeadersDefaultCellStyle.Padding.Vertical
                    + (int)Math.Ceiling(10D * DeviceDpi / 96D) + 1);
                if (ColumnHeadersHeight != height) ColumnHeadersHeight = height;
                int minRowHeight = Math.Max((int)Math.Ceiling(36D * DeviceDpi / 96D),
                    TextRenderer.MeasureText("Ag", Font).Height + (int)Math.Ceiling(14D * DeviceDpi / 96D));
                if (SelectionMode == DataGridViewSelectionMode.FullRowSelect && RowTemplate.MinimumHeight < minRowHeight)
                    RowTemplate.MinimumHeight = minRowHeight;
                Invalidate();
            }

            /// <summary>在原生内容之后补一条柔和灰色单线，空表和横向滚动时也贯穿客户区。</summary>
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (!ColumnHeadersVisible || ClientSize.Width == 0) return;
                using (Pen pen = new Pen(HeaderLineColor))
                    e.Graphics.DrawLine(pen, 0, ColumnHeadersHeight - 1,
                        ClientSize.Width - 1, ColumnHeadersHeight - 1);
            }

            /// <summary>先释放原生控件，再释放不再被绘制使用的自有字体。</summary>
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing && _headerFont != null)
                {
                    _headerFont.Dispose();
                    _headerFont = null;
                }
            }
        }

        /// <summary>按数据创建只读、不可排序、整行单选的明细表格。</summary>
        /// <param name="data">列、权重和行。</param>
        /// <returns>已填好数据的表格；列宽按权重铺满，长文字在单元格内折行。</returns>
        /// <remarks>必须在 UI 线程调用；控件所有权与空表创建入口相同。</remarks>
        public static DataGridView Create(MessageTable data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            string[] columns = data.Columns ?? new string[0];
            DataGridView grid = Create();
            grid.AllowUserToResizeColumns = false;
            grid.MultiSelect = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            grid.DefaultCellStyle.Padding = new Padding(8, 7, 8, 7);
            grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            grid.RowTemplate.MinimumHeight = 36;

            for (int index = 0; index < columns.Length; index++)
            {
                DataGridViewTextBoxColumn column = new DataGridViewTextBoxColumn
                {
                    HeaderText = columns[index],
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                    FillWeight = data.Weights != null && index < data.Weights.Length ? data.Weights[index] : 100F
                };
                grid.Columns.Add(column);
            }

            foreach (MessageTableRow row in data.Rows)
            {
                int rowIndex = grid.Rows.Add((object[])row.Cells);
                if (row.ForeColor.IsEmpty) continue;
                DataGridViewCell cell = grid.Rows[rowIndex].Cells[0];
                cell.Style.ForeColor = row.ForeColor;
                cell.Style.SelectionForeColor = SystemInformation.HighContrast ? SelectionText : row.ForeColor;
            }

            grid.ClearSelection();
            return grid;
        }
    }
}
