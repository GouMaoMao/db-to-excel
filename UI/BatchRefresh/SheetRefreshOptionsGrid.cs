using System;
using System.Drawing;
using System.Windows.Forms;

namespace DB2Sheet.UI.BatchRefresh
{
    /// <summary>支持 Shift 连续勾选、Ctrl+Z 撤销、Escape 取消参数草稿及非法布尔值只读展示的表格；仅在宿主 UI 线程使用。</summary>
    internal sealed class SheetRefreshOptionsGrid : DataGridView
    {
        /// <summary>当前结束编辑由取消触发，不得回写工作簿。</summary>
        internal bool CancellingOptionEdit { get; private set; }

        /// <summary>按住 Shift 左键点击某行时触发，参数为零基行索引。</summary>
        internal event Action<int> ShiftRangeCheckRequested;

        /// <summary>非编辑态按 Ctrl+Z 时触发。</summary>
        internal event Action UndoRequested;

        /// <summary>Shift 左键点击任意任务行时先取消参数草稿并触发连续勾选。</summary>
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && (ModifierKeys & Keys.Shift) != 0)
            {
                HitTestInfo hit = HitTest(e.X, e.Y);
                if (hit.Type == DataGridViewHitTestType.Cell && hit.RowIndex >= 0)
                {
                    CancelOptionEdit();
                    ShiftRangeCheckRequested?.Invoke(hit.RowIndex);
                    return;
                }
            }
            base.OnMouseDown(e);
        }

        /// <summary>编辑态处理 Escape 取消草稿；非编辑态分派 Ctrl+Z 撤销。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (IsCurrentCellInEditMode)
            {
                if ((keyData & Keys.KeyCode) == Keys.Escape && !(CurrentCell is DataGridViewCheckBoxCell))
                {
                    CancelOptionEdit();
                    return true;
                }
                return base.ProcessCmdKey(ref msg, keyData);
            }

            if (keyData == (Keys.Control | Keys.Z))
            {
                UndoRequested?.Invoke();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>同步取消期间暴露标记，供唯一的结束编辑回写入口恢复原值。</summary>
        internal void CancelOptionEdit()
        {
            if (!IsCurrentCellInEditMode || CurrentCell is DataGridViewCheckBoxCell) return;
            CancellingOptionEdit = true;
            try
            {
                CancelEdit();
                EndEdit();
            }
            finally { CancellingOptionEdit = false; }
        }

        /// <summary>对话键路径也取消参数草稿，避免编辑器将 Escape 转交为原生取消而丢失取消标记。</summary>
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if ((keyData & Keys.KeyCode) == Keys.Escape && IsCurrentCellInEditMode
                && !(CurrentCell is DataGridViewCheckBoxCell))
            {
                CancelOptionEdit();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }
    }

    /// <summary>合法值使用原生下拉；旧非法值原样显示为文本，进入编辑时只允许选择是或否。</summary>
    internal sealed class SheetRefreshBooleanCell : DataGridViewComboBoxCell
    {
        /// <summary>使用原生下拉编辑器的轻量子类，在下拉窗口消费 Escape 前取消整个参数草稿。</summary>
        public override Type EditType { get { return typeof(SheetRefreshBooleanEditor); } }

        /// <summary>创建与单元格同底色的平面下拉外观；选项由列统一设置，避免原生克隆单元格时重复追加。</summary>
        public SheetRefreshBooleanCell()
        {
            DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton;
            FlatStyle = FlatStyle.Flat;
        }

        /// <summary>判断值是否为可确认的布尔参数，不修剪或替换历史原文。</summary>
        internal static bool IsValid(object value)
        {
            return Equals(value, "是") || Equals(value, "否");
        }

        /// <summary>未选择任何选项时保留旧值，避免空编辑器的解析错误或自动修正历史非法值。</summary>
        public override object ParseFormattedValue(object formattedValue, DataGridViewCellStyle cellStyle,
            System.ComponentModel.TypeConverter formattedValueTypeConverter,
            System.ComponentModel.TypeConverter valueTypeConverter)
        {
            if (string.IsNullOrEmpty(Convert.ToString(formattedValue))) return Value;
            return base.ParseFormattedValue(formattedValue, cellStyle, formattedValueTypeConverter, valueTypeConverter);
        }

        /// <summary>非法旧值不进入原生选项校验，保留原文且不产生需要吞掉的 DataError。</summary>
        protected override object GetFormattedValue(object value, int rowIndex,
            ref DataGridViewCellStyle cellStyle, System.ComponentModel.TypeConverter valueTypeConverter,
            System.ComponentModel.TypeConverter formattedValueTypeConverter, DataGridViewDataErrorContexts context)
        {
            if (value != null && !IsValid(value)) return Convert.ToString(value);
            return base.GetFormattedValue(value, rowIndex, ref cellStyle, valueTypeConverter,
                formattedValueTypeConverter, context);
        }

        /// <summary>非法原文仅用于展示；原生 DropDownList 编辑器以无选择开始，确认合法选项后才允许回写。</summary>
        public override void InitializeEditingControl(int rowIndex, object initialFormattedValue,
            DataGridViewCellStyle dataGridViewCellStyle)
        {
            bool invalid = !IsValid(Value);
            base.InitializeEditingControl(rowIndex, invalid ? string.Empty : initialFormattedValue, dataGridViewCellStyle);
            ComboBox editor = DataGridView.EditingControl as ComboBox;
            if (editor != null)
            {
                editor.DropDownStyle = ComboBoxStyle.DropDownList;
                if (invalid) editor.SelectedIndex = -1;
            }
        }

        /// <summary>未编辑的非法值按只读文本外观绘制，合法值及编辑状态沿用原生下拉绘制。</summary>
        protected override void Paint(Graphics graphics, Rectangle clipBounds, Rectangle cellBounds,
            int rowIndex, DataGridViewElementStates cellState, object value, object formattedValue,
            string errorText, DataGridViewCellStyle cellStyle, DataGridViewAdvancedBorderStyle advancedBorderStyle,
            DataGridViewPaintParts paintParts)
        {
            if (IsValid(value) || IsInEditMode || value == null)
            {
                base.Paint(graphics, clipBounds, cellBounds, rowIndex, cellState, value, formattedValue,
                    errorText, cellStyle, advancedBorderStyle, paintParts);
                return;
            }
            base.Paint(graphics, clipBounds, cellBounds, rowIndex, cellState, null, null,
                errorText, cellStyle, advancedBorderStyle,
                paintParts & ~(DataGridViewPaintParts.ContentForeground | DataGridViewPaintParts.ContentBackground));
            if ((paintParts & DataGridViewPaintParts.ContentForeground) == 0) return;
            Rectangle textBounds = Rectangle.Inflate(cellBounds, -3, -2);
            textBounds = Rectangle.Intersect(textBounds, clipBounds);
            bool selected = (cellState & DataGridViewElementStates.Selected) != 0;
            TextRenderer.DrawText(graphics, Convert.ToString(value), cellStyle.Font, textBounds,
                selected ? cellStyle.SelectionForeColor : SystemColors.GrayText,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }

    /// <summary>保留原生 DropDownList 的选择交互，仅将 Escape 交给参数草稿取消边界。</summary>
    internal sealed class SheetRefreshBooleanEditor : DataGridViewComboBoxEditingControl
    {
        /// <summary>原生表格通过反射创建编辑器；控件由表格拥有并在 UI 线程释放。</summary>
        public SheetRefreshBooleanEditor() { }

        /// <summary>无论下拉是否展开，Escape 都不提交选中但尚未确认的参数值。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            SheetRefreshOptionsGrid grid = EditingControlDataGridView as SheetRefreshOptionsGrid;
            if ((keyData & Keys.KeyCode) == Keys.Escape && grid != null)
            {
                grid.CancelOptionEdit();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
