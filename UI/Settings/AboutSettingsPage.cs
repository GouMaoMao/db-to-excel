using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>展示本机环境、开源仓库，以及是否有新版本。</summary>
    /// <remarks>
    /// 由设置宿主在界面线程创建和释放，不拥有窗口尺寸或关闭行为。
    /// 每张卡片只用一张信息表；构建期间暂停布局，滚动宽度合并后只收敛一次。
    /// 正文按卡片宽度折行，仅页面外层纵向滚动；更新提示只改版本区高度。
    /// 环境文字来自调用方传入的快照，本页不读注册表、不发起版本请求。
    /// 发现新版本时只交给系统浏览器下载官方附件，不在插件进程创建安装包；打开失败显示详情。
    /// 后台检查失败只改状态文字。
    /// </remarks>
    public sealed class AboutSettingsPage : SettingsPage
    {
        private const int RowHeight = 52;

        private readonly ToolTip _tips = new ToolTip();
        private readonly List<Image> _images = new List<Image>();
        private readonly Label _status;
        private readonly WrapLabel _restartHint;
        private readonly Button _downloadButton;
        private ReleaseUpdateSnapshot _displaySnapshot;
        private readonly TableLayoutPanel _versionContent;
        private readonly Panel _scroll;
        private readonly TableLayoutPanel _body;
        private Control _downloadActions;
        private bool _layoutQueued;
        private volatile bool _released;

        /// <summary>使用后台准备的纯数据创建控件，并订阅已有版本检查，不访问注册表或发起网络请求。</summary>
        /// <param name="environment">进程内环境快照；控件及图像仍由本页在 UI 线程创建并释放。</param>
        internal AboutSettingsPage(HostEnvironmentInfo environment)
        {
            if (environment == null) throw new ArgumentNullException(nameof(environment));

            SuspendLayout();
            BackColor = AppPresentation.WorkspaceBackColor;
            _status = new WrapLabel
            {
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, AppPresentation.AboutUpdateSpacing, 0, 0),
                Text = AppPresentation.AboutChecking
            };
            _downloadButton = CreatePrimaryButton(AppPresentation.AboutDownload);
            _downloadButton.Visible = false;
            _downloadButton.Tag = "SettingsDedicatedTip";
            _restartHint = new WrapLabel
            {
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 8, 0, 0),
                Text = AppPresentation.AboutRestartHint,
                Visible = false
            };
            _tips.SetToolTip(_downloadButton, AppPresentation.AboutDownloadTip);
            _versionContent = CreateVersionLine(environment.ProductVersion);
            TableLayoutPanel versionRows = CreateInfoTable();
            AddInfoRow(versionRows, LoadRocket(), AppPresentation.AboutProductCaption, _versionContent);
            versionRows.ResumeLayout(false);
            Control version = CreateCard(AppPresentation.AboutVersionHeading, versionRows, true);
            TableLayoutPanel localRows = CreateInfoTable();
            AddInfoRow(localRows, LoadIcon("icon_windows.png"), AppPresentation.AboutOsCaption, CreateValue(environment.OperatingSystem), false);
            AddInfoRow(localRows, LoadIcon("icon_excel.png"), AppPresentation.AboutOfficeCaption, CreateValue(environment.Office), true);
            AddInfoRow(localRows, LoadIcon("icon_wps.png"), AppPresentation.AboutWpsCaption, CreateValue(environment.Wps), true);
            localRows.ResumeLayout(false);
            Control local = CreateCard(AppPresentation.AboutLocalHeading, localRows, true);
            TableLayoutPanel sourceRows = CreateInfoTable();
            AddInfoRow(sourceRows, LoadIcon("icon_github.png"), AppPresentation.AboutGitHubCaption,
                CreateLink(AppPresentation.AboutGitHubUrl, AppPresentation.AboutGitHubTip), false);
            AddInfoRow(sourceRows, LoadIcon("icon_gitee.png"), AppPresentation.AboutGiteeCaption,
                CreateLink(AppPresentation.AboutGiteeUrl, AppPresentation.AboutGiteeTip), true);
            sourceRows.ResumeLayout(false);
            Control source = CreateCard(AppPresentation.AboutSourceHeading, sourceRows, true);
            local.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);
            version.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);
            source.Margin = Padding.Empty;

            _body = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize));
            _body.Dock = DockStyle.None;
            _body.AutoSize = true;
            _body.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _body.SuspendLayout();
            _body.Controls.Add(version, 0, 0);
            _body.Controls.Add(local, 0, 1);
            _body.Controls.Add(source, 0, 2);
            _body.ResumeLayout(false);
            _scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            _scroll.Resize += delegate { QueueBodyWidth(); };
            _scroll.Layout += delegate { QueueBodyWidth(); };
            _scroll.Controls.Add(_body);
            Controls.Add(_scroll);

            _downloadButton.Click += DownloadClick;
            ReleaseUpdateMonitor.Changed += OnUpdateChanged;
            ResumeLayout(false);
        }

        /// <summary>停止接收检查结果，并释放图标和悬浮说明。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_released)
            {
                _released = true;
                ReleaseUpdateMonitor.Changed -= OnUpdateChanged;
                base.Dispose(disposing);
                _tips.Dispose();
                foreach (Image image in _images)
                    image.Dispose();
                return;
            }

            base.Dispose(disposing);
        }

        /// <summary>补读未创建句柄期间到达的检查结果，不创建额外窗口或请求。</summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyUpdate();
        }

        /// <summary>重新显示时读取最新快照，隐藏期间不更新控件或抢占导航。</summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible)
                QueueBodyWidth();
            ApplyUpdate();
        }

        /// <summary>等滚动条占位稳定后，把正文宽度收到客户区。</summary>
        /// <remarks>只在界面线程响应滚动区布局。隐藏或尚未建句柄时不测量；多次布局合并为一次。</remarks>
        private void QueueBodyWidth()
        {
            if (_layoutQueued || !Visible || !IsHandleCreated || IsDisposed || Disposing)
                return;
            _layoutQueued = true;
            BeginInvoke(new Action(ApplyQueuedBodyWidth));
        }

        /// <summary>执行已合并的宽度收敛，若滚动条随后改变客户区则再排一次。</summary>
        private void ApplyQueuedBodyWidth()
        {
            try
            {
                if (IsDisposed || Disposing || !Visible)
                    return;
                FitBody();
            }
            finally
            {
                _layoutQueued = false;
                if (!IsDisposed && !Disposing && Visible && _scroll.ClientSize.Width > 1
                    && _body.Width != _scroll.ClientSize.Width)
                    QueueBodyWidth();
            }
        }

        /// <summary>将三张卡片的宽度固定为滚动区客户区宽度，避免折行和横向滚动互相触发。</summary>
        /// <remarks>宽度未变化时直接返回。调用方只在界面线程使用。</remarks>
        private void FitBody()
        {
            if (IsDisposed || Disposing || _scroll.IsDisposed || _scroll.Disposing
                || _body.IsDisposed || _body.Disposing)
                return;
            int width = _scroll.ClientSize.Width;
            if (width <= 1)
                return;
            if (_body.Width == width && _body.MaximumSize.Width == width)
                return;
            _body.SuspendLayout();
            _body.MinimumSize = new Size(width, 0);
            _body.MaximumSize = new Size(width, 0);
            _body.Width = width;
            _body.ResumeLayout(true);
        }

        /// <summary>仅向有效句柄投递通知；销毁竞争中的回调直接丢弃，重新显示时补读快照。</summary>
        private void OnUpdateChanged()
        {
            if (_released || IsDisposed || Disposing || !IsHandleCreated)
                return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(ApplyUpdateNotification));
                }
                catch (InvalidOperationException) when (_released || IsDisposed || Disposing || !IsHandleCreated)
                {
                    // 句柄可能在检查后销毁；这是生命周期清理，不是用户操作失败。
                }
                return;
            }

            ApplyUpdateNotification();
        }

        /// <summary>接收无人等待的版本通知，在本页 UI 线程报告活跃控件的更新错误。</summary>
        private void ApplyUpdateNotification()
        {
            try
            {
                ApplyUpdate();
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>展示独立版本状态和浏览器下载操作，不在插件进程下载或启动安装器。</summary>
        private void ApplyUpdate()
        {
            if (_released || IsDisposed || Disposing || !IsHandleCreated || !Visible || _versionContent == null)
                return;

            ReleaseUpdateSnapshot snapshot = ReleaseUpdateMonitor.Current;
            _displaySnapshot = snapshot;
            if (snapshot.State == ReleaseUpdateState.UpdateAvailable)
            {
                _status.Text = AppPresentation.AboutUpdateFound(snapshot.LatestVersion);
                _status.ForeColor = SystemColors.ControlText;
                bool canDownload = !string.IsNullOrWhiteSpace(snapshot.DownloadUrl);
                if (!canDownload) _status.Text += "\r\n" + AppPresentation.AboutNoInstaller;
                _downloadButton.Visible = canDownload;
                SetRestartHint(canDownload);
                return;
            }

            _downloadButton.Visible = false;
            SetRestartHint(false);
            _status.ForeColor = SystemColors.GrayText;
            if (snapshot.State == ReleaseUpdateState.UpToDate)
                _status.Text = AppPresentation.AboutUpToDate;
            else if (snapshot.State == ReleaseUpdateState.Failed)
                _status.Text = AppPresentation.AboutCheckFailed;
            else
                _status.Text = AppPresentation.AboutChecking;
        }

        /// <summary>显示或收起重启提示。没有新版本时这一行高度为 0。</summary>
        /// <param name="show">为 true 时和下载按钮一起出现。</param>
        /// <remarks>只重排版本卡片，不调整设置宿主尺寸；隐藏行不留下空白。</remarks>
        private void SetRestartHint(bool show)
        {
            _restartHint.Visible = show;
            _versionContent.RowStyles[2] = show
                ? new RowStyle(SizeType.AutoSize)
                : new RowStyle(SizeType.Absolute, 0F);
            _versionContent.RowStyles[3] = show
                ? new RowStyle(SizeType.AutoSize)
                : new RowStyle(SizeType.Absolute, 0F);
            _downloadActions.Visible = show;
        }

        /// <summary>在系统浏览器打开当前版本快照的官方安装包地址。</summary>
        /// <remarks>只由界面线程响应一次点击；浏览器负责下载，页面不接触文件或安装进程。</remarks>
        private void DownloadClick(object sender, EventArgs e)
        {
            if (_released || _displaySnapshot == null) return;
            OpenAddress(_displaySnapshot.DownloadUrl);
        }

        /// <summary>用系统浏览器打开仓库页或安装包地址。</summary>
        /// <param name="url">https 地址。为空时不打开。</param>
        /// <remarks>此入口仅打开 HTTPS 地址；失败时弹出错误详情，不自动更换来源。</remarks>
        private void OpenAddress(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
            }
        }

        /// <summary>版本、独立状态、操作和说明纵向排列，隐藏操作行不占高度。</summary>
        private TableLayoutPanel CreateVersionLine(string version)
        {
            Label versionLabel = new Label
            {
                AutoSize = true,
                Margin = new Padding(0),
                Text = version ?? string.Empty
            };
            TableLayoutPanel content = CreateRootTable(new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Absolute, 0F), new RowStyle(SizeType.Absolute, 0F));
            content.Dock = DockStyle.Top;
            content.AutoSize = true;
            content.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            content.SuspendLayout();
            content.Controls.Add(versionLabel, 0, 0);
            content.Controls.Add(_status, 0, 1);
            content.Controls.Add(_restartHint, 0, 3);
            _downloadActions = CreateToolbar(_downloadButton);
            _downloadActions.Padding = new Padding(0, AppPresentation.AboutUpdateSpacing, 0, 0);
            _downloadButton.MinimumSize = new Size(AppPresentation.AboutUpdateButtonWidth, AppPresentation.AboutUpdateButtonHeight);
            _downloadActions.Visible = false;
            content.Controls.Add(_downloadActions, 0, 2);
            content.ResumeLayout(false);
            return content;
        }

        /// <summary>创建一张卡片内的信息表，图标列固定，正文列随卡片宽度伸缩。</summary>
        /// <returns>已暂停布局的表。调用方加完行后恢复布局。</returns>
        private static TableLayoutPanel CreateInfoTable()
        {
            TableLayoutPanel table = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top,
                ColumnCount = 2,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40F));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            table.SuspendLayout();
            return table;
        }

        /// <summary>向信息表追加一行。标准高度是最小值，正文变高时整行跟着增高；可选在上方绘制柔和细分隔线。</summary>
        /// <param name="table">由 <see cref="CreateInfoTable"/> 创建且仍暂停布局的表。</param>
        /// <param name="image">该行图标。由页面持有并释放。</param>
        /// <param name="caption">灰色小标题。</param>
        /// <param name="value">正文、版本区或链接。所有权交给这一行。</param>
        /// <param name="withTopDivider">为 true 时在该行上方追加一条极淡灰线。</param>
        private static void AddInfoRow(TableLayoutPanel table, Image image, string caption, Control value, bool withTopDivider = false)
        {
            if (withTopDivider)
            {
                int dividerRow = table.RowCount++;
                table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                Panel divider = new Panel
                {
                    Dock = DockStyle.Top,
                    Height = 1,
                    BackColor = AppPresentation.SubtleDividerColor,
                    Margin = new Padding(0, 6, 0, 6)
                };
                table.Controls.Add(divider, 0, dividerRow);
                table.SetColumnSpan(divider, 2);
            }
            int row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            PictureBox picture = new PictureBox
            {
                Image = image,
                Size = new Size(28, 28),
                SizeMode = PictureBoxSizeMode.Zoom,
                Margin = Padding.Empty,
                Anchor = AnchorStyles.None
            };
            Label captionLabel = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Top,
                ForeColor = SystemColors.GrayText,
                Text = caption,
                Margin = Padding.Empty
            };
            value.Dock = DockStyle.Top;
            value.Margin = new Padding(0, 1, 0, 0);
            Panel text = new Panel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Padding = new Padding(0, 6, 0, 0),
                MinimumSize = new Size(0, RowHeight)
            };
            text.Controls.Add(value);
            text.Controls.Add(captionLabel);
            table.Controls.Add(picture, 0, row);
            table.Controls.Add(text, 1, row);
        }

        /// <summary>创建可按卡片宽度折行的环境正文。</summary>
        /// <param name="value">已准备好的环境文字。为空时显示空行。</param>
        private static Control CreateValue(string value)
        {
            return new WrapLabel
            {
                AutoSize = true,
                Margin = Padding.Empty,
                Text = value ?? string.Empty
            };
        }

        /// <summary>创建浏览器仓库入口。宽度尚未确定时不测量，避免按极窄宽度反复折行。</summary>
        /// <param name="url">https 地址，同时作为链接文字。</param>
        /// <param name="tip">完整悬浮说明。</param>
        private Control CreateLink(string url, string tip)
        {
            Color linkColor = AppPresentation.LinkColor;
            LinkLabel link = new LinkLabel
            {
                AutoSize = false,
                Text = url,
                Margin = Padding.Empty,
                LinkColor = linkColor,
                ActiveLinkColor = linkColor,
                VisitedLinkColor = linkColor,
                LinkBehavior = LinkBehavior.HoverUnderline
            };
            link.SizeChanged += delegate
            {
                if (link.Width <= 1)
                    return;
                int height = link.GetPreferredSize(new Size(link.Width, 0)).Height;
                if (link.Height != height)
                    link.Height = height;
            };
            link.LinkClicked += delegate { OpenAddress(url); };
            _tips.SetToolTip(link, tip);
            return link;
        }

        /// <summary>加载页面独占的图标副本，由页面释放。</summary>
        private Image LoadIcon(string iconFile)
        {
            Image image = DatabaseTreeImageCatalog.LoadActionIcon(iconFile, 28);
            _images.Add(image);
            return image;
        }

        /// <summary>从嵌入资源创建独占产品图标，不依赖窗体图标或释放共享实例。</summary>
        private Image LoadRocket()
        {
            using (System.IO.Stream stream = typeof(AboutSettingsPage).Assembly.GetManifestResourceStream(AppPresentation.IconResourceName))
            using (Icon clone = new Icon(stream, 32, 32))
            {
                Image image = clone.ToBitmap();
                _images.Add(image);
                return image;
            }
        }
    }
}
