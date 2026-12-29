using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Providers;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>提供连接方案的新建、编辑、参数校验和连接测试界面。</summary>
    /// <remarks>
    /// 窗体本身不保存仓储；确认后通过 <see cref="Profile"/> 输出用户编辑得到的模型。
    /// 步骤标题和悬停文案来自 <see cref="AppPresentation"/>。
    /// 新建时先停在「请选择」；选中类型后才出现名称和参数。选 JDBC 时在参数上方显示 Java 是否就绪。
    /// 数据源下拉项及选中项复用连接树的彩色图标；图像列表由下拉控件释放时一并释放。
    /// 校验和缺项写在底部状态行，不弹提示框。
    /// </remarks>
    public sealed class ConnectionProfileEditForm : AppForm
    {
        private readonly IProviderRegistry _providers;
        private readonly IDataSourceExecutionService _executionService;
        private readonly IOperationRunner _operationRunner;
        private readonly IConnectionProfileRepository _connections;
        private readonly IJdbcEnvironmentStore _jdbcEnvironment;
        private readonly TextBox _name;
        private readonly Control _nameInput;
        private readonly ComboBox _provider;
        private readonly ImageList _providerImages;
        private readonly Label _nameLabel;
        private readonly Label _providerLabel;
        private readonly FlowLayoutPanel _steps;
        private Font _stepCurrentFont;
        private readonly Panel _detailHost;
        private readonly TableLayoutPanel _jdbcRow;
        private readonly Label _jdbcStatus;
        private readonly TableLayoutPanel _parameters;
        private readonly Label _status;
        private readonly Button _testButton;
        private readonly Button _saveButton;
        private readonly ToolTip _tips = new ToolTip();
        private readonly Dictionary<string, ParameterEditor> _editors =
            new Dictionary<string, ParameterEditor>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _storedParameters =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private string _initialName;
        private string _initialProviderId;
        private Dictionary<string, string> _initialParameters;
        private bool _testing;
        private readonly Button _jdbcEnvironmentButton;
        private readonly string _profileId;
        private readonly bool _isNew;
        private bool _loading;
        private bool _connectionTestPassed;
        private bool _nameOwnedByUser;
        private bool _javaFound;
        private string _lastAutoName = string.Empty;
        private bool _updatingName;

        /// <summary>创建连接方案编辑窗体。</summary>
        /// <param name="providers">提供数据源类型和参数定义的注册表。</param>
        /// <param name="executionService">用于测试连接的服务。</param>
        /// <param name="operationRunner">负责显示连接测试进度。</param>
        /// <param name="connections">用于校验方案名称是否与其它连接重名。</param>
        /// <param name="jdbcEnvironment">本机 Java 路径。选中 JDBC 和测试连接时做快速检查。</param>
        /// <param name="profile">要编辑的快照；为空表示新建方案。</param>
        public ConnectionProfileEditForm(
            IProviderRegistry providers,
            IDataSourceExecutionService executionService,
            IOperationRunner operationRunner,
            IConnectionProfileRepository connections,
            IJdbcEnvironmentStore jdbcEnvironment,
            ConnectionProfileSnapshot profile = null)
        {
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            _connections = connections ?? throw new ArgumentNullException(nameof(connections));
            _jdbcEnvironment = jdbcEnvironment ?? throw new ArgumentNullException(nameof(jdbcEnvironment));
            _profileId = profile?.Id ?? Guid.NewGuid().ToString("N");
            _isNew = profile == null;
            _nameOwnedByUser = !_isNew && !string.IsNullOrWhiteSpace(profile.Name);

            InitializeWindow(
                _isNew ? "新建连接方案" : "编辑连接方案",
                1000,
                640,
                new Size(800, 480),
                FormStartPosition.CenterParent);

            _stepCurrentFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            _steps = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(0, 0, 0, 8)
            };
            _name = new TextBox();
            _nameInput = CreateFieldHost(_name);
            _providerImages = DatabaseTreeImageCatalog.CreateImageList();
            _provider = new ComboBox
            {
                Dock = DockStyle.Fill,
                DropDownStyle = ComboBoxStyle.DropDownList,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = Math.Max(Font.Height, _providerImages.ImageSize.Height) + 4,
                DisplayMember = nameof(ProviderItem.DisplayName)
            };
            _provider.DrawItem += ProviderDrawItem;
            _provider.FontChanged += (sender, args) =>
                _provider.ItemHeight = Math.Max(_provider.Font.Height, _providerImages.ImageSize.Height) + 4;
            _provider.Disposed += (sender, args) => _providerImages.Dispose();
            _nameLabel = new Label { Text = "显示名称", AutoSize = true, Anchor = AnchorStyles.Left };
            _providerLabel = new Label { Text = "数据源类型", AutoSize = true, Anchor = AnchorStyles.Left };
            _jdbcStatus = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 8, 3) };
            _jdbcEnvironmentButton = new ActionButton("配置 JDBC 环境…", false)
            {
                Compact = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left,
                Visible = false
            };
            _jdbcRow = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                Visible = false,
                Padding = new Padding(0, 4, 0, 0)
            };
            _jdbcRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            _jdbcRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _jdbcRow.Controls.Add(_jdbcEnvironmentButton, 1, 0);
            _jdbcRow.Controls.Add(_jdbcStatus, 1, 1);
            _parameters = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                Padding = new Padding(0, 0, 0, 8)
            };
            _parameters.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            _parameters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _parameters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _status = new WrapLabel
            {
                ForeColor = SystemColors.GrayText,
                Padding = new Padding(0, 6, 0, 6)
            };
            _testButton = new ActionButton("测试连接", false);
            _saveButton = new ActionButton("保存", true) { Enabled = false };
            Button cancelButton = new ActionButton("取消", false) { DialogResult = DialogResult.Cancel };

            TableLayoutPanel header = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 2,
                Padding = new Padding(0, 0, 0, 4)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(_providerLabel, 0, 0);
            header.Controls.Add(_provider, 1, 0);

            Panel separatorHost = new Panel
            {
                Dock = DockStyle.Top,
                Height = 21,
                Padding = new Padding(0, 10, 0, 10)
            };
            separatorHost.Controls.Add(new Panel
            {
                Dock = DockStyle.Fill,
                Height = 1,
                BackColor = AppPresentation.SoftBorderColor
            });

            _detailHost = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false };
            _detailHost.Controls.Add(_parameters);
            _detailHost.Controls.Add(_jdbcRow);
            _detailHost.Controls.Add(separatorHost);

            FlowLayoutPanel actions = CreateActionBar(cancelButton, _saveButton, _testButton);

            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize));
            root.Controls.Add(_steps, 0, 0);
            root.Controls.Add(header, 0, 1);
            root.Controls.Add(_detailHost, 0, 2);
            root.Controls.Add(_status, 0, 3);
            root.Controls.Add(actions, 0, 4);
            Controls.Add(root);

            AppPresentation.SetCueBanner(_name, AppPresentation.ConnectionNameCue);
            AttachTip(_nameLabel, _name, "name");
            AttachTip(_providerLabel, _provider, "provider");
            AttachTip(null, _testButton, "test");
            AttachTip(null, _saveButton, "save");
            AttachTip(null, _jdbcEnvironmentButton, "jdbcEnvironment");

            _name.TextChanged += NameTextChanged;
            _provider.SelectedIndexChanged += ProviderSelectedIndexChanged;
            _jdbcEnvironmentButton.Click += JdbcEnvironmentButtonClick;
            _testButton.Click += TestButtonClick;
            _saveButton.Click += SaveButtonClick;
            Shown += (sender, args) => RefreshJdbcJavaUi(false);
            AcceptButton = _saveButton;
            CancelButton = cancelButton;

            LoadProviders(profile);
            CaptureEditorValues();
            _initialName = _name.Text;
            _initialProviderId = SelectedProvider?.ProviderId;
            _initialParameters = new Dictionary<string, string>(_storedParameters, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>获取用户验证并确认后的连接方案；取消或尚未保存时为空。</summary>
        public ConnectionProfile Profile { get; private set; }

        /// <summary>获取是否请求跳转 JDBC 环境；调用方须在模态编辑窗退出后导航，不能保存连接。</summary>
        public bool JdbcSettingsRequested { get; private set; }

        /// <summary>在界面线程绘制数据源图标和标题，占位项只显示文字。</summary>
        /// <param name="sender">数据源下拉框。</param>
        /// <param name="e">下拉项或收起后选中项的绘制参数。</param>
        /// <remarks>只借用窗体持有的图像列表；选中项用统一浅蓝底，其余背景和焦点提示沿用系统状态。</remarks>
        private void ProviderDrawItem(object sender, DrawItemEventArgs e)
        {
            bool selected = _provider.Enabled && (e.State & DrawItemState.Selected) != 0;
            if (selected)
            {
                using (SolidBrush back = new SolidBrush(AppPresentation.SelectionBackColor))
                    e.Graphics.FillRectangle(back, e.Bounds);
            }
            else
            {
                e.DrawBackground();
            }

            if (e.Index < 0 || e.Index >= _provider.Items.Count) return;

            ProviderItem item = (ProviderItem)_provider.Items[e.Index];
            int textLeft = e.Bounds.Left + 4;
            if (item.Provider != null)
            {
                string imageKey = DatabaseTreeImageCatalog.Provider(item.Provider.ProviderId, true);
                _providerImages.Draw(
                    e.Graphics,
                    textLeft,
                    e.Bounds.Top + (e.Bounds.Height - _providerImages.ImageSize.Height) / 2,
                    _providerImages.Images.IndexOfKey(imageKey));
                textLeft += _providerImages.ImageSize.Width + 4;
            }

            TextRenderer.DrawText(
                e.Graphics,
                item.DisplayName,
                e.Font,
                new Rectangle(textLeft, e.Bounds.Top, Math.Max(0, e.Bounds.Right - textLeft - 4), e.Bounds.Height),
                !_provider.Enabled ? SystemColors.GrayText : selected ? AppPresentation.SelectionForeColor : e.ForeColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            e.DrawFocusRectangle();
        }

        /// <summary>按固定顺序装入类型列表。新建停在「请选择」；编辑保留已保存类型。</summary>
        private void LoadProviders(ConnectionProfileSnapshot profile)
        {
            _loading = true;
            try
            {
                Dictionary<string, IDataSourceProvider> byId = _providers.GetAll()
                    .ToDictionary(item => item.ProviderId, item => item, StringComparer.OrdinalIgnoreCase);
                List<ProviderItem> items = new List<ProviderItem>();
                foreach (string id in AppPresentation.ConnectionProviderOrder)
                {
                    IDataSourceProvider provider;
                    if (byId.TryGetValue(id, out provider))
                    {
                        items.Add(new ProviderItem(provider));
                        byId.Remove(id);
                    }
                }

                foreach (IDataSourceProvider leftover in byId.Values.OrderBy(item => item.DisplayName))
                {
                    items.Add(new ProviderItem(leftover));
                }

                if (_isNew)
                {
                    items.Insert(0, new ProviderItem(null));
                }

                _provider.DataSource = items;
                _name.Text = profile?.Name ?? string.Empty;

                if (_isNew)
                {
                    _provider.SelectedIndex = 0;
                }
                else
                {
                    string providerId = profile?.ProviderId;
                    int selectedIndex = items.FindIndex(item =>
                        item.Provider != null &&
                        string.Equals(item.Provider.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
                    if (selectedIndex < 0)
                    {
                        selectedIndex = items.FindIndex(item =>
                            item.Provider != null &&
                            string.Equals(item.Provider.ProviderId, "sqlserver", StringComparison.OrdinalIgnoreCase));
                    }

                    _provider.SelectedIndex = selectedIndex >= 0 ? selectedIndex : (items.Count > 0 ? 0 : -1);
                    BuildParameterEditors(profile?.Parameters);
                }

                if (!_isNew && !_nameOwnedByUser)
                {
                    ApplySuggestedName();
                }

                if (!items.Any(item => item.Provider != null))
                {
                    ShowStatus(Color.DarkRed, "没有可用的数据源 Provider。");
                }

                RefreshJdbcJavaUi(false);
                UpdateDetailChrome();
            }
            finally
            {
                _loading = false;
            }
        }

        private void ProviderSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_loading) return;
            _editors.Clear();
            _storedParameters.Clear();
            BuildParameterEditors(null);
            InvalidateConnectionTest();
            RefreshJdbcJavaUi(false);
            if (SelectedProvider != null && !_nameOwnedByUser)
            {
                ApplySuggestedName();
            }

            UpdateDetailChrome();
        }

        private void NameTextChanged(object sender, EventArgs e)
        {
            if (_loading || _updatingName) return;
            if (!string.Equals(_name.Text, _lastAutoName, StringComparison.Ordinal))
            {
                _nameOwnedByUser = true;
            }

            InvalidateConnectionTest();
        }

        /// <summary>确认放弃未保存修改后退出模态窗，导航由调用方在退出后执行。</summary>
        private void JdbcEnvironmentButtonClick(object sender, EventArgs e)
        {
            if (_testing) return;
            CaptureEditorValues();
            bool changed = !string.Equals(_initialName, _name.Text, StringComparison.Ordinal)
                || !string.Equals(_initialProviderId, SelectedProvider?.ProviderId, StringComparison.OrdinalIgnoreCase)
                || _initialParameters.Count != _storedParameters.Count
                || _storedParameters.Any(pair => !_initialParameters.TryGetValue(pair.Key, out string value)
                    || !string.Equals(value, pair.Value, StringComparison.Ordinal));
            // 首次选 JDBC 产生的建议名称和空编辑器不是用户草稿，直接导航无需确认。
            if (_isNew && string.IsNullOrEmpty(_initialProviderId) && !_nameOwnedByUser
                && _storedParameters.Values.All(string.IsNullOrWhiteSpace))
                changed = false;
            if (changed && !MessageDialog.Confirm(this,
                AppPresentation.ConnectionDiscardForJdbcSettingsConfirmation, null, MessageKind.Warning, true)) return;
            JdbcSettingsRequested = true;
            DialogResult = DialogResult.Cancel;
            Close();
        }

        private void BuildParameterEditors(IReadOnlyDictionary<string, string> values)
        {
            bool restoreLoading = _loading;
            _loading = true;
            _parameters.SuspendLayout();
            try
            {
                CaptureEditorValues();
                if (values != null)
                {
                    foreach (KeyValuePair<string, string> pair in values)
                    {
                        _storedParameters[pair.Key] = pair.Value ?? string.Empty;
                    }
                }

                _parameters.Controls.Clear();
                _parameters.RowStyles.Clear();
                _parameters.RowCount = 0;
                _editors.Clear();

                IDataSourceProvider provider = SelectedProvider;
                if (provider == null)
                {
                    return;
                }

                AddNameRow();
                if (string.Equals(provider.ProviderId, JdbcConnectionComposer.ProviderId, StringComparison.OrdinalIgnoreCase))
                {
                    BuildJdbcParameterEditors();
                    return;
                }

                foreach (ParameterDefinition definition in provider.ConnectionParameters)
                {
                    if (!IsParameterVisible(definition)) continue;
                    int row = _parameters.RowCount++;
                    _parameters.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    Label label = new Label
                    {
                        Text = definition.DisplayName + (definition.IsRequired ? " *" : string.Empty),
                        AutoSize = true,
                        Anchor = AnchorStyles.Left,
                        Margin = new Padding(3, 8, 8, 3)
                    };
                    ParameterEditor editor = CreateEditor(definition);
                    editor.SetValue(CurrentParameterValue(definition));
                    if (definition.ValueType == ParameterValueType.Choice && editor.Control is ComboBox choice)
                    {
                        choice.SelectedIndexChanged += ParameterChoiceChanged;
                    }

                    WireEditorChangeHandlers(editor);
                    AttachTip(label, editor.Control, definition.Key);
                    if (editor.AuxiliaryControl != null)
                    {
                        AttachTip(null, editor.AuxiliaryControl, definition.Key);
                    }

                    _editors.Add(definition.Key, editor);
                    _parameters.Controls.Add(label, 0, row);
                    _parameters.Controls.Add(CreateFieldHost(editor.Control), 1, row);
                    if (editor.AuxiliaryControl != null)
                    {
                        _parameters.Controls.Add(editor.AuxiliaryControl, 2, row);
                    }

                }
            }
            finally
            {
                _parameters.ResumeLayout(true);
                _loading = restoreLoading;
            }
        }

        /// <summary>为 JDBC 连接生成专用字段：完整 URL、jar 列表、驱动类检测、用户名和密码。</summary>
        private void BuildJdbcParameterEditors()
        {
            TextBox url = new TextBox { Dock = DockStyle.Fill };
            Label urlLabel = AddLabeledRow("JDBC URL *", url, null);
            ParameterEditor urlEditor = new ParameterEditor(url, null, value => url.Text = value, () => url.Text.Trim());
            urlEditor.SetValue(CurrentParameterValue(JdbcParameterKeys.JdbcUrl));
            WireEditorChangeHandlers(urlEditor);
            AttachTip(urlLabel, url, JdbcParameterKeys.JdbcUrl);
            _editors.Add(JdbcParameterKeys.JdbcUrl, urlEditor);
            AppPresentation.SetCueBanner(url, AppPresentation.JdbcUrlCue);

            ListBox jars = new ListBox
            {
                BorderStyle = BorderStyle.None,
                IntegralHeight = false,
                HorizontalScrollbar = true
            };
            Panel jarsFrame = LightBorder.Wrap(jars);
            jarsFrame.Dock = DockStyle.Top;
            jarsFrame.Height = 90;
            Button addJar = new ActionButton("添加…", false) { Compact = true };
            Button removeJar = new ActionButton("移除", false) { Compact = true };
            FlowLayoutPanel jarButtons = new FlowLayoutPanel
            {
                AutoSize = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                Margin = Padding.Empty
            };
            jarButtons.Controls.Add(addJar);
            jarButtons.Controls.Add(removeJar);
            addJar.Click += (sender, args) =>
            {
                using (OpenFileDialog dialog = new OpenFileDialog
                {
                    Filter = "JDBC 驱动 (*.jar)|*.jar|所有文件|*.*",
                    Multiselect = true
                })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    foreach (string file in dialog.FileNames)
                    {
                        if (string.IsNullOrWhiteSpace(file)) continue;
                        string full = Path.GetFullPath(file);
                        bool exists = jars.Items.Cast<object>().Any(item =>
                            string.Equals(Convert.ToString(item), full, StringComparison.OrdinalIgnoreCase));
                        if (!exists) jars.Items.Add(full);
                    }

                    OnParameterEdited();
                }
            };
            removeJar.Click += (sender, args) =>
            {
                if (jars.SelectedIndices.Count == 0) return;
                while (jars.SelectedIndices.Count > 0)
                {
                    jars.Items.RemoveAt(jars.SelectedIndices[0]);
                }

                OnParameterEdited();
            };
            Label jarsLabel = AddLabeledRow("驱动 jar *", jarsFrame, jarButtons);
            ParameterEditor jarsEditor = new ParameterEditor(
                jars,
                jarButtons,
                value =>
                {
                    jars.Items.Clear();
                    foreach (string path in JdbcConnectionComposer.SplitDriverJars(value))
                    {
                        jars.Items.Add(path);
                    }
                },
                () => JdbcConnectionComposer.JoinDriverJars(jars.Items.Cast<object>().Select(item => Convert.ToString(item))));
            jarsEditor.SetValue(CurrentParameterValue(JdbcParameterKeys.DriverJars));
            AttachTip(jarsLabel, jars, JdbcParameterKeys.DriverJars);
            AttachTip(null, addJar, JdbcParameterKeys.DriverJars);
            _editors.Add(JdbcParameterKeys.DriverJars, jarsEditor);

            TextBox driverClass = new TextBox { Dock = DockStyle.Fill };
            AppPresentation.SetCueBanner(driverClass, AppPresentation.DriverClassCue);
            Button detectDriver = new ActionButton("检测驱动类", false) { Compact = true };
            detectDriver.Click += (sender, args) =>
            {
                List<string> paths = jars.Items.Cast<object>()
                    .Select(item => Convert.ToString(item))
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .ToList();
                if (paths.Count == 0)
                {
                    ShowStatus(Color.DarkRed, AppPresentation.DriverJarRequiredMessage);
                    jars.Focus();
                    return;
                }

                IReadOnlyList<string> names = JdbcDriverClassDetector.Detect(paths);
                if (names.Count == 0)
                {
                    ShowStatus(Color.DarkRed, AppPresentation.DriverClassMissingMessage);
                    driverClass.Focus();
                    return;
                }

                if (names.Count == 1)
                {
                    driverClass.Text = names[0];
                    OnParameterEdited();
                    ShowStatus(Color.DarkGreen, "已填入驱动类 " + names[0]);
                    return;
                }

                using (DriverClassChoiceForm chooser = new DriverClassChoiceForm(names))
                {
                    if (chooser.ShowDialog(this) == DialogResult.OK && chooser.SelectedName.Length > 0)
                    {
                        driverClass.Text = chooser.SelectedName;
                        OnParameterEdited();
                    }
                }
            };
            Label driverLabel = AddLabeledRow("驱动类 *", driverClass, detectDriver);
            ParameterEditor driverClassEditor = new ParameterEditor(
                driverClass, detectDriver, value => driverClass.Text = value, () => driverClass.Text.Trim());
            driverClassEditor.SetValue(CurrentParameterValue(JdbcParameterKeys.DriverClass));
            WireEditorChangeHandlers(driverClassEditor);
            AttachTip(driverLabel, driverClass, JdbcParameterKeys.DriverClass);
            AttachTip(null, detectDriver, JdbcParameterKeys.DriverClass);
            _editors.Add(JdbcParameterKeys.DriverClass, driverClassEditor);

            TextBox userName = new TextBox { Dock = DockStyle.Fill };
            Label userLabel = AddLabeledRow("用户名", userName, null);
            ParameterEditor userNameEditor = new ParameterEditor(
                userName, null, value => userName.Text = value, () => userName.Text.Trim());
            userNameEditor.SetValue(CurrentParameterValue(DatabaseParameterKeys.UserName));
            WireEditorChangeHandlers(userNameEditor);
            AttachTip(userLabel, userName, DatabaseParameterKeys.UserName);
            _editors.Add(DatabaseParameterKeys.UserName, userNameEditor);

            TextBox password = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
            Label passwordLabel = AddLabeledRow("密码", password, null);
            ParameterEditor passwordEditor = new ParameterEditor(
                password, null, value => password.Text = value, () => password.Text);
            passwordEditor.SetValue(CurrentParameterValue(DatabaseParameterKeys.Password));
            WireEditorChangeHandlers(passwordEditor);
            AttachTip(passwordLabel, password, DatabaseParameterKeys.Password);
            _editors.Add(DatabaseParameterKeys.Password, passwordEditor);
        }

        /// <summary>为文本框套上统一输入外框；其他编辑器直接进入布局。编辑器引用不变，校验和聚焦仍使用原控件。</summary>
        private static Control CreateFieldHost(Control editor)
        {
            return editor is TextBox text ? new InputFrame(text) { Margin = new Padding(3) } : editor;
        }

        /// <summary>追加一行标签加编辑器，并返回标签以便挂悬停说明。</summary>
        private Label AddLabeledRow(string labelText, Control editor, Control auxiliary)
        {
            int row = _parameters.RowCount++;
            _parameters.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Label label = new Label
            {
                Text = labelText,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 8, 8, 3)
            };
            _parameters.Controls.Add(label, 0, row);
            _parameters.Controls.Add(CreateFieldHost(editor), 1, row);
            if (auxiliary != null)
            {
                _parameters.Controls.Add(auxiliary, 2, row);
            }

            return label;
        }

        /// <summary>把显示名称放进参数表的第一行，和下面的字段共用列宽。</summary>
        private void AddNameRow()
        {
            int row = _parameters.RowCount++;
            _parameters.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _nameLabel.Margin = new Padding(3, 8, 8, 3);
            _parameters.Controls.Add(_nameLabel, 0, row);
            _parameters.Controls.Add(_nameInput, 1, row);
        }

        private void ParameterChoiceChanged(object sender, EventArgs e)
        {
            if (_loading) return;
            BuildParameterEditors(null);
            OnParameterEdited();
        }

        /// <summary>名称、类型或连接参数变更后须重新测试才能保存。</summary>
        private void InvalidateConnectionTest()
        {
            if (_loading) return;
            _connectionTestPassed = false;
            _saveButton.Enabled = false;
            ClearStatus();
            UpdateSteps();
        }

        /// <summary>参数变更后刷新测试状态，并在用户未改名称时更新建议名称。</summary>
        private void OnParameterEdited()
        {
            InvalidateConnectionTest();
            if (!_nameOwnedByUser)
            {
                ApplySuggestedName();
                UpdateSteps();
            }
        }

        /// <summary>监听编辑控件变更，使保存按钮在参数改动后重新禁用。</summary>
        private void WireEditorChangeHandlers(ParameterEditor editor)
        {
            if (editor == null) return;
            Control control = editor.Control;
            if (control is TextBox textBox)
            {
                textBox.TextChanged += (sender, args) => OnParameterEdited();
            }
            else if (control is ComboBox comboBox)
            {
                comboBox.SelectedIndexChanged += (sender, args) => OnParameterEdited();
            }
            else if (control is CheckBox checkBox)
            {
                checkBox.CheckedChanged += (sender, args) => OnParameterEdited();
            }
        }

        private void CaptureEditorValues()
        {
            foreach (KeyValuePair<string, ParameterEditor> pair in _editors)
            {
                _storedParameters[pair.Key] = pair.Value.GetValue() ?? string.Empty;
            }
        }

        private bool IsParameterVisible(ParameterDefinition definition)
        {
            if (definition == null || string.IsNullOrEmpty(definition.VisibleWhenKey)) return true;
            return string.Equals(
                CurrentParameterValue(definition.VisibleWhenKey),
                definition.VisibleWhenValue,
                StringComparison.OrdinalIgnoreCase);
        }

        private string CurrentParameterValue(ParameterDefinition definition)
        {
            return CurrentParameterValue(definition.Key, definition.DefaultValue);
        }

        private string CurrentParameterValue(string key, object defaultValue = null)
        {
            if (_editors.TryGetValue(key, out ParameterEditor editor))
            {
                return editor.GetValue() ?? string.Empty;
            }

            if (_storedParameters.TryGetValue(key, out string stored))
            {
                return stored ?? string.Empty;
            }

            if (defaultValue == null && SelectedProvider != null)
            {
                ParameterDefinition definition = SelectedProvider.ConnectionParameters.FirstOrDefault(item =>
                    string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
                defaultValue = definition?.DefaultValue;
            }

            return Convert.ToString(defaultValue, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        /// <summary>按当前类型显示或收起隔断线以下的内容，并刷新类型悬停。</summary>
        /// <remarks>未选具体类型时整块隐藏。必须在界面线程调用。</remarks>
        private void UpdateDetailChrome()
        {
            IDataSourceProvider provider = SelectedProvider;
            bool selected = provider != null;
            _detailHost.Visible = selected;
            _jdbcEnvironmentButton.Visible = IsJdbcSelected();
            AttachTip(_providerLabel, _provider, "provider");
            UpdateSteps();
        }

        /// <summary>按当前进度重画步骤条。当前步加粗并使用系统高亮色。</summary>
        /// <remarks>步骤不能点击。切换类型时步骤个数会变，旧标签先还原字体再释放，避免带走共用的粗体。</remarks>
        private void UpdateSteps()
        {
            string[] titles = IsJdbcSelected()
                ? AppPresentation.JdbcConnectionStepTitles
                : AppPresentation.ConnectionStepTitles;
            int current = CurrentStep();
            while (_steps.Controls.Count > 0)
            {
                Control child = _steps.Controls[0];
                _steps.Controls.RemoveAt(0);
                child.Font = Font;
                child.Dispose();
            }

            for (int index = 0; index < titles.Length; index++)
            {
                if (index > 0)
                {
                    _steps.Controls.Add(new Label
                    {
                        Text = "→",
                        AutoSize = true,
                        ForeColor = SystemColors.GrayText,
                        Margin = new Padding(8, 2, 8, 0)
                    });
                }

                int step = index + 1;
                Label title = new Label
                {
                    Text = step.ToString(CultureInfo.InvariantCulture) + " " + titles[index],
                    AutoSize = true,
                    Margin = new Padding(0, 0, 0, 0)
                };
                if (step == current)
                {
                    title.Font = _stepCurrentFont;
                    title.ForeColor = AppPresentation.LinkColor;
                }
                else if (step < current)
                {
                    title.ForeColor = SystemColors.WindowText;
                }
                else
                {
                    title.ForeColor = SystemColors.GrayText;
                }

                _steps.Controls.Add(title);
            }
        }

        /// <summary>返回第一个还没完成的步骤。测试已成功时停在保存。</summary>
        /// <returns>从 1 开始的步骤号。</returns>
        private int CurrentStep()
        {
            if (SelectedProvider == null) return 1;
            bool jdbc = IsJdbcSelected();
            if (jdbc && !_javaFound) return 2;
            if (!ParametersComplete()) return jdbc ? 3 : 2;
            if (!_connectionTestPassed) return jdbc ? 4 : 3;
            return jdbc ? 5 : 4;
        }

        /// <summary>显示名称和当前可见必填项都有内容时，填写参数这一步才算完成。</summary>
        /// <returns>可以进入测试时为 true。布尔项始终算已填。</returns>
        private bool ParametersComplete()
        {
            if (string.IsNullOrWhiteSpace(_name.Text)) return false;
            IDataSourceProvider provider = SelectedProvider;
            if (provider == null) return false;
            foreach (ParameterDefinition definition in provider.ConnectionParameters)
            {
                if (definition == null || !definition.IsRequired || !IsParameterVisible(definition)) continue;
                if (definition.ValueType == ParameterValueType.Boolean) continue;
                if (string.IsNullOrWhiteSpace(CurrentParameterValue(definition))) return false;
            }

            return true;
        }

        /// <summary>把一句结果写到底部状态行。</summary>
        /// <param name="color">成功用深绿，失败用深红，取消用灰色。</param>
        /// <param name="message">要显示的文字。多条错误用换行分开。</param>
        private void ShowStatus(Color color, string message)
        {
            _status.ForeColor = color;
            _status.Text = message ?? string.Empty;
        }

        /// <summary>清掉底部状态行。字段变更后调用，避免过期红字留着。</summary>
        private void ClearStatus()
        {
            _status.Text = string.Empty;
        }

        /// <summary>当前是否选中 JDBC 数据源。</summary>
        private bool IsJdbcSelected()
        {
            return string.Equals(
                SelectedProvider?.ProviderId,
                JdbcConnectionComposer.ProviderId,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>按已保存路径加快速档查找 java.exe，不扫描 C 盘。</summary>
        /// <returns>查找结果。</returns>
        private JavaResolution ResolveConfiguredJava()
        {
            return JavaRuntimeProbe.Resolve(_jdbcEnvironment.LoadJavaPath());
        }

        /// <summary>刷新 JDBC 行上的 Java 状态；已找到 Java 或测试期间禁用环境配置按钮，不弹窗。</summary>
        /// <param name="promptIfMissing">为 true 且未找到 Java 时，在底部用红字提示先配置环境。</param>
        /// <returns>已找到可用 java.exe 时为 true。非 JDBC 时直接为 true。</returns>
        /// <remarks>只按已保存路径做快速查找，不扫描磁盘。必须在界面线程调用。</remarks>
        private bool RefreshJdbcJavaUi(bool promptIfMissing)
        {
            if (!IsJdbcSelected())
            {
                _javaFound = true;
                _jdbcRow.Visible = false;
                _parameters.Enabled = true;
                _testButton.Enabled = !_testing && SelectedProvider != null;
                return true;
            }

            _jdbcRow.Visible = true;
            JavaResolution resolution = ResolveConfiguredJava();
            _javaFound = resolution.Found;
            _jdbcEnvironmentButton.Enabled = !_javaFound && !_testing;
            _parameters.Enabled = _javaFound && !_testing;
            _testButton.Enabled = _javaFound && !_testing;
            if (!_javaFound)
            {
                _connectionTestPassed = false;
                _saveButton.Enabled = false;
            }
            if (resolution.Found)
            {
                _jdbcStatus.ForeColor = Color.DarkGreen;
                _jdbcStatus.Text = AppPresentation.JdbcJavaFound;
                UpdateSteps();
                return true;
            }

            _jdbcStatus.ForeColor = Color.DarkRed;
            _jdbcStatus.Text = AppPresentation.JdbcJavaMissing;
            UpdateSteps();
            if (promptIfMissing)
            {
                ShowStatus(
                    Color.DarkRed,
                    AppPresentation.JdbcJavaTestBlocked);
            }

            return false;
        }

        /// <summary>在用户未改名称时，按类型和已填内容写入建议显示名称。</summary>
        private void ApplySuggestedName()
        {
            if (_nameOwnedByUser) return;
            string suggested = BuildSuggestedName();
            if (string.IsNullOrEmpty(suggested)) return;
            _updatingName = true;
            try
            {
                _lastAutoName = suggested;
                if (!string.Equals(_name.Text, suggested, StringComparison.Ordinal))
                {
                    _name.Text = suggested;
                }
            }
            finally
            {
                _updatingName = false;
            }
        }

        /// <summary>按当前类型和参数拼建议名称。缺段则省略。</summary>
        private string BuildSuggestedName()
        {
            IDataSourceProvider provider = SelectedProvider;
            if (provider == null) return string.Empty;

            if (IsJdbcSelected())
            {
                string fromUrl = ExtractJdbcNameHint(CurrentParameterValue(JdbcParameterKeys.JdbcUrl));
                return string.IsNullOrEmpty(fromUrl) ? "JDBC" : "JDBC-" + fromUrl;
            }

            string title = AppPresentation.ConnectionProviderTitle(provider.ProviderId);
            string filePath = CurrentParameterValue(DatabaseParameterKeys.FilePath);
            if (!string.IsNullOrWhiteSpace(filePath)
                && !(string.Equals(provider.ProviderId, "duckdb", StringComparison.OrdinalIgnoreCase)
                    && DuckDbProvider.IsInMemoryPath(filePath)))
            {
                string fileName = TryGetFileNameWithoutExtension(filePath);
                return string.IsNullOrWhiteSpace(fileName) ? title : title + "-" + fileName;
            }

            List<string> parts = new List<string> { title };
            string host = CurrentParameterValue(DatabaseParameterKeys.Host);
            if (!string.IsNullOrWhiteSpace(host) &&
                !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(host.Trim());
            }

            string database = CurrentParameterValue(DatabaseParameterKeys.Database);
            if (!string.IsNullOrWhiteSpace(database))
            {
                parts.Add(database.Trim());
            }

            return string.Join("-", parts);
        }

        /// <summary>从 JDBC URL 里尽量抽出主机或库名，供建议显示名称使用。</summary>
        private static string ExtractJdbcNameHint(string jdbcUrl)
        {
            if (string.IsNullOrWhiteSpace(jdbcUrl)) return string.Empty;
            Match host = Regex.Match(jdbcUrl, @"[@/](?://)?([^:/;?\s]+)");
            if (!host.Success) return string.Empty;
            string value = host.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(value) ||
                string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return value.Length > 40 ? value.Substring(0, 40) : value;
        }

        /// <summary>安全提取文件名（不含扩展名）；输入包含非法路径字符时返回空字符串，避免打断编辑。</summary>
        private static string TryGetFileNameWithoutExtension(string filePath)
        {
            try
            {
                return Path.GetFileNameWithoutExtension(filePath);
            }
            catch (ArgumentException)
            {
                // 建议名称仅作输入辅助，编辑期间出现非法路径字符（如 :memory:）时回退默认名称。
                return string.Empty;
            }
        }

        private void AttachTip(Control label, Control control, string fieldKey)
        {
            string tip = AppPresentation.ConnectionFieldTip(SelectedProvider?.ProviderId, fieldKey);
            if (string.IsNullOrEmpty(tip)) return;
            if (label != null) _tips.SetToolTip(label, tip);
            if (control != null) _tips.SetToolTip(control, tip);
        }

        private ParameterEditor CreateEditor(ParameterDefinition definition)
        {
            if (definition.ValueType == ParameterValueType.Boolean)
            {
                CheckBox checkBox = new CheckBox { AutoSize = true, Anchor = AnchorStyles.Left };
                return new ParameterEditor(
                    checkBox,
                    null,
                    value => checkBox.Checked = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase),
                    () => checkBox.Checked ? "true" : "false");
            }

            if (definition.ValueType == ParameterValueType.Choice)
            {
                ComboBox choice = new ComboBox
                {
                    Dock = DockStyle.Fill,
                    DropDownStyle = ComboBoxStyle.DropDownList
                };
                choice.Items.AddRange(definition.Choices.Cast<object>().ToArray());
                return new ParameterEditor(
                    choice,
                    null,
                    value => choice.SelectedItem = definition.Choices.FirstOrDefault(item =>
                        string.Equals(item, value, StringComparison.OrdinalIgnoreCase)),
                    () => Convert.ToString(choice.SelectedItem, CultureInfo.InvariantCulture) ?? string.Empty);
            }

            TextBox textBox = new TextBox
            {
                Dock = DockStyle.Fill,
                UseSystemPasswordChar = definition.ValueType == ParameterValueType.Password
            };
            if (string.Equals(definition.Key, DatabaseParameterKeys.Host, StringComparison.OrdinalIgnoreCase))
            {
                AppPresentation.SetCueBanner(textBox, AppPresentation.ConnectionHostCue);
            }
            else if (string.Equals(definition.Key, DatabaseParameterKeys.FilePath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(SelectedProvider?.ProviderId, "duckdb", StringComparison.OrdinalIgnoreCase))
            {
                AppPresentation.SetCueBanner(textBox, AppPresentation.DuckDbFilePathCue);
            }

            Control auxiliary = null;
            if (definition.ValueType == ParameterValueType.FilePath)
            {
                Button browse = new ActionButton("浏览…", false) { Compact = true };
                browse.Click += (sender, args) =>
                {
                    string initialFile = string.Equals(SelectedProvider?.ProviderId, "duckdb", StringComparison.OrdinalIgnoreCase)
                        && DuckDbProvider.IsInMemoryPath(textBox.Text)
                        ? string.Empty
                        : textBox.Text;
                    using (OpenFileDialog dialog = new OpenFileDialog { FileName = initialFile })
                    {
                        if (dialog.ShowDialog() == DialogResult.OK) textBox.Text = dialog.FileName;
                    }
                };
                auxiliary = browse;
            }

            return new ParameterEditor(textBox, auxiliary, value => textBox.Text = value, () => textBox.Text.Trim());
        }

        /// <summary>在 UI 线程校验并模态测试连接；进度内保留完整异常且不重复弹框，进度外错误由本事件报告。</summary>
        /// <remarks>每次尝试先撤销保存资格。结束后恢复界面，恢复失败不得覆盖测试或取消的原始异常；reported 仅属于本次进度委托。</remarks>
        private void TestButtonClick(object sender, EventArgs e)
        {
            if (_testing) return;
            bool reported = false;
            try
            {
                _connectionTestPassed = false;
                _saveButton.Enabled = false;
                if (!RefreshJdbcJavaUi(true)) return;
                if (!TryCreateProfile(out ConnectionProfile profile, true)) return;

                Exception failure = null;
                try
                {
                    _testing = true;
                    _jdbcEnvironmentButton.Enabled = false;
                    _testButton.Enabled = false;
                    _saveButton.Enabled = false;
                    _provider.Enabled = false;
                    _parameters.Enabled = false;
                    ConnectionTestResult result = _operationRunner.Run(
                        this,
                        "测试连接",
                        true,
                        async (progress, cancellationToken) =>
                        {
                            reported = true;
                            return await _executionService.TestConnectionAsync(
                                profile.CreateSnapshot(),
                                Guid.NewGuid().ToString("N"),
                                progress,
                                cancellationToken);
                        });
                    reported = false;
                    ShowStatus(
                        result.Succeeded ? Color.DarkGreen : Color.DarkRed,
                        result.Message + "（" + result.Elapsed.TotalSeconds.ToString("0.0") + " 秒）");
                    _connectionTestPassed = result.Succeeded;
                    _saveButton.Enabled = result.Succeeded;
                    UpdateSteps();
                }
                catch (Exception exception)
                {
                    failure = exception;
                    throw;
                }
                finally
                {
                    try
                    {
                        _testing = false;
                        _provider.Enabled = true;
                        RefreshJdbcJavaUi(false);
                        UpdateSteps();
                    }
                    catch (Exception) when (failure != null)
                    {
                        // 恢复属于失败清理，不让它覆盖进度已报告的主错误或正常取消。
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _connectionTestPassed = false;
                _saveButton.Enabled = false;
                ShowStatus(SystemColors.GrayText, "连接测试已取消。");
            }
            catch (Exception exception)
            {
                _connectionTestPassed = false;
                _saveButton.Enabled = false;
                ShowStatus(Color.DarkRed, "连接测试失败。");
                if (!reported) MessageDialog.Error(this, exception);
            }
        }

        /// <summary>从多个驱动类中选择一个；沿用公共窗口骨架与弹窗底栏，不记忆尺寸或连接设置。</summary>
        private sealed class DriverClassChoiceForm : AppForm
        {
            private readonly ListBox _list = new ListBox { BorderStyle = BorderStyle.None, IntegralHeight = false };
            private readonly Panel _content = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            private readonly DialogActionBar _actionBar;
            private readonly TableLayoutPanel _shell;

            /// <summary>在 UI 线程创建可滚动列表的小窗，默认选中第一项。</summary>
            /// <param name="names">至少包含一项的驱动类名称。</param>
            public DriverClassChoiceForm(IReadOnlyList<string> names)
            {
                InitializeWindow("选择驱动类", 480, 280, Size.Empty, FormStartPosition.CenterParent);
                FormBorderStyle = FormBorderStyle.Sizable;
                MaximizeBox = false;
                MinimizeBox = false;
                _list.Items.AddRange(names.Cast<object>().ToArray());
                _list.SelectedIndex = 0;
                DialogActionButton ok = new DialogActionButton("确定", DialogResult.OK, true);
                DialogActionButton cancel = new DialogActionButton("取消", DialogResult.Cancel, false);
                _actionBar = new DialogActionBar(ok, cancel);
                _content.Controls.Add(LightBorder.Wrap(_list));
                _shell = DialogActionBar.CreateShell(_content, _actionBar);
                Controls.Add(_shell);
                AcceptButton = ok;
                CancelButton = cancel;
            }

            /// <summary>当前选中的驱动类；没有选中时为空字符串。</summary>
            public string SelectedName => Convert.ToString(_list.SelectedItem) ?? string.Empty;

            /// <summary>首次显示前按实际 DPI 更新留白与底栏高度。</summary>
            protected override void PrepareFirstShow()
            {
                base.PrepareFirstShow();
                UpdateMetrics();
            }

            /// <summary>显示环境变化后重新测量留白与底栏高度。</summary>
            protected override void OnDisplayEnvironmentChanged()
            {
                base.OnDisplayEnvironmentChanged();
                UpdateMetrics();
            }

            private void UpdateMetrics()
            {
                if (_shell == null || IsDisposed || Disposing) return;
                _content.Padding = new Padding(ScaleLogical(this, 12));
                DialogActionBar.UpdateBarHeight(_shell, _actionBar, this);
            }
        }
        /// <summary>字体变化时替换步骤强调字体，所有标签换用新实例后释放旧实例。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_stepCurrentFont == null || IsDisposed || Disposing) return;
            Font previous = _stepCurrentFont;
            _stepCurrentFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            foreach (Control child in _steps.Controls)
                child.Font = ReferenceEquals(child.Font, previous) ? _stepCurrentFont : Font;
            previous.Dispose();
        }

        /// <summary>子控件停止绘制后释放本窗拥有的步骤字体和提示，未显示即释放也不泄漏。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            _tips.Dispose();
            if (_stepCurrentFont != null) _stepCurrentFont.Dispose();
            _stepCurrentFont = null;
        }

        /// <summary>重新检查 Java 前置条件，仅把本次测试成功的连接交给调用方持久化。</summary>
        private void SaveButtonClick(object sender, EventArgs e)
        {
            if (_testing || !RefreshJdbcJavaUi(true)) return;
            if (!_connectionTestPassed)
            {
                ShowStatus(Color.DarkRed, AppPresentation.ConnectionTestBeforeSave);
                return;
            }

            if (!TryCreateProfile(out ConnectionProfile profile, true)) return;
            Profile = profile;
            DialogResult = DialogResult.OK;
            Close();
        }

        private bool TryCreateProfile(out ConnectionProfile profile, bool showValidation)
        {
            profile = null;
            IDataSourceProvider provider = SelectedProvider;
            if (provider == null)
            {
                return ValidationFailure("请选择数据源类型。", showValidation, _provider);
            }
            if (string.IsNullOrWhiteSpace(_name.Text))
            {
                return ValidationFailure("请输入显示名称。", showValidation, _name);
            }

            string trimmedName = _name.Text.Trim();
            bool nameTaken = _connections.GetAll().Any(item =>
                !string.Equals(item.Id, _profileId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Name, trimmedName, StringComparison.CurrentCultureIgnoreCase));
            if (nameTaken)
            {
                return ValidationFailure("已存在同名连接方案。", showValidation, _name);
            }

            CaptureEditorValues();
            Dictionary<string, string> parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (ParameterDefinition definition in provider.ConnectionParameters)
            {
                parameters[definition.Key] = _storedParameters.TryGetValue(definition.Key, out string value)
                    ? value ?? string.Empty
                    : Convert.ToString(definition.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty;
            }
            profile = new ConnectionProfile
            {
                Id = _profileId,
                Name = trimmedName,
                ProviderId = provider.ProviderId,
                Parameters = parameters
            };

            IReadOnlyList<string> errors = provider.ValidateConnection(profile.CreateSnapshot());
            if (errors.Count > 0)
            {
                profile = null;
                return ValidationFailure(string.Join(Environment.NewLine, errors), showValidation, FirstEmptyRequiredControl());
            }
            return true;
        }

        /// <summary>把校验失败写到底部，并把焦点放到对应输入框。</summary>
        /// <param name="message">红字内容。多条错误已用换行拼好。</param>
        /// <param name="showValidation">为 false 时只返回失败，不改界面。</param>
        /// <param name="focusTarget">要聚焦的控件。为空时不移动焦点。</param>
        /// <returns>始终为 false，便于调用方直接返回。</returns>
        private bool ValidationFailure(string message, bool showValidation, Control focusTarget)
        {
            if (showValidation)
            {
                ShowStatus(Color.DarkRed, message);
                focusTarget?.Focus();
            }
            return false;
        }

        /// <summary>找第一个还空着的可见必填项，供校验失败时聚焦。</summary>
        /// <returns>对应编辑控件；名称和必填项都有值时为空。</returns>
        private Control FirstEmptyRequiredControl()
        {
            if (string.IsNullOrWhiteSpace(_name.Text)) return _name;
            IDataSourceProvider provider = SelectedProvider;
            if (provider == null) return _provider;
            foreach (ParameterDefinition definition in provider.ConnectionParameters)
            {
                if (definition == null || !definition.IsRequired || !IsParameterVisible(definition)) continue;
                if (definition.ValueType == ParameterValueType.Boolean) continue;
                if (!string.IsNullOrWhiteSpace(CurrentParameterValue(definition))) continue;
                ParameterEditor editor;
                if (_editors.TryGetValue(definition.Key, out editor)) return editor.Control;
            }

            return null;
        }

        private IDataSourceProvider SelectedProvider => (_provider.SelectedItem as ProviderItem)?.Provider;

        /// <summary>为下拉框包装数据源提供程序及其用户可见标题。</summary>
        private sealed class ProviderItem
        {
            public ProviderItem(IDataSourceProvider provider)
            {
                Provider = provider;
            }

            /// <summary>具体数据源。新建时的「请选择」没有提供程序。</summary>
            public IDataSourceProvider Provider { get; }

            /// <summary>下拉显示的标题。占位项用「请选择」，其余来自 AppPresentation。</summary>
            public string DisplayName
            {
                get
                {
                    return Provider == null
                        ? AppPresentation.ConnectionProviderPlaceholder
                        : AppPresentation.ConnectionProviderTitle(Provider.ProviderId);
                }
            }
        }

        /// <summary>统一封装不同类型参数控件的取值和赋值操作。</summary>
        private sealed class ParameterEditor
        {
            private readonly Action<string> _setValue;
            private readonly Func<string> _getValue;

            public ParameterEditor(Control control, Control auxiliaryControl, Action<string> setValue, Func<string> getValue)
            {
                Control = control;
                AuxiliaryControl = auxiliaryControl;
                _setValue = setValue;
                _getValue = getValue;
            }

            public Control Control { get; }
            public Control AuxiliaryControl { get; }
            public void SetValue(string value) => _setValue(value);
            public string GetValue() => _getValue();
        }
    }
}
