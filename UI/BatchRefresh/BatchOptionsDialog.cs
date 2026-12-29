using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.Excel;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.BatchRefresh
{
    /// <summary>收集批量刷新已勾选任务的四个已知参数修改；仅在 UI 线程使用。</summary>
    internal sealed class BatchOptionsDialog : AppForm
    {
        private const int ContentPadding = 16;
        private readonly ComboBox _includeComments;
        private readonly ComboBox _includeDataTypes;
        private readonly TextBox _startCell;
        private readonly ComboBox _clearExtraColumns;
        private readonly TableLayoutPanel _fields;
        private readonly Panel _contentHost;
        private readonly TableLayoutPanel _outerRoot;
        private readonly DialogActionBar _actionBar;

        /// <summary>初始化批量设置参数弹窗。</summary>
        /// <param name="checkedCount">全部已勾选任务数（含筛选隐藏任务）。</param>
        /// <param name="hiddenCheckedCount">其中当前被筛选隐藏的已勾选任务数。</param>
        public BatchOptionsDialog(int checkedCount, int hiddenCheckedCount)
        {
            InitializeWindow(
                AppPresentation.RefreshBatchOptionsDialogTitle,
                440,
                270,
                new Size(380, 240),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;

            string scopeText = hiddenCheckedCount > 0
                ? string.Format("将修改已勾选的 {0} 个任务（含 {1} 个当前筛选隐藏的任务）；保持「不修改」或留空的项目维持原值。",
                    checkedCount, hiddenCheckedCount)
                : string.Format("将修改已勾选的 {0} 个任务；保持「不修改」或留空的项目维持原值。", checkedCount);

            WrapLabel intro = new WrapLabel
            {
                Text = scopeText,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 0, 0, 10)
            };

            _includeComments = CreateBooleanChoice();
            _includeDataTypes = CreateBooleanChoice();
            _startCell = new TextBox
            {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty
            };
            AppPresentation.SetCueBanner(_startCell, AppPresentation.RefreshBatchOptionsStartCellCue);
            _clearExtraColumns = CreateBooleanChoice();

            _fields = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 5,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            _fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int i = 0; i < 5; i++)
                _fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _fields.Controls.Add(intro, 0, 0);
            _fields.SetColumnSpan(intro, 2);
            AddOptionRow(1, SqlSheetHeader.IncludeCommentsKey, _includeComments);
            AddOptionRow(2, SqlSheetHeader.IncludeDataTypesKey, _includeDataTypes);
            AddOptionRow(3, SqlSheetHeader.StartCellKey, new InputFrame(_startCell));
            AddOptionRow(4, SqlSheetHeader.ClearExtraColumnsKey, _clearExtraColumns);

            DialogActionButton fillDefaultsButton = new DialogActionButton(
                AppPresentation.RefreshBatchOptionsFillDefaults,
                DialogResult.None,
                false);
            fillDefaultsButton.Click += (sender, args) => ApplyDefaults();

            DialogActionButton okButton = new DialogActionButton("确定", DialogResult.None, true);
            okButton.Click += OkButtonClick;

            DialogActionButton cancelButton = new DialogActionButton("取消", DialogResult.Cancel, false);

            _actionBar = new DialogActionBar(fillDefaultsButton, okButton, cancelButton);
            _contentHost = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(ContentPadding),
                Margin = Padding.Empty
            };
            _contentHost.Controls.Add(_fields);
            _outerRoot = DialogActionBar.CreateShell(_contentHost, _actionBar);

            Controls.Add(_outerRoot);
            AcceptButton = okButton;
            CancelButton = cancelButton;
            Changes = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        /// <summary>获取用户确认后待覆写的参数键值映射。</summary>
        public IReadOnlyDictionary<string, string> Changes { get; private set; }

        /// <summary>校验并收集弹窗输入；均未修改或起始单元格非法时返回 false。</summary>
        internal static bool TryCollectChanges(
            string commentsChoice,
            string dataTypesChoice,
            string startCellText,
            string clearExtraChoice,
            out Dictionary<string, string> changes,
            out string error)
        {
            changes = new Dictionary<string, string>(StringComparer.Ordinal);
            AddBooleanIfSpecified(changes, SqlSheetHeader.IncludeCommentsKey, commentsChoice);
            AddBooleanIfSpecified(changes, SqlSheetHeader.IncludeDataTypesKey, dataTypesChoice);

            string cell = (startCellText ?? string.Empty).Trim();
            if (cell.Length > 0)
            {
                if (!SqlSheetHeader.TryValidateOptionValue(SqlSheetHeader.StartCellKey, cell, out string normalized, out string cellError))
                {
                    error = cellError;
                    return false;
                }
                changes[SqlSheetHeader.StartCellKey] = normalized;
            }

            AddBooleanIfSpecified(changes, SqlSheetHeader.ClearExtraColumnsKey, clearExtraChoice);
            if (changes.Count == 0)
            {
                error = "请至少选择或填写一项要修改的参数。";
                return false;
            }

            error = string.Empty;
            return true;
        }

        /// <summary>将 4 个参数框预填为当前系统默认值，不自动提交关闭。</summary>
        internal void ApplyDefaults()
        {
            _includeComments.SelectedItem = "否";
            _includeDataTypes.SelectedItem = "否";
            _startCell.Text = "A1";
            _clearExtraColumns.SelectedItem = "是";
        }

        /// <summary>按实际内容测算紧凑高度，不截断提示文字和按钮。</summary>
        protected override void PrepareFirstShow()
        {
            base.PrepareFirstShow();
            AdjustHeightToContent();
        }

        /// <summary>显示环境变化后重新测量内边距、底栏与内容高度。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            AdjustHeightToContent();
        }

        private void AdjustHeightToContent()
        {
            if (_outerRoot == null || _contentHost == null || _actionBar == null || IsDisposed || Disposing) return;
            Padding contentPadding = new Padding(ScaleLogical(this, ContentPadding));
            if (_contentHost.Padding != contentPadding) _contentHost.Padding = contentPadding;
            int actionHeight = DialogActionBar.UpdateBarHeight(_outerRoot, _actionBar, this);
            int desired = _fields.GetPreferredSize(new Size(Math.Max(1, _contentHost.ClientSize.Width - _contentHost.Padding.Horizontal), 0)).Height
                + _contentHost.Padding.Vertical
                + 1
                + actionHeight
                + SizeFromClientSize(Size.Empty).Height;
            Height = Math.Min(DisplayWorkingArea.Height - 16, Math.Max(MinimumSize.Height, Math.Max(Height, desired)));
        }

        private static ComboBox CreateBooleanChoice()
        {
            ComboBox combo = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Margin = Padding.Empty
            };
            combo.Items.AddRange(new object[] { AppPresentation.RefreshBatchOptionsUnchanged, "是", "否" });
            combo.SelectedIndex = 0;
            return combo;
        }

        private void AddOptionRow(int rowIndex, string labelText, Control input)
        {
            Label label = new Label
            {
                Text = labelText + "：",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 8, 6)
            };
            Panel host = new Panel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 3, 0, 3),
                Padding = Padding.Empty
            };
            host.Controls.Add(input);
            _fields.Controls.Add(label, 0, rowIndex);
            _fields.Controls.Add(host, 1, rowIndex);
        }

        private static void AddBooleanIfSpecified(IDictionary<string, string> target, string key, string choice)
        {
            if (choice == "是" || choice == "否")
                target[key] = choice;
        }

        private void OkButtonClick(object sender, EventArgs e)
        {
            if (!TryCollectChanges(
                Convert.ToString(_includeComments.SelectedItem),
                Convert.ToString(_includeDataTypes.SelectedItem),
                _startCell.Text,
                Convert.ToString(_clearExtraColumns.SelectedItem),
                out Dictionary<string, string> changes,
                out string error))
            {
                MessageDialog.Warn(this, error, AppPresentation.RefreshBatchOptionsDialogTitle);
                if (!string.IsNullOrWhiteSpace(_startCell.Text)
                    && !SqlSheetHeader.TryValidateOptionValue(SqlSheetHeader.StartCellKey, _startCell.Text, out _, out _))
                {
                    _startCell.Focus();
                    _startCell.SelectAll();
                }
                return;
            }

            Changes = changes;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
