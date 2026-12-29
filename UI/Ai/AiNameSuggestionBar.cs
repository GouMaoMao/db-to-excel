using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>命名弹窗里的「AI命名」复合输入条：在输入框同行右侧放置触发与切模按钮，下方紧贴轻量状态提示并以 ComboBox 风格下拉展示候选。</summary>
    /// <remarks>
    /// 仅在 UI 线程创建和操作。网络请求不阻塞界面，随时可取消；失败只在原位显示短提示，不弹错误窗。
    /// 调用 <see cref="CreateInputHost"/> 后外部输入框挂载至本控件内部布局树并随所属窗体一并释放；借用的进程缓存厂商图标及其字体不由本控件释放。自有状态字体、菜单、提示与取消令牌在释放时清理。
    /// </remarks>
    internal sealed class AiNameSuggestionBar : UserControl
    {
        private readonly AiNameSuggestionRequest _request;
        private readonly IReadOnlyList<AiModelSelection> _models;
        private readonly TableLayoutPanel _layout;
        private readonly Button _suggest;
        private readonly Button _arrow;
        private readonly Label _status;
        private readonly LinkLabel _cancel;
        private readonly AiChoicePanel _menu = new AiChoicePanel();
        private readonly CandidateDropDown _candidateMenu = new CandidateDropDown();
        private readonly ToolTip _tips = new ToolTip();
        private readonly Font _statusFont = AppPresentation.CreateUiFont(AppPresentation.AiComposerFontSize);
        private TextBox _input;
        private Control _inputHost;
        private InputFrame _inputFrame;
        private Button _candidatesArrow;
        private AiModelSelection _selection;
        private CancellationTokenSource _cts;
        private int _serial;
        private string _interactionRecordId;
        private bool _hasResult;
        private List<string> _last = new List<string>();

        /// <summary>用户选中某个候选时触发，参数是不含扩展名的名称。</summary>
        public event EventHandler<string> SuggestionChosen;

        /// <summary>供单元测试验证按钮文案的内部入口。</summary>
        internal Button SuggestButton => _suggest;

        /// <summary>供单元测试验证输入框右侧候选下拉箭头的内部入口。</summary>
        internal Button CandidatesArrow => _candidatesArrow;

        /// <summary>供单元测试检查候选下拉列表渲染和项边界的内部入口。</summary>
        internal ContextMenuStrip CandidateMenu => _candidateMenu;

        /// <summary>创建「AI命名」复合控制条。</summary>
        /// <param name="request">命名请求，必须已确认有可用型号。</param>
        public AiNameSuggestionBar(AiNameSuggestionRequest request)
        {
            _request = request ?? throw new ArgumentNullException(nameof(request));
            _models = AiNameSuggestionService.GetAvailableModels(request.Assistant);
            _selection = AiNameSuggestionService.ResolveModel(_models, request.Settings);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Dock = DockStyle.Top;
            Margin = Padding.Empty;

            _suggest = new ActionButton(AppPresentation.AiNamingSuggestAction, false)
            {
                Compact = true,
                Anchor = AnchorStyles.Left,
                Margin = Padding.Empty
            };
            _arrow = CommandDropDown.CreateArrow(_suggest.PreferredSize.Height, AppPresentation.AiNamingModelTip);
            _arrow.Anchor = AnchorStyles.Left;
            _arrow.Margin = Padding.Empty;
            _status = new Label
            {
                AutoSize = false,
                Dock = DockStyle.Top,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 0, 6, 0),
                Font = _statusFont
            };
            _cancel = new LinkLabel
            {
                Text = AppPresentation.AiNamingCancelText,
                AutoSize = true,
                Visible = false,
                Anchor = AnchorStyles.Right,
                Margin = Padding.Empty,
                Font = _statusFont
            };

            TableLayoutPanel statusRow = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 4, 0, 0),
                Padding = Padding.Empty
            };
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            statusRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            statusRow.Controls.Add(_status, 0, 0);
            statusRow.Controls.Add(_cancel, 1, 0);

            _layout = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Top,
                ColumnCount = 3,
                RowCount = 2,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _layout.Controls.Add(_suggest, 1, 0);
            _layout.Controls.Add(_arrow, 2, 0);
            _layout.Controls.Add(statusRow, 0, 1);
            _layout.SetColumnSpan(statusRow, 3);
            Controls.Add(_layout);

            _tips.SetToolTip(_suggest, AppPresentation.AiNamingSuggestTip);
            _tips.SetToolTip(_arrow, AppPresentation.AiNamingModelTip);
            _suggest.Click += (sender, args) => Begin();
            _arrow.Click += (sender, args) =>
            {
                _candidateMenu.Close();
                _menu.Toggle(_arrow, Populate);
            };
            _cancel.LinkClicked += (sender, args) => { CancelPending(); ShowStatus(AppPresentation.AiNamingCancelledText); };
            HandleCreated += (sender, args) => { SyncArrowSize(); SyncStatusHeight(); };
            FontChanged += (sender, args) => { SyncArrowSize(); SyncStatusHeight(); };
            DpiChangedAfterParent += (sender, args) => { SyncArrowSize(); SyncStatusHeight(); };
            SyncStatusHeight();
            ApplySelection();
        }

        /// <summary>将目标名称输入框嵌入同行左侧，挂接候选下拉箭头与键盘快捷键（F4 / Alt+Down），并返回本复合控件。</summary>
        /// <param name="input">名称输入框；嵌入后加入本控件布局树并随所属窗体释放。</param>
        /// <returns>可直接替代原输入框放入弹窗布局的本控件实例。</returns>
        public Control CreateInputHost(TextBox input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (_input != null) throw new InvalidOperationException("已经挂接过名称输入框。");

            _input = input;
            Margin = input.Margin;
            _inputFrame = new InputFrame(input)
            {
                Dock = DockStyle.None,
                Anchor = AnchorStyles.Left | AnchorStyles.Right
            };

            _candidatesArrow = CommandDropDown.CreateArrow(InputHeight, AppPresentation.AiNamingCandidatesTip);
            _candidatesArrow.Anchor = AnchorStyles.Left;
            _candidatesArrow.Margin = new Padding(4, 0, 0, 0);
            _candidatesArrow.Visible = false;
            _tips.SetToolTip(_candidatesArrow, AppPresentation.AiNamingCandidatesTip);

            TableLayoutPanel host = new TableLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                ColumnCount = 2,
                RowCount = 1,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            host.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            host.Controls.Add(_inputFrame, 0, 0);
            host.Controls.Add(_candidatesArrow, 1, 0);
            _inputHost = host;

            _suggest.Margin = new Padding(AppForm.ScaleLogical(this, 8), 0, 0, 0);
            _layout.SuspendLayout();
            try
            {
                _layout.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100F);
                _layout.Controls.Add(host, 0, 0);
            }
            finally
            {
                _layout.ResumeLayout(true);
            }

            _candidatesArrow.Click += OnCandidatesArrowClick;
            input.KeyDown += OnInputKeyDown;
            input.HandleCreated += OnInputLayoutChanged;
            input.FontChanged += OnInputLayoutChanged;
            input.DpiChangedAfterParent += OnInputLayoutChanged;
            SyncArrowSize();
            SyncCandidateArrowSize();
            return this;
        }

        /// <summary>按 Esc 先收起模型或候选菜单，避免直接关闭所属弹窗。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                if (_menu.Visible)
                {
                    _menu.Close(true);
                    return true;
                }
                if (_candidateMenu.Visible)
                {
                    _candidateMenu.Close();
                    FocusInput();
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>取消在途请求并使其回复失效，同时收起打开的下拉菜单。弹窗关闭时调用，可重复调用。</summary>
        public void CancelPending()
        {
            _serial++;
            CancellationTokenSource cts = _cts;
            _cts = null;
            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
                // 取消令牌的释放交给请求完成后的 finally，避免与在途回调竞争。
            }
            if (!IsDisposed && !Disposing)
            {
                _menu.Close();
                _candidateMenu.Close();
                SetBusy(false);
            }
        }

        /// <summary>在 UI 线程直接应用候选结果，供测试验证真实下拉渲染与选择行为。</summary>
        internal void ApplyCandidatesForTest(IReadOnlyList<string> names, bool openDropDown = true)
        {
            if (names == null || names.Count == 0) throw new ArgumentException("候选列表不能为空。", nameof(names));
            ApplyCandidates(names, !openDropDown);
        }

        private void OnInputLayoutChanged(object sender, EventArgs e)
        {
            SyncArrowSize();
            SyncCandidateArrowSize();
        }

        private void OnCandidatesArrowClick(object sender, EventArgs e)
        {
            if (_cts != null || _last.Count == 0) return;
            _menu.Close();
            if (_candidateMenu.Visible)
            {
                _candidateMenu.Close();
                return;
            }
            OpenCandidateMenu();
        }

        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (_cts != null || _last.Count == 0) return;
            if (e.KeyData == Keys.F4 || e.KeyData == (Keys.Alt | Keys.Down))
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                _menu.Close();
                if (_candidateMenu.Visible) _candidateMenu.Close();
                else OpenCandidateMenu();
            }
        }

        private void Populate(AiChoicePanel panel)
        {
            Dictionary<string, ToolStripItemCollection> groups = new Dictionary<string, ToolStripItemCollection>(StringComparer.OrdinalIgnoreCase);
            foreach (AiModelSelection item in _models)
            {
                ToolStripItemCollection items;
                if (!groups.TryGetValue(item.Profile.Id, out items))
                {
                    items = panel.AddGroup(item.Profile.DisplayName);
                    groups[item.Profile.Id] = items;
                }
                AiModelSelection captured = item;
                panel.AddAction(item.ModelId, () => Choose(captured), string.Equals(item.Key, _selection.Key, StringComparison.OrdinalIgnoreCase),
                    items, AiModelIcons.For(item.Profile.DisplayName, new[] { item.ModelId }));
            }
        }

        private void Choose(AiModelSelection selection)
        {
            _selection = selection;
            try { AiNameSuggestionService.SaveSelectedModel(_request.Settings, selection); }
            catch (Exception) { /* 记不住命名型号不影响本次使用，下次仍按默认顺序选择。 */ }
            ApplySelection();
        }

        private void ApplySelection()
        {
            _suggest.Image = AiModelIcons.For(_selection.Profile.DisplayName, new[] { _selection.ModelId });
            _tips.SetToolTip(_suggest, AppPresentation.AiNamingSuggestTip + "\r\n当前型号：" + _selection.Caption);
            SyncArrowSize();
            ShowStatus(_selection.ModelId);
        }

        /// <summary>输入外框的首选高度；不读实际高度，避免与表格自动行高产生尺寸反馈循环。</summary>
        private int InputHeight => _inputFrame.GetPreferredSize(Size.Empty).Height;

        private void SyncArrowSize()
        {
            if (IsDisposed || Disposing) return;
            if (_inputFrame != null) _suggest.MinimumSize = new Size(0, InputHeight);
            int height = _suggest.GetPreferredSize(Size.Empty).Height;
            Size size = new Size(AppForm.ScaleLogical(_arrow, 22), height);
            if (_arrow.Size != size) _arrow.Size = size;
            if (_inputHost != null && !_inputHost.IsDisposed)
            {
                Padding suggestMargin = new Padding(AppForm.ScaleLogical(this, 8), 0, 0, 0);
                if (_suggest.Margin != suggestMargin) _suggest.Margin = suggestMargin;
            }
        }

        private void SyncStatusHeight()
        {
            if (IsDisposed || Disposing || _status == null || _status.IsDisposed) return;
            int lineHeight = Math.Max(14, TextRenderer.MeasureText("测Ag", _statusFont).Height + 2);
            if (_status.Height != lineHeight) _status.Height = lineHeight;
        }

        private void SyncCandidateArrowSize()
        {
            if (IsDisposed || Disposing || _input == null || _input.IsDisposed
                || _candidatesArrow == null || _candidatesArrow.IsDisposed)
                return;
            Size size = new Size(AppForm.ScaleLogical(_candidatesArrow, 22), InputHeight);
            if (_candidatesArrow.Size != size) _candidatesArrow.Size = size;
        }

        private void ShowStatus(string text)
        {
            _status.Text = text ?? string.Empty;
            _status.ForeColor = SystemColors.GrayText;
            _tips.SetToolTip(_status, string.Equals(text, _selection.ModelId, StringComparison.Ordinal) ? _selection.Caption : (text ?? string.Empty));
        }

        private void SetBusy(bool busy)
        {
            _suggest.Enabled = !busy;
            _arrow.Enabled = !busy;
            if (_candidatesArrow != null && !_candidatesArrow.IsDisposed) _candidatesArrow.Enabled = !busy;
            _cancel.Visible = busy;
        }

        private void Begin()
        {
            if (_cts != null) return;
            _candidateMenu.Close();
            _menu.Close();
            CancellationTokenSource cts = new CancellationTokenSource();
            _cts = cts;
            int serial = ++_serial;
            string textAtStart = _input != null && !_input.IsDisposed ? _input.Text : null;
            SetBusy(true);
            ShowStatus(AppPresentation.AiNamingLoadingText);
            AiModelSelection model = _selection;
            IReadOnlyList<string> avoid = _hasResult ? _last.ToArray() : null;
            Run(serial, cts, model, avoid, textAtStart);
        }

        private async void Run(int serial, CancellationTokenSource cts, AiModelSelection model,
            IReadOnlyList<string> avoid, string textAtStart)
        {
            IReadOnlyList<string> names = null;
            Exception error = null;
            try
            {
                string recordId = Volatile.Read(ref _interactionRecordId);
                names = await AiNameSuggestionService.SuggestAsync(
                    _request.Assistant,
                    model,
                    _request.Context,
                    avoid,
                    recordId,
                    savedId =>
                    {
                        if (!string.IsNullOrEmpty(savedId))
                            Interlocked.Exchange(ref _interactionRecordId, savedId);
                    },
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) { error = exception; }
            finally { cts.Dispose(); }
            Post(() =>
            {
                if (serial != _serial) return;
                _cts = null;
                SetBusy(false);
                if (error != null) { ShowFailure(error); return; }
                bool userEdited = _input != null && !_input.IsDisposed && textAtStart != null
                    && !string.Equals(_input.Text, textAtStart, StringComparison.Ordinal);
                ApplyCandidates(names, userEdited);
            });
        }

        private void Post(Action action)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try { BeginInvoke(new Action(() => { if (!IsDisposed && !Disposing) action(); })); }
            catch (InvalidOperationException) { /* 句柄已销毁，迟到的回复直接丢弃。 */ }
        }

        private void ShowFailure(Exception error)
        {
            string text = error is TimeoutException ? AppPresentation.AiNamingTimeoutText : AppPresentation.AiNamingFailedText;
            _status.Text = text;
            _status.ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : Color.Firebrick;
            _tips.SetToolTip(_status, error.Message);
            _suggest.Text = AppPresentation.AiNamingRetryAction;
        }

        private void ApplyCandidates(IReadOnlyList<string> names, bool userEdited)
        {
            _hasResult = true;
            _last = new List<string>(names);
            _suggest.Text = AppPresentation.AiNamingRefreshAction;
            if (_candidatesArrow != null && !_candidatesArrow.IsDisposed)
            {
                SyncCandidateArrowSize();
                _candidatesArrow.Visible = true;
            }
            if (userEdited)
            {
                ShowStatus(string.Format(AppPresentation.AiNamingReadyFormat, names.Count));
                return;
            }
            ShowStatus(_selection.ModelId);
            if (Visible) OpenCandidateMenu();
        }

        private void OpenCandidateMenu()
        {
            if (_last.Count == 0 || IsDisposed || Disposing) return;
            Control anchor = _inputHost != null && !_inputHost.IsDisposed ? _inputHost : (Control)this;
            Font font = _input != null && !_input.IsDisposed ? _input.Font : Font;
            _candidateMenu.ShowFor(anchor, _candidatesArrow, font, _last, ChooseCandidate, FocusInput);
        }

        private void ChooseCandidate(string name)
        {
            EventHandler<string> handler = SuggestionChosen;
            if (handler != null) handler(this, name);
        }

        private void FocusInput()
        {
            if (_input != null && !_input.IsDisposed && _input.CanFocus) _input.Focus();
        }

        /// <summary>退订外部输入框事件、取消在途请求并释放自有资源；不释放借用的控件与字体。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_candidatesArrow != null && !_candidatesArrow.IsDisposed)
                    _candidatesArrow.Click -= OnCandidatesArrowClick;
                if (_input != null && !_input.IsDisposed)
                {
                    _input.KeyDown -= OnInputKeyDown;
                    _input.HandleCreated -= OnInputLayoutChanged;
                    _input.FontChanged -= OnInputLayoutChanged;
                    _input.DpiChangedAfterParent -= OnInputLayoutChanged;
                }
                _input = null;
                _inputHost = null;
                _candidatesArrow = null;
                CancelPending();
                _menu.Dispose();
                _candidateMenu.Dispose();
                _tips.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) _statusFont.Dispose();
        }

        /// <summary>输入框下方模拟 ComboBox 的候选下拉列表，逐行完整显示全部候选。</summary>
        private sealed class CandidateDropDown : ContextMenuStrip
        {
            private readonly List<Control> _tracked = new List<Control>();
            private Control _anchor;
            private Control _toggleButton;
            private Action _onKeyboardClose;

            public CandidateDropDown()
            {
                Renderer = new CandidateMenuRenderer();
                ShowImageMargin = false;
                ShowCheckMargin = false;
                ShowItemToolTips = true;
                AutoClose = true;
                Padding = new Padding(1, 2, 1, 2);
            }

            public void ShowFor(Control anchor, Control toggleButton, Font font, IReadOnlyList<string> names,
                Action<string> onChosen, Action onKeyboardClose)
            {
                if (anchor == null || anchor.IsDisposed || names == null || names.Count == 0) return;
                Close();
                while (Items.Count > 0)
                {
                    ToolStripItem old = Items[0];
                    Items.RemoveAt(0);
                    old.Dispose();
                }

                anchor.PerformLayout();
                if (font != null) Font = font;
                _anchor = anchor;
                _toggleButton = toggleButton;
                _onKeyboardClose = onKeyboardClose;

                Font effectiveFont = font ?? Font;
                Rectangle area = Screen.FromControl(anchor).WorkingArea;
                Rectangle anchorRect = anchor.RectangleToScreen(anchor.ClientRectangle);
                int padX = AppForm.ScaleLogical(anchor, 6);
                int textHeight = TextRenderer.MeasureText("测Ag", effectiveFont).Height;
                int itemHeight = Math.Max(anchor.Height, textHeight + AppForm.ScaleLogical(anchor, 8));
                int maxTextWidth = 0;
                foreach (string name in names)
                {
                    int width = TextRenderer.MeasureText(name, effectiveFont, Size.Empty,
                        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                    if (width > maxTextWidth) maxTextWidth = width;
                }

                int maxAllowedWidth = Math.Max(anchorRect.Width, area.Width - 16);
                int desiredWidth = Math.Min(maxAllowedWidth, Math.Max(anchorRect.Width, maxTextWidth + padX * 2 + 4));
                int itemWidth = Math.Max(1, desiredWidth - Padding.Horizontal);

                foreach (string name in names)
                {
                    string captured = name;
                    ToolStripMenuItem item = new ToolStripMenuItem(name.Replace("&", "&&"))
                    {
                        AccessibleName = name,
                        ToolTipText = name,
                        AutoSize = false,
                        Margin = Padding.Empty,
                        Padding = Padding.Empty,
                        Size = new Size(itemWidth, itemHeight)
                    };
                    item.Click += (sender, args) =>
                    {
                        // 先关闭列表再通知填入并聚焦，防止菜单关闭把输入框焦点抢走。
                        Close();
                        if (onChosen != null) onChosen(captured);
                    };
                    Items.Add(item);
                }

                try
                {
                    for (Control current = anchor; current != null; current = current.Parent)
                    {
                        _tracked.Add(current);
                        current.LocationChanged += Reposition;
                        current.SizeChanged += Reposition;
                        current.VisibleChanged += Reposition;
                    }
                    Point screenLocation = MenuLocation(anchor, area, GetPreferredSize(Size.Empty));
                    Show(anchor, anchor.PointToClient(screenLocation));
                    if (Visible && Items.Count > 0) Items[0].Select();
                }
                finally
                {
                    if (!Visible) DetachAnchor();
                }
            }

            private static Point MenuLocation(Control anchor, Rectangle area, Size menuSize)
            {
                Rectangle anchorRect = anchor.RectangleToScreen(anchor.ClientRectangle);
                int above = Math.Max(0, anchorRect.Top - area.Top);
                int below = Math.Max(0, area.Bottom - anchorRect.Bottom);
                bool up = below < menuSize.Height && above >= menuSize.Height;
                int x = Math.Max(area.Left, Math.Min(anchorRect.Left, area.Right - menuSize.Width));
                int y = up ? anchorRect.Top - menuSize.Height : anchorRect.Bottom;
                y = Math.Max(area.Top, Math.Min(y, area.Bottom - menuSize.Height));
                return new Point(x, y);
            }

            private void Reposition(object sender, EventArgs e)
            {
                if (!Visible || _anchor == null || _anchor.IsDisposed) return;
                if (!_anchor.Visible) { Close(); return; }
                Rectangle area = Screen.FromControl(_anchor).WorkingArea;
                Point location = MenuLocation(_anchor, area, GetPreferredSize(Size.Empty));
                if (Location != location) Location = location;
            }

            protected override void OnClosing(ToolStripDropDownClosingEventArgs e)
            {
                if (e.CloseReason == ToolStripDropDownCloseReason.AppClicked && _toggleButton != null && !_toggleButton.IsDisposed
                    && _toggleButton.RectangleToScreen(_toggleButton.ClientRectangle).Contains(Cursor.Position))
                    e.Cancel = true;
                base.OnClosing(e);
            }

            protected override void OnClosed(ToolStripDropDownClosedEventArgs e)
            {
                Action keyboardClose = e.CloseReason == ToolStripDropDownCloseReason.Keyboard ? _onKeyboardClose : null;
                DetachAnchor();
                base.OnClosed(e);
                if (keyboardClose != null) keyboardClose();
            }

            private void DetachAnchor()
            {
                foreach (Control control in _tracked)
                {
                    control.LocationChanged -= Reposition;
                    control.SizeChanged -= Reposition;
                    control.VisibleChanged -= Reposition;
                }
                _tracked.Clear();
                _anchor = null;
                _toggleButton = null;
                _onKeyboardClose = null;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) DetachAnchor();
                base.Dispose(disposing);
            }

            /// <summary>绘制类似 ComboBox 的白底列表并按条目垂直居中文本，保留原文中的 &amp;。</summary>
            private sealed class CandidateMenuRenderer : ToolStripProfessionalRenderer
            {
                protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
                {
                    if (!SystemInformation.HighContrast)
                    {
                        using (SolidBrush brush = new SolidBrush(SystemColors.Window))
                            e.Graphics.FillRectangle(brush, e.AffectedBounds);
                        return;
                    }
                    base.OnRenderToolStripBackground(e);
                }

                protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
                {
                    int padX = AppForm.ScaleLogical(e.ToolStrip, 6);
                    Rectangle bounds = new Rectangle(padX, 0, Math.Max(1, e.Item.Width - padX * 2), e.Item.Height);
                    string text = string.IsNullOrEmpty(e.Item.AccessibleName) ? e.Text : e.Item.AccessibleName;
                    TextRenderer.DrawText(
                        e.Graphics,
                        text,
                        e.TextFont,
                        bounds,
                        e.TextColor,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                            | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            }
        }
    }
}
