using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Windows.Forms.VisualStyles;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>管理连接参数、完整检测快照和用户启用意向，仅提交已检测通过的勾选型号。</summary>
    /// <remarks>页面由宿主在 UI 线程拥有；网络操作使用可取消进度，退出前禁止切页和关闭。共享型号图像仅借用，不释放。</remarks>
    public sealed class AiModelSettingsPage : SettingsPage
    {
        private const string KeyMask = "••••••••";
        private readonly AiAssistant _assistant;
        private readonly IOperationRunner _operationRunner;
        private readonly ToolTip _tips = new ToolTip();
        private readonly ContextMenuStrip _listMenu = new ContextMenuStrip();
        private readonly AddItemListBox _list = new AddItemListBox(null);
        private readonly TextBox _name = new TextBox();
        private readonly ComboBox _protocol = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox _endpoint = new TextBox();
        private readonly TextBox _key = new TextBox { UseSystemPasswordChar = true };
        private readonly WrapLabel _status = new WrapLabel { ForeColor = SystemColors.GrayText, Margin = new Padding(0, 6, 0, 0) };
        private readonly Label _counts = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };
        private readonly LinkLabel _failureCount = new LinkLabel { AutoSize = true, ForeColor = SystemColors.GrayText, LinkBehavior = LinkBehavior.AlwaysUnderline };
        private readonly WrapLabel _empty = new WrapLabel { Dock = DockStyle.Top, ForeColor = SystemColors.GrayText };
        private readonly DataGridView _models = new DataGridView();
        private readonly FlowLayoutPanel _steps = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 0, 0, 12) };
        private readonly List<Label> _stepLabels = new List<Label>();
        private Font _stepBold;
        private readonly Button _addButton;
        private readonly Button _saveButton;
        private readonly Button _testButton;
        private List<AiModelCheckResult> _results = new List<AiModelCheckResult>();
        private HashSet<string> _selection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, Exception> _failures = new Dictionary<string, Exception>();
        private string _baseline;
        private string _loadedId;
        private string _loadedKey;
        private string _testedFingerprint;
        private string _listTip;
        private bool _binding;
        private bool _busy;
        private bool _keyDirty;
        private bool _hasDetectionAttempt;
        private bool _rowsValid;

        /// <summary>创建可拖动的配置列表与详情外框；新增按钮在左侧单列内铺满，内容只纵向滚动，底部状态和动作固定在详情内。</summary>
        /// <param name="assistant">借用的模型业务服务，不由页面释放。</param>
        /// <param name="operationRunner">提供真实 HTTP 取消能力的进度运行器。</param>
        /// <param name="settings">宿主设置；本页不保存窗口尺寸。</param>
        public AiModelSettingsPage(AiAssistant assistant, IOperationRunner operationRunner, ISettingsStore settings)
        {
            _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            ClearInvalidChoice(settings);
            _stepBold = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            _addButton = ButtonOf(AppPresentation.AiModelAddText, AppPresentation.AiModelAddTip, true);
            _saveButton = ButtonOf(AppPresentation.SettingsSaveText, AppPresentation.AiModelSaveTip, true);
            _testButton = ButtonOf(AppPresentation.AiModelTestText, AppPresentation.AiModelTestTip, false);
            _addButton.Click += (sender, args) => { if (CanReplaceDraft()) LoadProfile(null); };
            _saveButton.Click += (sender, args) => SaveSelected();
            _testButton.Click += TestButtonClick;
            _failureCount.LinkClicked += (sender, args) => { if (!_busy && SnapshotMatches()) ShowFailureDetails(); };
            _tips.SetToolTip(_failureCount, AppPresentation.AiModelDetailsTip);

            _list.BorderStyle = BorderStyle.None;
            _list.Margin = Padding.Empty;
            _list.BackColor = AppPresentation.WorkspaceBackColor;
            _list.SelectableItem = item => item is AiModelProfile;
            _list.Tag = "SettingsDedicatedTip";
            _list.EntryDraw += ListDrawItem;
            _list.SelectedIndexChanged += ListSelectedIndexChanged;
            _list.MouseMove += (sender, args) =>
            {
                int index = _list.IndexFromPoint(args.Location);
                string tip = index < 0 ? string.Empty : ((AiModelProfile)_list.Items[index]).DisplayName + "\r\n" + AppPresentation.AiModelGroupTip;
                if (tip == _listTip) return;
                _listTip = tip;
                _tips.SetToolTip(_list, tip);
            };
            _list.MouseLeave += (sender, args) => { _listTip = null; _tips.SetToolTip(_list, string.Empty); };
            _list.MouseUp += (sender, args) =>
            {
                if (_busy || args.Button != MouseButtons.Right) return;
                int index = _list.IndexFromPoint(args.Location);
                if (index < 0) return;
                _list.SelectedIndex = index;
                if (_list.SelectedItem is AiModelProfile item && item.Id == _loadedId) _listMenu.Show(_list, args.Location);
            };
            _listMenu.Items.Add(new ToolStripMenuItem(AppPresentation.AiModelDeleteText, null, (sender, args) => DeleteSelected()) { ToolTipText = AppPresentation.AiModelDeleteTip });

            _protocol.Items.AddRange(new object[] { AiProtocol.OpenAiCompatible, AiProtocol.Claude, AiProtocol.Gemini });
            _protocol.Format += (sender, args) => { if (args.ListItem is AiProtocol protocol) args.Value = AiProtocolNames.DisplayName(protocol); };
            _name.TextChanged += (sender, args) => RefreshState();
            _endpoint.TextChanged += (sender, args) => RefreshState();
            _protocol.SelectedIndexChanged += (sender, args) => RefreshState();
            _key.TextChanged += (sender, args) => { if (!_binding) { _keyDirty = true; RefreshState(); } };
            _key.Enter += (sender, args) => SelectMask();
            _key.MouseUp += (sender, args) => SelectMask();
            AppPresentation.SetCueBanner(_name, AppPresentation.AiModelNameCue);
            AppPresentation.SetCueBanner(_endpoint, AppPresentation.AiModelEndpointCue);
            AppPresentation.SetCueBanner(_key, AppPresentation.AiModelKeyCue);

            for (int index = 0; index < AppPresentation.AiModelStepTitles.Length; index++)
            {
                if (index > 0) _steps.Controls.Add(new Label { Text = AppPresentation.AiModelStepArrow, AutoSize = true, Margin = new Padding(0, 0, 6, 4) });
                Label label = new Label { Text = (index + 1) + " " + AppPresentation.AiModelStepTitles[index], AutoSize = true, Margin = new Padding(0, 0, 6, 4) };
                _stepLabels.Add(label);
                _steps.Controls.Add(label);
            }
            TableLayoutPanel fields = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, Margin = Padding.Empty };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            int row = AddField(fields, 0, AppPresentation.AiModelNameLabel, _name, AppPresentation.AiModelNameNote);
            row = AddField(fields, row, AppPresentation.AiModelProtocolLabel, _protocol, AppPresentation.AiModelProtocolNote);
            row = AddField(fields, row, AppPresentation.AiModelEndpointLabel, _endpoint, AppPresentation.AiModelEndpointNote);
            AddField(fields, row, AppPresentation.AiModelKeyLabel, _key, AppPresentation.AiModelKeyNote);
            ConfigureModelGrid();
            FlowLayoutPanel modelActions = CreateToolbar(_counts, _failureCount);
            Panel modelArea = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            modelArea.Controls.Add(_models);
            modelArea.Controls.Add(_empty);
            TableLayoutPanel content = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100));
            content.Dock = DockStyle.Top;
            Control fieldsSection = CreateInnerSection(AppPresentation.SettingsAiModelParametersCardTitle, fields, true);
            TableLayoutPanel modelContent = CreateRootTable(new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.Percent, 100));
            modelContent.Controls.Add(modelActions, 0, 0);
            modelContent.Controls.Add(modelArea, 0, 1);
            Control modelSection = CreateInnerSection(AppPresentation.SettingsAiModelModelsCardTitle, modelContent, false);
            Panel divider = new Panel
            {
                Dock = DockStyle.Top,
                Height = 1,
                BackColor = AppPresentation.SubtleDividerColor,
                Margin = new Padding(0, AppPresentation.SettingsCardGap, 0, AppPresentation.SettingsCardGap)
            };
            content.Controls.Add(_steps, 0, 0);
            content.Controls.Add(fieldsSection, 0, 1);
            content.Controls.Add(divider, 0, 2);
            content.Controls.Add(modelSection, 0, 3);
            Panel scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            scroll.Controls.Add(content);
            Action fitContent = () =>
            {
                if (IsDisposed || Disposing) return;
                int width = Math.Max(1, scroll.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
                content.Width = width;
                content.Height = Math.Max(scroll.ClientSize.Height, _steps.GetPreferredSize(new Size(width, 0)).Height + _steps.Margin.Vertical
                    + fieldsSection.GetPreferredSize(new Size(width, 0)).Height + fieldsSection.Margin.Vertical
                    + divider.Height + divider.Margin.Vertical
                    + modelActions.GetPreferredSize(new Size(width, 0)).Height + 170);
            };
            scroll.SizeChanged += (sender, args) => fitContent();
            fields.SizeChanged += (sender, args) => fitContent();
            _steps.SizeChanged += (sender, args) => fitContent();
            TableLayoutPanel details = CreateRootTable(new RowStyle(SizeType.Percent, 100), new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.AutoSize));
            details.Controls.Add(scroll, 0, 0);
            details.Controls.Add(_status, 0, 1);
            details.Controls.Add(CreatePageActions(null, _testButton, _saveButton), 0, 2);
            TableLayoutPanel left = CreateRootTable(new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.Percent, 100));
            _addButton.Dock = DockStyle.Fill;
            _addButton.Margin = new Padding(0, 0, 0, 12);
            left.Controls.Add(_addButton, 0, 0);
            left.Controls.Add(_list, 0, 1);
            SplitContainer split = new AiSettingsSplit(this, FixedPanel.Panel1,
                width => Math.Min(180 * DeviceDpi / 96, width * 180 / 520),
                () => 340 * DeviceDpi / 96,
                width => width * 27 / 100);
            split.Panel1.Controls.Add(CreateCard(AppPresentation.SettingsAiModelListCardTitle, left));
            split.Panel2.Controls.Add(CreateCard(AppPresentation.SettingsAiModelDetailsCardTitle, details));
            Controls.Add(split);
            Reload(null);
        }

        /// <summary>在旧配置重测取得资格之前清除失效记忆，避免先设置后聊天时复活升级前的选择。</summary>
        /// <remarks>仅失效记忆会写回设置；有效的其他配置选择保持不变，保存检测结果不选择聊天型号。</remarks>
        private void ClearInvalidChoice(ISettingsStore settings)
        {
            string stored = settings.Get(CoreSettings.AiModelChoice) ?? string.Empty;
            if (stored.Length == 0) return;
            int bar = stored.IndexOf('|');
            bool valid = bar > 0 && _assistant.Models.GetAll().Any(profile => string.Equals(profile.Id, stored.Substring(0, bar), StringComparison.OrdinalIgnoreCase)
                && AiModelCatalog.Ids(profile).Any(id => string.Equals(id, stored.Substring(bar + 1), StringComparison.OrdinalIgnoreCase)));
            if (!valid) settings.Set(CoreSettings.AiModelChoice, string.Empty);
        }

        /// <summary>比较参数、勾选意向与完整检测快照；加载密钥掩码不产生草稿。</summary>
        public override bool HasChanges => _baseline != null && !string.Equals(_baseline, DraftValue(), StringComparison.Ordinal);
        /// <summary>读取和探测期间均禁止宿主导航与关闭。</summary>
        public override bool IsBusy => _busy;
        /// <summary>Enter 只触发保存，不触发计费检测。</summary>
        public override Button DefaultButton => _saveButton;

        /// <summary>继承字体改变后同步步骤强调字体，先替换所有引用再释放旧字体。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_stepBold == null || IsDisposed || Disposing) return;
            Font previous = _stepBold;
            _stepBold = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            foreach (Label label in _stepLabels)
                label.Font = ReferenceEquals(label.Font, previous) ? _stepBold : Font;
            previous.Dispose();
        }

        /// <summary>释放页面自有字体、提示和菜单；宿主必须先等待异步操作退出。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            _stepBold.Dispose();
            _tips.Dispose();
            _listMenu.Dispose();
            _testedFingerprint = null;
        }

        /// <summary>建立原生勾选表格；只有当前快照通过项可编辑，完整型号和原因保留于悬浮说明。</summary>
        private void ConfigureModelGrid()
        {
            _models.Dock = DockStyle.Fill;
            _models.BorderStyle = BorderStyle.None;
            _models.BackgroundColor = AppPresentation.WorkspaceBackColor;
            _models.GridColor = AppPresentation.SubtleDividerColor;
            _models.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            _models.EnableHeadersVisualStyles = false;
            _models.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            _models.ColumnHeadersDefaultCellStyle.BackColor = AppPresentation.WorkspaceBackColor;
            _models.ColumnHeadersDefaultCellStyle.SelectionBackColor = AppPresentation.WorkspaceBackColor;
            _models.ColumnHeadersDefaultCellStyle.ForeColor = SystemColors.ControlText;
            _models.ColumnHeadersDefaultCellStyle.SelectionForeColor = SystemColors.ControlText;
            _models.DefaultCellStyle.BackColor = AppPresentation.WorkspaceBackColor;
            _models.DefaultCellStyle.SelectionBackColor = AppPresentation.SelectionBackColor;
            _models.DefaultCellStyle.SelectionForeColor = SystemInformation.HighContrast
                ? SystemColors.HighlightText : SystemColors.ControlText;
            _models.DefaultCellStyle.Padding = new Padding(6, 5, 6, 5);
            _models.RowTemplate.MinimumHeight = 30;
            _models.RowHeadersVisible = false;
            _models.AllowUserToAddRows = _models.AllowUserToDeleteRows = _models.AllowUserToResizeRows = false;
            _models.AutoGenerateColumns = false;
            _models.MultiSelect = false;
            _models.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _models.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _models.ScrollBars = ScrollBars.Both;
            _models.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            _models.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            _models.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = AppPresentation.AiModelEnabledHeader, Width = 44, AutoSizeMode = DataGridViewAutoSizeColumnMode.None });
            _models.Columns[0].HeaderCell.ToolTipText = AppPresentation.AiModelHeaderCheckTip;
            _models.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppPresentation.AiModelIdHeader, ReadOnly = true, FillWeight = 75 });
            _models.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = AppPresentation.AiModelStatusHeader, ReadOnly = true, FillWeight = 25 });
            _models.FontChanged += (sender, args) => MeasureModelColumns();
            _models.HandleCreated += (sender, args) => MeasureModelColumns();
            _models.DpiChangedAfterParent += (sender, args) => MeasureModelColumns();
            MeasureModelColumns();
            foreach (DataGridViewColumn column in _models.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
            _models.CellPainting += (sender, args) => { if (args.RowIndex == -1 && args.ColumnIndex == 0) PaintHeaderCheck(args); };
            _models.ColumnHeaderMouseClick += (sender, args) =>
            {
                if (args.ColumnIndex == 0 && args.Button == MouseButtons.Left && !_busy)
                    BeginInvoke(new Action(() => { if (!IsDisposed && !Disposing) ToggleSelection(); }));
            };
            _models.KeyDown += (sender, args) =>
            {
                if (args.Control && args.KeyCode == Keys.Space)
                {
                    ToggleSelection();
                    args.Handled = args.SuppressKeyPress = true;
                }
            };
            _models.CurrentCellDirtyStateChanged += (sender, args) => { if (_models.IsCurrentCellDirty) _models.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            _models.CellValueChanged += (sender, args) =>
            {
                if (_binding || args.RowIndex < 0 || args.ColumnIndex != 0) return;
                AiModelCheckResult result = (AiModelCheckResult)_models.Rows[args.RowIndex].Tag;
                if (Convert.ToBoolean(_models.Rows[args.RowIndex].Cells[0].Value)) _selection.Add(result.ModelId);
                else _selection.Remove(result.ModelId);
                RefreshState();
            };
            _models.Tag = "SettingsDedicatedTip";
            _tips.SetToolTip(_models, AppPresentation.AiModelGridTip);
        }

        /// <summary>勾选列容纳系统主题字形，文字表头保留单行首选宽度；不足时允许表格横向滚动。</summary>
        private void MeasureModelColumns()
        {
            if (_models.Columns.Count < 3 || _models.IsDisposed || _models.Disposing) return;
            using (Graphics graphics = _models.CreateGraphics())
            {
                Size glyph = CheckBoxRenderer.GetGlyphSize(graphics, CheckBoxState.UncheckedNormal);
                int padding = (int)Math.Ceiling(16 * _models.DeviceDpi / 96D);
                _models.Columns[0].MinimumWidth = Math.Max((int)Math.Ceiling(44 * _models.DeviceDpi / 96D), glyph.Width + padding);
                _models.Columns[0].Width = _models.Columns[0].MinimumWidth;
                for (int index = 1; index < _models.Columns.Count; index++)
                    _models.Columns[index].MinimumWidth = TextRenderer.MeasureText(graphics, _models.Columns[index].HeaderText, _models.Font).Width + padding;
            }
        }

        /// <summary>只投影非失败行，完整快照不变；失效时禁止勾选，空状态解释当前检测资格。</summary>
        private void RefreshRows()
        {
            bool oldBinding = _binding;
            _binding = true;
            _models.Rows.Clear();
            bool valid = SnapshotMatches();
            _rowsValid = valid;
            foreach (AiModelCheckResult result in _results)
            {
                if (result.Status == "failed") continue;
                bool passed = valid && result.Status == "passed";
                int index = _models.Rows.Add(passed && _selection.Contains(result.ModelId), result.ModelId,
                    AppPresentation.AiModelCheckStatus(valid ? result.Status : "untested"));
                DataGridViewRow row = _models.Rows[index];
                row.Tag = result;
                row.Cells[0].ReadOnly = !passed;
                row.DefaultCellStyle.ForeColor = passed ? SystemColors.ControlText : SystemColors.GrayText;
                foreach (DataGridViewCell cell in row.Cells) cell.ToolTipText = result.ModelId + "\r\n" + (valid ? result.Reason : AppPresentation.AiModelInvalidatedHint);
            }
            _empty.Text = valid && _results.Any(item => item.Status == "failed") ? AppPresentation.AiModelAllFailedHint : string.Empty;
            _empty.Visible = _models.Rows.Count == 0 && _empty.Text.Length > 0;
            _models.Visible = _models.Rows.Count > 0;
            _binding = oldBinding;
        }

        /// <summary>同步计数、步骤与动作；连接指纹变化不丢选择意向，但立即撤销旧检测资格。</summary>
        private void RefreshState()
        {
            if (_binding) return;
            bool valid = SnapshotMatches();
            int available = valid ? _results.Count(item => item.Status == "passed") : 0;
            int selected = valid ? _results.Count(item => item.Status == "passed" && _selection.Contains(item.ModelId)) : 0;
            _counts.Text = string.Format(AppPresentation.AiModelCountFormat, selected, available);
            bool parameters = !string.IsNullOrWhiteSpace(_name.Text) && !string.IsNullOrWhiteSpace(_endpoint.Text)
                && ((!_keyDirty && !string.IsNullOrEmpty(_loadedKey)) || (_keyDirty && !string.IsNullOrWhiteSpace(_key.Text)));
            int step = !parameters ? 0 : !valid || available == 0 ? 1 : selected == 0 ? 2 : 3;
            for (int index = 0; index < _stepLabels.Count; index++)
            {
                _stepLabels[index].Font = index == step ? _stepBold : Font;
                _stepLabels[index].ForeColor = index == step
                    ? (SystemInformation.HighContrast ? SystemColors.Highlight : AppPresentation.PrimaryBackColor)
                    : index < step ? SystemColors.ControlText : SystemColors.GrayText;
            }
            _saveButton.Enabled = !_busy && parameters && valid && selected > 0;
            int failed = valid ? _results.Count(item => item.Status == "failed") : 0;
            string number = failed.ToString("N0");
            _failureCount.Text = AppPresentation.AiModelFailureCountPrefix + number;
            _failureCount.Links.Clear();
            if (failed > 0) _failureCount.Links.Add(AppPresentation.AiModelFailureCountPrefix.Length, number.Length);
            _failureCount.Visible = valid;
            _failureCount.TabStop = valid && failed > 0 && !_busy;
            _failureCount.Enabled = !_busy;
            _failureCount.LinkColor = AppPresentation.LinkColor;
            _failureCount.ActiveLinkColor = SystemInformation.HighContrast ? SystemColors.HotTrack : AppPresentation.PrimaryHoverBackColor;
            _models.InvalidateCell(0, -1);
            if (!_busy)
            {
                if (!valid) _status.Text = _loadedId == null && !_hasDetectionAttempt ? AppPresentation.AiModelNewHint : AppPresentation.AiModelRetestHint;
                else _status.Text = selected == 0 ? AppPresentation.AiModelChooseHint : string.Empty;
            }
            // 仅资格发生变化时更新行，避免每次勾选重建原生表格丢失键盘焦点。
            if (_rowsValid != valid) RefreshRows();
        }

        /// <summary>只对当前有效通过集合执行全选或清空，失败项永远不能启用。</summary>
        private void SetAll(bool check)
        {
            if (_busy || !SnapshotMatches() || !_results.Any(item => item.Status == "passed")) return;
            _models.EndEdit();
            _binding = true;
            try
            {
                _selection.Clear();
                if (check) foreach (AiModelCheckResult result in _results.Where(item => item.Status == "passed")) _selection.Add(result.ModelId);
                foreach (DataGridViewRow row in _models.Rows)
                    row.Cells[0].Value = ((AiModelCheckResult)row.Tag).Status == "passed" && check;
            }
            finally { _binding = false; }
            _models.RefreshEdit();
            RefreshState();
        }

        /// <summary>提交当前编辑后按通过集合切换，不把行高亮当作启用集合。</summary>
        private void ToggleSelection()
        {
            if (_busy || _models.IsDisposed) return;
            _models.EndEdit();
            SetAll(HeaderSelectionState() != CheckState.Checked);
        }

        /// <summary>只统计当前有效通过项，返回表头的未选、半选或全选状态。</summary>
        private CheckState HeaderSelectionState()
        {
            if (!SnapshotMatches()) return CheckState.Unchecked;
            int available = _results.Count(item => item.Status == "passed");
            int selected = _results.Count(item => item.Status == "passed" && _selection.Contains(item.ModelId));
            return selected == 0 ? CheckState.Unchecked : selected == available ? CheckState.Checked : CheckState.Indeterminate;
        }

        /// <summary>以系统主题绘制三态表头；零可用和忙碌使用禁用状态，非主题环境保留三态。</summary>
        private void PaintHeaderCheck(DataGridViewCellPaintingEventArgs e)
        {
            e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
            CheckState selection = HeaderSelectionState();
            bool disabled = _busy || !SnapshotMatches() || !_results.Any(item => item.Status == "passed");
            CheckBoxState state = selection == CheckState.Checked ? CheckBoxState.CheckedNormal
                : selection == CheckState.Indeterminate ? CheckBoxState.MixedNormal : CheckBoxState.UncheckedNormal;
            if (disabled) state = (CheckBoxState)((int)state + 3);
            Size glyph = Application.RenderWithVisualStyles ? CheckBoxRenderer.GetGlyphSize(e.Graphics, state) : new Size(13, 13);
            Rectangle box = new Rectangle(e.CellBounds.X + (e.CellBounds.Width - glyph.Width) / 2,
                e.CellBounds.Y + (e.CellBounds.Height - glyph.Height) / 2, glyph.Width, glyph.Height);
            if (Application.RenderWithVisualStyles) CheckBoxRenderer.DrawCheckBox(e.Graphics, box.Location, state);
            else
            {
                ButtonState fallback = disabled ? ButtonState.Inactive : ButtonState.Normal;
                if (selection == CheckState.Indeterminate) ControlPaint.DrawMixedCheckBox(e.Graphics, box, fallback | ButtonState.Checked);
                else ControlPaint.DrawCheckBox(e.Graphics, box, selection == CheckState.Checked ? fallback | ButtonState.Checked : fallback);
            }
            e.Handled = true;
        }

        /// <summary>在同一可取消进度内读取完整清单并受限并发检测；退出后在 UI 线程应用部分结果，不重复弹出进度已保留的错误。</summary>
        private async void TestButtonClick(object sender, EventArgs e)
        {
            if (_busy) return;
            AiModelProfile profile;
            string key;
            try { profile = ReadProfile(); key = ResolveKey(); }
            catch (Exception exception) { MessageDialog.Error(this, exception); return; }
            HashSet<string> intent = new HashSet<string>(_selection, StringComparer.OrdinalIgnoreCase);
            bool selectAll = _loadedId == null && !_hasDetectionAttempt;
            _results.Clear();
            _testedFingerprint = null;
            _failures.Clear();
            RefreshRows();
            SetBusy(true);
            _status.Text = string.Empty;
            bool progressStarted = false;
            AiModelProbeBatchResult batch = null;
            try
            {
                progressStarted = true;
                await _operationRunner.RunAsync(FindForm(), AppPresentation.AiModelTestText, true,
                    async (progress, token) =>
                    {
                        progress.Report(new OperationProgress { Stage = OperationStage.Connecting, Message = AppPresentation.AiModelReadingText, IsIndeterminate = true });
                        IReadOnlyList<string> found = await _assistant.ListModelsAsync(AiProtocolNames.Parse(profile.Protocol), profile.Endpoint, key, token);
                        if (found.Count == 0) throw new InvalidOperationException(AppPresentation.AiModelNoIds);
                        progress.Report(new OperationProgress { Stage = OperationStage.Executing,
                            Message = string.Format(AppPresentation.AiModelProbeStartingFormat, found.Count, Math.Min(found.Count, AiAssistant.DefaultProbeParallelism)), TotalTasks = found.Count, IsIndeterminate = true });
                        batch = await _assistant.ProbeModelsAsync(profile, key, found, progress, token);
                        if (batch.FatalError != null) throw batch.FatalError;
                    });
            }
            catch (OperationCanceledException) { if (!IsDisposed && !Disposing) _status.Text = AppPresentation.AiModelCancelledText; }
            catch (Exception exception)
            {
                if (IsDisposed || Disposing) return;
                _status.Text = AppPresentation.AiModelFailedText;
                if (!progressStarted) MessageDialog.Error(this, exception);
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    string status = _status.Text;
                    _hasDetectionAttempt = true;
                    if (batch != null) ApplyBatch(batch, profile, key, intent, selectAll);
                    if (batch != null && batch.Cancelled) status = AppPresentation.AiModelCancelledText;
                    SetBusy(false);
                    if (status == AppPresentation.AiModelCancelledText || status == AppPresentation.AiModelFailedText) _status.Text = status;
                }
                else _busy = false;
            }
        }

        /// <summary>以本轮完整快照替换旧资格；首次全选通过项，重测仅保留当前意向与本轮通过集合的交集。</summary>
        /// <remarks>仅在网络退出后的 UI 线程调用；取消和致命错误也保留已完成项，不自动保存。</remarks>
        private void ApplyBatch(AiModelProbeBatchResult batch, AiModelProfile profile, string key, HashSet<string> intent, bool selectAll)
        {
            _results = batch.Results;
            _failures = batch.Failures;
            _testedFingerprint = Fingerprint(profile.Protocol, profile.Endpoint, key);
            _selection = new HashSet<string>(_results.Where(item => item.Status == "passed" && (selectAll || intent.Contains(item.ModelId))).Select(item => item.ModelId), StringComparer.OrdinalIgnoreCase);
            RefreshRows();
            if (batch.Cancelled) _status.Text = AppPresentation.AiModelCancelledText;
        }

        /// <summary>统一读取与探测的繁忙边界，不允许编辑参数、重复检测或离开页面。</summary>
        private void SetBusy(bool busy)
        {
            _busy = busy;
            _list.Enabled = _addButton.Enabled = _name.Enabled = _protocol.Enabled = _endpoint.Enabled = _key.Enabled = _models.Enabled = _testButton.Enabled = !busy;
            RefreshState();
        }

        /// <summary>提交当前快照及通过交集；写盘失败保留草稿，成功后留在当前配置。</summary>
        private void SaveSelected()
        {
            if (_busy) return;
            try
            {
                if (!SnapshotMatches() || !_results.Any(item => item.Status == "passed" && _selection.Contains(item.ModelId))) throw new InvalidOperationException(AppPresentation.AiModelChooseHint);
                AiModelProfile profile = ReadProfile();
                profile.CheckVersion = 1;
                profile.CheckResults = _results;
                profile.ModelIds = _results.Where(item => item.Status == "passed" && _selection.Contains(item.ModelId)).Select(item => item.ModelId).ToList();
                if (string.IsNullOrEmpty(profile.Id)) profile.Id = Guid.NewGuid().ToString("N");
                _assistant.Models.Save(profile);
                _baseline = null;
                Reload(profile.Id);
                _status.Text = AppPresentation.SettingsSavedText;
                _assistant.WriteAction("model.save", "display=" + profile.DisplayName + "\r\nprotocol=" + profile.Protocol + "\r\nendpoint=" + AiEndpoints.Describe(profile.Endpoint) + "\r\nmodels=" + string.Join(",", profile.ModelIds), null, null);
                NotifyAction("已保存模型配置");
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>删除当前配置即时生效；拒绝放弃时维持原列表选择与草稿。</summary>
        private void DeleteSelected()
        {
            AiModelProfile profile = _list.SelectedItem as AiModelProfile;
            if (_busy || profile == null || !CanReplaceDraft()) return;
            if (!MessageDialog.Confirm(this, string.Format(AppPresentation.AiModelDeleteConfirmationFormat, profile.DisplayName), AppPresentation.AiModelSettingsTitle, MessageKind.Warning, true)) return;
            try
            {
                _assistant.Models.Delete(profile.Id);
                _baseline = null;
                Reload(null);
                _assistant.WriteAction("model.delete", "display=" + profile.DisplayName + "\r\nprotocol=" + profile.Protocol, null, null);
                NotifyAction("已删除模型配置");
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>显示集中失败详情，本轮内存异常保留类型、堆栈与内部异常，持久化快照仅展示短原因。</summary>
        private void ShowFailureDetails()
        {
            StringBuilder detail = new StringBuilder();
            foreach (AiModelCheckResult result in _results.Where(item => item.Status == "failed"))
            {
                detail.AppendLine(result.ModelId);
                detail.AppendLine(_failures.TryGetValue(result.ModelId, out Exception exception) ? exception.ToString() : result.Reason);
                detail.AppendLine();
            }
            MessageDialog.Show(this, new MessageOptions { Kind = MessageKind.Warning, Title = AppPresentation.AiModelDetailsText, Body = AppPresentation.AiModelSavedDetailsHint, DetailText = detail.ToString() });
        }

        /// <summary>读取参数及密文，不把页面测试指纹写盘。</summary>
        private AiModelProfile ReadProfile()
        {
            AiEndpoints.EnsureUsable(_endpoint.Text);
            if (string.IsNullOrWhiteSpace(_name.Text)) throw new ArgumentException(AppPresentation.AiModelNameRequired);
            string protectedKey = !_keyDirty && !string.IsNullOrWhiteSpace(_loadedKey) ? _loadedKey : AiSecretProtector.Protect(ResolveKey());
            return new AiModelProfile { Id = _loadedId, DisplayName = _name.Text.Trim(), Protocol = AiProtocolNames.ToStorage((AiProtocol)_protocol.SelectedItem), Endpoint = _endpoint.Text.Trim(), ProtectedKey = protectedKey, ModelName = string.Empty };
        }

        /// <summary>仅在必要时解开已保存密钥，明文只用于请求和页面内指纹。</summary>
        private string ResolveKey()
        {
            if (!_keyDirty && !string.IsNullOrWhiteSpace(_loadedKey)) return AiSecretProtector.Unprotect(_loadedKey);
            if (string.IsNullOrWhiteSpace(_key.Text) || _key.Text == KeyMask) throw new ArgumentException(AppPresentation.AiModelKeyRequired);
            return _key.Text;
        }

        /// <summary>固定掩码获得焦点时全选，避免掩码拼接到新密钥。</summary>
        private void SelectMask() { if (!_binding && !_keyDirty && _key.Text == KeyMask) _key.SelectAll(); }

        /// <summary>连接指纹不含显示名或启用意向，改名称和勾选无需联网。</summary>
        private static string Fingerprint(string protocol, string endpoint, string key) => protocol + "\n" + endpoint.Trim() + "\n" + key;

        /// <summary>只验证当前连接是否匹配快照，不以旧意向作为检测通过资格。</summary>
        private bool SnapshotMatches()
        {
            if (_testedFingerprint == null || _protocol.SelectedItem == null) return false;
            try { return _testedFingerprint == Fingerprint(AiProtocolNames.ToStorage((AiProtocol)_protocol.SelectedItem), _endpoint.Text, ResolveKey()); }
            catch (Exception) { return false; } // 未填完或旧密钥不可解时只撤销资格，显式检测再展示完整错误。
        }

        /// <summary>使用长度前缀比较业务草稿，避免分隔符或固定密钥掩码造成误判。</summary>
        private string DraftValue()
        {
            List<string> values = new List<string> { _name.Text, _endpoint.Text, Convert.ToString(_protocol.SelectedItem), _testedFingerprint };
            string key = _loadedKey;
            if (_keyDirty)
            {
                try { key = _key.Text == AiSecretProtector.Unprotect(_loadedKey) ? _loadedKey : _key.Text; }
                catch (Exception) { key = _key.Text; } // 草稿比较不弹错误，显式请求时再报告密钥问题。
            }
            values.Add(key);
            values.AddRange(_selection.OrderBy(item => item, StringComparer.OrdinalIgnoreCase));
            values.Add(null);
            foreach (AiModelCheckResult result in _results) values.AddRange(new[] { result.ModelId, result.Status, result.Reason, result.CheckedUtc });
            return string.Concat(values.Select(item => item == null ? "-1:" : item.Length + ":" + item));
        }

        /// <summary>覆盖草稿前确认，拒绝时恢复保存配置或无选择的新建状态。</summary>
        private bool CanReplaceDraft()
        {
            if (!_busy && (!HasChanges || MessageDialog.Confirm(this, AppPresentation.AiModelDiscardDraftConfirmation, AppPresentation.AiModelSettingsTitle, MessageKind.Warning, true))) return true;
            _binding = true;
            _list.SelectedIndex = FindProfileIndex(_loadedId);
            _binding = false;
            return false;
        }

        /// <summary>刷新仅含配置的列表，不创建虚构新增项或展开子型号。</summary>
        private void Reload(string selectId)
        {
            _binding = true;
            _list.Items.Clear();
            foreach (AiModelProfile profile in _assistant.Models.GetAll()) _list.Items.Add(profile);
            int index = FindProfileIndex(selectId);
            if (index < 0 && _list.Items.Count > 0) index = 0;
            _list.SelectedIndex = index;
            _binding = false;
            LoadProfile(_list.SelectedItem as AiModelProfile);
        }

        /// <summary>查找配置行；新建状态没有列表行。</summary>
        private int FindProfileIndex(string id)
        {
            for (int index = 0; index < _list.Items.Count; index++) if (((AiModelProfile)_list.Items[index]).Id == id) return index;
            return -1;
        }

        /// <summary>选择切换只载入已提交快照，不联网；拒绝放弃后恢复原选中项。</summary>
        private void ListSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding || !(_list.SelectedItem is AiModelProfile profile) || profile.Id == _loadedId) return;
            if (CanReplaceDraft()) LoadProfile(profile);
        }

        /// <summary>恢复参数、完整快照和选择意向为基线；旧配置仍需重新检测，不冒充已通过。</summary>
        private void LoadProfile(AiModelProfile profile)
        {
            _binding = true;
            _loadedId = profile?.Id;
            _loadedKey = profile?.ProtectedKey;
            _keyDirty = false;
            _list.SelectedIndex = FindProfileIndex(_loadedId);
            _name.Text = profile?.DisplayName ?? string.Empty;
            _endpoint.Text = profile?.Endpoint ?? string.Empty;
            _key.Text = string.IsNullOrEmpty(_loadedKey) ? string.Empty : KeyMask;
            _protocol.SelectedItem = AiProtocolNames.Parse(profile?.Protocol);
            _selection = new HashSet<string>(AiModelCatalog.IntentIds(profile), StringComparer.OrdinalIgnoreCase);
            _results = profile?.CheckVersion == 1 && profile.CheckResults != null ? profile.CheckResults.Select(item => new AiModelCheckResult { ModelId = item.ModelId, Status = item.Status, Reason = item.Reason, CheckedUtc = item.CheckedUtc }).ToList() : new List<AiModelCheckResult>();
            _failures = new Dictionary<string, Exception>();
            _hasDetectionAttempt = profile != null;
            _testedFingerprint = null;
            if (profile?.CheckVersion == 1)
            {
                try { _testedFingerprint = Fingerprint(profile.Protocol, profile.Endpoint, ResolveKey()); }
                catch (Exception) { /* 加载不联网、不弹错；显式检测时报告不可解密的旧密钥。 */ }
            }
            _binding = false;
            RefreshRows();
            _baseline = DraftValue();
            RefreshState();
        }

        /// <summary>只绘制配置图标和名称，使用柔和浅蓝选中与悬停态；借用的共享图像由目录持有。</summary>
        private void ListDrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            AiModelProfile profile = (AiModelProfile)_list.Items[e.Index];
            bool selected = (e.State & DrawItemState.Selected) != 0;
            AddItemListBox.DrawItemBackground(e.Graphics, e.Bounds, selected, e.Index == _list.HoverIndex, _list.BackColor);
            AddItemListBox.DrawEntry(e.Graphics, e.Font, e.Bounds, profile.DisplayName,
                AiModelIcons.For(profile.DisplayName, AiModelCatalog.IntentIds(profile)), selected, 30, 8);
            e.DrawFocusRectangle();
        }

        /// <summary>创建卡片内部的无框分区（粗体小标题加内容），避免双层卡片嵌套边框。</summary>
        private static TableLayoutPanel CreateInnerSection(string title, Control content, bool autoSize)
        {
            TableLayoutPanel section = new TableLayoutPanel
            {
                Dock = autoSize ? DockStyle.Top : DockStyle.Fill,
                AutoSize = autoSize,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Font headingFont = AppPresentation.CreateUiFont(AppPresentation.SettingsCardHeadingFontSize, FontStyle.Bold);
            Label heading = new Label
            {
                Text = title,
                Font = headingFont,
                AutoSize = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardHeadingGap)
            };
            heading.Disposed += (sender, args) => headingFont.Dispose();
            section.Controls.Add(heading, 0, 0);
            section.RowStyles.Add(new RowStyle(autoSize ? SizeType.AutoSize : SizeType.Percent, 100));
            content.Margin = Padding.Empty;
            content.Dock = autoSize ? DockStyle.Top : DockStyle.Fill;
            section.Controls.Add(content, 0, 1);
            return section;
        }

        /// <summary>保留共享单行高度，字段间隔十像素，解释仅作为专用悬浮提示。</summary>
        private int AddField(TableLayoutPanel table, int row, string label, Control input, string note)
        {
            ComboBox combo = input as ComboBox;
            RowStyle style = combo == null ? new RowStyle(SizeType.AutoSize) : new RowStyle(SizeType.Absolute, combo.PreferredHeight + 12);
            table.RowStyles.Add(style);
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 10) }, 0, row);
            Control field = input is TextBox text ? CreateInput(text) : input;
            field.Dock = DockStyle.Top;
            field.Margin = new Padding(0, 0, 0, 10);
            if (combo != null) combo.FontChanged += (sender, args) => style.Height = combo.PreferredHeight + 12;
            table.Controls.Add(field, 1, row);
            input.Tag = "SettingsDedicatedTip";
            _tips.SetToolTip(input, label + "\r\n" + note);
            return row + 1;
        }

        /// <summary>创建扁平主次按钮并设置集中定义的专用悬浮说明。</summary>
        private Button ButtonOf(string text, string tip, bool isPrimary)
        {
            Button button = isPrimary ? CreatePrimaryButton(text) : CreateSecondaryButton(text);
            button.Margin = Padding.Empty;
            button.Tag = "SettingsDedicatedTip";
            _tips.SetToolTip(button, tip);
            return button;
        }
    }
}
