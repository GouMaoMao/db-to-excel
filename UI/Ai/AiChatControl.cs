using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using Microsoft.Web.WebView2.Core;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>查询窗右侧和报错弹窗共用的对话控件。</summary>
    /// <remarks>
    /// 正文由 WebView2 显示。发送在界面线程发起，等待网络时不占用界面线程，完成后回到界面线程更新页面和页签。
    /// 两个控件可以同时打开，各自记住当前对话；列表变化通过存储事件刷新。
    /// 没有当前对话时用原生历史首页代替浏览器，首次有效发送才创建对话，不重置这次输入和引用。
    /// </remarks>
    public sealed class AiChatControl : UserControl
    {
        private const int MaxFileBytes = 64 * 1024;
        private const int ConversationTabIconDefault = 0;
        private const int ConversationTabIconPending = 1;
        private const int ConversationTabIconError = 2;
        private const int ConversationTabIconUnread = 3;
        private const int ConversationTabIconOther = 4;
        private const string RecentChatTabKey = "chat";
        private const string RecentOtherTabKey = "other";
        private const int AiRecentHistoryDisplayLimit = 20;
        private const int InputHeightDefault = 72;
        private const int InputHeightMin = 48;
        private const int InputHeightStoreMax = 16384;
        private const int InputGripHeight = 6;

        private readonly AiAssistant _assistant;
        private readonly Action<IWin32Window, string> _openSettings;
        private readonly ISettingsStore _settings;
        private readonly Func<AiEditorSnapshot> _readEditor;
        private readonly Func<AiMentionSource> _readMentions;
        private readonly Action _closePanel;
        private readonly Action<string> _replaceActiveSql;
        private readonly TabControl _tabs = CloseMark.CreateTabs();
        private readonly Panel _tabBar;
        private Size _visibleTabSize;
        private readonly Label _homeTitle = new Label
        {
            Text = AppPresentation.AiHomeTitle, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0),
            BackColor = AppPresentation.WorkspaceAccentColor
        };
        private readonly Font _homeTitleFont = AppPresentation.CreateUiFont(AppPresentation.DefaultFontSize, FontStyle.Bold);
        private readonly ImageList _conversationTabIcons = CreateConversationTabIcons();
        private readonly Panel _empty = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = AppPresentation.WorkspaceBackColor,
            Visible = false
        };
        private readonly RecentHistoryList _recentHistory;
        private readonly AiTranscriptView _transcript;
        private readonly Panel _transcriptHost;
        private readonly WorkspaceNoticePopup _workspaceNotice = new WorkspaceNoticePopup();
        private readonly ChoiceChip _modelChip;
        private readonly ChoiceChip _thinkingChip;
        private readonly ChoiceChip _skillChip;
        private readonly Button _sqlRef;
        private readonly FlowLayoutPanel _chipRow;
        private readonly Panel _inputHost;
        private readonly Panel _inputGrip;
        private readonly Panel _composer;
        private readonly Panel _readOnlyBar;
        private readonly Label _readOnlyLabel;
        private int _composerLayoutDepth;
        private int _inputHeight = InputHeightDefault;
        private int _inputRoom = InputHeightStoreMax;
        private bool _draggingInput;
        private int _dragStartY;
        private int _dragStartHeight;
        private readonly Dictionary<string, Image> _mentionIcons = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Attachment> _attachments = new List<Attachment>();
        private readonly MentionPopup _mention;
        private readonly ToolTip _tips = new ToolTip();
        private readonly TextBox _input = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            AcceptsReturn = true,
            BackColor = SystemColors.Window
        };
        private readonly Button _send;
        private readonly Font _chipFont = AppPresentation.CreateUiFont(AppPresentation.AiComposerFontSize);
        private readonly Image _deleteIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_delete.png", 16, true);
        private readonly List<Image> _menuIcons = new List<Image>();
        private readonly Label _mentionHint;
        private readonly string _composerHint = AppPresentation.PickAiComposerHint();
        private readonly Panel _modelRow;
        private readonly ContextMenuStrip _tabMenu = new ContextMenuStrip { ShowItemToolTips = true };
        private readonly ToolStripMenuItem _newItem;
        private readonly ToolStripMenuItem _renameItem;
        private readonly ToolStripMenuItem _openLocalLogItem;
        private readonly ToolStripMenuItem _archiveItem;
        private readonly ToolStripMenuItem _deleteItem;
        private string _menuConversationId;
        private readonly AiChoicePanel _choicePanel;
        private bool _querySessionStarted;
        private bool _closingSession;
        private readonly List<Image> _tabIcons = new List<Image>();
        private readonly HashSet<string> _errorConversationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _unreadConversationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _otherConversationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Image _thinkingIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_reasoning_effort.png");
        private readonly List<ModelPick> _models = new List<ModelPick>();
        private readonly List<AiSkill> _skills = new List<AiSkill>();
        private bool _binding;
        private bool _suppressMention;
        private bool _sending;
        private int _mentionStart = -1;
        private bool _omitSql;
        private string _currentId;
        private string _modelId;
        private string _modelName;
        private string _thinkingLevel = AiThinkingLevels.Automatic;
        private readonly List<string> _skillNames = new List<string>();
        private bool _skillChoiceLoaded;
        private Form _host;
        private string _pendingConversationId;
        private string _pendingUser;
        private List<AiImageAttachment> _pendingImages;
        private List<AiSentSection> _pendingSent;
        private AiSentCall _pendingCall;
        private int _pastedImageCount;
        private int _titleSerial;

        /// <summary>创建对话页签图标集合。顺序固定为默认、等待、失败和未读。</summary>
        /// <returns>调用方负责释放的图像列表。</returns>
        private static ImageList CreateConversationTabIcons()
        {
            ImageList images = new ImageList
            {
                ColorDepth = ColorDepth.Depth32Bit,
                ImageSize = new Size(16, 16),
                TransparentColor = Color.Transparent
            };
            try
            {
                images.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_talk.png", 16));
                images.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_ing.png", 16));
                images.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_error.png", 16));
                images.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_unread.png", 16));
                images.Images.Add(DatabaseTreeImageCatalog.LoadActionIcon("icon_flash.png", 16));
                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        /// <summary>在资源管理器中选中单对话日志文件的动作钩子；测试可替换以避免拉起真实资源管理器。</summary>
        internal Action<string> RevealFileInExplorer { get; set; } = DefaultRevealFileInExplorer;

        /// <summary>创建对话控件。</summary>
        /// <param name="assistant">模型、Skill、对话和审计。</param>
        /// <param name="settings">记住上次选中的子型号。</param>
        /// <param name="readEditor">点击发送时读取当前页签。由查询窗提供。</param>
        /// <param name="readMentions">输入 @ 时列出查询方案和当前预览。</param>
        /// <param name="closePanel">右上角关闭图标要做的事。弹出的对话窗不传，那里用窗体自己的关闭。</param>
        /// <param name="openSettings">在界面线程以当前窗为所有者导航统一设置中心，控件不拥有设置窗。</param>
        /// <param name="replaceActiveSql">用户从对比窗确认替换当前 SQL 页签时的回调；可为空。</param>
        public AiChatControl(
            AiAssistant assistant,
            ISettingsStore settings,
            Func<AiEditorSnapshot> readEditor,
            Func<AiMentionSource> readMentions,
            Action closePanel,
            Action<IWin32Window, string> openSettings,
            Action<string> replaceActiveSql = null)
        {
            _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
            _openSettings = openSettings ?? throw new ArgumentNullException(nameof(openSettings));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _inputHeight = NormalizeStoredInputHeight(_settings.Get(CoreSettings.AiComposerInputHeight));
            _readEditor = readEditor ?? throw new ArgumentNullException(nameof(readEditor));
            _readMentions = readMentions ?? throw new ArgumentNullException(nameof(readMentions));
            _closePanel = closePanel;
            _replaceActiveSql = replaceActiveSql;
            _transcript = new AiTranscriptView(_assistant.BrowserDataDirectory, TryOpenSent);
            _transcript.Ready += (sender, args) => ShowTranscript();
            _transcript.PointerPressed += (sender, args) => CloseTranscriptPopups();
            Font = AppPresentation.CreateUiFont();
            Dock = DockStyle.Fill;
            BackColor = AppPresentation.WorkspaceBackColor;
            Padding = Padding.Empty;
            _homeTitle.Font = _homeTitleFont;

            _choicePanel = new AiChoicePanel();
            _modelChip = CreateChoice(AppPresentation.AiModelTip, PopulateModels);
            _thinkingChip = CreateChoice(AppPresentation.AiThinkingTip, PopulateThinking);
            _skillChip = CreateChoice(AppPresentation.AiSkillTip, PopulateSkills);
            _sqlRef = ReferenceChip(MentionKind.Query);
            _sqlRef.Margin = new Padding(4, 2, 4, 0);
            _sqlRef.MouseDown += SqlRefMouseDown;
            _input.KeyDown += InputKeyDown;
            _input.TextChanged += InputTextChanged;
            _input.LostFocus += (sender, args) => BeginInvoke(new Action(HideMentionUnlessInside));
            _send = IconTextButton.Create("发送", "icon_send.png", _menuIcons, Font, true);
            _send.Click += SendButtonClick;
            _mention = new MentionPopup(AcceptMention, MentionIcon);
            _recentHistory = new RecentHistoryList(
                new[]
                {
                    new RecentHistoryList.ViewTab
                    {
                        Key = RecentChatTabKey,
                        Title = AppPresentation.AiRecentChatTitle,
                        Icon = "icon_talk.png",
                        DisplayLimit = AiRecentHistoryDisplayLimit,
                        EmptyText = AppPresentation.EmptyConversationHistory,
                        OpenTip = AppPresentation.AiHistoryOpenTip,
                        RemoveTip = AppPresentation.AiHistoryDeleteTip
                    },
                    new RecentHistoryList.ViewTab
                    {
                        Key = RecentOtherTabKey,
                        Title = AppPresentation.AiRecentOtherTitle,
                        Icon = "icon_flash.png",
                        DisplayLimit = AiRecentHistoryDisplayLimit,
                        EmptyText = AppPresentation.AiOtherEmptyHistory,
                        OpenTip = AppPresentation.AiOtherHistoryOpenTip,
                        RemoveTip = AppPresentation.AiOtherHistoryDeleteTip
                    }
                },
                id => Guard(() => RestoreConversation(id)),
                id => Guard(() =>
                {
                    AiConversation conversation = _assistant.Conversations.Get(id);
                    if (conversation != null) DeleteConversation(conversation, false);
                }));
            _recentHistory.ItemContextMenu = HistoryItemContextMenu;
            _recentHistory.MouseUp += EmptyMouseUp;
            _empty.Controls.Add(_recentHistory);
            _tips.SetToolTip(_sqlRef, AppPresentation.AiSqlRefTip);
            _tips.SetToolTip(_send, AppPresentation.AiSendHint);

            _newItem = DatabaseTreeImageCatalog.CreateMenuItem("新建", "icon_session_add.png", (sender, args) => StartConversation("新对话", string.Empty, false), _menuIcons);
            _renameItem = DatabaseTreeImageCatalog.CreateMenuItem("重命名", "icon_rename.png", (sender, args) => Guard(RenameMenuTarget), _menuIcons);
            _openLocalLogItem = DatabaseTreeImageCatalog.CreateMenuItem(AppPresentation.AiTabMenuOpenLocalLog, "icon_folder.png", (sender, args) => Guard(OpenMenuTargetLocalLog), _menuIcons);
            _archiveItem = DatabaseTreeImageCatalog.CreateMenuItem("归档", "icon_archive.png", (sender, args) => Guard(ArchiveMenuTarget), _menuIcons);
            _deleteItem = new ToolStripMenuItem("删除", _deleteIcon, (sender, args) => Guard(DeleteMenuTarget));
            _newItem.ToolTipText = AppPresentation.AiTabMenuNewTip;
            _renameItem.ToolTipText = AppPresentation.AiTabMenuRenameTip;
            _openLocalLogItem.ToolTipText = AppPresentation.AiTabMenuOpenLocalLogTip;
            _archiveItem.ToolTipText = AppPresentation.AiTabMenuArchiveTip;
            _deleteItem.ToolTipText = AppPresentation.AiTabMenuDeleteTip;
            _tabMenu.Items.AddRange(new ToolStripItem[] { _newItem, _renameItem, _openLocalLogItem, _archiveItem, _deleteItem });
            _tabs.MouseDown += TabsMouseDown;
            _tabs.MouseUp += TabsMouseUp;
            _homeTitle.MouseUp += EmptyMouseUp;
            _tabs.SelectedIndexChanged += TabsSelectedIndexChanged;
            _empty.MouseUp += EmptyMouseUp;

            _chipRow = ChoiceRow();
            _chipRow.AutoSize = false;
            _chipRow.Controls.Add(_skillChip);
            _chipRow.Controls.Add(_sqlRef);
            _inputHost = new Panel { Height = _inputHeight, Padding = Padding.Empty, BackColor = AppPresentation.WorkspaceBackColor };
            _inputHost.Controls.Add(new InputFrame(_input));
            _inputGrip = CreateInputGrip();
            _mentionHint = new Label
            {
                Height = 20,
                Text = _composerHint,
                Font = _chipFont,
                ForeColor = SystemColors.GrayText,
                TextAlign = ContentAlignment.TopLeft,
                Padding = new Padding(4, 2, 4, 0),
                BackColor = AppPresentation.WorkspaceBackColor
            };
            _send.Margin = Padding.Empty;
            _send.AutoSize = false;
            Size sendSize = _send.GetPreferredSize(Size.Empty);
            _send.Size = sendSize;
            _modelChip.Location = new Point(4, 4);
            _modelRow = new Panel
            {
                Height = Math.Max(36, sendSize.Height),
                Padding = Padding.Empty,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            _modelRow.Controls.Add(_modelChip);
            _modelRow.Controls.Add(_thinkingChip);
            _modelRow.Controls.Add(_send);
            _composer = new Panel { Dock = DockStyle.Bottom, Height = 156, Padding = new Padding(0, 0, 0, 8), BackColor = AppPresentation.WorkspaceBackColor };
            _composer.Controls.Add(_modelRow);
            _composer.Controls.Add(_mentionHint);
            _composer.Controls.Add(_inputHost);
            _composer.Controls.Add(_inputGrip);
            _composer.Controls.Add(_chipRow);
            _readOnlyLabel = new Label
            {
                Text = AppPresentation.AiOtherReadOnlyHint,
                Font = _chipFont,
                ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : SystemColors.GrayText,
                BackColor = AppPresentation.WorkspaceBackColor,
                TextAlign = ContentAlignment.MiddleLeft,
                UseMnemonic = false
            };
            _readOnlyBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Visible = false,
                Height = 32,
                BackColor = AppPresentation.WorkspaceBackColor,
                Padding = new Padding(8, 8, 8, 8)
            };
            _readOnlyBar.Controls.Add(_readOnlyLabel);
            Panel transcript = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Window };
            transcript.Controls.Add(_transcript);
            transcript.Controls.Add(_empty);

            Panel tabBar = _tabBar = new Panel { Dock = DockStyle.Top, BackColor = AppPresentation.WorkspaceAccentColor };
            _tabs.ImageList = _conversationTabIcons;
            // 页签贴顶栏底边停靠，顶栏被右侧动作撑高时多出的高度留在页签上方，不夹在页签与正文之间。
            _tabs.Dock = DockStyle.Bottom;
            tabBar.Controls.Add(_tabs);
            tabBar.Controls.Add(_homeTitle);
            tabBar.Controls.Add(TabIconButton("icon_add.png", AppPresentation.AiNewConversationTip, (sender, args) => StartConversation("新对话", string.Empty, false)));
            if (_closePanel != null)
                tabBar.Controls.Add(TabIconButton("icon_close.png", AppPresentation.AiCloseChatTip, (sender, args) => _closePanel()));
            _transcriptHost = new Panel
            {
                Dock = DockStyle.Fill, Padding = Padding.Empty,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            _transcriptHost.Controls.Add(LightBorder.Wrap(transcript));
            Controls.Add(_transcriptHost);
            Controls.Add(_readOnlyBar);
            Controls.Add(_composer);
            Controls.Add(tabBar);
            tabBar.Layout += (sender, args) => MeasureTabBar();
            _tabs.FontChanged += (sender, args) => MeasureTabBar();
            _tabs.HandleCreated += (sender, args) => MeasureTabBar();
            _tabs.SizeChanged += (sender, args) => ClipTabPages();
            _tabs.DpiChangedAfterParent += (sender, args) => MeasureTabBar();
            MeasureTabBar();

            _assistant.Conversations.Changed += ConversationsChanged;
            _assistant.Models.Changed += ChoicesChanged;
            _assistant.Skills.Changed += ChoicesChanged;
            _settings.Changed += ModelChoiceChanged;
            ReloadChoices();
            ReloadTabs();
            RefreshSqlReference();
            LayoutComposer();
            UpdateSendButton();
        }

        /// <summary>新打开的 SQL 查询窗开始一轮对话。本控件只做一次。</summary>
        /// <remarks>
        /// 先结束上次查询窗留下的未归档对话，停留历史首页，首次发送时才创建。与 AI 栏当时是否展开无关。
        /// 只收起再打开 AI 栏不会调用这里。在界面线程调用。
        /// </remarks>
        public void BeginQuerySession()
        {
            if (_querySessionStarted || IsDisposed) return;
            try
            {
                EndOpenConversations();
                _recentHistory.ResetActiveTab();
                _querySessionStarted = true;
            }
            catch (Exception exception)
            {
                MessageDialog.Error(FindForm(), exception);
            }
        }

        /// <summary>标记当前查询会话已由无 UI 路径完成旧对话归档，避免首次按需创建控件时重复归档。</summary>
        internal void MarkQuerySessionStarted()
        {
            _querySessionStarted = true;
        }

        /// <summary>常驻查询窗重新打开时开始新一轮对话会话，并清掉上一轮未发送附件。</summary>
        public void RestartQuerySession()
        {
            if (IsDisposed) return;
            _workspaceNotice.Dismiss();
            _querySessionStarted = false;
            _omitSql = false;
            if (_attachments.Count > 0)
            {
                _attachments.Clear();
                RebuildAttachmentChips();
            }
            if (!_sending && _input != null && !_input.IsDisposed)
                _input.Clear();
            BeginQuerySession();
            ReloadChoices();
        }

        /// <summary>SQL 查询窗已经关闭时，结束本窗仍开着的对话。不逐条确认。</summary>
        /// <remarks>
        /// 没有消息且标题仍是「新对话」的删除文件，其余归档。不删除审计记录。
        /// 用户取消关闭时不要调用。在界面线程调用。
        /// </remarks>
        public void EndQuerySession()
        {
            if (IsDisposed) return;
            EndOpenConversations();
        }

        /// <summary>查询页签切换或标题变化时刷新输入框上方的引用。</summary>
        /// <remarks>用户删掉引用后，这次编写期间保持不附带，直到这次发送结束。</remarks>
        public void NotifyEditorChanged()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(NotifyEditorChanged));
                return;
            }

            RefreshSqlReference();
        }

        /// <summary>刷新已提交的可用型号和 Skill；型号只恢复全局手动选择，不自动回退。</summary>
        /// <remarks>在 UI 线程调用。失效记忆立即清除，避免旧配置重测后重新获得隐式选择。</remarks>
        public void ReloadChoices()
        {
            if (IsDisposed) return;
            IReadOnlyList<AiModelProfile> models = _assistant.Models.GetAll();
            var skills = _assistant.Skills.GetAll();
            _choicePanel.Close();
            _thinkingLevel = AiThinkingLevels.Normalize(_settings.Get(CoreSettings.AiThinkingChoice));
            _models.Clear();
            string stored = _settings.Get(CoreSettings.AiModelChoice) ?? string.Empty;
            int bar = stored.IndexOf('|');
            string storedProfile = bar > 0 ? stored.Substring(0, bar) : string.Empty;
            string storedModel = bar >= 0 ? stored.Substring(bar + 1) : string.Empty;
            ModelPick preferred = null;
            foreach (AiModelProfile profile in models)
            {
                foreach (string modelId in AiModelCatalog.Ids(profile))
                {
                    ModelPick pick = new ModelPick(profile, modelId);
                    _models.Add(pick);
                    if (preferred == null
                        && string.Equals(profile.Id, storedProfile, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(modelId, storedModel, StringComparison.OrdinalIgnoreCase))
                        preferred = pick;
                }
            }

            ModelPick chosen = preferred;
            _modelId = chosen == null ? null : chosen.Profile.Id;
            _modelName = chosen == null ? null : chosen.ModelId;
            if (chosen == null && stored.Length > 0)
                _settings.Set(CoreSettings.AiModelChoice, string.Empty);
            _skills.Clear();
            _skills.AddRange(skills);
            LoadSkillChoice();
            PruneSelectedSkillNames();
            ApplyChoiceButtons();
        }

        /// <summary>释放时退订存储事件、关掉浏览器并释放菜单图标，避免查询窗关掉后仍被回调。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _assistant.Conversations.Changed -= ConversationsChanged;
                _assistant.Models.Changed -= ChoicesChanged;
                _assistant.Skills.Changed -= ChoicesChanged;
                _settings.Changed -= ModelChoiceChanged;
                if (_host != null)
                {
                    _host.Move -= HostMoved;
                    _host.Deactivate -= HostDeactivated;
                }
                _choicePanel?.Dispose();
                _workspaceNotice?.Dispose();
                _tips.Dispose();
                _tabMenu.Dispose();
                foreach (Image icon in _menuIcons)
                    icon.Dispose();
                _menuIcons.Clear();
                _deleteIcon.Dispose();
                foreach (Image icon in _tabIcons)
                    icon.Dispose();
                _tabIcons.Clear();
                foreach (Image icon in _mentionIcons.Values)
                    icon.Dispose();
                _mentionIcons.Clear();
                _tabs.ImageList = null;
                _conversationTabIcons.Dispose();
                _thinkingIcon.Dispose();
                _chipFont.Dispose();
                if (_mention != null)
                    _mention.Dispose();
            }

            base.Dispose(disposing);
            if (disposing) _homeTitleFont.Dispose();
        }

        /// <summary>句柄创建后仅为可见的当前对话初始化浏览器，历史首页不需要 WebView2。</summary>
        /// <param name="e">句柄参数。</param>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Form host = FindForm();
            if (host != null && _host == null)
            {
                _host = host;
                _host.Move += HostMoved;
                _host.Deactivate += HostDeactivated;
            }

            RequestBrowser();
        }

        /// <summary>展开包含当前对话的对话栏时才开始浏览器初始化，不阻塞原生历史首页。</summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible)
            {
                _choicePanel?.Close();
                _workspaceNotice.Dismiss();
            }
            RequestBrowser();
        }

        /// <summary>焦点移出 AI 栏时收起选择器，覆盖键盘导航和查询窗中的宿主控件。</summary>
        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            _choicePanel?.Close();
        }

        /// <summary>窗口切换时关闭内嵌选择器；不会改变已勾选的内容。</summary>
        private void HostDeactivated(object sender, EventArgs e) => _choicePanel.Close();

        /// <summary>Esc 关闭选择器并把焦点返回入口，其余按键交回给宿主。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape && _choicePanel != null && _choicePanel.Visible)
            {
                _choicePanel.Close(true);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>在控件所属 UI 消息循环中启动初始化；重复排队由初始化入口去重。</summary>
        private void RequestBrowser()
        {
            if (IsDisposed || !IsHandleCreated || !Visible || FindForm() == null || _tabs.TabCount == 0 || _transcript.Started) return;
            BeginInvoke(new Action(_transcript.Start));
        }

        /// <summary>宿主窗体移动后引用弹窗会错位，直接收起。</summary>
        private void HostMoved(object sender, EventArgs e)
        {
            HideMention();
        }

        /// <summary>显式新建时重置草稿和 SQL 引用；首次发送不走此重置入口。</summary>
        private void StartConversation(string title, string draft, bool titleLocked)
        {
            try
            {
                CreateConversation(title, titleLocked);
                _omitSql = false;
                _input.Text = draft ?? string.Empty;
                RefreshSqlReference();
                if (_input.CanFocus)
                    _input.Focus();
            }
            catch (Exception exception)
            {
                MessageDialog.Error(FindForm(), exception);
            }
        }

        /// <summary>共享的创建与选中入口，不改输入或引用；落盘或审计失败向调用方抛出。</summary>
        /// <remarks>在界面线程调用。先选中已创建记录，即使审计失败，重试也不重复创建文件。</remarks>
        private AiConversation CreateConversation(string title, bool titleLocked)
        {
            AiConversation created = _assistant.Conversations.Create(title, titleLocked);
            Select(created.Id);
            _assistant.WriteAction("conversation.create", "title=" + created.Title, created.Id, created.Title);
            NotifyConversationCreated(created);
            return created;
        }

        /// <summary>为刚创建的 AI 对话在正文区顶部显示非阻塞自动淡出提示。</summary>
        /// <param name="conversation">刚创建并已选中的对话。</param>
        private void NotifyConversationCreated(AiConversation conversation)
        {
            if (IsDisposed || conversation == null) return;
            ShowWorkspaceNotice(AppPresentation.AiConversationCreatedNotice(conversation.Title, _tabs.TabCount));
        }

        /// <summary>在 AI 对话正文区顶部显示非阻塞自动淡出提示；刚从折叠态展开时延迟至布局后锚定。</summary>
        /// <param name="notice">要展示的单行提示文案。</param>
        private void ShowWorkspaceNotice(string notice)
        {
            if (IsDisposed || string.IsNullOrWhiteSpace(notice)) return;
            if (_transcriptHost.IsHandleCreated && _transcriptHost.Visible
                && _transcriptHost.ClientSize.Width > 0 && _transcriptHost.ClientSize.Height > 0)
            {
                _workspaceNotice.ShowNotice(_transcriptHost, notice, FindForm());
                return;
            }

            if (IsHandleCreated && Visible)
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || _transcriptHost.IsDisposed) return;
                    if (_transcriptHost.IsHandleCreated && _transcriptHost.Visible
                        && _transcriptHost.ClientSize.Width > 0 && _transcriptHost.ClientSize.Height > 0)
                        _workspaceNotice.ShowNotice(_transcriptHost, notice, FindForm());
                }));
            }
        }

        private void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                MessageDialog.Error(FindForm(), exception);
            }
        }

        private void RenameMenuTarget()
        {
            AiConversation conversation = MenuTargetConversation();
            if (conversation == null) return;
            if (!AiConversationKinds.CanRename(conversation.Kind))
            {
                MessageDialog.Info(FindForm(), AppPresentation.AiOtherRenameBlocked, AppPresentation.AiHomeTitle);
                return;
            }
            if (!TextPromptDialog.TryShow(FindForm(), "重命名对话", "请输入对话标题", conversation.Title, out string title))
                return;
            _assistant.Conversations.Rename(conversation.Id, title);
            _assistant.WriteAction("conversation.rename", "title=" + title, conversation.Id, title);
            ShowWorkspaceNotice("已重命名对话：" + title.Trim());
        }

        private void ArchiveCurrent(bool showNotice = false)
        {
            ArchiveConversation(Current(), showNotice);
        }

        private void ArchiveMenuTarget()
        {
            AiConversation conversation = MenuTargetConversation();
            if (conversation == null || conversation.Archived) return;
            ArchiveConversation(conversation, true);
        }

        private void ArchiveConversation(AiConversation conversation, bool showNotice = true)
        {
            if (conversation == null) return;
            ClearConversationAlerts(conversation.Id);
            if (string.Equals(_currentId, conversation.Id, StringComparison.OrdinalIgnoreCase))
                _currentId = null;
            _assistant.Conversations.SetArchived(conversation.Id, true);
            _assistant.WriteAction("conversation.archive", "title=" + conversation.Title, conversation.Id, conversation.Title);
            if (showNotice)
                ShowWorkspaceNotice("已归档对话：" + conversation.Title);
        }

        private void DeleteMenuTarget()
        {
            AiConversation conversation = MenuTargetConversation();
            if (conversation == null) return;
            DeleteConversation(conversation, true);
        }

        /// <summary>在 Windows 资源管理器中定位并选中右键目标对话对应的单文件本地记录。</summary>
        /// <remarks>在界面线程调用。文件不存在时仅弹窗提示，不创建空文件；启动资源管理器失败由外层错误边界完整展示。</remarks>
        private void OpenMenuTargetLocalLog()
        {
            AiConversation conversation = MenuTargetConversation();
            if (conversation == null) return;
            if (!TryGetExistingConversationFilePath(conversation.Id, out string path))
            {
                MessageDialog.Warn(FindForm(), AppPresentation.AiConversationFileMissing, AppPresentation.AiTabMenuOpenLocalLog);
                return;
            }

            (RevealFileInExplorer ?? DefaultRevealFileInExplorer)(path);
        }

        /// <summary>解析指定对话在本地磁盘上的文件路径，并校验文件是否真实存在；不会创建目录或文件。</summary>
        /// <param name="conversationId">对话标识。</param>
        /// <param name="path">解析出的完整路径。</param>
        /// <returns>路径非空且文件存在时为 true。</returns>
        internal bool TryGetExistingConversationFilePath(string conversationId, out string path)
        {
            path = _assistant.Conversations.GetFilePath(conversationId);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        /// <summary>使用 Windows 资源管理器选中指定本地文件。</summary>
        /// <param name="path">已确认存在的完整文件路径。</param>
        private static void DefaultRevealFileInExplorer(string path)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }

        /// <summary>解析当前右键菜单操作的目标对话；未记录菜单目标时回退到当前激活页签对话。</summary>
        private AiConversation MenuTargetConversation()
        {
            if (!string.IsNullOrWhiteSpace(_menuConversationId))
                return _assistant.Conversations.Get(_menuConversationId);
            return Current();
        }

        private void DeleteConversation(AiConversation conversation, bool confirmWhenContent, bool showNotice = true)
        {
            int count = conversation.Messages == null ? 0 : conversation.Messages.Count;
            if (confirmWhenContent && count > 0
                && !MessageDialog.Confirm(FindForm(), "删除这条对话？已经发出的内容仍留在审计日志里。", "删除对话", MessageKind.Warning))
                return;
            if (string.Equals(_currentId, conversation.Id, StringComparison.OrdinalIgnoreCase))
                _currentId = null;
            ClearConversationAlerts(conversation.Id);
            _assistant.Conversations.Delete(conversation.Id);
            _assistant.WriteAction(
                "conversation.delete",
                "title=" + conversation.Title + "\r\nmessages=" + count.ToString(),
                conversation.Id,
                conversation.Title);
            SelectFirstActive();
            if (showNotice)
                ShowWorkspaceNotice("已删除对话：" + conversation.Title);
        }

        /// <summary>结束当前仍未归档的对话。查询窗打开时清掉上一轮，关闭时结束这一轮。</summary>
        /// <remarks>
        /// 在界面线程调用。批量改动期间忽略存储刷新，避免页签在中途被重新选中。
        /// 删除与归档判定统一委托给 <see cref="AiAssistant.EndOpenConversations(Action{string})"/>。
        /// </remarks>
        private void EndOpenConversations()
        {
            if (_closingSession) return;
            _workspaceNotice.Dismiss();
            _closingSession = true;
            try
            {
                _assistant.EndOpenConversations(id =>
                {
                    ClearConversationAlerts(id);
                    if (string.Equals(_currentId, id, StringComparison.OrdinalIgnoreCase))
                        _currentId = null;
                });
            }
            finally
            {
                _closingSession = false;
                ReloadFromStore();
            }
        }

        private void RestoreConversation(string id)
        {
            AiConversation conversation = _assistant.Conversations.Get(id);
            if (conversation == null) return;
            _currentId = conversation.Id;
            _assistant.Conversations.SetArchived(conversation.Id, false);
            _assistant.WriteAction("conversation.restore", "title=" + conversation.Title, conversation.Id, conversation.Title);
            Select(conversation.Id);
            ShowWorkspaceNotice("已恢复对话：" + conversation.Title);
        }

        /// <summary>新建独立钻取明细对话并发起请求（不附带 Skill、不清空输入框草稿、沿用当前思考强度）。</summary>
        /// <param name="context">钻取明细上下文，包含原始 SQL、标题行、完整选中数据行与选区模式。</param>
        /// <param name="onSqlGenerated">首次回复完成时在 UI 线程回调：成功提取 SQL 代码块时传入 SQL，未提取到时传入 null。</param>
        /// <returns>校验通过并已发起异步请求时为 true；正忙或未选择模型时为 false。</returns>
        /// <remarks>仅在 UI 线程调用。后续用户在该对话继续追问沿用普通发送流程，不会再次触发 <paramref name="onSqlGenerated"/>。</remarks>
        public bool StartDrillDown(DrillDownContext context, Action<string> onSqlGenerated)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (IsDisposed) return false;
            if (_sending)
            {
                MessageDialog.Info(FindForm(), AppPresentation.AiBusyPrompt, AppPresentation.DrillDownAction);
                return false;
            }

            ModelPick model = CurrentModel();
            if (model == null)
            {
                bool hasModels = _models.Count > 0;
                MessageDialog.Info(FindForm(), hasModels
                    ? AppPresentation.AiModelSelectBeforeSend
                    : AppPresentation.AiModelConfigureBeforeSend, AppPresentation.DrillDownAction);
                if (hasModels)
                    _choicePanel.Toggle(_modelChip.Arrow, PopulateModels);
                return false;
            }

            AiConversation conversation;
            try
            {
                conversation = CreateConversation(AiDrillDownService.BuildConversationTitle(context.SourceName), true);
            }
            catch (Exception exception)
            {
                MessageDialog.Error(FindForm(), exception);
                return false;
            }

            SendDrillDownAsync(conversation, model, context, onSqlGenerated);
            return true;
        }

        /// <summary>在后台执行钻取明细 AI 请求，并在 UI 线程更新对话记录与回调 SQL 提取结果。</summary>
        private async void SendDrillDownAsync(
            AiConversation conversation,
            ModelPick model,
            DrillDownContext context,
            Action<string> onSqlGenerated)
        {
            string conversationId = conversation.Id;
            string rawQuestion = AiDrillDownService.BuildUserQuestion(context);
            string rawData = AiDrillDownService.FormatSelectedData(context);
            string rawSql = context.SourceSql ?? string.Empty;
            string tabName = string.IsNullOrWhiteSpace(context.SourceName) ? "当前结果" : context.SourceName.Trim();
            string thinkingLevel = _thinkingLevel;

            _sending = true;
            _errorConversationIds.Remove(conversationId);
            _unreadConversationIds.Remove(conversationId);
            SetComposerBusy(true);
            HideMention();
            _pendingConversationId = conversationId;
            _pendingUser = rawQuestion;
            RefreshConversationTabIcons();
            ShowTranscript();

            try
            {
                string questionNote;
                string sqlNote;
                string dataNote;
                string safeQuestion = AiTextRedactor.Redact(rawQuestion, out questionNote);
                string safeSql = AiTextRedactor.Redact(rawSql, out sqlNote);
                string safeData = AiTextRedactor.Redact(rawData, out dataNote);
                string thinkingDisplay = AiThinkingLevels.DisplayName(thinkingLevel);
                string systemText = AiDrillDownService.ComposeSystemText(model.Profile.DisplayName, model.ModelId, thinkingDisplay);
                string dialect = AiTextRedactor.DescribeDialect(context.ProviderId);
                string citationBlock = AiPrompt.Context(AppPresentation.DrillDownSentDataTitle, safeData);

                List<AiSentSection> sent = new List<AiSentSection>
                {
                    new AiSentSection
                    {
                        Kind = AiSentSection.Question,
                        Title = AppPresentation.AiSentQuestion,
                        Body = safeQuestion
                    },
                    new AiSentSection
                    {
                        Kind = AiSentSection.System,
                        Title = AppPresentation.AiSentSystem,
                        Body = systemText
                    },
                    new AiSentSection
                    {
                        Kind = AiSentSection.Dialect,
                        Title = AppPresentation.AiSentDialect,
                        Body = dialect
                    },
                    new AiSentSection
                    {
                        Kind = AiSentSection.Tab,
                        Title = tabName,
                        Body = safeSql
                    },
                    new AiSentSection
                    {
                        Kind = AiSentSection.Citation,
                        Title = AppPresentation.DrillDownSentDataTitle,
                        Body = safeData
                    }
                };

                AiSentCall call = AiAssistant.CreateCallSnapshot(model.Profile, model.ModelId, thinkingLevel);
                string finalUser = AiAssistant.ComposeUserMessage(
                    dialect,
                    true,
                    tabName,
                    safeSql,
                    safeQuestion,
                    citationBlock);
                string apiKey = AiSecretProtector.Unprotect(model.Profile.ProtectedKey);
                AiAuditEntry entry = new AiAuditEntry
                {
                    Action = "drilldown.send",
                    ConversationId = conversationId,
                    ConversationTitle = conversation.Title,
                    ModelDisplayName = AiModelCaption.Audit(model.Profile.DisplayName, model.ModelId),
                    Protocol = model.Profile.Protocol,
                    Endpoint = AiEndpoints.Describe(model.Profile.Endpoint),
                    SkillName = string.Empty,
                    SkillBody = string.Empty,
                    SystemText = systemText,
                    UserText = safeQuestion,
                    HistoryText = string.Empty,
                    TabName = tabName,
                    TabSql = safeSql,
                    HasTab = true,
                    Dialect = dialect,
                    ContextText = citationBlock,
                    IncludesPreview = true,
                    Redaction = CombineNotes(questionNote, CombineNotes(sqlNote, dataNote))
                };
                await ExecuteConversationTurnAsync(
                    conversationId,
                    model,
                    apiKey,
                    entry,
                    null,
                    systemText,
                    finalUser,
                    thinkingLevel,
                    safeQuestion,
                    sent,
                    call,
                    null,
                    reply =>
                    {
                        string extractedSql;
                        bool extracted = AiDrillDownService.TryExtractSqlBlock(reply.Text, out extractedSql);
                        onSqlGenerated?.Invoke(extracted ? extractedSql : null);
                    },
                    null,
                    null);
            }
            catch (Exception exception)
            {
                _sending = false;
                RunOnUiThread(() =>
                {
                    if (IsDisposed) return;
                    ClearPendingTurn();
                    MarkConversationError(conversationId);
                    SetComposerBusy(false);
                    RefreshConversationTabIcons();
                    ShowTranscript();
                    MessageDialog.Error(FindForm(), exception);
                });
            }
        }

        /// <summary>执行一次对话请求的共享生命周期（状态切换、调用模型、落盘、告警与异常恢复）。</summary>
        private async Task ExecuteConversationTurnAsync(
            string conversationId,
            ModelPick model,
            string apiKey,
            AiAuditEntry entry,
            IList<AiChatTurn> history,
            string systemText,
            string finalUserText,
            string thinkingLevel,
            string userTurnText,
            List<AiSentSection> sent,
            AiSentCall call,
            List<AiImageAttachment> images,
            Action<AiReply> onSucceeded,
            Action onFailed,
            Action onFinally)
        {
            _pendingConversationId = conversationId;
            _pendingUser = userTurnText;
            _pendingImages = images != null && images.Count > 0 ? images : null;
            _pendingSent = sent;
            _pendingCall = call;
            ShowTranscript();

            try
            {
                AiReply reply = await _assistant.AskAsync(
                    model.Profile,
                    apiKey,
                    model.ModelId,
                    entry,
                    history,
                    systemText,
                    finalUserText,
                    thinkingLevel,
                    call,
                    images);
                RunOnUiThread(() =>
                {
                    if (IsDisposed) return;
                    call.HttpStatus = reply.HttpStatus;
                    call.ElapsedMs = reply.ElapsedMs;
                    ClearPendingTurn();
                    // 等待期间用户可能已归档并删除对话；有意删除后不再保存回复或重建记录。
                    if (_assistant.Conversations.Get(conversationId) == null) return;
                    _assistant.Conversations.Append(conversationId, new AiChatTurn
                    {
                        Role = "user",
                        Text = userTurnText,
                        Sent = sent,
                        Call = call,
                        Images = images != null && images.Count > 0 ? images : null
                    });
                    _assistant.Conversations.Append(conversationId, new AiChatTurn
                    {
                        Role = "assistant",
                        Text = reply.Text,
                        InputTokens = reply.InputTokens,
                        OutputTokens = reply.OutputTokens
                    });
                    if (string.Equals(_currentId, conversationId, StringComparison.OrdinalIgnoreCase))
                        ClearConversationAlerts(conversationId);
                    else
                        MarkConversationUnread(conversationId);
                    RefreshConversationTabIcons();
                    ShowTranscript();
                    onSucceeded?.Invoke(reply);
                });
            }
            catch (Exception exception)
            {
                RunOnUiThread(() =>
                {
                    if (IsDisposed) return;
                    ClearPendingTurn();
                    MarkConversationError(conversationId);
                    onFailed?.Invoke();
                    RefreshConversationTabIcons();
                    ShowTranscript();
                    MessageDialog.Error(FindForm(), exception);
                });
            }
            finally
            {
                _sending = false;
                RunOnUiThread(() =>
                {
                    if (IsDisposed) return;
                    SetComposerBusy(false);
                    onFinally?.Invoke();
                    RefreshConversationTabIcons();
                });
            }
        }

        private void ClearPendingTurn()
        {
            _pendingUser = null;
            _pendingImages = null;
            _pendingConversationId = null;
            _pendingSent = null;
            _pendingCall = null;
        }

        /// <summary>有效输入通过模型校验后按需创建对话，保留这次编写的引用与附件，再沿用原请求链路。</summary>
        private async void SendButtonClick(object sender, EventArgs e)
        {
            if (_sending || IsCurrentOther()) return;
            string raw = _input.Text ?? string.Empty;
            bool hasImageAttachment = _attachments.Any(item => item.IsImage);
            if (string.IsNullOrWhiteSpace(raw) && !hasImageAttachment)
            {
                return;
            }

            ModelPick model = CurrentModel();
            if (model == null)
            {
                bool hasModels = _models.Count > 0;
                MessageDialog.Info(FindForm(), hasModels
                    ? AppPresentation.AiModelSelectBeforeSend
                    : AppPresentation.AiModelConfigureBeforeSend, "AI 对话");
                if (hasModels)
                    _choicePanel.Toggle(_modelChip.Arrow, PopulateModels);
                return;
            }

            AiConversation conversation = Current();
            if (conversation == null)
            {
                try
                {
                    conversation = CreateConversation("新对话", false);
                }
                catch (Exception exception)
                {
                    MessageDialog.Error(FindForm(), exception);
                    return;
                }
            }

            AiEditorSnapshot snapshot = _readEditor() ?? new AiEditorSnapshot();
            bool attachSql = !_omitSql && snapshot.HasTab;
            string conversationId = conversation.Id;
            IList<AiChatTurn> history = conversation.Messages;
            List<Attachment> sentAttachments = new List<Attachment>(_attachments);
            List<AiImageAttachment> sentImages = sentAttachments
                .Where(item => item.IsImage)
                .Select(item => item.Image)
                .ToList();
            _sending = true;
            _errorConversationIds.Remove(conversationId);
            _unreadConversationIds.Remove(conversationId);
            SetComposerBusy(true);
            HideMention();
            _input.Clear();
            _attachments.Clear();
            RebuildAttachmentChips();
            _pendingConversationId = conversationId;
            _pendingUser = raw;
            _pendingImages = sentImages.Count > 0 ? sentImages : null;
            RefreshConversationTabIcons();
            ShowTranscript();
            try
            {
                string userNote;
                string sqlNote = "无";
                string safeUser = AiTextRedactor.Redact(raw, out userNote);
                string safeSql = string.Empty;
                if (attachSql)
                    safeSql = AiTextRedactor.Redact(snapshot.Sql, out sqlNote);
                string skillNote = "无";
                StringBuilder skillNames = new StringBuilder();
                StringBuilder skillBodies = new StringBuilder();
                List<AiSentSection> sent = new List<AiSentSection>();
                sent.Add(new AiSentSection
                {
                    Kind = AiSentSection.Question,
                    Title = AppPresentation.AiSentQuestion,
                    Body = safeUser
                });
                string thinkingDisplay = AiThinkingLevels.DisplayName(_thinkingLevel);
                string systemBase = AiPrompt.SystemText(model.Profile.DisplayName, model.ModelId, thinkingDisplay);
                sent.Add(new AiSentSection
                {
                    Kind = AiSentSection.System,
                    Title = AppPresentation.AiSentSystem,
                    Body = systemBase
                });
                StringBuilder systemText = new StringBuilder(systemBase);
                foreach (AiSkill skill in SelectedSkills())
                {
                    if (skill == null || string.IsNullOrWhiteSpace(skill.Body)) continue;
                    string safeSkill = AiTextRedactor.Redact(skill.Body, out string note);
                    sent.Add(new AiSentSection
                    {
                        Kind = AiSentSection.Skill,
                        Title = skill.Name ?? string.Empty,
                        Body = safeSkill
                    });
                    skillNote = CombineNotes(skillNote, note);
                    if (skillNames.Length > 0) skillNames.Append("、");
                    skillNames.Append(skill.Name ?? string.Empty);
                    if (skillBodies.Length > 0)
                        skillBodies.AppendLine().AppendLine();
                    skillBodies.Append(safeSkill);
                    systemText.Append("\r\n\r\n");
                    systemText.Append(AiPrompt.Skill(skill.Name, safeSkill));
                }

                string system = systemText.ToString();
                string dialect = AiTextRedactor.DescribeDialect(snapshot.ProviderId);
                sent.Add(new AiSentSection
                {
                    Kind = AiSentSection.Dialect,
                    Title = AppPresentation.AiSentDialect,
                    Body = dialect
                });
                if (attachSql)
                {
                    sent.Add(new AiSentSection
                    {
                        Kind = AiSentSection.Tab,
                        Title = snapshot.TabName ?? string.Empty,
                        Body = safeSql
                    });
                }

                string contextNote = "无";
                bool includesPreview = false;
                StringBuilder context = new StringBuilder();
                foreach (Attachment attachment in sentAttachments)
                {
                    if (attachment.IsImage)
                    {
                        sent.Add(new AiSentSection
                        {
                            Kind = AiSentSection.Citation,
                            Title = "图片：" + (attachment.Image.FileName ?? "图片"),
                            Body = attachment.Image.SummaryText()
                        });
                        continue;
                    }
                    string safeBody = AiTextRedactor.Redact(attachment.Body, out string note);
                    sent.Add(new AiSentSection
                    {
                        Kind = AiSentSection.Citation,
                        Title = attachment.Label ?? string.Empty,
                        Body = safeBody
                    });
                    contextNote = CombineNotes(contextNote, note);
                    if (attachment.Preview)
                        includesPreview = true;
                    if (context.Length > 0)
                        context.AppendLine().AppendLine();
                    context.Append(AiPrompt.Context(attachment.Label, safeBody));
                }

                string historyText = AiAssistant.FormatHistory(history);
                if (historyText.Length > 0)
                {
                    sent.Add(new AiSentSection
                    {
                        Kind = AiSentSection.History,
                        Title = AppPresentation.AiSentHistory,
                        Body = historyText
                    });
                }

                AiSentCall call = AiAssistant.CreateCallSnapshot(model.Profile, model.ModelId, _thinkingLevel);
                _pendingSent = sent;
                _pendingCall = call;

                string questionForModel = string.IsNullOrWhiteSpace(safeUser) && sentImages.Count > 0
                    ? "请结合附带图片回答。"
                    : safeUser;
                string finalUser = AiAssistant.ComposeUserMessage(
                    dialect,
                    attachSql,
                    attachSql ? snapshot.TabName : string.Empty,
                    safeSql,
                    questionForModel,
                    context.ToString());
                string apiKey = AiSecretProtector.Unprotect(model.Profile.ProtectedKey);
                AiAuditEntry entry = new AiAuditEntry
                {
                    Action = "chat.send",
                    ConversationId = conversationId,
                    ConversationTitle = conversation.Title,
                    ModelDisplayName = AiModelCaption.Audit(model.Profile.DisplayName, model.ModelId),
                    Protocol = model.Profile.Protocol,
                    Endpoint = AiEndpoints.Describe(model.Profile.Endpoint),
                    SkillName = skillNames.ToString(),
                    SkillBody = skillBodies.ToString(),
                    SystemText = system,
                    UserText = safeUser,
                    HistoryText = AiAssistant.FormatHistory(history),
                    TabName = attachSql ? snapshot.TabName : string.Empty,
                    TabSql = attachSql ? safeSql : string.Empty,
                    HasTab = attachSql,
                    Dialect = dialect,
                    ContextText = context.ToString(),
                    IncludesPreview = includesPreview,
                    Redaction = CombineNotes(userNote, CombineNotes(sqlNote, CombineNotes(skillNote, contextNote)))
                };
                await ExecuteConversationTurnAsync(
                    conversationId,
                    model,
                    apiKey,
                    entry,
                    history,
                    system,
                    finalUser,
                    _thinkingLevel,
                    safeUser,
                    sent,
                    call,
                    sentImages,
                    reply => MaybeTitle(conversationId, model, apiKey),
                    () => RestoreComposerAfterFailure(conversationId, raw, sentAttachments),
                    () =>
                    {
                        _omitSql = false;
                        RefreshSqlReference();
                    });
            }
            catch (Exception exception)
            {
                _sending = false;
                RunOnUiThread(() =>
                {
                    if (IsDisposed) return;
                    ClearPendingTurn();
                    MarkConversationError(conversationId);
                    RestoreComposerAfterFailure(conversationId, raw, sentAttachments);
                    SetComposerBusy(false);
                    _omitSql = false;
                    RefreshSqlReference();
                    RefreshConversationTabIcons();
                    ShowTranscript();
                    MessageDialog.Error(FindForm(), exception);
                });
            }
        }

        private void RestoreComposerAfterFailure(string conversationId, string raw, List<Attachment> sentAttachments)
        {
            if (string.Equals(_currentId, conversationId, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrEmpty(_input.Text))
                _input.Text = raw;
            if (_attachments.Count == 0)
            {
                foreach (Attachment item in sentAttachments)
                {
                    if (item.IsImage)
                        AddImageAttachment(item.Image);
                    else
                        AddAttachment(item.Label, item.Body, item.Kind);
                }
            }
        }

        /// <summary>存储通知的 UI 边界，读取失败显示完整异常而不替换旧页签或输入。</summary>
        private void ConversationsChanged(object sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Guard(ReloadFromStore)));
                return;
            }

            Guard(ReloadFromStore);
        }

        private void ChoicesChanged(object sender, EventArgs e)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Guard(ReloadChoices)));
                return;
            }

            Guard(ReloadChoices);
        }

        private void ReloadFromStore()
        {
            if (_closingSession) return;
            string id = _currentId;
            ReloadTabs();
            if (!string.IsNullOrEmpty(id))
                Select(id);
            if (string.IsNullOrEmpty(_currentId) || !TabExists(_currentId))
                SelectFirstActive();
            ShowTranscript();
        }

        /// <summary>先读取轻量对话摘要及历史快照，再在 UI 线程替换页签；不触碰未发送输入与附件。</summary>
        private void ReloadTabs()
        {
            IReadOnlyList<AiConversationSummary> conversations = _assistant.Conversations.GetSummaries();
            List<RecentHistoryList.Entry> chatHistory = BuildRecentHistory(conversations, AiConversationKinds.Chat);
            List<RecentHistoryList.Entry> otherHistory = BuildRecentHistory(conversations, AiConversationKinds.Other);
            List<TabPage> pages = new List<TabPage>();
            HashSet<string> otherIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AiConversationSummary conversation in conversations)
            {
                if (conversation == null) continue;
                if (AiConversationKinds.IsOther(conversation.Kind))
                    otherIds.Add(conversation.Id);
                if (conversation.Archived) continue;
                pages.Add(new TabPage(CloseMark.Caption(conversation.Title, _tabs.Font))
                {
                    Tag = conversation.Id,
                    ImageIndex = ConversationTabIconDefault
                });
            }
            _binding = true;
            try
            {
                _otherConversationIds.Clear();
                foreach (string otherId in otherIds)
                    _otherConversationIds.Add(otherId);
                _tabs.TabPages.Clear();
                _tabs.TabPages.AddRange(pages.ToArray());
                _recentHistory.SetItems(RecentChatTabKey, chatHistory);
                _recentHistory.SetItems(RecentOtherTabKey, otherHistory);
                RefreshConversationTabIcons();
                ApplyTranscriptVisibility(false);
            }
            finally { _binding = false; }
        }

        /// <summary>按会话状态刷新所有页签图标。状态优先级是等待、失败、未读、默认。</summary>
        private void RefreshConversationTabIcons()
        {
            for (int index = 0; index < _tabs.TabPages.Count; index++)
            {
                TabPage page = _tabs.TabPages[index];
                page.ImageIndex = ResolveConversationTabIcon(page.Tag as string);
            }
        }

        /// <summary>计算某条会话应显示的图标索引。</summary>
        /// <param name="conversationId">会话标识。</param>
        /// <returns>页签图标索引。</returns>
        private int ResolveConversationTabIcon(string conversationId)
        {
            if (!string.IsNullOrEmpty(conversationId) && _otherConversationIds.Contains(conversationId))
                return ConversationTabIconOther;
            if (!string.IsNullOrEmpty(conversationId)
                && _sending
                && string.Equals(conversationId, _pendingConversationId, StringComparison.OrdinalIgnoreCase))
                return ConversationTabIconPending;
            if (!string.IsNullOrEmpty(conversationId) && _errorConversationIds.Contains(conversationId))
                return ConversationTabIconError;
            if (!string.IsNullOrEmpty(conversationId) && _unreadConversationIds.Contains(conversationId))
                return ConversationTabIconUnread;
            return ConversationTabIconDefault;
        }

        /// <summary>没有对话时显示原生历史首页，避免 WebView 吃掉首页点击。</summary>
        private void ApplyTranscriptVisibility(bool refreshHistory = true)
        {
            bool any = _tabs.TabPages.Count > 0;
            _tabs.Visible = any;
            MeasureTabBar();
            _homeTitle.Visible = !any;
            _empty.Visible = !any;
            _transcript.Visible = any;
            if (any) RequestBrowser();
            else if (refreshHistory) RefreshRecentHistory();
            ApplyComposerMode();
        }

        private void TabsSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding) return;
            if (_tabs.SelectedTab == null) return;
            _currentId = _tabs.SelectedTab.Tag as string;
            ClearConversationAlerts(_currentId);
            RefreshConversationTabIcons();
            ApplyComposerMode();
            ShowTranscript();
        }

        private void TabsMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            int index = CloseMark.TabIndexAt(_tabs, e.Location);
            if (index < 0) return;
            if (!CloseMark.Hit(_tabs.GetTabRect(index), e.Location, _tabs.Font)) return;
            string id = _tabs.TabPages[index].Tag as string;
            BeginInvoke(new Action(() => Guard(() => CloseByGlyph(id))));
        }

        private void TabsMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            int index = CloseMark.TabIndexAt(_tabs, e.Location);
            if (index >= 0 && _tabs.SelectedIndex != index)
                _tabs.SelectedIndex = index;
            string id = index >= 0 ? _tabs.TabPages[index].Tag as string : null;
            ShowConversationMenu(_tabs, e.Location, id, false);
        }

        private void HistoryItemContextMenu(string id, Point location)
        {
            ShowConversationMenu(_recentHistory, location, id, true);
        }

        private void EmptyMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            Control source = sender as Control ?? _empty;
            ShowConversationMenu(source, e.Location, null, false);
        }

        /// <summary>同步对话右键菜单目标、启用状态与动态悬浮说明后弹出菜单。</summary>
        /// <param name="source">弹出锚点控件。</param>
        /// <param name="location">相对 <paramref name="source"/> 的客户区坐标。</param>
        /// <param name="conversationId">命中的对话标识；空白区域传 null。</param>
        /// <param name="isArchivedHistoryItem">为 true 时表示来自历史首页已归档条目。</param>
        /// <remarks>WinForms 中 Closed 早于菜单项 Click 触发，因此仅在每次弹出前更新 <see cref="_menuConversationId"/>，不在 Closed 中清空。</remarks>
        private void ShowConversationMenu(Control source, Point location, string conversationId, bool isArchivedHistoryItem)
        {
            _menuConversationId = conversationId;
            bool hasTarget = !string.IsNullOrEmpty(conversationId);
            bool isOther = hasTarget && IsOtherConversation(conversationId);
            _renameItem.Enabled = hasTarget && !isOther;
            _renameItem.ToolTipText = isOther ? AppPresentation.AiTabMenuRenameOtherDisabledTip : AppPresentation.AiTabMenuRenameTip;
            _openLocalLogItem.Enabled = hasTarget;
            _archiveItem.Enabled = hasTarget && !isArchivedHistoryItem;
            _archiveItem.ToolTipText = isArchivedHistoryItem ? AppPresentation.AiTabMenuArchiveAlreadyTip : AppPresentation.AiTabMenuArchiveTip;
            _deleteItem.Enabled = hasTarget;
            _tabMenu.Show(source, location);
        }

        /// <summary>判断指定对话是否为只读「其他」交互记录，优先查内存集合并在未命中时回查存储。</summary>
        private bool IsOtherConversation(string conversationId)
        {
            if (string.IsNullOrEmpty(conversationId)) return false;
            if (_otherConversationIds.Contains(conversationId)) return true;
            AiConversation conversation = _assistant.Conversations.Get(conversationId);
            return conversation != null && AiConversationKinds.IsOther(conversation.Kind);
        }

        /// <summary>归档历史按聊天时间显示，旧记录仅使用创建时间，不迁移或回填文件。</summary>
        private void RefreshRecentHistory()
        {
            IReadOnlyList<AiConversationSummary> summaries = _assistant.Conversations.GetSummaries();
            _recentHistory.SetItems(RecentChatTabKey, BuildRecentHistory(summaries, AiConversationKinds.Chat));
            _recentHistory.SetItems(RecentOtherTabKey, BuildRecentHistory(summaries, AiConversationKinds.Other));
        }

        /// <summary>在改动界面前验证并生成完整历史条目，坏时间或读取错误不交付半成品。</summary>
        private static List<RecentHistoryList.Entry> BuildRecentHistory(IReadOnlyList<AiConversationSummary> conversations, string kind)
        {
            string targetKind = AiConversationKinds.Normalize(kind);
            List<RecentHistoryList.Entry> items = new List<RecentHistoryList.Entry>();
            foreach (AiConversationSummary conversation in conversations)
            {
                if (conversation == null || !conversation.Archived) continue;
                if (!string.Equals(AiConversationKinds.Normalize(conversation.Kind), targetKind, StringComparison.OrdinalIgnoreCase)) continue;
                string time = string.IsNullOrEmpty(conversation.LastChatUtc) ? conversation.CreatedUtc : conversation.LastChatUtc;
                string detail = !string.IsNullOrWhiteSpace(conversation.Subtitle)
                    ? conversation.Title + "\r\n" + conversation.Subtitle
                    : conversation.Title;
                items.Add(new RecentHistoryList.Entry
                {
                    Id = conversation.Id,
                    Title = conversation.Title,
                    Subtitle = conversation.Subtitle,
                    Detail = detail,
                    Utc = DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime()
                });
            }
            return items;
        }

        /// <summary>单独按 Enter 发送。Shift+Enter 留给文本框换行。等待回复或处于只读记录时不响应发送。</summary>
        private void InputKeyDown(object sender, KeyEventArgs e)
        {
            if (IsCurrentOther()) return;
            if (_mention != null && _mention.Visible)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    HideMention();
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }

                if (e.KeyCode == Keys.Down)
                {
                    _mention.MoveSelection(1);
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }

                if (e.KeyCode == Keys.Up)
                {
                    _mention.MoveSelection(-1);
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }

                if (e.KeyCode == Keys.Enter && !e.Shift)
                {
                    _mention.AcceptCurrent();
                    e.SuppressKeyPress = true;
                    e.Handled = true;
                    return;
                }
            }

            if (e.Control && !e.Alt && !e.Shift && e.KeyCode == Keys.V && Clipboard.ContainsImage())
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
                PasteClipboardImage();
                return;
            }

            if (e.KeyCode != Keys.Enter || e.Shift || e.Control || e.Alt) return;
            e.SuppressKeyPress = true;
            e.Handled = true;
            if (_sending || !_send.Enabled) return;
            SendButtonClick(_send, EventArgs.Empty);
        }

        private void InputTextChanged(object sender, EventArgs e)
        {
            UpdateSendButton();
            if (_suppressMention || _sending || _mention == null || IsCurrentOther()) return;
            string text = _input.Text ?? string.Empty;
            int caret = _input.SelectionStart;
            string filter;
            int at = MentionAt(text, caret, out filter);
            if (at < 0)
            {
                HideMention();
                return;
            }

            _mentionStart = at;
            Guard(() => ShowMention(filter));
        }

        private static int MentionAt(string text, int caret, out string filter)
        {
            filter = string.Empty;
            if (text == null || caret < 1 || caret > text.Length) return -1;
            int start = caret;
            while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
                start--;
            if (start >= text.Length || text[start] != '@') return -1;
            filter = text.Substring(start + 1, caret - start - 1);
            return start;
        }

        private void ShowMention(string filter)
        {
            AiMentionSource source = _readMentions() ?? new AiMentionSource();
            List<MentionChoice> choices = new List<MentionChoice>();
            choices.Add(new MentionChoice("文件", MentionKind.File, null, null));
            choices.Add(new MentionChoice("图片", MentionKind.Image, null, null));
            if (source.HasPreview && !string.IsNullOrWhiteSpace(source.PreviewText))
                choices.Add(new MentionChoice("结果预览", MentionKind.Preview, source.PreviewLabel, source.PreviewText));
            else
                choices.Add(new MentionChoice("结果预览", MentionKind.Preview, null, null) { Enabled = false });
            IReadOnlyList<AiSavedQuery> queries = source.Queries ?? new AiSavedQuery[0];
            foreach (AiSavedQuery query in queries)
            {
                if (query == null || string.IsNullOrWhiteSpace(query.Name)) continue;
                if (!string.IsNullOrEmpty(filter)
                    && query.Name.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) < 0)
                    continue;
                choices.Add(new MentionChoice(query.Name, MentionKind.Query, query.Name, query.Sql ?? string.Empty));
            }

            Point origin = _input.GetPositionFromCharIndex(Math.Max(0, _input.SelectionStart));
            Point screen = _input.PointToScreen(new Point(origin.X, origin.Y + _input.Font.Height));
            _mention.ShowChoices(choices, screen, _input.Font.Height, _input.Font, FindForm());
        }

        private void HideMention()
        {
            if (_mention != null && _mention.Visible)
                _mention.Hide();
        }

        /// <summary>输入框失去焦点后收起引用弹窗。鼠标正点在弹窗上时保留，让单击能选中条目。</summary>
        /// <remarks>由 <see cref="Control.BeginInvoke(Delegate)"/> 延后调用，此时焦点已经落到新位置。</remarks>
        private void HideMentionUnlessInside()
        {
            if (IsDisposed || _mention == null || !_mention.Visible || _input.Focused) return;
            if (_mention.Bounds.Contains(Cursor.Position)) return;
            HideMention();
        }

        /// <summary>正文点击通过 WebView2 通知，只收起本对话的弹层。</summary>
        private void CloseTranscriptPopups()
        {
            _choicePanel.Close();
            if (_tabMenu.Visible) _tabMenu.Close(ToolStripDropDownCloseReason.AppClicked);
            HideMention();
        }

        private void AcceptMention(MentionChoice choice)
        {
            HideMention();
            if (choice == null || !choice.Enabled) return;
            if (choice.Kind == MentionKind.File)
            {
                AttachFile();
                return;
            }

            if (choice.Kind == MentionKind.Image)
            {
                AttachImageFiles();
                return;
            }

            if (choice.Kind == MentionKind.Preview && string.IsNullOrWhiteSpace(choice.Body))
                return;
            RemoveMentionToken();
            string label = choice.Kind == MentionKind.Preview
                ? "预览 " + (string.IsNullOrWhiteSpace(choice.Label) ? "结果" : choice.Label)
                : choice.Label;
            AddAttachment(label, choice.Body ?? string.Empty, choice.Kind);
        }

        private void AttachFile()
        {
            RemoveMentionToken();
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择要引用的文件";
                dialog.Filter = "文本文件|*.txt;*.sql;*.csv;*.json;*.md;*.log|所有文件|*.*";
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    string body = ReadTextFile(dialog.FileName, out bool truncated);
                    if (truncated)
                        body += Environment.NewLine + "（文件已截断，只附上前 64KB。）";
                    AddAttachment(Path.GetFileName(dialog.FileName), body, MentionKind.File);
                }
                catch (Exception exception)
                {
                    MessageDialog.Error(FindForm(), exception);
                }
            }
        }

        private static string ReadTextFile(string path, out bool truncated)
        {
            truncated = false;
            byte[] buffer = new byte[MaxFileBytes + 1];
            int read;
            using (FileStream stream = File.OpenRead(path))
                read = stream.Read(buffer, 0, buffer.Length);
            int length = Math.Min(read, MaxFileBytes);
            for (int index = 0; index < length; index++)
            {
                if (buffer[index] == 0)
                    throw new InvalidOperationException("这个文件不是文本，不能作为引用。");
            }

            truncated = read > MaxFileBytes;
            return Encoding.UTF8.GetString(buffer, 0, length);
        }

        private void RemoveMentionToken()
        {
            string text = _input.Text ?? string.Empty;
            int caret = _input.SelectionStart;
            if (_mentionStart < 0 || _mentionStart > caret || _mentionStart >= text.Length) return;
            _suppressMention = true;
            _input.Text = text.Remove(_mentionStart, caret - _mentionStart);
            _input.SelectionStart = Math.Min(_mentionStart, _input.Text.Length);
            _suppressMention = false;
            _mentionStart = -1;
        }

        private void AttachImageFiles()
        {
            RemoveMentionToken();
            int remaining = AiImageHelper.MaxImagesPerTurn - _attachments.Count(item => item.IsImage);
            if (remaining <= 0)
            {
                MessageDialog.Info(FindForm(), "每轮最多附带 " + AiImageHelper.MaxImagesPerTurn.ToString(CultureInfo.InvariantCulture) + " 张图片。", "AI 对话");
                return;
            }

            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择要发送的图片";
                dialog.Filter = "图片文件|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|所有文件|*.*";
                dialog.Multiselect = true;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    foreach (string path in dialog.FileNames.Take(remaining))
                    {
                        AiImageAttachment image = AiImageHelper.FromFile(path, _assistant.ConversationImagesDirectory);
                        AddImageAttachment(image);
                    }
                    if (dialog.FileNames.Length > remaining)
                        ShowWorkspaceNotice("已达到单轮 " + AiImageHelper.MaxImagesPerTurn.ToString(CultureInfo.InvariantCulture) + " 张图片上限");
                }
                catch (Exception exception)
                {
                    MessageDialog.Error(FindForm(), exception);
                }
            }
        }

        private void PasteClipboardImage()
        {
            if (_sending || IsCurrentOther()) return;
            if (_attachments.Count(item => item.IsImage) >= AiImageHelper.MaxImagesPerTurn)
            {
                ShowWorkspaceNotice("每轮最多附带 " + AiImageHelper.MaxImagesPerTurn.ToString(CultureInfo.InvariantCulture) + " 张图片");
                return;
            }

            try
            {
                using (Image clip = Clipboard.GetImage())
                {
                    if (clip == null) return;
                    _pastedImageCount++;
                    string name = "截图" + _pastedImageCount.ToString(CultureInfo.InvariantCulture) + ".png";
                    AiImageAttachment image = AiImageHelper.FromImage(clip, name, _assistant.ConversationImagesDirectory);
                    AddImageAttachment(image);
                }
            }
            catch (Exception exception)
            {
                MessageDialog.Error(FindForm(), exception);
            }
        }

        private void AddImageAttachment(AiImageAttachment image)
        {
            if (image == null) return;
            Attachment attachment = new Attachment
            {
                Label = image.FileName ?? "图片",
                Image = image,
                Kind = MentionKind.Image
            };
            Button chip = ReferenceChip(MentionKind.Image);
            chip.Text = CloseMark.Caption(attachment.Label, chip.Font);
            attachment.View = chip;
            chip.MouseDown += (sender, args) =>
            {
                if (args.Button != MouseButtons.Left) return;
                if (CloseMark.Hit(chip.ClientRectangle, args.Location, chip.Font))
                {
                    _attachments.Remove(attachment);
                    BeginInvoke(new Action(RebuildAttachmentChips));
                    return;
                }

                Guard(() => AiAttachmentPreviewForm.ShowImage(FindForm(), image, _assistant.ConversationImagesDirectory));
            };
            _tips.SetToolTip(chip, "点击预览图片，点右侧 × 移除" + Environment.NewLine + image.SummaryText());
            _attachments.Add(attachment);
            chip.Visible = !IsCurrentOther();
            _chipRow.Controls.Add(chip);
            UpdateSendButton();
            LayoutComposer();
        }

        private void AddAttachment(string label, string body, MentionKind kind)
        {
            Attachment attachment = new Attachment
            {
                Label = label ?? string.Empty,
                Body = body ?? string.Empty,
                Kind = kind
            };
            Button chip = ReferenceChip(kind);
            chip.Text = CloseMark.Caption(attachment.Label, chip.Font);
            attachment.View = chip;
            chip.MouseDown += (sender, args) =>
            {
                if (args.Button != MouseButtons.Left) return;
                if (CloseMark.Hit(chip.ClientRectangle, args.Location, chip.Font))
                {
                    _attachments.Remove(attachment);
                    BeginInvoke(new Action(RebuildAttachmentChips));
                    return;
                }

                Guard(() => AiAttachmentPreviewForm.ShowText(FindForm(), attachment.Label, attachment.Body));
            };
            _tips.SetToolTip(chip, kind == MentionKind.Preview ? AppPresentation.AiPreviewChipTip : AppPresentation.AiAttachmentChipTip);
            _attachments.Add(attachment);
            chip.Visible = !IsCurrentOther();
            _chipRow.Controls.Add(chip);
            LayoutComposer();
        }

        private void RebuildAttachmentChips()
        {
            List<Control> keep = new List<Control>();
            foreach (Attachment attachment in _attachments)
            {
                if (attachment.View != null)
                    keep.Add(attachment.View);
            }

            for (int index = _chipRow.Controls.Count - 1; index >= 0; index--)
            {
                Control control = _chipRow.Controls[index];
                if (control == _skillChip || control == _sqlRef) continue;
                _chipRow.Controls.RemoveAt(index);
                if (!keep.Contains(control))
                    control.Dispose();
            }

            bool showAttachments = !IsCurrentOther();
            foreach (Control view in keep)
            {
                if (!view.IsDisposed)
                {
                    view.Visible = showAttachments;
                    _chipRow.Controls.Add(view);
                }
            }

            UpdateSendButton();
            LayoutComposer();
        }

        /// <summary>先按新宽度重排底栏；底栏变高或变矮时再排一次，让对话正文把这块高度让出来。</summary>
        /// <param name="e">本次布局的原因。</param>
        /// <remarks>只在界面线程由 WinForms 调用。重入时只做基类布局，避免测量和摆放互相触发。第二次布局会改正文区域的高度。</remarks>
        protected override void OnLayout(LayoutEventArgs e)
        {
            if (_composerLayoutDepth > 0)
            {
                base.OnLayout(e);
                return;
            }

            _composerLayoutDepth++;
            try
            {
                base.OnLayout(e);
                int before = BottomChromeHeight();
                if (_composer != null && _composer.Visible)
                    LayoutComposer();
                if (_readOnlyBar != null && _readOnlyBar.Visible)
                    LayoutReadOnlyBar();
                if (BottomChromeHeight() != before)
                    base.OnLayout(e);
            }
            finally
            {
                _composerLayoutDepth--;
            }
        }

        private int BottomChromeHeight()
        {
            int height = 0;
            if (_composer != null && !_composer.IsDisposed && _composer.Visible)
                height += _composer.Height;
            if (_readOnlyBar != null && !_readOnlyBar.IsDisposed && _readOnlyBar.Visible)
                height += _readOnlyBar.Height;
            return height;
        }

        /// <summary>按栏宽与当前 DPI 排布紧凑只读提示栏，仅展示只读说明文字。</summary>
        private void LayoutReadOnlyBar()
        {
            if (_readOnlyBar == null || _readOnlyLabel == null || !_readOnlyBar.Visible)
                return;
            int width = _readOnlyBar.ClientSize.Width;
            if (width <= 0) return;
            int padX = AppForm.ScaleLogical(this, 8);
            int padY = AppForm.ScaleLogical(this, 8);
            int labelWidth = Math.Max(1, width - padX * 2);
            Size measured = TextRenderer.MeasureText(
                _readOnlyLabel.Text,
                _readOnlyLabel.Font,
                new Size(labelWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.TextBoxControl);
            int contentHeight = Math.Max(_readOnlyLabel.Font.Height + 2, measured.Height + 2);
            int barHeight = contentHeight + padY * 2;
            _readOnlyLabel.SetBounds(padX, padY, labelWidth, contentHeight);
            if (_readOnlyBar.Height != barHeight)
                _readOnlyBar.Height = barHeight;
        }

        /// <summary>输入框铺满栏宽，发送按钮对齐输入客户区右缘，底栏按内容和底部留白撑开。</summary>
        /// <remarks>只在界面线程调用。手柄在对话正文下沿。五个区域不靠停靠，避免分割条拖动时输入框留在旧位置盖住 Skill 和引用。这里仅测量当前说明，不切换文字。测量比文字区略窄并多留几像素，避免末行被挡住。宽度还没有时不改。模型芯片每次都按完整子型号测量，栏变宽后把文字放回来。输入框不设固定上限，只受当前对话栏剩余高度限制。</remarks>
        private void LayoutComposer()
        {
            if (_composer == null || _chipRow == null || _inputGrip == null || _inputHost == null || _mentionHint == null || _modelRow == null || _tabBar == null) return;
            int width = _composer.ClientSize.Width;
            if (width <= 0) return;
            if (_chipRow.Width != width)
                _chipRow.Width = width;
            Size preferred = _chipRow.GetPreferredSize(new Size(width, int.MaxValue));
            int chips = Math.Max(36, preferred.Height);
            int hintWidth = Math.Max(1, width - _mentionHint.Padding.Horizontal - 4);
            Size measured = TextRenderer.MeasureText(
                _mentionHint.Text,
                _mentionHint.Font,
                new Size(hintWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.TextBoxControl);
            int hint = Math.Max(20, measured.Height + _mentionHint.Padding.Vertical + 4);
            Size sendSize = _send.GetPreferredSize(Size.Empty);
            int modelRowHeight = Math.Max(Math.Max(36, sendSize.Height), _thinkingChip.GetPreferredSize(Size.Empty).Height);
            _inputRoom = ClientSize.Height - Padding.Vertical - _tabBar.Height - InputGripHeight - chips - hint - modelRowHeight - _composer.Padding.Bottom;
            int inputHeight = ClampInputToRoom(_inputHeight, _inputRoom);
            int y = 0;
            _inputGrip.SetBounds(0, y, width, InputGripHeight);
            y += InputGripHeight;
            _chipRow.SetBounds(0, y, width, chips);
            y += chips;
            _inputHost.SetBounds(0, y, width, inputHeight);
            y += inputHeight;
            _mentionHint.SetBounds(0, y, width, hint);
            y += hint;
            _modelRow.SetBounds(0, y, width, modelRowHeight);
            y += modelRowHeight;
            int modelLeft = 4;
            string modelCaption = CurrentModelText();
            Size thinking = _thinkingChip.GetPreferredSize(Size.Empty);
            int sendLeft = Math.Max(0, width - sendSize.Width);
            _send.SetBounds(sendLeft, (modelRowHeight - sendSize.Height) / 2, sendSize.Width, sendSize.Height);
            int available = Math.Max(0, sendLeft - modelLeft - 8);
            int thinkingWidth = Math.Min(thinking.Width, Math.Max(0, available - _modelChip.Arrow.Width));
            int modelWidth = Math.Min(_modelChip.WidthFor(modelCaption), available - thinkingWidth);
            _modelChip.SetBounds(modelLeft, (modelRowHeight - thinking.Height) / 2, modelWidth, thinking.Height);
            _modelChip.Caption.Text = AiComposerLayout.FitCaption(modelCaption, _chipFont,
                Math.Max(0, modelWidth - _modelChip.WidthFor(string.Empty)));
            _thinkingChip.SetBounds(_modelChip.Right + 4, _modelChip.Top, thinkingWidth, thinking.Height);
            int composerHeight = y + _composer.Padding.Bottom;
            if (_composer.Height != composerHeight)
                _composer.Height = composerHeight;
        }

        /// <summary>当前激活页签是否为只读「其他」交互记录。</summary>
        private bool IsCurrentOther()
        {
            return _tabs != null
                && _tabs.TabPages.Count > 0
                && !string.IsNullOrEmpty(_currentId)
                && _otherConversationIds.Contains(_currentId);
        }

        /// <summary>按当前页签类型在完整输入区与紧凑只读底栏之间切换，并修正禁用态输入框灰底；不清空草稿与附件数据。</summary>
        private void ApplyComposerMode()
        {
            if (_input == null || _modelChip == null || _thinkingChip == null || _skillChip == null || _mentionHint == null)
                return;
            bool readOnly = IsCurrentOther();
            if (readOnly)
            {
                _choicePanel?.Close();
                HideMention();
            }

            bool visibilityChanged = false;
            if (_composer != null && _composer.Visible == readOnly)
            {
                _composer.Visible = !readOnly;
                visibilityChanged = true;
            }
            if (_readOnlyBar != null && _readOnlyBar.Visible != readOnly)
            {
                _readOnlyBar.Visible = readOnly;
                visibilityChanged = true;
            }

            bool inputEnabled = !readOnly && !_sending;
            _input.Enabled = inputEnabled;
            _input.BackColor = inputEnabled ? SystemColors.Window : SystemColors.Control;
            _modelChip.Enabled = !readOnly;
            _thinkingChip.Enabled = !readOnly;
            _skillChip.Enabled = !readOnly;
            foreach (Attachment attachment in _attachments)
            {
                if (attachment != null && attachment.View != null && !attachment.View.IsDisposed)
                    attachment.View.Visible = !readOnly;
            }
            RefreshSqlReference();
            UpdateMentionHint();
            UpdateSendButton();
            if (readOnly)
                LayoutReadOnlyBar();
            else
                LayoutComposer();
            if (visibilityChanged)
                PerformLayout();
        }

        /// <summary>按 Skill 勾选状态更新输入区下方提示行。</summary>
        private void UpdateMentionHint()
        {
            if (_mentionHint == null || _mentionHint.IsDisposed) return;
            bool skillOn = _skillNames.Count != 0;
            _mentionHint.Text = skillOn ? _composerHint : AppPresentation.AiNoSkillHint;
            _mentionHint.ForeColor = skillOn ? SystemColors.GrayText : Color.Red;
        }

        /// <summary>等待回复或处于只读记录时禁用输入与发送按钮。</summary>
        /// <param name="busy">为 true 时正在等模型回复。</param>
        /// <remarks>只在界面线程调用。回复到达或失败后传 false。恢复可编辑状态时仍尊重当前是否处于只读页签。</remarks>
        private void SetComposerBusy(bool busy)
        {
            ApplyComposerMode();
        }

        /// <summary>按只读状态、等待状态和输入文字切换发送按钮。空白输入不发送，也不弹出「请输入问题。」。</summary>
        /// <remarks>只在界面线程调用。没有模型时点下去说明配置入口，没有对话时首次发送自动创建。</remarks>
        private void UpdateSendButton()
        {
            if (_send == null || _send.IsDisposed) return;
            bool hasContent = !string.IsNullOrWhiteSpace(_input.Text) || _attachments.Any(item => item.IsImage);
            bool canSend = !IsCurrentOther() && !_sending && hasContent;
            if (_send.Enabled != canSend) _send.Enabled = canSend;
        }

        /// <summary>点中引用文字末尾的关闭标记去掉这次页签；点主体区域则只读预览当前 SQL。</summary>
        private void SqlRefMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (CloseMark.Hit(_sqlRef.ClientRectangle, e.Location, _sqlRef.Font))
            {
                _omitSql = true;
                RefreshSqlReference();
                return;
            }

            AiEditorSnapshot snapshot = _readEditor();
            if (snapshot != null && snapshot.HasTab)
                Guard(() => AiAttachmentPreviewForm.ShowText(FindForm(), snapshot.TabName, snapshot.Sql));
        }

        private void CloseByGlyph(string id)
        {
            AiConversation conversation = _assistant.Conversations.Get(id);
            if (conversation == null) return;
            int count = conversation.Messages == null ? 0 : conversation.Messages.Count;
            if (AiConversationKinds.ShouldDropEmptyOnClose(conversation.Kind, count, conversation.Title))
            {
                DeleteConversation(conversation, false, false);
                return;
            }

            if (!string.Equals(_currentId, conversation.Id, StringComparison.OrdinalIgnoreCase))
                Select(conversation.Id);
            ArchiveCurrent(true);
        }

        /// <summary>对话正文下沿的拖动手柄。高度固定，位置由底栏测量后写入。</summary>
        /// <returns>尚未加入底栏的面板。调用方负责加入并在布局时摆放。</returns>
        private Panel CreateInputGrip()
        {
            Panel grip = new Panel
            {
                Height = InputGripHeight,
                Cursor = Cursors.SizeNS,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            grip.MouseDown += InputGripMouseDown;
            grip.MouseMove += InputGripMouseMove;
            grip.MouseUp += InputGripMouseUp;
            grip.MouseCaptureChanged += InputGripCaptureChanged;
            _tips.SetToolTip(grip, AppPresentation.AiInputResizeTip);
            return grip;
        }

        /// <summary>按下手柄后记住起点，随后的移动按垂直位移改输入框高度。</summary>
        private void InputGripMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || _inputGrip == null) return;
            _draggingInput = true;
            _dragStartY = Cursor.Position.Y;
            _dragStartHeight = ClampInputToRoom(_inputHeight, _inputRoom);
            _inputGrip.Capture = true;
        }

        /// <summary>拖动时按对话栏剩余高度限制输入框，并立刻重排底栏。</summary>
        /// <remarks>底栏贴在下方。手柄在对话正文下沿，向上拖使输入框变高，手柄跟着上移。最低约一行。</remarks>
        private void InputGripMouseMove(object sender, MouseEventArgs e)
        {
            if (!_draggingInput) return;
            int next = ClampInputToRoom(_dragStartHeight + (_dragStartY - Cursor.Position.Y), _inputRoom);
            if (next == _inputHeight) return;
            _inputHeight = next;
            LayoutComposer();
        }

        /// <summary>松开鼠标后把高度写入会话，下次打开沿用。</summary>
        private void InputGripMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            FinishInputResize();
        }

        /// <summary>捕获被系统拿走时同样结束拖动，避免高度停在半截状态却没记住。</summary>
        private void InputGripCaptureChanged(object sender, EventArgs e)
        {
            if (_inputGrip != null && !_inputGrip.Capture)
                FinishInputResize();
        }

        /// <summary>结束拖动。高度没变则不写设置。</summary>
        /// <remarks>只在界面线程调用。写入 <c>session.aiComposerInputHeight</c>，不出现在参数设置里。</remarks>
        private void FinishInputResize()
        {
            if (!_draggingInput) return;
            _draggingInput = false;
            if (_inputGrip != null && _inputGrip.Capture)
                _inputGrip.Capture = false;
            int stored = _settings.Get(CoreSettings.AiComposerInputHeight);
            if (stored == _inputHeight) return;
            _settings.Set(CoreSettings.AiComposerInputHeight, _inputHeight);
        }

        /// <summary>读出上次记住的输入框高度。超出可保存范围时回到默认。</summary>
        /// <param name="height">设置里的像素高度。</param>
        /// <returns>48 到 16384 之间的高度。越界时为 72。</returns>
        private static int NormalizeStoredInputHeight(int height)
        {
            if (height < InputHeightMin || height > InputHeightStoreMax)
                return InputHeightDefault;
            return height;
        }

        /// <summary>把拖动中的高度限制在一行以上，并且不超过当前对话栏放得下的高度。</summary>
        /// <param name="height">希望的像素高度。</param>
        /// <param name="room">当前对话栏在页签和底栏其余行之外还能给输入框的高度。尚未布局时可能很小。</param>
        /// <returns>实际用于摆放的高度。对话栏还没高度时不按剩余空间裁剪。</returns>
        private static int ClampInputToRoom(int height, int room)
        {
            if (height < InputHeightMin) height = InputHeightMin;
            if (height > InputHeightStoreMax) height = InputHeightStoreMax;
            if (room >= InputHeightMin && height > room)
                height = room;
            return height;
        }

        /// <summary>页签条右侧的图标按钮，共用标题深灰背景。图像由本控件在释放时丢掉。</summary>
        /// <param name="fileName">Resources 下的文件名。</param>
        /// <param name="tip">悬浮说明。</param>
        /// <param name="click">点击时执行的动作。</param>
        /// <returns>停靠在右侧、宽 40 的平按钮，高度随页签条。</returns>
        private Button TabIconButton(string fileName, string tip, EventHandler click)
        {
            Image image = DatabaseTreeImageCatalog.LoadActionIcon(fileName, 24);
            _tabIcons.Add(image);
            Button button = new TabActionButton
            {
                Dock = DockStyle.Right,
                Width = 40,
                Image = image
            };
            button.Click += click;
            _tips.SetToolTip(button, tip);
            return button;
        }

        /// <summary>认出查看请求/响应详情或 SQL 对比链接并分派处理。其他地址返回 false。</summary>
        /// <param name="uriText">WebView 将要打开的地址。</param>
        /// <returns>这是插件内部链接时为 true。调用方应取消跳转。</returns>
        private bool TryOpenSent(string uriText)
        {
            if (!Uri.TryCreate(uriText ?? string.Empty, UriKind.Absolute, out Uri uri))
                return false;
            if (!string.Equals(uri.Host, "db2sheet.invalid", StringComparison.OrdinalIgnoreCase))
                return false;
            string path = uri.AbsolutePath ?? string.Empty;
            const string sentPrefix = "/sent/";
            const string responsePrefix = "/response/";
            const string comparePrefix = "/compare/";
            const string imagePrefix = "/image/";
            if (path.StartsWith(imagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = path.Substring(imagePrefix.Length).Trim('/').Split('/');
                if (parts.Length != 2
                    || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int imageIndex))
                    return false;
                string turnKey = parts[0];
                if (!string.Equals(turnKey, "pending", StringComparison.OrdinalIgnoreCase)
                    && !int.TryParse(turnKey, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return false;
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke(new Action(() => Guard(() => ShowTranscriptImage(turnKey, imageIndex))));
                return true;
            }
            if (path.StartsWith(comparePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = path.Substring(comparePrefix.Length).Trim('/').Split('/');
                if (parts.Length != 2
                    || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int turnIndex)
                    || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int codeIndex))
                    return false;
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke(new Action(() => Guard(() => ShowSqlCompare(turnIndex, codeIndex))));
                return true;
            }

            bool response = path.StartsWith(responsePrefix, StringComparison.OrdinalIgnoreCase);
            string prefix = response ? responsePrefix : sentPrefix;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            string key = path.Substring(prefix.Length).Trim('/');
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke(new Action(() =>
                {
                    if (response) ShowResponse(key);
                    else ShowSent(key);
                }));
            }
            return true;
        }

        /// <summary>提取助手 SQL 代码块并弹出模态双栏差异对比窗，按用户确认执行替换。</summary>
        /// <param name="turnIndex">助手消息在当前对话 <see cref="AiConversation.Messages"/> 中的索引。</param>
        /// <param name="codeIndex">代码块在该条助手回复中的 0 基顺序索引。</param>
        private void ShowSqlCompare(int turnIndex, int codeIndex)
        {
            if (IsDisposed || IsCurrentOther()) return;
            AiConversation conversation = Current();
            if (conversation == null || conversation.Messages == null
                || turnIndex < 0 || turnIndex >= conversation.Messages.Count)
                return;

            AiChatTurn turn = conversation.Messages[turnIndex];
            if (turn == null || !string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                return;

            string suggestedSql;
            if (!AiTranscriptHtml.TryExtractCodeBlock(turn.Text, codeIndex, out suggestedSql))
                return;

            AiEditorSnapshot snapshot = _readEditor() ?? new AiEditorSnapshot();
            AiSqlDiffDecision decision = AiSqlDiffForm.Show(
                FindForm(),
                snapshot,
                suggestedSql,
                _assistant.BrowserDataDirectory,
                _transcript.Environment,
                ex => _assistant.LogBrowserError("AI SQL 差异对比窗 WebView2 初始化失败：" + ex.Message, ex));

            if (decision == AiSqlDiffDecision.ReplaceCurrent)
                _replaceActiveSql?.Invoke(suggestedSql);
        }

        /// <summary>放大预览对话气泡中的图片缩略图。</summary>
        /// <param name="turnKey">pending 或用户消息序号。</param>
        /// <param name="imageIndex">图片在该轮 <see cref="AiChatTurn.Images"/> 中的 0 基索引。</param>
        private void ShowTranscriptImage(string turnKey, int imageIndex)
        {
            if (IsDisposed || imageIndex < 0) return;
            IList<AiImageAttachment> images = null;
            if (string.Equals(turnKey, "pending", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(_currentId, _pendingConversationId, StringComparison.OrdinalIgnoreCase))
                    images = _pendingImages;
            }
            else if (int.TryParse(turnKey, NumberStyles.None, CultureInfo.InvariantCulture, out int turnIndex))
            {
                AiConversation conversation = Current();
                if (conversation != null
                    && conversation.Messages != null
                    && turnIndex >= 0
                    && turnIndex < conversation.Messages.Count
                    && conversation.Messages[turnIndex] != null)
                {
                    images = conversation.Messages[turnIndex].Images;
                }
            }

            if (images == null || imageIndex >= images.Count || images[imageIndex] == null)
                return;
            AiAttachmentPreviewForm.ShowImage(FindForm(), images[imageIndex], _assistant.ConversationImagesDirectory);
        }

        /// <summary>按序号或等待中的这一轮打开请求详情。已有回复时带上那一次的输入 token 和调用信息。</summary>
        /// <param name="key">pending，或往来列表里的序号。</param>
        private void ShowSent(string key)
        {
            if (IsDisposed) return;
            IList<AiSentSection> sent = null;
            AiSentCall call = null;
            int? inputTokens = null;
            if (string.Equals(key, "pending", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(_currentId, _pendingConversationId, StringComparison.OrdinalIgnoreCase))
                {
                    sent = _pendingSent;
                    call = _pendingCall;
                }
            }
            else
            {
                int index;
                AiConversation conversation = Current();
                if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index)
                    && conversation != null
                    && conversation.Messages != null
                    && index >= 0
                    && index < conversation.Messages.Count
                    && conversation.Messages[index] != null)
                {
                    sent = conversation.Messages[index].Sent;
                    call = conversation.Messages[index].Call;
                    if (index + 1 < conversation.Messages.Count)
                    {
                        AiChatTurn reply = conversation.Messages[index + 1];
                        if (reply != null
                            && string.Equals(reply.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                            && reply.InputTokens.HasValue)
                        {
                            inputTokens = reply.InputTokens;
                        }
                    }
                }
            }

            if ((sent == null || sent.Count == 0) && call == null) return;
            AiSentDetailForm.Show(FindForm(), sent, inputTokens, call, _assistant.BrowserDataDirectory);
        }

        /// <summary>从助手消息序号找到前一条用户请求，并打开独立响应详情。</summary>
        /// <param name="key">助手消息在往来列表中的序号。</param>
        private void ShowResponse(string key)
        {
            if (IsDisposed) return;
            int index;
            AiConversation conversation = Current();
            if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index)
                || conversation == null
                || conversation.Messages == null
                || index <= 0
                || index >= conversation.Messages.Count)
                return;
            AiSentCall call = conversation.Messages[index - 1] == null
                ? null
                : conversation.Messages[index - 1].Call;
            if (call == null) return;
            AiSentDetailForm.ShowResponse(FindForm(), call, _assistant.BrowserDataDirectory);
        }

        /// <summary>第 1、3、7、13 次用户消息后，另起一次短请求生成标题。之后不再改。</summary>
        /// <param name="conversationId">刚写入回复的对话。</param>
        /// <param name="model">这次回答用的型号。</param>
        /// <param name="apiKey">已经解开的密钥。</param>
        private void MaybeTitle(string conversationId, ModelPick model, string apiKey)
        {
            AiConversation conversation = _assistant.Conversations.Get(conversationId);
            if (!ShouldRefreshTitle(conversation) || model == null) return;
            int serial = ++_titleSerial;
            BeginTitle(serial, conversation, model, apiKey);
        }

        /// <summary>标题请求无论成功或失败均聚合记入「其他」只读记录；失败时保留原标题且不弹错误详情。</summary>
        /// <param name="serial">这次请求的序号。更新的请求开始后，旧结果不再写标题。</param>
        /// <param name="conversation">发起时的对话副本，含刚写入的问答。</param>
        /// <param name="model">这次回答用的型号。</param>
        /// <param name="apiKey">已经解开的密钥。</param>
        private async void BeginTitle(int serial, AiConversation conversation, ModelPick model, string apiKey)
        {
            string prompt = null;
            string sourceKey = null;
            AiSentCall call = null;
            List<AiSentSection> sent = null;
            try
            {
                if (conversation == null || model.Profile == null) return;
                sourceKey = "chat.title:" + conversation.Id;
                prompt = AiPrompt.Title(conversation.Title, AiAssistant.RecentVisible(conversation.Messages, 1500));
                call = AiAssistant.CreateCallSnapshot(model.Profile, model.ModelId, AiThinkingLevels.Off);
                sent = new List<AiSentSection>
                {
                    new AiSentSection
                    {
                        Kind = AiSentSection.Question,
                        Title = "对话重命名提示词",
                        Body = prompt
                    }
                };
                AiAuditEntry entry = new AiAuditEntry
                {
                    Action = "chat.title",
                    ConversationId = conversation.Id,
                    ConversationTitle = conversation.Title,
                    ModelDisplayName = AiModelCaption.Audit(model.Profile.DisplayName, model.ModelId),
                    Protocol = model.Profile.Protocol,
                    Endpoint = AiEndpoints.Describe(model.Profile.Endpoint),
                    UserText = prompt,
                    HasTab = false,
                    Redaction = "无"
                };
                AiReply reply = await _assistant.AskPreferOffAsync(
                    model.Profile,
                    apiKey,
                    model.ModelId,
                    entry,
                    prompt,
                    call);
                string normalized = AiConversationStore.NormalizeGeneratedTitle(reply == null ? null : reply.Text);
                string recordTitle = "对话重命名：" + (normalized ?? conversation.Title);
                string subtitle = normalized != null ? "新标题：" + normalized : "未生成有效标题";
                _assistant.TryRecordOtherInteraction(
                    null,
                    sourceKey,
                    recordTitle,
                    subtitle,
                    new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                    new AiChatTurn
                    {
                        Role = "assistant",
                        Text = reply == null ? string.Empty : reply.Text,
                        InputTokens = reply == null ? (int?)null : reply.InputTokens,
                        OutputTokens = reply == null ? (int?)null : reply.OutputTokens,
                        IsError = normalized == null
                    });
                if (serial != _titleSerial) return;
                RunOnUiThread(() =>
                {
                    if (IsDisposed || serial != _titleSerial) return;
                    _assistant.Conversations.SetGeneratedTitle(conversation.Id, reply == null ? null : reply.Text);
                });
            }
            catch (Exception exception)
            {
                // 标题是附带请求。主回复已经成功，失败或审计写失败时保留原标题，不弹错误详情，但仍写入「其他」历史记录。
                if (call != null && !IsDisposed)
                {
                    string reason = AiAssistant.RedactErrorText(exception.Message, apiKey);
                    if (string.IsNullOrWhiteSpace(call.Failure)) call.Failure = reason;
                    _assistant.TryRecordOtherInteraction(
                        null,
                        sourceKey,
                        "对话重命名：" + (conversation == null ? string.Empty : conversation.Title),
                        "请求失败：" + AiAssistant.ShortSummary(reason),
                        new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                        new AiChatTurn { Role = "assistant", Text = "请求失败：" + reason, IsError = true });
                }
            }
        }

        /// <summary>未锁定，且这一轮是第 1、3、7 或 13 次用户消息时才刷新标题。</summary>
        /// <param name="conversation">刚写入回复的对话。</param>
        /// <returns>需要另起标题请求时为 true。第 13 轮之后不再自动改。</returns>
        private static bool ShouldRefreshTitle(AiConversation conversation)
        {
            if (conversation == null || conversation.TitleLocked || conversation.Messages == null) return false;
            int users = 0;
            foreach (AiChatTurn turn in conversation.Messages)
            {
                if (turn != null && string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase))
                    users++;
            }

            return users == 1 || users == 3 || users == 7 || users == 13;
        }

        private void ShowTranscript()
        {
            if (!_transcript.IsReady) return;
            AiConversation conversation = Current();
            bool pendingHere = (!string.IsNullOrEmpty(_pendingUser) || (_pendingImages != null && _pendingImages.Count > 0))
                && string.Equals(_currentId, _pendingConversationId, StringComparison.OrdinalIgnoreCase);
            AiChatTurn pending = null;
            if (pendingHere)
            {
                pending = new AiChatTurn
                {
                    Role = "user",
                    Text = _pendingUser,
                    Images = _pendingImages,
                    Sent = _pendingSent,
                    Call = _pendingCall
                };
            }

            string html = AiTranscriptHtml.Document(
                conversation == null ? null : conversation.Messages,
                pending,
                pendingHere && _sending,
                !IsCurrentOther(),
                _assistant.ConversationImagesDirectory);
            _transcript.Render(html);
        }

        private bool Select(string id)
        {
            for (int index = 0; index < _tabs.TabPages.Count; index++)
            {
                if (!string.Equals(_tabs.TabPages[index].Tag as string, id, StringComparison.OrdinalIgnoreCase))
                    continue;
                _binding = true;
                _tabs.SelectedIndex = index;
                _currentId = id;
                _binding = false;
                ClearConversationAlerts(_currentId);
                RefreshConversationTabIcons();
                ApplyComposerMode();
                ShowTranscript();
                return true;
            }

            return false;
        }

        /// <summary>把会话标记成失败，并清掉该会话的未读标记。</summary>
        /// <param name="conversationId">会话标识。</param>
        private void MarkConversationError(string conversationId)
        {
            if (string.IsNullOrEmpty(conversationId)) return;
            _unreadConversationIds.Remove(conversationId);
            _errorConversationIds.Add(conversationId);
        }

        /// <summary>把会话标记成未读，并清掉失败标记。</summary>
        /// <param name="conversationId">会话标识。</param>
        private void MarkConversationUnread(string conversationId)
        {
            if (string.IsNullOrEmpty(conversationId)) return;
            _errorConversationIds.Remove(conversationId);
            _unreadConversationIds.Add(conversationId);
        }

        /// <summary>用户查看会话后清除失败和未读提示。</summary>
        /// <param name="conversationId">会话标识。</param>
        private void ClearConversationAlerts(string conversationId)
        {
            if (string.IsNullOrEmpty(conversationId)) return;
            _errorConversationIds.Remove(conversationId);
            _unreadConversationIds.Remove(conversationId);
        }

        private void SelectFirstActive()
        {
            if (_tabs.TabPages.Count == 0)
            {
                _currentId = null;
                ApplyComposerMode();
                ShowTranscript();
                return;
            }

            Select(_tabs.TabPages[0].Tag as string);
        }

        private bool TabExists(string id)
        {
            for (int index = 0; index < _tabs.TabPages.Count; index++)
            {
                if (string.Equals(_tabs.TabPages[index].Tag as string, id, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>仅读取一次会话记忆，按名称去重并保留首次出现的顺序。</summary>
        private void LoadSkillChoice()
        {
            if (_skillChoiceLoaded) return;
            _skillChoiceLoaded = true;
            foreach (string part in (_settings.Get(CoreSettings.AiSkillChoice) ?? string.Empty).Split('|'))
            {
                string name = part.Trim();
                if (name.Length != 0 && !SkillChosen(name)) _skillNames.Add(name);
            }
        }

        /// <summary>按当前 Skill 列表顺序保留仍有效的已选名称，仅在名称序列改变时同步会话记忆。</summary>
        private void PruneSelectedSkillNames()
        {
            string before = string.Join("|", _skillNames);
            List<string> kept = SelectedSkills().Select(skill => skill.Name).ToList();
            _skillNames.Clear();
            _skillNames.AddRange(kept);
            if (!string.Equals(before, string.Join("|", _skillNames), StringComparison.Ordinal)) RememberSkillChoice();
        }

        private bool SkillChosen(string name) => _skillNames.Contains(name, StringComparer.OrdinalIgnoreCase);

        private IEnumerable<AiSkill> SelectedSkills() => _skills.Where(skill => SkillChosen(skill.Name));

        /// <summary>仅在选择变化时写入会话设置；不改变持久化格式。</summary>
        private void RememberSkillChoice()
        {
            string text = string.Join("|", _skillNames);
            if (!string.Equals(_settings.Get(CoreSettings.AiSkillChoice) ?? string.Empty, text, StringComparison.Ordinal))
                _settings.Set(CoreSettings.AiSkillChoice, text);
        }

        /// <summary>从本次已提交的快照绘制模型分组；选定子型号后保存全局选择。</summary>
        private void PopulateModels(AiChoicePanel panel)
        {
            foreach (var group in _models.GroupBy(pick => pick.Profile.Id, StringComparer.OrdinalIgnoreCase))
            {
                var models = panel.AddGroup(group.First().Profile.DisplayName);
                foreach (ModelPick pick in group)
                    panel.AddAction(pick.ModelId, () => Guard(() =>
                    {
                        bool changed = !SameModel(pick);
                        _modelId = pick.Profile.Id;
                        _modelName = pick.ModelId;
                        RememberModel();
                        ApplyChoiceButtons();
                        if (changed)
                            ShowWorkspaceNotice("已切换模型：" + pick.ModelId);
                    }), SameModel(pick), items: models);
            }
            panel.AddAction(AppPresentation.AiAddModelMenu, () => Guard(() => _openSettings(FindForm(), "AiModels")), image: CachedMentionIcon("icon_add.png", false));
        }

        /// <summary>逐项勾选或取消立即生效。设置窗由查询窗拥有。</summary>
        private void PopulateSkills(AiChoicePanel panel)
        {
            foreach (AiSkill skill in _skills)
                panel.AddCheck(skill.Name, SkillChosen(skill.Name), selected => Guard(() =>
                {
                    if (selected && !SkillChosen(skill.Name)) _skillNames.Add(skill.Name);
                    else if (!selected) _skillNames.RemoveAll(name => string.Equals(name, skill.Name, StringComparison.OrdinalIgnoreCase));
                    ApplyChoiceButtons();
                    RememberSkillChoice();
                    ShowWorkspaceNotice(AppPresentation.AiSkillToggledNotice(skill.Name, selected, _skillNames.Count));
                }));
            panel.AddAction(AppPresentation.AiAddSkillMenu, () => Guard(() => _openSettings(FindForm(), "AiSkills")), image: CachedMentionIcon("icon_add.png", false));
        }

        /// <summary>以单选方式修改思考强度，选定后立即保存。</summary>
        private void PopulateThinking(AiChoicePanel panel)
        {
            foreach (string level in new[] { AiThinkingLevels.Automatic, AiThinkingLevels.Low, AiThinkingLevels.Medium, AiThinkingLevels.High })
                panel.AddAction(AiThinkingLevels.DisplayName(level), () => Guard(() =>
                {
                    bool changed = !string.Equals(level, _thinkingLevel, StringComparison.OrdinalIgnoreCase);
                    _thinkingLevel = level;
                    _settings.Set(CoreSettings.AiThinkingChoice, level);
                    ApplyChoiceButtons();
                    if (changed)
                        ShowWorkspaceNotice("已切换思考强度：" + AiThinkingLevels.DisplayName(level));
                }), string.Equals(level, _thinkingLevel, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>从存储重新核对聊天资格，捕获本次发送的配置副本；不影响已经在途的请求。</summary>
        private ModelPick CurrentModel()
        {
            foreach (AiModelProfile profile in _assistant.Models.GetAll())
            {
                if (!string.Equals(profile.Id, _modelId, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string modelId in AiModelCatalog.Ids(profile))
                {
                    if (string.Equals(modelId, _modelName, StringComparison.OrdinalIgnoreCase))
                        return new ModelPick(profile, modelId);
                }
            }

            return null;
        }

        private bool SameModel(ModelPick pick)
        {
            return pick != null
                && string.Equals(pick.Profile.Id, _modelId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pick.ModelId, _modelName, StringComparison.OrdinalIgnoreCase);
        }

        private void RememberModel()
        {
            if (string.IsNullOrEmpty(_modelId) || string.IsNullOrEmpty(_modelName)) return;
            _settings.Set(CoreSettings.AiModelChoice, _modelId + "|" + _modelName);
        }

        /// <summary>对话正文独立于原生页体；只保留页签行，防止右侧按钮撑高时露出空白页框。Region 由控件接管。</summary>
        private void ClipTabPages()
        {
            if (!_tabs.IsHandleCreated || _tabs.TabCount == 0 || _tabs.Width <= 0) return;
            int bottom = _tabs.GetTabRect(0).Bottom;
            Size size = new Size(_tabs.Width, bottom);
            if (bottom <= 0 || size == _visibleTabSize) return;
            _visibleTabSize = size;
            _tabs.Region = new Region(new Rectangle(Point.Empty, size));
        }

        /// <summary>标题、原生页签和右侧动作共用动态条高，底部输入布局读取最终高度。</summary>
        /// <remarks>
        /// 页签控件高度收敛为页签行高度并贴底停靠，使页签下沿与对话正文相接；句柄未建或无页签时保持顶栏高度。
        /// 仅在 UI 线程调用；高度不变时不写回，避免与顶栏 Layout 事件循环触发。
        /// </remarks>
        private void MeasureTabBar()
        {
            if (_tabBar == null || IsDisposed || Disposing) return;
            int height = CloseMark.MeasureTabBarHeight(_tabs, _tabBar.Controls.Cast<Control>().Where(control => control != _tabs).ToArray());
            int tabsHeight = height;
            if (_tabs.IsHandleCreated && _tabs.TabCount > 0)
            {
                int row = _tabs.GetTabRect(0).Bottom;
                if (row > 0) tabsHeight = Math.Min(height, row);
            }
            if (_tabs.Height != tabsHeight) _tabs.Height = tabsHeight;
            ClipTabPages();
            if (_tabBar.Height == height) return;
            _tabBar.Height = height;
            LayoutComposer();
        }

        /// <summary>同步其他聊天窗口的最近手动选择；无关设置变化不重建菜单。</summary>
        /// <remarks>设置通知可能来自后台线程，菜单始终在所属 UI 线程刷新，释放后不再回调。</remarks>
        private void ModelChoiceChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => ModelChoiceChanged(sender, e)));
                return;
            }
            string current = string.IsNullOrEmpty(_modelId) ? string.Empty : _modelId + "|" + _modelName;
            if (!string.Equals(current, _settings.Get(CoreSettings.AiModelChoice) ?? string.Empty, StringComparison.Ordinal))
                ReloadChoices();
        }

        /// <summary>区分需要配置与已有可用型号但尚未手动选择的状态。</summary>
        private string CurrentModelText()
        {
            ModelPick model = _models.Find(SameModel);
            return model != null ? model.ModelId : _models.Count > 0
                ? AppPresentation.AiModelSelectionRequired : AppPresentation.AiModelConfigurationRequired;
        }

        /// <summary>同步模型与 Skill 芯片，并在未勾选 Skill 时用风险提醒替换原说明。</summary>
        /// <remarks>在界面线程调用；恢复说明时沿用本窗口抽中的文字，随后重算底栏高度，不影响发送。</remarks>
        private void ApplyChoiceButtons()
        {
            ModelPick model = _models.Find(SameModel);
            _tips.SetToolTip(_modelChip.Caption, model == null ? AppPresentation.AiModelTip : model.ModelId);
            _modelChip.Image = model == null
                ? AiModelIcons.For(string.Empty, null)
                : AiModelIcons.For(model.Profile.DisplayName, new[] { model.ModelId });
            _thinkingChip.Caption.Text = AiThinkingLevels.DisplayName(_thinkingLevel);
            _thinkingChip.Image = _thinkingIcon;
            int selected = _skillNames.Count;
            bool skillOn = selected != 0;
            _skillChip.Caption.Text = skillOn ? "Skills (" + selected + ")" : "Skills";
            _skillChip.Image = AiModelIcons.Skill(skillOn);
            UpdateMentionHint();
            LayoutComposer();
        }

        private AiConversation Current()
        {
            if (string.IsNullOrEmpty(_currentId)) return null;
            return _assistant.Conversations.Get(_currentId);
        }

        private void RefreshSqlReference()
        {
            if (IsCurrentOther() || _omitSql)
            {
                _sqlRef.Visible = false;
                return;
            }

            AiEditorSnapshot snapshot = _readEditor() ?? new AiEditorSnapshot();
            bool show = snapshot.HasTab && !string.IsNullOrWhiteSpace(snapshot.TabName);
            _sqlRef.Visible = show;
            _sqlRef.Text = show ? CloseMark.Caption(snapshot.TabName, _sqlRef.Font) : string.Empty;
        }

        private void RunOnUiThread(Action action)
        {
            if (action == null) return;
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                if (!IsHandleCreated) return;
                Invoke(action);
                return;
            }

            action();
        }

        private static string CombineNotes(string left, string right)
        {
            if (left == "无") return right ?? "无";
            if (right == "无" || string.IsNullOrEmpty(right) || left == right) return left;
            return left + "、" + right;
        }

        /// <summary>引用标签。共用工作区深灰，文字用链接色，左侧是类型图标，左右留出间隔。</summary>
        /// <param name="kind">查询方案、预览、文件或其他。</param>
        /// <returns>尚未写入文字的平按钮。调用方设置文字并接上关闭。</returns>
        private Button ReferenceChip(MentionKind kind)
        {
            Button button = CloseMark.CreateChip();
            button.AutoSize = true;
            button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = AppPresentation.WorkspaceAccentColor;
            button.ForeColor = AppPresentation.LinkColor;
            button.Font = _chipFont;
            button.Image = MentionIcon(kind, true);
            button.TextImageRelation = TextImageRelation.ImageBeforeText;
            button.ImageAlign = ContentAlignment.MiddleLeft;
            button.TextAlign = ContentAlignment.MiddleLeft;
            button.Margin = new Padding(4, 2, 4, 0);
            button.Padding = new Padding(2, 0, 2, 0);
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
            button.TabStop = false;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = AppPresentation.WorkspaceAccentColor;
            button.FlatAppearance.MouseDownBackColor = AppPresentation.WorkspaceAccentColor;
            return button;
        }

        /// <summary>按引用类型取 16 像素图标。不可用项用灰色，避免和能点的行混在一起。</summary>
        /// <param name="kind">查询方案、预览、文件或其他。</param>
        /// <param name="enabled">为 false 时返回灰度图。</param>
        /// <returns>本控件缓存的图像。不要释放。</returns>
        private Image MentionIcon(MentionKind kind, bool enabled)
        {
            string fileName;
            switch (kind)
            {
                case MentionKind.Query:
                    fileName = "icon_script.png";
                    break;
                case MentionKind.Preview:
                    fileName = "icon_table.png";
                    break;
                case MentionKind.File:
                    fileName = "icon_file.png";
                    break;
                case MentionKind.Image:
                    fileName = "icon_image.png";
                    break;
                default:
                    fileName = "icon_attachment.png";
                    break;
            }

            return CachedMentionIcon(fileName, !enabled);
        }

        /// <summary>加载并记住引用图标。同名同色只加载一次。</summary>
        /// <param name="fileName">Resources 下的文件名。</param>
        /// <param name="grayscale">为 true 时要灰度图。</param>
        /// <returns>缓存中的图像。</returns>
        private Image CachedMentionIcon(string fileName, bool grayscale)
        {
            string key = (grayscale ? "gray:" : "color:") + (fileName ?? string.Empty);
            Image image;
            if (_mentionIcons.TryGetValue(key, out image))
                return image;
            image = DatabaseTreeImageCatalog.LoadActionIcon(fileName, 16, grayscale);
            _mentionIcons.Add(key, image);
            return image;
        }

        /// <summary>输入框上方的引用行。位置由底栏测量后写入，不参与停靠。</summary>
        private static FlowLayoutPanel ChoiceRow()
        {
            return new FlowLayoutPanel
            {
                Height = 36,
                WrapContents = true,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(4, 4, 4, 0),
                BackColor = AppPresentation.WorkspaceBackColor
            };
        }

        /// <summary>只有右侧箭头接受选择操作；图文保留提示，不参与焦点导航。</summary>
        private ChoiceChip CreateChoice(string tip, Action<AiChoicePanel> populate)
        {
            var chip = new ChoiceChip(_chipFont, tip);
            chip.Arrow.Click += (sender, args) => Guard(() => _choicePanel.Toggle(chip.Arrow, populate));
            _tips.SetToolTip(chip.Caption, tip);
            _tips.SetToolTip(chip.Arrow, tip);
            return chip;
        }

        /// <summary>在 UI 线程将只读图文和独立箭头作为一个换行单元；借用宿主字体及图像。</summary>
        private sealed class ChoiceChip : Panel
        {
            private readonly PictureBox _icon = new PictureBox { Dock = DockStyle.Left, SizeMode = PictureBoxSizeMode.CenterImage, TabStop = false };
            public readonly Label Caption = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, AutoEllipsis = true };
            public readonly Button Arrow;

            public ChoiceChip(Font font, string tip)
            {
                Font = font;
                BackColor = AppPresentation.WorkspaceAccentColor;
                Margin = new Padding(0, 0, 4, 0);
                Arrow = CommandDropDown.CreateArrow(24, tip);
                Arrow.Dock = DockStyle.Right;
                Controls.Add(Caption);
                Controls.Add(_icon);
                Controls.Add(Arrow);
                DpiChangedAfterParent += (sender, args) => MeasureParts();
                HandleCreated += (sender, args) => MeasureParts();
                MeasureParts();
            }

            public Image Image
            {
                set { _icon.Image = value; MeasureParts(); }
            }

            private void MeasureParts()
            {
                Arrow.Width = AppForm.ScaleLogical(this, 22);
                _icon.Width = (_icon.Image?.Width ?? 0) + AppForm.ScaleLogical(this, 6);
                Size = GetPreferredSize(Size.Empty);
            }

            public int WidthFor(string text) => Arrow.Width + _icon.Width + AppForm.ScaleLogical(this, 8)
                + AiComposerLayout.CaptionWidth(text, Font);

            public override Size GetPreferredSize(Size proposedSize) => new Size(WidthFor(Caption.Text),
                Math.Max(Font.Height + AppForm.ScaleLogical(this, 6), AppForm.ScaleLogical(this, 24)));
        }

        private sealed class ModelPick
        {
            public ModelPick(AiModelProfile profile, string modelId)
            {
                Profile = profile;
                ModelId = modelId ?? string.Empty;
            }

            public AiModelProfile Profile { get; }
            public string ModelId { get; }
        }

        private sealed class Attachment
        {
            public string Label { get; set; }
            public string Body { get; set; }
            public AiImageAttachment Image { get; set; }
            public MentionKind Kind { get; set; }
            public bool Preview { get { return Kind == MentionKind.Preview; } }
            public bool IsImage { get { return Kind == MentionKind.Image && Image != null; } }
            public Control View { get; set; }
        }

        private enum MentionKind
        {
            File,
            Image,
            Preview,
            Query
        }

        private sealed class MentionChoice
        {
            public MentionChoice(string text, MentionKind kind, string label, string body)
            {
                Text = text ?? string.Empty;
                Kind = kind;
                Label = label ?? string.Empty;
                Body = body ?? string.Empty;
                Enabled = true;
            }

            public string Text { get; }
            public MentionKind Kind { get; }
            public string Label { get; }
            public string Body { get; }
            public bool Enabled { get; set; }
        }

        /// <summary>停在输入框旁的引用菜单。不抢走输入框焦点，方便继续用键盘筛选。</summary>
        private sealed class MentionPopup : Form
        {
            private readonly ListBox _list = new ListBox
            {
                Dock = DockStyle.Fill,
                IntegralHeight = false,
                BorderStyle = BorderStyle.None
            };
            private readonly Action<MentionChoice> _accept;
            private readonly List<MentionChoice> _choices = new List<MentionChoice>();

            private readonly Func<MentionKind, bool, Image> _iconOf;

            public MentionPopup(Action<MentionChoice> accept, Func<MentionKind, bool, Image> iconOf)
            {
                _accept = accept ?? throw new ArgumentNullException(nameof(accept));
                _iconOf = iconOf;
                FormBorderStyle = FormBorderStyle.FixedSingle;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                ControlBox = false;
                AutoScaleMode = AutoScaleMode.None;
                Width = 280;
                Height = 220;
                Controls.Add(_list);
                _list.DrawMode = DrawMode.OwnerDrawFixed;
                _list.ItemHeight = 24;
                _list.DrawItem += DrawChoice;
                _list.Click += (sender, args) => AcceptCurrent();
            }

            private void DrawChoice(object sender, DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= _choices.Count) return;
                MentionChoice choice = _choices[e.Index];
                bool selected = choice.Enabled && (e.State & DrawItemState.Selected) != 0;
                using (SolidBrush back = new SolidBrush(selected ? AppPresentation.SelectionBackColor : SystemColors.Window))
                    e.Graphics.FillRectangle(back, e.Bounds);
                Image icon = _iconOf == null ? null : _iconOf(choice.Kind, choice.Enabled);
                Rectangle text = e.Bounds;
                if (icon != null)
                {
                    int y = e.Bounds.Top + Math.Max(0, (e.Bounds.Height - icon.Height) / 2);
                    e.Graphics.DrawImage(icon, e.Bounds.Left + 4, y, icon.Width, icon.Height);
                    text = new Rectangle(e.Bounds.Left + icon.Width + 8, e.Bounds.Top, Math.Max(0, e.Bounds.Width - icon.Width - 8), e.Bounds.Height);
                }

                TextRenderer.DrawText(
                    e.Graphics,
                    choice.Text,
                    e.Font,
                    text,
                    !choice.Enabled ? SystemColors.GrayText : (selected ? AppPresentation.SelectionForeColor : SystemColors.ControlText),
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams parameters = base.CreateParams;
                    parameters.ExStyle |= 0x08000000;
                    return parameters;
                }
            }

            /// <summary>沿光标工作区向上或向下展开，保留非激活语义；输入字体仅借用，不在此释放。</summary>
            public void ShowChoices(IList<MentionChoice> choices, Point screen, int caretHeight, Font font, Form owner)
            {
                Font = font;
                _choices.Clear();
                _list.Items.Clear();
                if (choices != null)
                {
                    foreach (MentionChoice choice in choices)
                    {
                        _choices.Add(choice);
                        _list.Items.Add(choice.Text);
                    }
                }

                int index = FirstEnabled();
                if (index >= 0)
                    _list.SelectedIndex = index;
                if (!IsHandleCreated) CreateHandle();
                Rectangle work = Screen.FromPoint(screen).WorkingArea;
                int padding = (int)Math.Ceiling(8 * DeviceDpi / 96D);
                _list.ItemHeight = Math.Max((int)Math.Ceiling(24 * DeviceDpi / 96D), Math.Max(16, _list.Font.Height) + padding);
                int width = (int)Math.Ceiling(280 * DeviceDpi / 96D);
                foreach (MentionChoice choice in _choices)
                    width = Math.Max(width, TextRenderer.MeasureText(choice.Text, _list.Font).Width + 32 + SystemInformation.VerticalScrollBarWidth);
                Size frame = SizeFromClientSize(Size.Empty);
                int desiredHeight = Math.Min((int)Math.Ceiling(220 * DeviceDpi / 96D), Math.Max(1, _choices.Count) * _list.ItemHeight + frame.Height);
                int below = Math.Max(0, work.Bottom - screen.Y);
                int above = Math.Max(0, screen.Y - caretHeight - work.Top);
                bool down = below >= desiredHeight || below >= above;
                int height = Math.Max(1, Math.Min(desiredHeight, down ? below : above));
                width = Math.Max(1, Math.Min(width + frame.Width, work.Width));
                int x = Math.Max(work.Left, Math.Min(screen.X, work.Right - width));
                int y = down ? screen.Y : screen.Y - caretHeight - height;
                Bounds = new Rectangle(x, Math.Max(work.Top, Math.Min(y, work.Bottom - height)), width, height);
                if (!Visible)
                {
                    if (owner != null && !owner.IsDisposed)
                        Show(owner);
                    else
                        Show();
                }
            }

            public void MoveSelection(int delta)
            {
                if (_choices.Count == 0 || delta == 0) return;
                int index = _list.SelectedIndex;
                if (index < 0)
                    index = delta > 0 ? -1 : _choices.Count;
                for (int step = 0; step < _choices.Count; step++)
                {
                    index += delta;
                    if (index < 0)
                        index = _choices.Count - 1;
                    if (index >= _choices.Count)
                        index = 0;
                    if (_choices[index].Enabled)
                    {
                        _list.SelectedIndex = index;
                        return;
                    }
                }
            }

            public void AcceptCurrent()
            {
                int index = _list.SelectedIndex;
                if (index < 0 || index >= _choices.Count || !_choices[index].Enabled) return;
                MentionChoice choice = _choices[index];
                Hide();
                _accept(choice);
            }

            private int FirstEnabled()
            {
                for (int index = 0; index < _choices.Count; index++)
                {
                    if (_choices[index].Enabled)
                        return index;
                }

                return -1;
            }
        }
    }

    /// <summary>准备 WebView2 加载器，并在每个调用方所属 STA 上创建浏览器环境。</summary>
    /// <remarks>环境中的 COM 对象不能跨 UI 线程生命周期缓存；相同数据目录的浏览器进程共享交给 WebView2 管理。</remarks>
    internal static class AiChatBrowserHost
    {
        private static readonly object Gate = new object();
        private static bool _loaderReady;

        /// <summary>在创建任何 WebView2 控件之前指定加载器目录。同一进程只调用一次。</summary>
        /// <remarks>加载器路径是进程级配置，创建环境后不能再次修改；这不表示可以跨 STA 缓存环境对象。</remarks>
        public static void PrepareLoader()
        {
            lock (Gate)
            {
                if (_loaderReady) return;
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string bitness = IntPtr.Size == 8 ? "x64" : "x86";
                string runtimes = Path.Combine(baseDir, "runtimes", "win-" + bitness, "native");
                string linked = Path.Combine(baseDir, bitness);
                string folder = Directory.Exists(runtimes) ? runtimes : linked;
                CoreWebView2Environment.SetLoaderDllFolderPath(folder);
                _loaderReady = true;
            }
        }

        /// <summary>在调用方 UI 线程创建环境，不复用来自已结束 STA 的 RCW 或失败任务。</summary>
        /// <param name="userData">可写的用户数据目录。</param>
        /// <returns>本次环境任务，失败由调用方展示详情。环境生命周期交给持有它的 WebView2 控件管理。</returns>
        public static Task<CoreWebView2Environment> CreateAsync(string userData)
        {
            Directory.CreateDirectory(userData ?? string.Empty);
            return CoreWebView2Environment.CreateAsync(null, userData);
        }
    }
}
