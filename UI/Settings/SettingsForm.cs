using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;
using DB2Sheet.Services;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>承载设置导航和独立页面，不承担跨仓储保存事务。</summary>
    /// <remarks>在 UI 线程以模态方式显示；页面延迟创建并由本窗统一释放，切页保留输入。</remarks>
    public sealed class SettingsForm : AppForm
    {
        private readonly Dictionary<string, Func<SettingsPage>> _factories;
        private readonly Dictionary<string, SettingsPage> _pages = new Dictionary<string, SettingsPage>();
        private readonly Dictionary<string, SettingsNavigationButton> _navigation = new Dictionary<string, SettingsNavigationButton>();
        private readonly List<Image> _icons = new List<Image>();
        private readonly Font _navigationFont = AppPresentation.CreateUiFont(AppPresentation.SettingsNavigationFontSize);
        private readonly Font _navigationSelectedFont = AppPresentation.CreateUiFont(AppPresentation.SettingsNavigationFontSize, FontStyle.Bold);
        private readonly Panel _content = new Panel { Dock = DockStyle.Fill };
        private readonly Label _heading;
        private readonly WrapLabel _description;
        private readonly ToolTip _tips = new ToolTip();
        private readonly WorkspaceNoticePopup _workspaceNotice = new WorkspaceNoticePopup();
        private readonly ISettingsRegistry _registry;
        private readonly string _initialCategory;
        private readonly string _initialKey;
        private string _currentPage;
        private bool _preparing;
        private bool _initialFocusPending = true;
        private HostEnvironmentInfo _environment;
        private TableLayoutPanel _navigationRows;
        private TableLayoutPanel _navigationHost;
        private TableLayoutPanel _body;
        private Panel _aboutSeparator;
        private TableLayoutPanel _columns;
        private bool _updatingDisplayLayout;
        private int _iconSize;

        /// <summary>只在准备阶段推迟首帧；直接模态打开时不保持透明。</summary>
        protected override bool DeferFirstShow { get { return _preparing; } }

        /// <summary>透明准备时不抢占焦点。</summary>
        protected override bool ShowWithoutActivation { get { return _preparing; } }

        /// <summary>创建统一设置骨架；初始页面由准备阶段创建，不启动检测或联网操作。</summary>
        /// <remarks>注入服务由调用方持有，本窗仅拥有创建的页面、图像和提示组件。</remarks>
        public SettingsForm(ISettingsRegistry registry, ISettingsStore settings,
            IConnectionProfileRepository connections, IProviderRegistry providers,
            IDataSourceExecutionService executionService, IOperationRunner runner,
            IJdbcEnvironmentStore jdbc, AiAssistant assistant, ApplicationPaths paths,
            IQueryProfileRepository queries, string initialCategory = null, string initialKey = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (runner == null) throw new ArgumentNullException(nameof(runner));
            _initialCategory = initialCategory;
            _initialKey = initialKey;
            AutoScaleMode = AutoScaleMode.None;
            InitializeWindow(AppPresentation.SettingsButtonText, 1280, 860,
                new Size(1040, 700), settings, "Settings");
            _factories = new Dictionary<string, Func<SettingsPage>>
            {
                ["Connections"] = () => new ConnectionProfilesPage(connections, providers, executionService,
                    runner, settings, jdbc, null, () =>
                    {
                        try { Navigate("JdbcEnvironment"); }
                        catch (Exception exception) { MessageDialog.Error(this, exception); }
                    }),
                ["JdbcEnvironment"] = () => new JdbcEnvironmentPage(jdbc, settings, runner),
                ["SqlQuery"] = () => new SettingsParametersPage(registry, settings),
                ["AiModels"] = () => new AiModelSettingsPage(assistant, runner, settings),
                ["AiSkills"] = () => new AiSkillSettingsPage(assistant, settings),
                ["LocalData"] = () => new LocalDataPage(paths, queries),
                ["About"] = () => new AboutSettingsPage(_environment)
            };

            TableLayoutPanel navigation = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Margin = new Padding(0)
            };
            navigation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _navigationRows = navigation;
            string[] ids = { "Connections", "JdbcEnvironment", "SqlQuery", "AiModels", "AiSkills", "LocalData" };
            string[] icons = { "icon_nav_connect.png", "icon_nav_java.png", "icon_nav_param.png", "icon_nav_llm.png", "icon_book_grey.png", "icon_nav_other.png" };
            for (int index = 0; index < ids.Length; index++)
            {
                if (index == 3 || index == 5)
                {
                    Panel separator = new Panel { Height = 1, Dock = DockStyle.Top,
                        BackColor = AppPresentation.SoftBorderColor,
                        Margin = new Padding(AppPresentation.SettingsNavigationPillInsetX + 4,
                            AppPresentation.SettingsNavigationSeparatorGap,
                            AppPresentation.SettingsNavigationPillInsetX + 4,
                            AppPresentation.SettingsNavigationSeparatorGap) };
                    navigation.RowStyles.Add(new RowStyle(SizeType.Absolute, AppPresentation.SettingsNavigationGroupHeight));
                    navigation.Controls.Add(separator, 0, navigation.RowCount++);
                }
                string id = ids[index];
                Image icon = DatabaseTreeImageCatalog.LoadActionIcon(icons[index], AppPresentation.SettingsNavigationIconSize);
                _icons.Add(icon);
                SettingsNavigationButton button = new SettingsNavigationButton
                {
                    Text = AppPresentation.SettingsPageTitle(id),
                    Image = icon,
                    Font = _navigationFont,
                    SelectedFont = _navigationSelectedFont,
                    Height = AppPresentation.SettingsNavigationHeight,
                    Margin = new Padding(0, 0, 0, AppPresentation.SettingsNavigationItemGap)
                };
                button.Click += (sender, args) =>
                {
                    try { Navigate(id); }
                    catch (Exception exception) { MessageDialog.Error(this, exception); }
                };
                _tips.SetToolTip(button, AppPresentation.SettingsPageTip(id));
                _navigation.Add(id, button);
                navigation.RowStyles.Add(new RowStyle(SizeType.Absolute,
                    AppPresentation.SettingsNavigationHeight + AppPresentation.SettingsNavigationItemGap));
                navigation.Controls.Add(button, 0, navigation.RowCount++);
            }
            Image aboutIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_info.png", AppPresentation.SettingsNavigationIconSize);
            _icons.Add(aboutIcon);
            _aboutSeparator = new Panel
            {
                Height = 1,
                Dock = DockStyle.Top,
                BackColor = AppPresentation.SoftBorderColor,
                Margin = new Padding(AppPresentation.SettingsNavigationPillInsetX + 4,
                    AppPresentation.SettingsNavigationSeparatorGap,
                    AppPresentation.SettingsNavigationPillInsetX + 4,
                    AppPresentation.SettingsNavigationSeparatorGap)
            };
            SettingsNavigationButton about = new SettingsNavigationButton
            {
                Text = AppPresentation.SettingsPageTitle("About"),
                Image = aboutIcon,
                Font = _navigationFont,
                SelectedFont = _navigationSelectedFont
            };
            about.Click += (sender, args) =>
            {
                try { Navigate("About"); }
                catch (Exception exception) { MessageDialog.Error(this, exception); }
            };
            _navigation.Add("About", about);
            _tips.SetToolTip(about, AppPresentation.SettingsPageTip("About"));
            Panel navigationScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = new Padding(0) };
            navigationScroll.Controls.Add(navigation);
            TableLayoutPanel navigationHost = CreateRootTable(
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.Absolute, AppPresentation.SettingsNavigationGroupHeight),
                new RowStyle(SizeType.Absolute, AppPresentation.SettingsNavigationHeight));
            navigationHost.Padding = new Padding(0, 14, 0, 14);
            navigationHost.Margin = new Padding(0);
            _navigationHost = navigationHost;
            navigationHost.Controls.Add(navigationScroll, 0, 0);
            navigationHost.Controls.Add(_aboutSeparator, 0, 1);
            navigationHost.Controls.Add(about, 0, 2);
            _heading = new Label { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
            _heading.Font = AppPresentation.CreateUiFont(AppPresentation.SettingsHeadingFontSize, FontStyle.Bold);
            _description = new WrapLabel
            {
                Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, AppPresentation.SettingsDescriptionGap), UseMnemonic = false,
                ForeColor = AppPresentation.SettingsPageDescriptionColor
            };
            TableLayoutPanel body = CreateRootTable(new RowStyle(SizeType.AutoSize), new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100));
            body.Padding = new Padding(AppPresentation.SettingsContentPadding, AppPresentation.SettingsHeadingTop,
                AppPresentation.SettingsContentPadding, 18);
            body.Margin = new Padding(0);
            _body = body;
            _content.Margin = new Padding(0);
            body.Controls.Add(_heading, 0, 0);
            body.Controls.Add(_description, 0, 1);
            body.Controls.Add(_content, 0, 2);
            TableLayoutPanel columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
                Margin = new Padding(0), Padding = new Padding(0) };
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, AppPresentation.SettingsNavigationWidth));
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 1));
            columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _columns = columns;
            columns.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            columns.Controls.Add(navigationHost, 0, 0);
            columns.Controls.Add(new Panel { Dock = DockStyle.Fill, Margin = new Padding(0), BackColor = AppPresentation.SoftBorderColor }, 1, 0);
            columns.Controls.Add(body, 2, 0);
            Controls.Add(columns);
            UpdateDisplayLayout();
            VisibleChanged += (sender, args) =>
            {
                if (!Visible || _preparing || !_initialFocusPending || !IsHandleCreated) return;
                QueueDisplayLayout();
                _initialFocusPending = false;
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !Disposing && _currentPage != null)
                        _pages[_currentPage].FocusSetting(_initialKey ?? _initialCategory);
                }));
            };
        }

        /// <summary>透明准备期间不响应排队的显示通知，也不提前恢复最大化。</summary>
        protected override bool IsDisplayPreparation { get { return _preparing; } }

        /// <summary>无记忆时按目标工作区计算舒适高度，不提升已有正常像素尺寸。</summary>
        protected override Size GetDefaultWindowSize(Rectangle area)
        {
            return new Size(ScaleLogical(this, 1280), Math.Min(ScaleLogical(this, 860),
                Math.Max(ScaleLogical(this, 700), (int)(area.Height * .8))));
        }

        /// <summary>在 UI 线程刷新页头说明颜色并测量导航，页面保持自身字体缩放责任。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            if (_description != null) _description.ForeColor = AppPresentation.SettingsPageDescriptionColor;
            UpdateDisplayLayout();
        }

        /// <summary>按最终字体和独立纵向留白测量导航，统一更新分组、吸底行及竖标的 DPI 指标。</summary>
        /// <remarks>仅 UI 线程调用；导航图片先替换全部引用再释放旧图，页面不重复执行全树缩放。</remarks>
        private void UpdateDisplayLayout()
        {
            if (_columns == null || _updatingDisplayLayout) return;
            _updatingDisplayLayout = true;
            SuspendLayout();
            try
            {
                float scale = DeviceDpi / 96F;
                int iconSize = (int)Math.Round(AppPresentation.SettingsNavigationIconSize * scale);
                int iconLeft = (int)Math.Round(AppPresentation.SettingsNavigationIconLeft * scale);
                int textLeft = (int)Math.Round(AppPresentation.SettingsNavigationTextLeft * scale);
                int textRightPixels = (int)Math.Round(AppPresentation.SettingsNavigationTextRightPadding * scale);
                int pillInsetX = (int)Math.Round(AppPresentation.SettingsNavigationPillInsetX * scale);
                int pillRadius = (int)Math.Round(AppPresentation.SettingsNavigationPillRadius * scale);
                int itemGap = (int)Math.Round(AppPresentation.SettingsNavigationItemGap * scale);
                int verticalPadding = (int)Math.Round(AppPresentation.SettingsNavigationVerticalPadding * scale);
                int rowHeight = (int)Math.Round(AppPresentation.SettingsNavigationHeight * scale);
                int width = (int)Math.Round(AppPresentation.SettingsNavigationWidth * scale);
                int indicatorWidth = (int)Math.Round(AppPresentation.SettingsNavigationIndicatorWidth * scale);
                int groupHeight = (int)Math.Round(AppPresentation.SettingsNavigationGroupHeight * scale);
                int separatorHorizontal = pillInsetX + (int)Math.Round(4 * scale);
                foreach (SettingsNavigationButton button in _navigation.Values)
                {
                    Size text = TextRenderer.MeasureText(button.Text, _navigationSelectedFont, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    rowHeight = Math.Max(rowHeight, Math.Max(text.Height, iconSize) + verticalPadding * 2);
                    width = Math.Max(width, textLeft + text.Width + textRightPixels + pillInsetX + SystemInformation.VerticalScrollBarWidth);
                    button.IconSize = iconSize;
                    button.IconLeft = iconLeft;
                    button.TextLeft = textLeft;
                    button.TextRight = textRightPixels;
                    button.IndicatorWidth = indicatorWidth;
                    button.PillInsetX = pillInsetX;
                    button.PillRadius = pillRadius;
                    button.SelectedFont = _navigationSelectedFont;
                }
                if (_iconSize != iconSize)
                {
                    string[] names = { "icon_nav_connect.png", "icon_nav_java.png", "icon_nav_param.png", "icon_nav_llm.png", "icon_book_grey.png", "icon_nav_other.png", "icon_info.png" };
                    string[] ids = { "Connections", "JdbcEnvironment", "SqlQuery", "AiModels", "AiSkills", "LocalData", "About" };
                    List<Image> replacement = new List<Image>();
                    try
                    {
                        foreach (string name in names)
                            replacement.Add(DatabaseTreeImageCatalog.LoadActionIcon(name, iconSize));
                    }
                    catch
                    {
                        foreach (Image image in replacement) image.Dispose();
                        throw;
                    }
                    for (int index = 0; index < ids.Length; index++) _navigation[ids[index]].Image = replacement[index];
                    foreach (Image image in _icons) image.Dispose();
                    _icons.Clear();
                    _icons.AddRange(replacement);
                    _iconSize = iconSize;
                }
                _columns.ColumnStyles[0].Width = width;
                for (int index = 0; index < _navigationRows.RowStyles.Count; index++)
                {
                    Control control = _navigationRows.GetControlFromPosition(0, index);
                    if (control is Button)
                    {
                        control.Margin = new Padding(0, 0, 0, itemGap);
                        _navigationRows.RowStyles[index].Height = rowHeight + itemGap;
                    }
                    else
                    {
                        _navigationRows.RowStyles[index].Height = groupHeight;
                        control.Height = Math.Max(1, (int)Math.Round(scale));
                        int gap = Math.Min((int)Math.Round(AppPresentation.SettingsNavigationSeparatorGap * scale),
                            Math.Max(0, (groupHeight - control.Height) / 2));
                        control.Margin = new Padding(separatorHorizontal, gap, separatorHorizontal, gap);
                        control.BackColor = AppPresentation.SoftBorderColor;
                    }
                }
                if (_aboutSeparator != null)
                {
                    _aboutSeparator.Height = Math.Max(1, (int)Math.Round(scale));
                    int gap = Math.Min((int)Math.Round(AppPresentation.SettingsNavigationSeparatorGap * scale),
                        Math.Max(0, (groupHeight - _aboutSeparator.Height) / 2));
                    _aboutSeparator.Margin = new Padding(separatorHorizontal, gap, separatorHorizontal, gap);
                    _aboutSeparator.BackColor = AppPresentation.SoftBorderColor;
                }
                int navPad = (int)Math.Round(14 * scale);
                _navigationHost.Padding = new Padding(0, navPad, 0, navPad);
                _navigationHost.RowStyles[1].Height = groupHeight;
                _navigationHost.RowStyles[2].Height = rowHeight;
                if (_body != null)
                {
                    int horizontalPad = (int)Math.Round(AppPresentation.SettingsContentPadding * scale);
                    int topPad = (int)Math.Round(AppPresentation.SettingsHeadingTop * scale);
                    int bottomPad = (int)Math.Round(18 * scale);
                    _body.Padding = new Padding(horizontalPad, topPad, horizontalPad, bottomPad);
                }
                if (_description != null)
                {
                    _description.Margin = new Padding(0, (int)Math.Round(4 * scale), 0,
                        (int)Math.Round(AppPresentation.SettingsDescriptionGap * scale));
                }
                foreach (Button button in _navigation.Values) button.Invalidate();
            }
            finally
            {
                ResumeLayout(true);
                _updatingDisplayLayout = false;
            }
        }

        /// <summary>在 UI 线程直接创建宿主及初始页，不使用操作进度窗；成功后将窗体所有权交给调用方。</summary>
        /// <remarks>必须由 UI 线程调用；透明预显示与最终模态显示分别定位，准备时不抢焦点；失败释放半成品并原样上抛。</remarks>
        internal static SettingsForm Prepare(IWin32Window owner, Func<SettingsForm> factory)
        {
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            SettingsForm form = null;
            try
            {
                form = factory();
                form._preparing = true;
                form.Show(owner);
                form.PerformLayout();
                string target = form.ResolvePage(form._initialCategory, form._initialKey);
                form.PreparePage(target, form._initialKey ?? form._initialCategory);
                form.Hide();
                form.RevealFirstShow();
                form._preparing = false;
                return form;
            }
            catch (Exception)
            {
                form?.Dispose();
                throw;
            }
        }

        /// <summary>准备目标页纯数据，在 UI 暂存容器完成 Load 和布局后一次发布；失败释放新页，原页及导航保持不变。</summary>
        /// <remarks>仅 UI 线程调用；关于页的环境快照读取不接触控件或 COM，无同步上下文死锁风险。</remarks>
        private SettingsPage PreparePage(string target, string focus)
        {
            HostEnvironmentInfo environment = target == "About"
                ? HostEnvironmentInfo.ReadAsync().GetAwaiter().GetResult()
                : null;
            SettingsPage candidate = null;
            Panel staging = null;
            try
            {
                if (IsDisposed || Disposing) throw new ObjectDisposedException(nameof(SettingsForm));
                _environment = environment;
                candidate = _factories[target]();
                staging = new Panel { Size = _content.ClientSize, Visible = false };
                Controls.Add(staging);
                staging.Controls.Add(candidate);
                staging.CreateControl();
                IntPtr handle = staging.Handle;
                candidate.CreateControl();
                candidate.PerformLayout();
                // Load 必须在提交前完成，避免页工厂成功而首次显示失败时留下半成品缓存。
                candidate.Visible = true;
                staging.Visible = true;
                staging.SendToBack();
                candidate.PerformLayout();

                string previous = _currentPage;
                try
                {
                    _content.Controls.Add(candidate);
                    candidate.PerformLayout();
                    candidate.FocusSetting(focus);
                    candidate.ActionNoticeRequested += OnPageActionNotice;
                    PublishPage(target, candidate, null);
                    _pages.Add(target, candidate);
                }
                catch
                {
                    candidate.ActionNoticeRequested -= OnPageActionNotice;
                    candidate.Visible = false;
                    _content.Controls.Remove(candidate);
                    if (previous != null) PublishPage(previous, _pages[previous], null);
                    throw;
                }
                return candidate;
            }
            finally
            {
                if (candidate != null && !_pages.ContainsValue(candidate)) candidate.Dispose();
                staging?.Dispose();
            }
        }

        /// <summary>定位页面及字段；运行中的页面不允许被隐藏或重建。</summary>
        public void Navigate(string category, string key = null)
        {
            if (IsDisposed || Disposing || _preparing || _pages.Values.Any(page => page.IsBusy)) return;
            string target = ResolvePage(category, key);
            if (!_pages.TryGetValue(target, out SettingsPage selected))
            {
                _preparing = true;
                UseWaitCursor = true;
                try
                {
                    PreparePage(target, key ?? category);
                }
                finally
                {
                    UseWaitCursor = false;
                    _preparing = false;
                }
                return;
            }
            PublishPage(target, selected, key ?? category);
        }

        /// <summary>在 UI 线程提交已经准备完成的页及导航状态；缓存页不重建或再次探测。</summary>
        private void PublishPage(string target, SettingsPage selected, string focus)
        {
            selected.Visible = true;
            foreach (KeyValuePair<string, SettingsPage> pair in _pages)
                pair.Value.Visible = pair.Key == target;
            selected.BringToFront();
            _heading.Text = AppPresentation.SettingsPageTitle(target);
            _description.Text = AppPresentation.SettingsPageDescription(target);
            _tips.SetToolTip(_heading, AppPresentation.SettingsPageTip(target));
            foreach (KeyValuePair<string, SettingsNavigationButton> pair in _navigation)
            {
                bool active = pair.Key == target;
                pair.Value.Selected = active;
                pair.Value.Invalidate();
            }
            AcceptButton = selected.DefaultButton;
            _currentPage = target;
            if (focus != null) selected.FocusSetting(focus);
        }

        /// <summary>保留旧分类和按键快捷入口，导航名称不参与持久化。</summary>
        private string ResolvePage(string category, string key)
        {
            var definition = string.IsNullOrEmpty(key) ? null : _registry.GetByKey(key);
            if (definition != null && !definition.Key.StartsWith("session.", StringComparison.OrdinalIgnoreCase))
                category = definition.Category;
            if (category == "查询" || category == "Excel" || category == "批量") return "SqlQuery";
            return category != null && _factories.ContainsKey(category) ? category : "Connections";
        }

        /// <summary>所有关闭路径统一检查忙碌和草稿，不撤销已经生效的操作。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_preparing || _pages.Values.Any(page => page.IsBusy))
            {
                e.Cancel = true;
                MessageDialog.Warn(this, AppPresentation.SettingsBusyText);
            }
            else
            {
                string[] dirty = _pages.Where(pair => pair.Value.HasChanges).Select(pair => pair.Key).ToArray();
                if (dirty.Length > 0)
                {
                    DialogResult result = MessageDialog.Show(this, new MessageOptions
                    {
                        Kind = MessageKind.Warning, Title = AppPresentation.SettingsButtonText,
                        Body = string.Format(AppPresentation.SettingsUnsavedFormat,
                            string.Join("、", dirty.Select(AppPresentation.SettingsPageTitle))),
                        Buttons = new[] { new MessageButton(AppPresentation.SettingsDiscardText, DialogResult.Yes),
                            new MessageButton(AppPresentation.SettingsReturnText, DialogResult.Cancel) }, DefaultButton = 1
                    });
                    if (result != DialogResult.Yes)
                    {
                        e.Cancel = true;
                        Navigate(dirty[0]);
                    }
                }
            }
            if (e.Cancel) DialogResult = DialogResult.None;
            base.OnFormClosing(e);
        }

        /// <summary>转发当前设置页上报的操作完成轻提示到内容区顶部。</summary>
        private void OnPageActionNotice(object sender, string message)
        {
            if (IsDisposed || !Visible || string.IsNullOrWhiteSpace(message)) return;
            _workspaceNotice.ShowNotice(_content, message, this);
        }

        /// <summary>保留 Esc 关闭设置窗的键盘契约，触发与右上角关闭一致的忙碌及草稿检查。</summary>
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        /// <summary>先释放页面和导航控件，再释放它们引用的共享图像与字体。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (SettingsPage page in _pages.Values)
                    page.ActionNoticeRequested -= OnPageActionNotice;
                _workspaceNotice?.Dispose();
            }
            Font headingFont = disposing ? _heading?.Font : null;
            base.Dispose(disposing);
            if (disposing)
            {
                _tips.Dispose();
                foreach (Image icon in _icons) icon.Dispose();
                _navigationFont.Dispose();
                _navigationSelectedFont.Dispose();
                headingFont?.Dispose();
            }
        }
    }
}
