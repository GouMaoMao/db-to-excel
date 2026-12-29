using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>应用内唯一的提示和确认窗：左上图标，右侧正文，下方可选明细，底部按钮。</summary>
    /// <remarks>
    /// 明细三选一：只读文本、可按字符选中的结构化明细、勾选列表；没有明细时是固定大小的小窗，有明细时可调整大小。
    /// 取代系统 MessageBox 和各处单独写的提示窗。需要收集文本输入的窗体不走这里。
    /// 必须在界面线程以模态方式打开。图标位图由本窗持有，关闭时释放。
    /// 用户操作失败时用 <see cref="Error(IWin32Window, Exception)"/> 弹出完整错误详情。
    /// </remarks>
    internal sealed class MessageDialog : AppForm
    {
        private const int IconSize = 32;
        private const int IconColumnWidth = 48;
        private const int Gap = 16;
        private const int ContentPaddingX = 24;
        private const int ContentPaddingY = 22;
        private const int LeadSubGap = 8;
        private const int DetailTopGap = 12;
        private const int BodyMaxHeight = 180;
        private const int DetailHeight = 240;
        private const int NoDetailWidth = 540;
        private const int DetailWidth = 720;
        private const int CopyFeedbackMilliseconds = 1500;

        private readonly CheckedListBox _checkList;
        private readonly string _requireCheckMessage;
        private readonly string _bodyText;
        private IReadOnlyList<object> _checkedItems = new object[0];
        private readonly TableLayoutPanel _outerRoot;
        private readonly TableLayoutPanel _contentRoot;
        private readonly TableLayoutPanel _header;
        private readonly DialogActionBar _actionBar;
        private readonly PictureBox _icon;
        private readonly Control _detail;
        private Font _detailFont;
        private Font _leadFont;
        private Label _leadLabel;
        private Label _subLabel;
        private Timer _copyFeedbackTimer;
        private Control _body;
        private readonly bool _hasDetail;
        private bool _measuringBody;

        /// <summary>按选项摆好图标、正文、明细和全宽等分按钮栏。</summary>
        /// <param name="options">提示内容。</param>
        /// <exception cref="ArgumentException">明细同时指定了多种。</exception>
        private MessageDialog(MessageOptions options)
        {
            int details = (string.IsNullOrEmpty(options.DetailText) ? 0 : 1)
                + (options.Table == null ? 0 : 1)
                + (options.CheckItems == null ? 0 : 1);
            if (details > 1) throw new ArgumentException("明细文本、表格和勾选列表只能选一种。", nameof(options));

            IList<MessageButton> buttons = options.Buttons == null || options.Buttons.Count == 0
                ? MessageButton.Ok()
                : options.Buttons;
            string body = options.Body ?? string.Empty;
            _bodyText = body;
            bool hasDetail = details == 1;
            _hasDetail = hasDetail;
            int clientWidth = hasDetail ? DetailWidth : NoDetailWidth;
            int textWidth = clientWidth - ContentPaddingX * 2 - IconColumnWidth;
            _requireCheckMessage = options.RequireCheckMessage;

            InitializeWindow(
                TitleOf(options),
                clientWidth,
                200,
                hasDetail ? new Size(520, 300) : Size.Empty,
                FormStartPosition.CenterParent);
            ShowInTaskbar = options.TopMost;
            TopMost = options.TopMost;
            FormBorderStyle = hasDetail ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;

            Control bodyControl = CreateBody(body, textWidth, out int bodyHeight);
            _body = bodyControl;
            _icon = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.CenterImage,
                Image = DatabaseTreeImageCatalog.LoadActionIcon(IconFile(options.Kind), IconSize),
                Margin = new Padding(0, 0, Gap, 0)
            };

            _header = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = Padding.Empty
            };
            _header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, IconColumnWidth));
            _header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _header.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            _header.Controls.Add(_icon, 0, 0);
            _header.Controls.Add(bodyControl, 1, 0);

            if (!string.IsNullOrEmpty(options.DetailText))
                _detail = CreateDetailText(options.DetailText, options.DetailMonospace);
            else if (options.Table != null)
                _detail = CreateDetailText(FormatTableDetail(options.Table), false);
            else if (options.CheckItems != null)
            {
                _checkList = CreateCheckList(options);
                _detail = LightBorder.Wrap(_checkList);
            }

            List<DialogActionButton> actionControls = new List<DialogActionButton>();
            if (_detail != null && !string.IsNullOrEmpty(options.DetailText) && options.ShowCopyButton)
                actionControls.Add(CreateCopyButton(options.DetailText));

            int defaultIndex = options.DefaultButton >= 0 && options.DefaultButton < buttons.Count
                ? options.DefaultButton
                : 0;
            Button defaultButton = null;
            Button cancelButton = null;
            for (int index = 0; index < buttons.Count; index++)
            {
                MessageButton spec = buttons[index];
                bool isPrimary = spec.Role == MessageButtonRole.Primary
                    || (spec.Role == MessageButtonRole.Auto && index == defaultIndex);
                DialogActionButton button = new DialogActionButton(spec.Text, spec.Result, isPrimary);
                actionControls.Add(button);
                if (index == defaultIndex) defaultButton = button;
                if (spec.Result == DialogResult.Cancel || (spec.Result == DialogResult.No && cancelButton == null))
                    cancelButton = button;
            }

            if (defaultButton == null) defaultButton = actionControls[actionControls.Count - 1];
            if (cancelButton == null && buttons.Count == 1) cancelButton = defaultButton;

            _contentRoot = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(ContentPaddingX, ContentPaddingY, ContentPaddingX, ContentPaddingY),
                Margin = Padding.Empty,
                ColumnCount = 1,
                RowCount = _detail != null ? 2 : 1
            };
            _contentRoot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _contentRoot.RowStyles.Add(new RowStyle(SizeType.Absolute, bodyHeight));
            _contentRoot.Controls.Add(_header, 0, 0);
            if (_detail != null)
            {
                _contentRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
                _detail.Margin = new Padding(0, DetailTopGap, 0, 0);
                _contentRoot.Controls.Add(_detail, 0, 1);
            }

            _actionBar = new DialogActionBar(actionControls.ToArray());
            _outerRoot = DialogActionBar.CreateShell(_contentRoot, _actionBar);

            int clientHeight = ContentPaddingY * 2 + bodyHeight + (_detail != null ? DetailTopGap + DetailHeight : 0) + 1 + AppPresentation.MessageActionBarHeight;
            Controls.Add(_outerRoot);
            ClientSize = new Size(clientWidth, clientHeight);
            AcceptButton = defaultButton;
            CancelButton = cancelButton;
            Shown += (sender, args) => defaultButton.Focus();
            _contentRoot.SizeChanged += (sender, args) => MeasureBody(false);
        }

        /// <summary>释放本窗持有的定时器、图标位图、正文主标题字体与等宽明细字体；底栏字体由 <see cref="DialogActionBar"/> 释放。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_copyFeedbackTimer != null)
                {
                    _copyFeedbackTimer.Stop();
                    _copyFeedbackTimer.Dispose();
                    _copyFeedbackTimer = null;
                }

                if (_icon != null && _icon.Image != null)
                {
                    _icon.Image.Dispose();
                    _icon.Image = null;
                }
            }

            base.Dispose(disposing);

            if (disposing)
            {
                if (_detailFont != null)
                {
                    _detailFont.Dispose();
                    _detailFont = null;
                }

                if (_leadFont != null)
                {
                    _leadFont.Dispose();
                    _leadFont = null;
                }
            }
        }

        /// <summary>最终字体和客户区确定后测量正文与底栏高度，明细继续使用独立滚动区域。</summary>
        protected override void PrepareFirstShow()
        {
            base.PrepareFirstShow();
            MeasureBody(true);
        }

        /// <summary>显示环境变化后重新测量正文与底栏，避免固定高度裁切最终字体。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            MeasureBody(false);
        }

        /// <summary>按可用宽度测量有界正文并维护主次双层排版；不足的高度优先留给全宽动作栏和可滚动明细。</summary>
        private void MeasureBody(bool initial)
        {
            if (_outerRoot == null || _contentRoot == null || _body == null || _measuringBody || IsDisposed || Disposing) return;
            if (_body.Width <= 0 || _contentRoot.ClientSize.Width <= 0) return;
            _measuringBody = true;
            try
            {
                int padX = ScaleLogical(this, ContentPaddingX);
                int padY = ScaleLogical(this, ContentPaddingY);
                Padding contentPadding = new Padding(padX, padY, padX, padY);
                if (_contentRoot.Padding != contentPadding) _contentRoot.Padding = contentPadding;
                int iconColumnWidth = ScaleLogical(this, IconColumnWidth);
                if (_header.ColumnStyles[0].Width != iconColumnWidth) _header.ColumnStyles[0].Width = iconColumnWidth;
                Padding iconMargin = new Padding(0, 0, ScaleLogical(this, Gap), 0);
                if (_icon.Margin != iconMargin) _icon.Margin = iconMargin;
                if (_detail != null)
                {
                    Padding detailMargin = new Padding(0, ScaleLogical(this, DetailTopGap), 0, 0);
                    if (_detail.Margin != detailMargin) _detail.Margin = detailMargin;
                }

                int actionHeight = DialogActionBar.UpdateBarHeight(_outerRoot, _actionBar, this);

                int width = Math.Max(1, _body.Width);
                int leadHeight = 0;
                int subHeight = 0;
                int subGap = ScaleLogical(this, LeadSubGap);
                int wanted;
                if (_leadLabel != null && _subLabel != null)
                {
                    leadHeight = TextRenderer.MeasureText(_leadLabel.Text, _leadLabel.Font, new Size(width, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + ScaleLogical(this, 2);
                    subHeight = TextRenderer.MeasureText(_subLabel.Text, _subLabel.Font, new Size(width, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + ScaleLogical(this, 2);
                    wanted = leadHeight + subGap + subHeight;
                }
                else
                {
                    wanted = TextRenderer.MeasureText(_bodyText, _body.Font, new Size(width, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + ScaleLogical(this, 4);
                }

                int bodyHeight = Math.Max(ScaleLogical(this, IconSize), Math.Min(ScaleLogical(this, BodyMaxHeight), wanted));
                if (initial || !_hasDetail)
                {
                    int height = bodyHeight + _contentRoot.Padding.Vertical + (_hasDetail ? ScaleLogical(this, DetailHeight + DetailTopGap) : 0) + 1 + actionHeight;
                    Height = Math.Min(DisplayWorkingArea.Height - 16, height + SizeFromClientSize(Size.Empty).Height);
                }

                int available = Math.Max(1, ClientSize.Height - actionHeight - 1 - _contentRoot.Padding.Vertical);
                bodyHeight = Math.Min(bodyHeight, Math.Max(1, available - (_hasDetail ? Math.Min(available / 2, ScaleLogical(this, 80)) : 0)));
                if (!(_body is TextBox) && wanted > bodyHeight)
                {
                    Control previous = _body;
                    _leadLabel = null;
                    _subLabel = null;
                    _body = new TextBox
                    {
                        Text = _bodyText,
                        Dock = DockStyle.Fill,
                        Multiline = true,
                        ReadOnly = true,
                        HideSelection = true,
                        BorderStyle = BorderStyle.None,
                        BackColor = BackColor,
                        ScrollBars = ScrollBars.Vertical,
                        Margin = Padding.Empty
                    };
                    _header.Controls.Remove(previous);
                    _header.Controls.Add(_body, 1, 0);
                    previous.Dispose();
                }

                if (_contentRoot.RowStyles[0].Height != bodyHeight) _contentRoot.RowStyles[0].Height = bodyHeight;
                if (_leadLabel != null && _subLabel != null)
                {
                    int topOffset = Math.Max(0, (bodyHeight - wanted) / 2);
                    Rectangle leadBounds = new Rectangle(0, topOffset, width, leadHeight);
                    Rectangle subBounds = new Rectangle(0, topOffset + leadHeight + subGap, width, subHeight);
                    if (_leadLabel.Bounds != leadBounds) _leadLabel.Bounds = leadBounds;
                    if (_subLabel.Bounds != subBounds) _subLabel.Bounds = subBounds;
                }
            }
            finally { _measuringBody = false; }
        }

        /// <summary>用户勾中的候选项。取消、没有勾选列表或勾选校验未通过时为空。</summary>
        public IReadOnlyList<object> CheckedItems => _checkedItems;

        /// <summary>弹出提示窗并返回用户点的按钮。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="options">提示内容。</param>
        /// <returns>被点按钮的结果；直接关闭窗体时为取消。</returns>
        public static DialogResult Show(IWin32Window owner, MessageOptions options)
        {
            IReadOnlyList<object> ignored;
            return Show(owner, options, out ignored);
        }

        /// <summary>弹出带勾选列表的提示窗，并输出勾中的项。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="options">提示内容。</param>
        /// <param name="checkedItems">用户确认时勾中的项；其他结果为空。</param>
        /// <returns>被点按钮的结果；直接关闭窗体时为取消。</returns>
        public static DialogResult Show(IWin32Window owner, MessageOptions options, out IReadOnlyList<object> checkedItems)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            using (MessageDialog dialog = new MessageDialog(options))
            {
                DialogResult result = dialog.ShowDialog(owner);
                checkedItems = dialog.CheckedItems;
                return result;
            }
        }

        /// <summary>弹出只有「确定」的信息提示。</summary>
        public static void Info(IWin32Window owner, string body, string title = null)
        {
            Show(owner, new MessageOptions { Kind = MessageKind.Info, Title = title, Body = body });
        }

        /// <summary>弹出只有「确定」的成功提示。</summary>
        public static void Success(IWin32Window owner, string body, string title = null)
        {
            Show(owner, new MessageOptions { Kind = MessageKind.Success, Title = title, Body = body });
        }

        /// <summary>弹出只有「确定」的警告。</summary>
        public static void Warn(IWin32Window owner, string body, string title = null)
        {
            Show(owner, new MessageOptions { Kind = MessageKind.Warning, Title = title, Body = body });
        }

        /// <summary>弹出只有「确定」的错误提示，没有明细。有异常对象时用 <see cref="Error(IWin32Window, Exception)"/>。</summary>
        public static void Error(IWin32Window owner, string body)
        {
            Show(owner, new MessageOptions { Kind = MessageKind.Error, Body = body });
        }

        /// <summary>让用户在「是」和「否」之间选择。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="body">要确认的内容。</param>
        /// <param name="title">窗口标题。</param>
        /// <param name="kind">图标。删除等有风险的操作用 <see cref="MessageKind.Warning"/>。</param>
        /// <param name="defaultNo">为 true 时默认按钮是「否」，回车不会误确认。</param>
        /// <returns>用户选「是」时为 true。</returns>
        public static bool Confirm(
            IWin32Window owner,
            string body,
            string title = null,
            MessageKind kind = MessageKind.Question,
            bool defaultNo = false)
        {
            return Ask(owner, body, title, kind, MessageButton.YesNo(), defaultNo ? 1 : 0) == DialogResult.Yes;
        }

        /// <summary>弹出带自定义按钮组的选择提示，例如「是 / 否 / 取消」。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="body">要确认的内容。</param>
        /// <param name="title">窗口标题。</param>
        /// <param name="kind">图标。</param>
        /// <param name="buttons">按钮，第一个显示在最左。</param>
        /// <param name="defaultButton">默认按钮序号。有风险的操作不要放在第一个。</param>
        /// <returns>被点按钮的结果；直接关闭窗体时为取消。</returns>
        public static DialogResult Ask(
            IWin32Window owner,
            string body,
            string title,
            MessageKind kind,
            IList<MessageButton> buttons,
            int defaultButton = 0)
        {
            return Show(owner, new MessageOptions
            {
                Kind = kind,
                Title = title,
                Body = body,
                Buttons = buttons,
                DefaultButton = defaultButton
            });
        }

        /// <summary>弹出异常详情，含类型、消息、堆栈和内部异常，详情可复制。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="exception">异常；为空时显示未知错误。</param>
        /// <remarks>
        /// 用户操作失败时必须弹出，不得只写状态栏或静默吞掉。
        /// SQL 查询执行失败且进度窗已保留失败信息时，由调用方决定不再弹出。
        /// </remarks>
        public static void Error(IWin32Window owner, Exception exception)
        {
            Error(owner, exception?.Message ?? "未知错误", exception?.ToString() ?? "没有可用的异常对象。");
        }

        /// <summary>弹出带明细的错误窗（没有异常对象时使用，例如连接测试失败消息）。</summary>
        /// <param name="owner">父窗体；可为 null。</param>
        /// <param name="summary">简短说明。</param>
        /// <param name="detail">完整详情；为空时用说明代替。</param>
        public static void Error(IWin32Window owner, string summary, string detail)
        {
            Show(owner, new MessageOptions
            {
                Kind = MessageKind.Error,
                Title = "错误详情",
                Body = string.IsNullOrWhiteSpace(summary) ? "操作失败。" : summary.Trim(),
                DetailText = string.IsNullOrWhiteSpace(detail) ? (summary ?? string.Empty) : detail,
                DetailMonospace = true
            });
        }

        /// <summary>勾选列表要求至少勾一项时，在窗体真正关闭前拦下，并记录勾选结果。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            bool affirmative = DialogResult == DialogResult.OK || DialogResult == DialogResult.Yes;
            if (_checkList != null && affirmative && _requireCheckMessage != null && _checkList.CheckedItems.Count == 0)
            {
                e.Cancel = true;
                DialogResult = DialogResult.None;
                Warn(this, _requireCheckMessage);
                return;
            }

            if (_checkList != null && affirmative)
            {
                List<object> items = new List<object>();
                foreach (object item in _checkList.CheckedItems)
                    items.Add(item);
                _checkedItems = items.AsReadOnly();
            }

            base.OnFormClosing(e);
        }

        /// <summary>按图标类型补全空标题；非空标题原样使用。</summary>
        private static string TitleOf(MessageOptions options)
        {
            string title = options.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                switch (options.Kind)
                {
                    case MessageKind.Success: title = "完成"; break;
                    case MessageKind.Question: title = "确认"; break;
                    case MessageKind.Warning: title = "警告"; break;
                    case MessageKind.Error: title = "错误"; break;
                    default: title = "提示"; break;
                }
            }

            return title;
        }

        /// <summary>按提示性质取图标文件名。</summary>
        private static string IconFile(MessageKind kind)
        {
            switch (kind)
            {
                case MessageKind.Success: return "icon_success.png";
                case MessageKind.Question: return "icon_question.png";
                case MessageKind.Warning: return "icon_alert.png";
                case MessageKind.Error: return "icon_error.png";
                default: return "icon_info.png";
            }
        }

        /// <summary>将多行提示拆分为首行主提示与后续补充说明；仅首行与余文均非空时返回 <see langword="true"/>。</summary>
        private static bool SplitBody(string body, out string lead, out string subtext)
        {
            string normalized = (body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            int breakIndex = normalized.IndexOf('\n');
            if (breakIndex <= 0)
            {
                lead = body ?? string.Empty;
                subtext = string.Empty;
                return false;
            }

            string first = normalized.Substring(0, breakIndex).TrimEnd();
            string rest = normalized.Substring(breakIndex + 1).TrimStart('\n');
            if (first.Length == 0 || rest.Trim().Length == 0)
            {
                lead = body ?? string.Empty;
                subtext = string.Empty;
                return false;
            }

            lead = first;
            subtext = rest.Replace("\n", Environment.NewLine);
            return true;
        }

        /// <summary>正文控件。多行提示自动拆为主标题与灰色补充说明；过长时改用只读滚动文本框。</summary>
        /// <param name="body">正文。</param>
        /// <param name="width">可用宽度。</param>
        /// <param name="height">正文区高度，不小于图标高度。</param>
        private Control CreateBody(string body, int width, out int height)
        {
            bool twoTier = SplitBody(body, out string lead, out string subtext);
            if (twoTier)
            {
                _leadFont = AppPresentation.CreateUiFont(AppPresentation.MessageLeadFontSize, FontStyle.Bold);
                int leadHeight = TextRenderer.MeasureText(
                    lead,
                    _leadFont,
                    new Size(width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 2;
                int subHeight = TextRenderer.MeasureText(
                    subtext,
                    Font,
                    new Size(width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 2;
                int total = leadHeight + LeadSubGap + subHeight;
                height = Math.Max(IconSize, total);
                if (height <= BodyMaxHeight)
                {
                    Panel panel = new Panel
                    {
                        Dock = DockStyle.Fill,
                        Margin = Padding.Empty,
                        Padding = Padding.Empty
                    };
                    _leadLabel = new Label
                    {
                        Text = lead,
                        Font = _leadFont,
                        ForeColor = SystemColors.ControlText,
                        AutoSize = false,
                        UseMnemonic = false,
                        TextAlign = ContentAlignment.TopLeft,
                        Bounds = new Rectangle(0, 0, width, leadHeight)
                    };
                    _subLabel = new Label
                    {
                        Text = subtext,
                        Font = Font,
                        ForeColor = AppPresentation.SettingsPageDescriptionColor,
                        AutoSize = false,
                        UseMnemonic = false,
                        TextAlign = ContentAlignment.TopLeft,
                        Bounds = new Rectangle(0, leadHeight + LeadSubGap, width, subHeight)
                    };
                    panel.Controls.Add(_leadLabel);
                    panel.Controls.Add(_subLabel);
                    return panel;
                }
            }
            else
            {
                _leadFont = AppPresentation.CreateUiFont(AppPresentation.MessageBodyFontSize);
                Size measured = TextRenderer.MeasureText(
                    body,
                    _leadFont,
                    new Size(width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                height = Math.Max(IconSize, measured.Height + 4);
                if (height <= BodyMaxHeight)
                {
                    return new Label
                    {
                        Text = body,
                        Font = _leadFont,
                        ForeColor = SystemColors.ControlText,
                        Dock = DockStyle.Fill,
                        AutoSize = false,
                        UseMnemonic = false,
                        TextAlign = ContentAlignment.MiddleLeft,
                        Margin = Padding.Empty
                    };
                }
            }

            height = BodyMaxHeight;
            return new TextBox
            {
                Text = body,
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                HideSelection = true,
                BorderStyle = BorderStyle.None,
                BackColor = BackColor,
                ScrollBars = ScrollBars.Vertical,
                Margin = Padding.Empty
            };
        }

        /// <summary>只读明细文本。等宽模式用于堆栈和日志，不折行。</summary>
        private Control CreateDetailText(string text, bool monospace)
        {
            TextBox box = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                HideSelection = true,
                BackColor = SystemColors.Window,
                BorderStyle = BorderStyle.None,
                ScrollBars = monospace ? ScrollBars.Both : ScrollBars.Vertical,
                WordWrap = !monospace,
                Text = text
            };
            if (monospace)
            {
                _detailFont = AppPresentation.CreateLogFont();
                box.Font = _detailFont;
            }

            return LightBorder.Wrap(box);
        }

        /// <summary>将结构化明细按字段分行，记录之间留空行，供只读文本框直接显示和选取。</summary>
        private static string FormatTableDetail(MessageTable data)
        {
            string[] columns = data.Columns ?? Array.Empty<string>();
            return string.Join(Environment.NewLine + Environment.NewLine, data.Rows.Select(row =>
                string.Join(Environment.NewLine, columns.Zip(row.Cells, (name, value) =>
                    string.IsNullOrEmpty(name) ? value : name + "：" + value))));
        }

        /// <summary>按选项建立勾选列表，默认全部勾上。</summary>
        private static CheckedListBox CreateCheckList(MessageOptions options)
        {
            CheckedListBox list = new CheckedListBox
            {
                Dock = DockStyle.Fill,
                CheckOnClick = true,
                IntegralHeight = false,
                BorderStyle = BorderStyle.None
            };
            for (int index = 0; index < options.CheckItems.Count; index++)
                list.SetItemChecked(list.Items.Add(options.CheckItems[index]), true);

            return list;
        }

        /// <summary>复制明细文本的次要按钮，排在按钮栏最左，成功后短暂显示「已复制」。</summary>
        private DialogActionButton CreateCopyButton(string text)
        {
            DialogActionButton copy = new DialogActionButton(AppPresentation.MessageCopyDetailText, DialogResult.None, false);
            copy.Click += (sender, args) =>
            {
                try
                {
                    Clipboard.SetText(text);
                }
                catch (Exception)
                {
                    // 剪贴板偶发被其他程序占用；复制失败不阻断用户继续操作。
                    return;
                }

                if (IsDisposed || Disposing || copy.IsDisposed) return;
                copy.Text = AppPresentation.MessageCopiedText;
                if (_copyFeedbackTimer == null)
                {
                    _copyFeedbackTimer = new Timer { Interval = CopyFeedbackMilliseconds };
                    _copyFeedbackTimer.Tick += (timerSender, timerArgs) =>
                    {
                        if (_copyFeedbackTimer != null) _copyFeedbackTimer.Stop();
                        if (!IsDisposed && !Disposing && !copy.IsDisposed)
                            copy.Text = AppPresentation.MessageCopyDetailText;
                    };
                }
                else
                {
                    _copyFeedbackTimer.Stop();
                }

                _copyFeedbackTimer.Start();
            };
            return copy;
        }
    }
}
