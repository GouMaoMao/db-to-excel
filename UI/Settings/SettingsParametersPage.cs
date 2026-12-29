using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>复用注册表编辑器，在卡片中批量编辑查询、Excel 写入、批量执行及常规与更新设置。</summary>
    /// <remarks>仅在界面线程使用；各区共用一个滚动容器和保存基线，不拥有注入存储。</remarks>
    public sealed class SettingsParametersPage : SettingsPage
    {
        private readonly ISettingsStore _store;
        private readonly Dictionary<string, SettingEditor> _editors =
            new Dictionary<string, SettingEditor>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> _baseline =
            new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private readonly ToolTip _tips = new ToolTip
        {
            InitialDelay = 150,
            ReshowDelay = 80,
            AutoPopDelay = 15000,
            ShowAlways = true
        };
        private readonly List<TableLayoutPanel> _sectionTables = new List<TableLayoutPanel>();
        private readonly List<Control> _inputHosts = new List<Control>();
        private readonly List<RowStyle> _spacerRows = new List<RowStyle>();
        private readonly List<TableLayoutPanel> _labelHosts = new List<TableLayoutPanel>();
        private readonly List<Tuple<RowStyle, ComboBox>> _comboRows = new List<Tuple<RowStyle, ComboBox>>();
        private const int ParameterRowGap = 10;
        private readonly WrapLabel _status;
        private readonly Button _saveButton;
        private readonly Panel _scroll;
        private readonly TableLayoutPanel _sections;
        private readonly WheelRedirector _wheelRedirector;
        private bool _busy;
        private string _pendingFocus;
        private bool _layoutQueued;

        /// <summary>创建动态参数页并读取一次存储值作为编辑基线。</summary>
        /// <param name="registry">提供类型、分类、解析器和约束的注册表。</param>
        /// <param name="store">保存当前页设置；页面不拥有也不释放该存储。</param>
        public SettingsParametersPage(ISettingsRegistry registry, ISettingsStore store)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            AutoScroll = false;
            Dock = DockStyle.Fill;
            SuspendLayout();

            _sections = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1,
                Margin = new Padding(0),
                Dock = DockStyle.None
            };
            _sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _sections.SuspendLayout();
            string[] categories = { "查询", "Excel", "批量", "常规" };
            IReadOnlyList<SettingDefinition> definitions = registry.GetAll();
            string[] fieldOrder =
            {
                "query.maxPreviewRows", "query.autoCountTruncatedPreview", "query.timeoutSeconds", "query.resultBlockSize",
                "excel.maxExportRows",
                "batch.mode", "batch.maxParallelism",
                "update.promptOnExit"
            };
            foreach (string category in categories)
            {
                List<SettingDefinition> items = definitions.Where(definition =>
                    !definition.Key.StartsWith("session.", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(definition.Category, category, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(definition =>
                    {
                        int index = Array.IndexOf(fieldOrder, definition.Key);
                        return index < 0 ? int.MaxValue : index;
                    }).ToList();
                if (items.Count == 0) continue;
                AddSection(category, items);
            }

            _status = new WrapLabel
            {
                ForeColor = SystemColors.GrayText,
                Padding = new Padding(0, 6, 0, 2),
                Visible = false
            };
            _saveButton = CreatePrimaryButton(AppPresentation.SettingsSaveText);
            Button defaults = CreateSecondaryButton(AppPresentation.SettingsDefaultsText);
            _saveButton.Click += SaveButtonClick;
            defaults.Click += DefaultsButtonClick;
            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize));
            _scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0) };
            _scroll.Controls.Add(_sections);
            _scroll.Resize += (sender, args) => QueueScrollLayout();
            _scroll.Layout += (sender, args) => QueueScrollLayout();
            root.Controls.Add(_scroll, 0, 0);
            _wheelRedirector = new WheelRedirector(this);
            Application.AddMessageFilter(_wheelRedirector);
            root.Controls.Add(_status, 0, 1);
            root.Controls.Add(CreatePageActions(defaults, _saveButton), 0, 2);
            Controls.Add(root);
            _sections.ResumeLayout(false);
            ResumeLayout(false);
            UpdateParameterMetrics();
        }

        /// <summary>按解析后的值比较基线；任何非法输入都视为未保存修改。</summary>
        public override bool HasChanges
        {
            get
            {
                foreach (KeyValuePair<string, SettingEditor> pair in _editors)
                {
                    try
                    {
                        object value = pair.Value.GetValue();
                        if (!pair.Value.Definition.IsValid(value)
                            || pair.Value.Definition.Serialize(value) != pair.Value.Definition.Serialize(_baseline[pair.Key]))
                            return true;
                    }
                    catch (Exception exception) when (exception is FormatException || exception is ArgumentException)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>同步保存期间阻止宿主切页或关闭。</summary>
        public override bool IsBusy => _busy;

        /// <summary>由宿主将 Enter 路由到当前页的保存按钮。</summary>
        public override Button DefaultButton => _saveButton;

        /// <summary>定位字段或分类，向唯一滚动容器滚入该字段并聚焦。</summary>
        /// <param name="key">设置键或原始分类名；分类定位到其中第一个字段。未知值忽略。</param>
        public override void FocusSetting(string key)
        {
            if (IsDisposed || Disposing || string.IsNullOrEmpty(key)) return;
            if (!IsHandleCreated || !Visible)
            {
                _pendingFocus = key;
                return;
            }
            SettingEditor editor;
            if (!_editors.TryGetValue(key, out editor))
                editor = _editors.Values.FirstOrDefault(item =>
                    string.Equals(item.Definition.Category, key, StringComparison.OrdinalIgnoreCase));
            if (editor == null || editor.Control.IsDisposed || editor.Control.Disposing) return;
            Control control = editor.Control;
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                ScrollableControl scroll = parent as ScrollableControl;
                if (scroll != null && scroll.AutoScroll) scroll.ScrollControlIntoView(control);
            }
            Control focus = control is FlowLayoutPanel ? FirstFocusable(control)
                : control.CanFocus ? control : FirstFocusable(control);
            if (focus == null) return;
            focus.Focus();
            TextBox textBox = focus as TextBox;
            if (textBox != null) textBox.SelectAll();
        }

        /// <summary>等宿主展示并完成布局后执行尚未完成的字段定位。</summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) QueueScrollLayout();
            if (IsDisposed || Disposing || !Visible || !IsHandleCreated || string.IsNullOrEmpty(_pendingFocus)) return;
            string key = _pendingFocus;
            _pendingFocus = null;
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && !Disposing) FocusSetting(key);
            }));
        }

        /// <summary>首次加载时补做句柄创建前请求的字段定位。</summary>
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (IsDisposed || Disposing || !IsHandleCreated || string.IsNullOrEmpty(_pendingFocus)) return;
            string key = _pendingFocus;
            _pendingFocus = null;
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && !Disposing) FocusSetting(key);
            }));
        }

        /// <summary>句柄创建后按实际设备 DPI 更新参数列宽。</summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateParameterMetrics();
        }

        /// <summary>父容器 DPI 变化后更新列宽和输入宽度。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            UpdateParameterMetrics();
        }

        /// <summary>移除本页滚轮过滤器并释放字段提示，不释放外部存储。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_wheelRedirector != null) Application.RemoveMessageFilter(_wheelRedirector);
                _tips.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>按当前 DPI 同步标题列宽和输入框紧凑宽度。</summary>
        private void UpdateParameterMetrics()
        {
            if (IsDisposed || Disposing) return;
            int labelWidth = AppForm.ScaleLogical(this, AppPresentation.SettingsParameterLabelWidth);
            int inputWidth = AppForm.ScaleLogical(this, AppPresentation.SettingsParameterInputWidth);
            int rowGap = AppForm.ScaleLogical(this, ParameterRowGap);
            int labelRightGap = AppForm.ScaleLogical(this, 12);
            foreach (TableLayoutPanel table in _sectionTables)
            {
                if (!table.IsDisposed && table.ColumnStyles.Count > 0)
                    table.ColumnStyles[0].Width = labelWidth;
            }
            foreach (RowStyle spacer in _spacerRows)
            {
                spacer.Height = rowGap;
            }
            foreach (TableLayoutPanel labelHost in _labelHosts)
            {
                if (!labelHost.IsDisposed)
                    labelHost.Margin = new Padding(0, 0, labelRightGap, 0);
            }
            foreach (Control host in _inputHosts)
            {
                if (!host.IsDisposed)
                {
                    if (host is ComboBox)
                    {
                        // 不对 ComboBox 设置 MaximumSize=(width,0)，避免 TableLayoutPanel 将其测算高度钳制为 0 引发与下一行重叠。
                        host.MinimumSize = Size.Empty;
                        host.MaximumSize = Size.Empty;
                        host.Width = inputWidth;
                    }
                    else
                    {
                        host.MinimumSize = new Size(inputWidth, 0);
                        host.MaximumSize = new Size(inputWidth, 0);
                        host.Size = new Size(inputWidth, host.GetPreferredSize(new Size(inputWidth, 0)).Height);
                    }
                }
            }
            foreach (Tuple<RowStyle, ComboBox> comboRow in _comboRows)
            {
                SyncComboRowHeight(comboRow.Item1, comboRow.Item2);
            }
            foreach (TableLayoutPanel table in _sectionTables)
            {
                if (!table.IsDisposed)
                    table.PerformLayout();
            }
        }

        /// <summary>同步下拉框所在行高度，确保不小于视觉样式下的真实绘制高度。</summary>
        private static void SyncComboRowHeight(RowStyle rowStyle, ComboBox combo)
        {
            if (combo == null || combo.IsDisposed || combo.Disposing) return;
            int height = Math.Max(combo.Height, combo.PreferredHeight);
            if (rowStyle.SizeType != SizeType.Absolute || Math.Abs(rowStyle.Height - height) > 0.1F)
            {
                rowStyle.SizeType = SizeType.Absolute;
                rowStyle.Height = height;
            }
        }

        /// <summary>以统一卡片承载双列紧凑参数表，说明文字统一收纳到参数名称右侧的问号图标悬浮提示。</summary>
        private void AddSection(string category, IEnumerable<SettingDefinition> definitions)
        {
            List<SettingDefinition> items = definitions.ToList();
            TableLayoutPanel table = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0),
                ColumnCount = 2
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, AppPresentation.SettingsParameterLabelWidth));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            table.SuspendLayout();
            table.RowCount = 0;
            int rowGap = AppForm.ScaleLogical(this, ParameterRowGap);
            int labelRightGap = AppForm.ScaleLogical(this, 12);
            int inputWidth = AppForm.ScaleLogical(this, AppPresentation.SettingsParameterInputWidth);
            for (int index = 0; index < items.Count; index++)
            {
                if (index > 0)
                {
                    // 相邻参数行之间使用独立空白行，避免依赖单侧 Margin 与垂直居中锚点冲突或因下拉框高度计算导致贴靠。
                    RowStyle spacerStyle = new RowStyle(SizeType.Absolute, rowGap);
                    table.RowCount++;
                    table.RowStyles.Add(spacerStyle);
                    _spacerRows.Add(spacerStyle);
                }

                SettingDefinition definition = items[index];
                int row = table.RowCount++;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                string note = AppPresentation.SettingNote(definition.Key);
                string tipText = definition.DisplayName + (string.IsNullOrEmpty(note) ? string.Empty : "\r\n" + note);

                TableLayoutPanel labelHost = new TableLayoutPanel
                {
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = string.IsNullOrEmpty(note) ? 1 : 2,
                    RowCount = 1,
                    Anchor = AnchorStyles.Left,
                    Margin = new Padding(0, 0, labelRightGap, 0),
                    Padding = Padding.Empty
                };
                labelHost.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                labelHost.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                Label label = new Label
                {
                    Text = definition.DisplayName,
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Margin = Padding.Empty
                };
                labelHost.Controls.Add(label, 0, 0);
                if (!string.IsNullOrEmpty(note))
                {
                    labelHost.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                    labelHost.Controls.Add(new QuestionTipIcon(tipText, _tips), 1, 0);
                }
                _labelHosts.Add(labelHost);

                SettingEditor editor = CreateEditor(definition);
                object value = _store.Get(definition);
                editor.SetValue(value);
                _baseline.Add(definition.Key, value);
                _editors.Add(definition.Key, editor);

                Control inputHost = editor.Control is TextBox text ? CreateInput(text) : editor.Control;
                inputHost.Dock = DockStyle.None;
                inputHost.Anchor = AnchorStyles.Left;
                if (inputHost is ComboBox combo)
                {
                    // WinForms ComboBox 在启用视觉样式下报告的 PreferredSize 小于实际绘制高度：
                    // 若使用 Anchor.Left 居中，TableLayoutPanel 会按偏小的首选高度下移 Top 并造成底部溢出，故固定 Top|Left 并锁定行高。
                    combo.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                    combo.MinimumSize = Size.Empty;
                    combo.MaximumSize = Size.Empty;
                    combo.Width = inputWidth;
                    RowStyle rowStyle = table.RowStyles[row];
                    SyncComboRowHeight(rowStyle, combo);
                    EventHandler sync = (s, e) => SyncComboRowHeight(rowStyle, combo);
                    combo.HandleCreated += sync;
                    combo.FontChanged += sync;
                    combo.SizeChanged += sync;
                    _comboRows.Add(Tuple.Create(rowStyle, combo));
                }
                else
                {
                    inputHost.MinimumSize = new Size(inputWidth, 0);
                    inputHost.MaximumSize = new Size(inputWidth, 0);
                    inputHost.Width = inputWidth;
                }
                inputHost.Margin = Padding.Empty;
                _inputHosts.Add(inputHost);

                table.Controls.Add(labelHost, 0, row);
                table.Controls.Add(inputHost, 1, row);
                SetFieldTip(editor.Control, tipText);
            }
            _sectionTables.Add(table);
            int sectionRow = _sections.RowCount++;
            _sections.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            TableLayoutPanel card = CreateCard(AppPresentation.SettingsSectionTitle(category), table, true);
            card.Margin = new Padding(0, sectionRow == 0 ? 0 : AppPresentation.SettingsCardGap, 0, 0);
            _sections.Controls.Add(card, 0, sectionRow);
            table.ResumeLayout(false);
        }

        /// <summary>字段专用说明覆盖通用提示。</summary>
        private void SetFieldTip(Control control, string text)
        {
            control.Tag = "SettingsDedicatedTip";
            _tips.SetToolTip(control, text);
            foreach (Control child in control.Controls) SetFieldTip(child, text);
        }

        /// <summary>只在客户区宽度变化时更新卡片约束，滚动条占宽由唯一滚动容器决定。</summary>
        private void FitSections()
        {
            if (IsDisposed || Disposing || _scroll == null || _scroll.IsDisposed || _scroll.Disposing
                || _sections.IsDisposed || _sections.Disposing) return;
            int width = _scroll.ClientSize.Width;
            if (width <= 1) return;
            if (_sections.Width == width && _sections.MaximumSize.Width == width) return;
            _sections.SuspendLayout();
            _sections.MinimumSize = new Size(width, 0);
            _sections.MaximumSize = new Size(width, 0);
            _sections.Width = width;
            _sections.ResumeLayout(true);
        }

        /// <summary>等自动高度和滚动条布局结束后再收敛宽度，避免缩窗残留旧的横向滚动范围。</summary>
        private void QueueScrollLayout()
        {
            if (_layoutQueued || !Visible || !IsHandleCreated || IsDisposed || Disposing) return;
            _layoutQueued = true;
            BeginInvoke(new Action(() =>
            {
                try
                {
                    if (IsDisposed || Disposing || !Visible) return;
                    FitSections();
                }
                finally
                {
                    _layoutQueued = false;
                    if (!IsDisposed && !Disposing && Visible && _scroll.ClientSize.Width > 1
                        && _sections.Width != _scroll.ClientSize.Width)
                        QueueScrollLayout();
                }
            }));
        }

        /// <summary>读取并验证当前页全部字段，只有落盘成功才推进编辑基线。</summary>
        private void SaveButtonClick(object sender, EventArgs e)
        {
            if (_busy) return;
            _busy = true;
            string invalidKey = null;
            try
            {
                Dictionary<string, object> values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, SettingEditor> pair in _editors)
                {
                    invalidKey = pair.Key;
                    object value = pair.Value.GetValue();
                    if (!pair.Value.Definition.IsValid(value)) throw InvalidValue(pair.Value.Definition);
                    values.Add(pair.Key, value);
                }
                invalidKey = null;
                _store.SetMany(values);
                foreach (KeyValuePair<string, object> pair in values) _baseline[pair.Key] = pair.Value;
                _status.ForeColor = SystemColors.GrayText;
                _status.Text = AppPresentation.SettingsSavedText;
                _status.Visible = true;
                NotifyAction("已保存参数设置");
            }
            catch (Exception exception)
            {
                _status.ForeColor = Color.DarkRed;
                _status.Text = invalidKey == null ? AppPresentation.SettingsSaveFailedText : exception.Message;
                _status.Visible = true;
                if (invalidKey != null) FocusSetting(invalidKey);
                MessageDialog.Error(this, exception);
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>确认后只改当前页的界面值，保留原基线直到保存成功。</summary>
        private void DefaultsButtonClick(object sender, EventArgs e)
        {
            if (_busy || !MessageDialog.Confirm(this, AppPresentation.SettingsDefaultsConfirmation,
                AppPresentation.SettingsButtonText, MessageKind.Question, true)) return;
            foreach (SettingEditor editor in _editors.Values) editor.SetValue(editor.Definition.DefaultValue);
            _status.ForeColor = SystemColors.GrayText;
            _status.Text = AppPresentation.SettingsDefaultsAppliedText;
            _status.Visible = true;
            NotifyAction("已恢复默认值，请点击「保存」生效");
        }

        /// <summary>沿用现有布尔、枚举和文本编辑器，解析与约束仍由注册定义负责。</summary>
        private static SettingEditor CreateEditor(SettingDefinition definition)
        {
            if (definition.ValueType == typeof(bool))
            {
                CheckBox checkBox = new CheckBox
                {
                    Text = "启用",
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Margin = new Padding(0, 2, 0, 0)
                };
                return new SettingEditor(definition, checkBox,
                    value => checkBox.Checked = value is bool state && state, () => checkBox.Checked);
            }
            if (definition.ValueType.IsEnum)
            {
                ComboBox choice = new ComboBox
                {
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    DropDownStyle = ComboBoxStyle.DropDownList
                };
                choice.Items.AddRange(Enum.GetValues(definition.ValueType).Cast<object>().ToArray());
                return new SettingEditor(definition, choice, value => choice.SelectedItem = value, () => choice.SelectedItem);
            }
            TextBox textBox = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
            return new SettingEditor(definition, textBox, value => textBox.Text = definition.Serialize(value), () =>
            {
                object parsed;
                if (!definition.TryParse(textBox.Text.Trim(), out parsed)) throw InvalidValue(definition);
                return parsed;
            });
        }

        /// <summary>将字段错误转换成统一文案，不在页面重复定义用户可见文字。</summary>
        private static FormatException InvalidValue(SettingDefinition definition)
        {
            return new FormatException(string.Format(CultureInfo.CurrentCulture,
                AppPresentation.SettingsInvalidValueFormat, definition.DisplayName));
        }

        /// <summary>编辑器本身无法聚焦时定位其中第一个可操作控件。</summary>
        private static Control FirstFocusable(Control root)
        {
            foreach (Control child in root.Controls)
            {
                if (!(child is Panel) && child.CanFocus) return child;
                Control nested = FirstFocusable(child);
                if (nested != null) return nested;
            }
            return null;
        }

        /// <summary>把鼠标位于本页滚动区内的滚轮交给唯一纵向滚动容器。</summary>
        private bool ScrollAtCursor(Message message)
        {
            if (IsDisposed || Disposing || !Visible || _scroll == null || _scroll.IsDisposed || _scroll.Disposing
                || !_scroll.VerticalScroll.Visible
                || !_scroll.ClientRectangle.Contains(_scroll.PointToClient(Cursor.Position))) return false;
            int delta = (short)((message.WParam.ToInt64() >> 16) & 0xFFFF);
            _scroll.AutoScrollPosition = new Point(0, Math.Max(0, -_scroll.AutoScrollPosition.Y - delta));
            return true;
        }

        /// <summary>关联设置定义、控件和原窗体编辑器的取值赋值行为。</summary>
        private sealed class SettingEditor
        {
            private readonly Action<object> _setValue;
            private readonly Func<object> _getValue;

            /// <summary>创建不持有存储资源的编辑器适配器。</summary>
            public SettingEditor(SettingDefinition definition, Control control, Action<object> setValue, Func<object> getValue)
            {
                Definition = definition;
                Control = control;
                _setValue = setValue;
                _getValue = getValue;
            }

            public SettingDefinition Definition { get; }
            public Control Control { get; }
            public void SetValue(object value) => _setValue(value);
            public object GetValue() => _getValue();
        }

        /// <summary>只在本页存活期间接管指针下的滚轮，不影响其他页面。</summary>
        private sealed class WheelRedirector : IMessageFilter
        {
            private readonly SettingsParametersPage _page;

            /// <summary>页面负责注册和释放本消息过滤器。</summary>
            public WheelRedirector(SettingsParametersPage page) { _page = page; }

            /// <inheritdoc/>
            public bool PreFilterMessage(ref Message message)
            {
                return message.Msg == 0x020A && _page.ScrollAtCursor(message);
            }
        }
    }
}
