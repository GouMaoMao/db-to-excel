using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>表示一段需要高亮绘制的查找命中范围。</summary>
    internal struct SqlSearchHitRange
    {
        /// <summary>创建查找命中区间。</summary>
        public SqlSearchHitRange(int start, int length)
        {
            Start = start;
            Length = length;
        }

        /// <summary>起始字符偏移。</summary>
        public int Start { get; }

        /// <summary>命中长度。</summary>
        public int Length { get; }

        /// <summary>结束字符偏移（不含）。</summary>
        public int End => Start + Length;
    }

    /// <summary>字符输入通知参数，供代码补全在写入普通字符后触发。</summary>
    internal sealed class SqlTextEnteredEventArgs : EventArgs
    {
        /// <summary>创建字符输入参数。</summary>
        public SqlTextEnteredEventArgs(string text)
        {
            Text = text ?? string.Empty;
        }

        /// <summary>本次插入的文本。</summary>
        public string Text { get; }
    }

    /// <summary>纯 WinForms 双缓冲虚拟化 SQL 代码画布控件，支持自动折行、语法高亮、折叠、行号与中文输入法跟随。</summary>
    /// <remarks>
    /// 不依赖 WPF 或 AvalonEdit。全查询窗仅持有一个实例，切页时通过 <see cref="BindDocument"/> 毫秒级切换数据模型。
    /// 仅对当前垂直视口可见的视觉行执行词法着色与 GDI 文本绘制。
    /// </remarks>
    internal sealed class SqlCodeView : Control
    {
        private const int WmImeStartComposition = 0x010D;
        private const int WmImeEndComposition = 0x010E;
        private const int WmImeComposition = 0x010F;
        private const int CfsPoint = 0x0002;
        private const int CaretBlinkIntervalMs = 530;
        private const int CodeLeftPadding = 6;
        private const int CodeRightPadding = 6;
        private const TextFormatFlags MeasureFlags =
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        private static readonly Color SearchHitColor = Color.FromArgb(255, 243, 176);
        private static readonly Color SelectionBackColor = Color.FromArgb(173, 214, 255);
        private static readonly Color FoldBoxBackColor = Color.FromArgb(245, 245, 245);

        private readonly VScrollBar _vScroll;
        private readonly Timer _caretTimer;
        private readonly Timer _dragScrollTimer;
        private readonly List<VisualLine> _visualLines = new List<VisualLine>();
        private readonly List<SqlTokenSpan> _paintTokens = new List<SqlTokenSpan>();
        private IReadOnlyList<SqlSearchHitRange> _searchHits = Array.Empty<SqlSearchHitRange>();

        private SqlEditorDocument _document = new SqlEditorDocument();
        private Font _codeFont;
        private bool _readOnly;
        private bool _imeComposing;
        private bool _caretVisible = true;
        private bool _draggingSelection;
        private int _dragLastY;
        private int _dragLastX;
        private int _lastClickTick;
        private int _clickCount;
        private Point _lastClickPoint;
        private int _lastWrappedVersion = -1;
        private int _lastWrappedWidth = -1;
        private bool _layoutDirty = true;
        private int _gutterWidth = 44;
        private int _lineNumberWidth = 24;
        private int _foldMarginWidth = 14;
        private int _lineHeight = 18;
        private int _charWidthEstimate = 8;

        /// <summary>创建原生虚拟化 SQL 代码画布。</summary>
        public SqlCodeView()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.UserPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.Selectable,
                true);

            TabStop = true;
            Cursor = Cursors.IBeam;
            BackColor = SystemColors.Window;
            ForeColor = SystemColors.WindowText;

            _codeFont = AppPresentation.CreateCodeFont();

            _vScroll = new VScrollBar
            {
                Dock = DockStyle.Right,
                Visible = false,
                TabStop = false
            };
            _vScroll.Scroll += VScrollScrolled;
            Controls.Add(_vScroll);

            _caretTimer = new Timer { Interval = CaretBlinkIntervalMs };
            _caretTimer.Tick += (sender, args) =>
            {
                if (!Focused || _readOnly) return;
                _caretVisible = !_caretVisible;
                InvalidateCaretArea();
            };

            _dragScrollTimer = new Timer { Interval = 45 };
            _dragScrollTimer.Tick += DragScrollTick;

            AttachDocumentEvents(_document);
            UpdateFontMetrics();
        }

        /// <summary>文档正文发生任何修改时触发。</summary>
        public event EventHandler DocumentTextChanged;

        /// <summary>文档底层片段变更时触发。</summary>
        public event EventHandler<SqlDocumentChangeEventArgs> DocumentSegmentChanged;

        /// <summary>用户通过键盘或输入法写入字符后触发。</summary>
        public event EventHandler<SqlTextEnteredEventArgs> TextEntered;

        /// <summary>插入符位置发生变化时触发。</summary>
        public event EventHandler CaretPositionChanged;

        /// <summary>选区范围发生变化时触发。</summary>
        public event EventHandler SelectionChanged;

        /// <summary>输入法组字状态变化时触发。</summary>
        public event EventHandler ImeCompositionChanged;

        /// <summary>用户右键点击编辑区（不移动现有选区）时触发。</summary>
        public event MouseEventHandler RightMousePressed;

        /// <summary>按键预览事件，优先拦截 Ctrl+F / Ctrl+H / F3 / Ctrl+Space / Ctrl+/ / Tab 等快捷键。</summary>
        public event KeyEventHandler PreviewEditorKeyDown;

        /// <summary>获取当前绑定的文档模型。</summary>
        public SqlEditorDocument Document => _document;

        /// <summary>获取或设置当前文档文本（内部 \n 换行）。</summary>
        public override string Text
        {
            get => _document.Text;
            set => _document.Text = value ?? string.Empty;
        }

        /// <summary>获取或设置当前插入符偏移。</summary>
        public int CaretOffset
        {
            get => _document.CaretOffset;
            set
            {
                int prevStart = _document.SelectionStart;
                int prevLen = _document.SelectionLength;
                int prevCaret = _document.CaretOffset;
                _document.CaretOffset = value;
                NotifySelectionAndCaret(prevStart, prevLen, prevCaret);
            }
        }

        /// <summary>获取当前选区起点。</summary>
        public int SelectionStart => _document.SelectionStart;

        /// <summary>获取当前选区长度。</summary>
        public int SelectionLength => _document.SelectionLength;

        /// <summary>获取当前选中文本。</summary>
        public string SelectedText => _document.SelectedText;

        /// <summary>获取当前是否处于只读模式。</summary>
        public bool IsReadOnly
        {
            get => _readOnly;
            set
            {
                if (_readOnly == value) return;
                _readOnly = value;
                Invalidate();
            }
        }

        /// <summary>获取当前是否正在输入法组字。</summary>
        public bool IsImeComposing => _imeComposing;

        /// <summary>获取当前代码字体（仅借用，不由调用方释放）。</summary>
        public Font CodeFont => _codeFont;

        /// <summary>获取单行视觉行高（像素）。</summary>
        public int LineHeight => _lineHeight;

        /// <summary>获取是否可从剪贴板粘贴纯文本。</summary>
        public bool CanPaste => !_readOnly && Clipboard.ContainsText();

        /// <summary>在毫秒内切换到另一份页签文档并恢复其光标、选区、折叠与滚动条位置。</summary>
        /// <param name="document">目标页签文档。</param>
        /// <param name="readOnly">是否只读。</param>
        public void BindDocument(SqlEditorDocument document, bool readOnly)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (ReferenceEquals(_document, document))
            {
                _readOnly = readOnly;
                Invalidate();
                return;
            }

            DetachDocumentEvents(_document);
            _document = document;
            _readOnly = readOnly;
            _searchHits = Array.Empty<SqlSearchHitRange>();
            AttachDocumentEvents(_document);
            _layoutDirty = true;
            _lastWrappedVersion = -1;
            EnsureVisualLines();
            RestoreScrollFromDocument();
            ResetCaretBlink();
            Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>设置查找命中高亮区间并重绘。</summary>
        public void SetSearchHits(IReadOnlyList<SqlSearchHitRange> hits)
        {
            _searchHits = hits ?? Array.Empty<SqlSearchHitRange>();
            Invalidate();
        }

        /// <summary>按起点和长度选中文本，自动展开折叠并滚入视图。</summary>
        public void Select(int start, int length)
        {
            int prevStart = _document.SelectionStart;
            int prevLen = _document.SelectionLength;
            int prevCaret = _document.CaretOffset;
            _document.Select(start, length);
            if (_document.ExpandFoldingsContaining(_document.SelectionStart))
                _layoutDirty = true;
            BringCaretToView();
            NotifySelectionAndCaret(prevStart, prevLen, prevCaret);
        }

        /// <summary>选中全部文档文本。</summary>
        public void SelectAll()
        {
            Select(0, _document.TextLength);
        }

        /// <summary>复制选区文本到剪贴板（转换为 CRLF 换行）。</summary>
        public void Copy()
        {
            if (_document.SelectionLength <= 0) return;
            string external = SqlEditorControl.ToExternalNewlines(_document.SelectedText);
            if (!string.IsNullOrEmpty(external))
                Clipboard.SetText(external);
        }

        /// <summary>剪切选区文本到剪贴板。</summary>
        public void Cut()
        {
            if (_readOnly || _document.SelectionLength <= 0) return;
            Copy();
            int start = _document.SelectionStart;
            int len = _document.SelectionLength;
            _document.Replace(start, len, string.Empty);
            BringCaretToView();
        }

        /// <summary>从剪贴板粘贴文本，替换当前选区或插入光标处。</summary>
        public void Paste()
        {
            if (_readOnly || !Clipboard.ContainsText()) return;
            string text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text)) return;
            int start = _document.SelectionStart;
            int len = _document.SelectionLength;
            _document.Replace(start, len, text);
            BringCaretToView();
        }

        /// <summary>重绘左侧执行竖条与行号区。</summary>
        public void InvalidateGutter()
        {
            if (!IsHandleCreated || IsDisposed) return;
            Invalidate(new Rectangle(0, 0, _gutterWidth + 2, ClientSize.Height));
        }

        /// <summary>确保当前插入符位于可见视口中，并在被折叠时展开对应区块。</summary>
        public void BringCaretToView()
        {
            if (_document.ExpandFoldingsContaining(_document.CaretOffset))
                _layoutDirty = true;
            EnsureVisualLines();
            int visualIndex = FindVisualLineForOffset(_document.CaretOffset);
            if (visualIndex < 0 || visualIndex >= _visualLines.Count) return;

            int caretTop = visualIndex * _lineHeight;
            int caretBottom = caretTop + _lineHeight;
            int viewHeight = Math.Max(_lineHeight, ClientSize.Height);
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;

            if (caretTop < scrollY)
                SetScrollOffset(caretTop);
            else if (caretBottom > scrollY + viewHeight)
                SetScrollOffset(caretBottom - viewHeight);

            UpdateImePosition();
        }

        /// <summary>计算插入符左下角屏幕坐标，供补全弹窗定位。</summary>
        public Point GetCaretScreenBottomLeft()
        {
            EnsureVisualLines();
            Point client = GetCaretClientPosition();
            return PointToScreen(new Point(client.X, client.Y + _lineHeight));
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DetachDocumentEvents(_document);
                _caretTimer.Dispose();
                _dragScrollTimer.Dispose();
                _codeFont?.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <inheritdoc/>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            ReloadCodeFonts();
            _layoutDirty = true;
            Invalidate();
        }

        /// <inheritdoc/>
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            _layoutDirty = true;
            EnsureVisualLines();
            RestoreScrollFromDocument();
        }

        /// <inheritdoc/>
        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            _caretVisible = true;
            _caretTimer.Start();
            UpdateImePosition();
            InvalidateCaretArea();
        }

        /// <inheritdoc/>
        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            _caretTimer.Stop();
            _caretVisible = false;
            _draggingSelection = false;
            _dragScrollTimer.Stop();
            Invalidate();
        }

        /// <inheritdoc/>
        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            if (key == Keys.Tab || key == Keys.Return || key == Keys.Escape
                || key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down
                || key == Keys.Home || key == Keys.End || key == Keys.PageUp || key == Keys.PageDown)
                return true;
            return base.IsInputKey(keyData);
        }

        /// <inheritdoc/>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmImeStartComposition)
            {
                _imeComposing = true;
                UpdateImePosition();
                ImeCompositionChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (m.Msg == WmImeComposition)
            {
                UpdateImePosition();
            }
            else if (m.Msg == WmImeEndComposition)
            {
                _imeComposing = false;
                ImeCompositionChanged?.Invoke(this, EventArgs.Empty);
            }

            base.WndProc(ref m);
        }

        /// <inheritdoc/>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (PreviewEditorKeyDown != null)
            {
                PreviewEditorKeyDown(this, e);
                if (e.Handled) return;
            }

            base.OnKeyDown(e);
            if (e.Handled) return;

            bool ctrl = e.Control && !e.Alt;
            bool shift = e.Shift;

            if (ctrl && !shift && e.KeyCode == Keys.A)
            {
                SelectAll();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (ctrl && !shift && e.KeyCode == Keys.C)
            {
                Copy();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (ctrl && !shift && e.KeyCode == Keys.X)
            {
                Cut();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (ctrl && !shift && e.KeyCode == Keys.V)
            {
                Paste();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (ctrl && !shift && e.KeyCode == Keys.Z)
            {
                if (!_readOnly && _document.Undo()) BringCaretToView();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (ctrl && (e.KeyCode == Keys.Y || (shift && e.KeyCode == Keys.Z)))
            {
                if (!_readOnly && _document.Redo()) BringCaretToView();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right
                || e.KeyCode == Keys.Up || e.KeyCode == Keys.Down
                || e.KeyCode == Keys.Home || e.KeyCode == Keys.End
                || e.KeyCode == Keys.PageUp || e.KeyCode == Keys.PageDown)
            {
                HandleNavigationKey(e.KeyCode, ctrl, shift);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (_readOnly) return;

            if (e.KeyCode == Keys.Back)
            {
                HandleBackspace(ctrl);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Delete)
            {
                HandleDelete(ctrl);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (e.KeyCode == Keys.Enter)
            {
                InsertNewLineWithAutoIndent();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        /// <inheritdoc/>
        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            base.OnKeyPress(e);
            if (e.Handled || _readOnly) return;
            char ch = e.KeyChar;
            if (ch < ' ' && ch != '\t') return;
            if (ch == '\x7f') return; // Ctrl+Backspace DEL 字符

            string inserted = ch.ToString();
            int start = _document.SelectionStart;
            int len = _document.SelectionLength;
            _document.Replace(start, len, inserted, coalesceTyping: true);
            BringCaretToView();
            ResetCaretBlink();
            TextEntered?.Invoke(this, new SqlTextEnteredEventArgs(inserted));
            e.Handled = true;
        }

        /// <inheritdoc/>
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                Focus();
                RightMousePressed?.Invoke(this, e);
                return;
            }

            if (e.Button != MouseButtons.Left) return;
            Focus();
            EnsureVisualLines();

            // 检查是否点中了左侧折叠符号框
            if (e.X < _gutterWidth)
            {
                if (TryHandleGutterClick(e.Location))
                    return;
            }

            int offset = HitTestOffset(e.Location);
            int now = Environment.TickCount;
            if (Math.Abs(now - _lastClickTick) <= SystemInformation.DoubleClickTime
                && Math.Abs(e.X - _lastClickPoint.X) <= SystemInformation.DoubleClickSize.Width
                && Math.Abs(e.Y - _lastClickPoint.Y) <= SystemInformation.DoubleClickSize.Height)
            {
                _clickCount++;
            }
            else
            {
                _clickCount = 1;
            }

            _lastClickTick = now;
            _lastClickPoint = e.Location;

            if (_clickCount == 2)
            {
                SelectWordAt(offset);
                return;
            }

            if (_clickCount >= 3)
            {
                SqlDocumentLine line = _document.GetLineByOffset(offset);
                Select(line.Offset, line.TotalLength);
                return;
            }

            int prevStart = _document.SelectionStart;
            int prevLen = _document.SelectionLength;
            int prevCaret = _document.CaretOffset;

            if ((ModifierKeys & Keys.Shift) == Keys.Shift)
                _document.SetSelection(_document.SelectionAnchor, offset);
            else
                _document.CaretOffset = offset;

            _draggingSelection = true;
            _dragLastX = e.X;
            _dragLastY = e.Y;
            _dragScrollTimer.Start();
            ResetCaretBlink();
            NotifySelectionAndCaret(prevStart, prevLen, prevCaret);
        }

        /// <inheritdoc/>
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Cursor = e.X < _gutterWidth ? Cursors.Default : Cursors.IBeam;
            if (!_draggingSelection) return;

            _dragLastX = e.X;
            _dragLastY = e.Y;
            ExtendSelectionToPoint(e.Location);
        }

        /// <inheritdoc/>
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && _draggingSelection)
            {
                _draggingSelection = false;
                _dragScrollTimer.Stop();
            }
        }

        /// <inheritdoc/>
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!_vScroll.Visible) return;
            int lines = SystemInformation.MouseWheelScrollLines;
            if (lines <= 0) lines = 3;
            int deltaPixels = -(e.Delta / 120) * lines * _lineHeight;
            SetScrollOffset(_vScroll.Value + deltaPixels);
        }

        /// <inheritdoc/>
        protected override void OnPaint(PaintEventArgs e)
        {
            if (e == null) return;
            EnsureVisualLines();

            Graphics g = e.Graphics;
            int width = ClientSize.Width - (_vScroll.Visible ? _vScroll.Width : 0);
            int height = ClientSize.Height;
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;

            using (SolidBrush winBrush = new SolidBrush(SystemColors.Window))
                g.FillRectangle(winBrush, _gutterWidth, 0, Math.Max(0, width - _gutterWidth), height);

            using (SolidBrush gutterBrush = new SolidBrush(AppPresentation.WorkspaceBackColor))
                g.FillRectangle(gutterBrush, 0, 0, _gutterWidth, height);

            using (Pen dividerPen = new Pen(AppPresentation.SoftBorderColor))
                g.DrawLine(dividerPen, _gutterWidth - 1, 0, _gutterWidth - 1, height);

            if (_visualLines.Count == 0) return;

            int firstVisual = Math.Max(0, scrollY / _lineHeight);
            int lastVisual = Math.Min(_visualLines.Count - 1, (scrollY + height) / _lineHeight + 1);
            string text = _document.Text;
            int lastTokenizedLine = -1;
            int selStart = _document.SelectionStart;
            int selEnd = selStart + _document.SelectionLength;
            int codeLeft = _gutterWidth + CodeLeftPadding;
            int codeAreaWidth = Math.Max(1, width - codeLeft - CodeRightPadding);

            for (int vIdx = firstVisual; vIdx <= lastVisual; vIdx++)
            {
                VisualLine vline = _visualLines[vIdx];
                int y = vIdx * _lineHeight - scrollY;
                if (y + _lineHeight < 0 || y > height) continue;

                // 1. 绘制左侧行号与执行竖条及折叠标记
                if (vline.IsFirstOfLogicalLine)
                {
                    bool executed = _document.LineIsExecuted(vline.LineNumber);
                    if (executed)
                    {
                        using (SolidBrush markBrush = new SolidBrush(SystemColors.Highlight))
                            g.FillRectangle(markBrush, 0, y, 3, _lineHeight);
                    }

                    string numStr = vline.LineNumber.ToString(CultureInfo.CurrentCulture);
                    Color numColor = executed ? SystemColors.Highlight : SystemColors.GrayText;
                    Rectangle numRect = new Rectangle(4, y, Math.Max(0, _lineNumberWidth - 2), _lineHeight);
                    TextRenderer.DrawText(
                        g,
                        numStr,
                        _codeFont,
                        numRect,
                        numColor,
                        AppPresentation.WorkspaceBackColor,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

                    if (vline.Fold != null)
                        DrawFoldGlyph(g, y, vline.Fold.IsFolded);
                }

                // 2. 确定该视觉行对应的物理行文本与词法着色记号
                if (vline.LineNumber != lastTokenizedLine)
                {
                    lastTokenizedLine = vline.LineNumber;
                    _paintTokens.Clear();
                    SqlDocumentLine docLine = _document.GetLineByNumber(vline.LineNumber);
                    int depth = _document.GetLineCommentDepth(vline.LineNumber);
                    SqlSyntax.TokenizeLine(text, docLine.Offset, docLine.Length, depth, _paintTokens);
                }

                string slice = vline.Length > 0 ? text.Substring(vline.StartOffset, vline.Length) : string.Empty;
                int vStart = vline.StartOffset;
                int vEnd = vStart + vline.Length;

                // 3. 绘制查找命中高亮（淡黄底色）
                if (_searchHits != null && _searchHits.Count > 0)
                {
                    for (int h = 0; h < _searchHits.Count; h++)
                    {
                        SqlSearchHitRange hit = _searchHits[h];
                        if (hit.End <= vStart || hit.Start >= vEnd) continue;
                        int hs = Math.Max(hit.Start, vStart) - vStart;
                        int he = Math.Min(hit.End, vEnd) - vStart;
                        if (he <= hs) continue;
                        int x1 = codeLeft + MeasurePrefixWidth(g, slice, hs);
                        int x2 = codeLeft + MeasurePrefixWidth(g, slice, he);
                        using (SolidBrush hitBrush = new SolidBrush(SearchHitColor))
                            g.FillRectangle(hitBrush, x1, y, Math.Max(2, x2 - x1), _lineHeight);
                    }
                }

                // 4. 绘制选区高亮
                if (selEnd > selStart && !(selEnd <= vStart || selStart >= vEnd))
                {
                    int ss = Math.Max(selStart, vStart) - vStart;
                    int se = Math.Min(selEnd, vEnd) - vStart;
                    int x1 = codeLeft + MeasurePrefixWidth(g, slice, ss);
                    int x2 = codeLeft + MeasurePrefixWidth(g, slice, se);
                    int extraEmptyBreak = (se == vline.Length && selEnd > vEnd) ? Math.Max(4, _charWidthEstimate / 2) : 0;
                    Color selColor = SystemInformation.HighContrast ? SystemColors.Highlight : SelectionBackColor;
                    using (SolidBrush selBrush = new SolidBrush(selColor))
                        g.FillRectangle(selBrush, x1, y, Math.Max(2, x2 - x1 + extraEmptyBreak), _lineHeight);
                }

                // 5. 按词法记号分段绘制正文
                DrawColoredSlice(g, slice, vStart, codeLeft, y);

                // 6. 折叠占位符 [...]
                if (vline.Fold != null && vline.Fold.IsFolded)
                {
                    int endX = codeLeft + MeasurePrefixWidth(g, slice, slice.Length) + 6;
                    if (endX + 24 < codeLeft + codeAreaWidth)
                        DrawCollapsedBadge(g, endX, y);
                }
            }

            // 7. 绘制闪烁插入符
            if (Focused && !_readOnly && _caretVisible)
            {
                Point caretPt = GetCaretClientPosition();
                if (caretPt.X >= _gutterWidth && caretPt.Y + _lineHeight > 0 && caretPt.Y < height)
                {
                    using (Pen caretPen = new Pen(SystemColors.WindowText, 1.5f))
                        g.DrawLine(caretPen, caretPt.X, caretPt.Y + 1, caretPt.X, caretPt.Y + _lineHeight - 2);
                }
            }
        }

        private void DrawColoredSlice(Graphics g, string slice, int sliceStartOffset, int codeLeft, int y)
        {
            if (string.IsNullOrEmpty(slice)) return;
            int localPos = 0;
            int sliceEndOffset = sliceStartOffset + slice.Length;
            Color defaultFore = SystemColors.WindowText;

            for (int t = 0; t < _paintTokens.Count; t++)
            {
                SqlTokenSpan token = _paintTokens[t];
                int tEnd = token.Start + token.Length;
                if (tEnd <= sliceStartOffset || token.Start >= sliceEndOffset) continue;

                int localStart = Math.Max(token.Start, sliceStartOffset) - sliceStartOffset;
                int localEnd = Math.Min(tEnd, sliceEndOffset) - sliceStartOffset;
                if (localStart > localPos)
                {
                    string plain = slice.Substring(localPos, localStart - localPos);
                    if (plain.IndexOf('\t') >= 0) plain = plain.Replace("\t", "    ");
                    int px = codeLeft + MeasurePrefixWidth(g, slice, localPos);
                    TextRenderer.DrawText(g, plain, _codeFont, new Point(px, y + 1), defaultFore, MeasureFlags);
                }

                if (localEnd > localStart)
                {
                    Color color;
                    bool ignoredBold;
                    if (!SqlSyntax.TryGetHighlightStyle(token.Kind, out color, out ignoredBold))
                        color = defaultFore;

                    string seg = slice.Substring(localStart, localEnd - localStart);
                    if (seg.IndexOf('\t') >= 0) seg = seg.Replace("\t", "    ");
                    int sx = codeLeft + MeasurePrefixWidth(g, slice, localStart);
                    TextRenderer.DrawText(g, seg, _codeFont, new Point(sx, y + 1), color, MeasureFlags);
                }

                localPos = Math.Max(localPos, localEnd);
            }

            if (localPos < slice.Length)
            {
                string tail = slice.Substring(localPos);
                if (tail.IndexOf('\t') >= 0) tail = tail.Replace("\t", "    ");
                int tx = codeLeft + MeasurePrefixWidth(g, slice, localPos);
                TextRenderer.DrawText(g, tail, _codeFont, new Point(tx, y + 1), defaultFore, MeasureFlags);
            }
        }

        private void DrawFoldGlyph(Graphics g, int y, bool folded)
        {
            int size = 9;
            int gx = _gutterWidth - _foldMarginWidth + Math.Max(1, (_foldMarginWidth - size) / 2) - 1;
            int gy = y + Math.Max(1, (_lineHeight - size) / 2);
            using (SolidBrush bg = new SolidBrush(FoldBoxBackColor))
                g.FillRectangle(bg, gx, gy, size, size);
            using (Pen border = new Pen(SystemColors.ControlDark))
                g.DrawRectangle(border, gx, gy, size - 1, size - 1);
            using (Pen glyph = new Pen(SystemColors.ControlText))
            {
                int midY = gy + size / 2;
                int midX = gx + size / 2;
                g.DrawLine(glyph, gx + 2, midY, gx + size - 3, midY);
                if (folded)
                    g.DrawLine(glyph, midX, gy + 2, midX, gy + size - 3);
            }
        }

        private void DrawCollapsedBadge(Graphics g, int x, int y)
        {
            Rectangle rect = new Rectangle(x, y + 2, 22, Math.Max(10, _lineHeight - 4));
            using (SolidBrush bg = new SolidBrush(FoldBoxBackColor))
                g.FillRectangle(bg, rect);
            using (Pen border = new Pen(SystemColors.ControlDark))
                g.DrawRectangle(border, rect);
            TextRenderer.DrawText(
                g,
                "...",
                _codeFont,
                rect,
                SystemColors.GrayText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        private void AttachDocumentEvents(SqlEditorDocument document)
        {
            if (document == null) return;
            document.Changed += OnDocumentChanged;
        }

        private void DetachDocumentEvents(SqlEditorDocument document)
        {
            if (document == null) return;
            document.Changed -= OnDocumentChanged;
        }

        private void OnDocumentChanged(object sender, SqlDocumentChangeEventArgs e)
        {
            _layoutDirty = true;
            Invalidate();
            DocumentSegmentChanged?.Invoke(this, e);
            DocumentTextChanged?.Invoke(this, EventArgs.Empty);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReloadCodeFonts()
        {
            Font next = AppPresentation.CreateCodeFont();
            Font old = _codeFont;
            _codeFont = next;
            old?.Dispose();
            UpdateFontMetrics();
        }

        private void UpdateFontMetrics()
        {
            using (Graphics g = CreateGraphics())
            {
                Size sample = TextRenderer.MeasureText(g, "8", _codeFont, new Size(int.MaxValue, int.MaxValue), MeasureFlags);
                _charWidthEstimate = Math.Max(6, sample.Width);
                _lineHeight = Math.Max(16, _codeFont.Height + 3);
            }
        }

        private void EnsureVisualLines()
        {
            int codeWidth = ComputeCodeAreaWidth();
            if (!_layoutDirty && _lastWrappedVersion == _document.TextVersion && _lastWrappedWidth == codeWidth)
                return;

            _layoutDirty = false;
            _lastWrappedVersion = _document.TextVersion;
            _lastWrappedWidth = codeWidth;

            UpdateGutterMetrics();
            codeWidth = ComputeCodeAreaWidth();
            _lastWrappedWidth = codeWidth;

            _visualLines.Clear();
            string text = _document.Text;
            int lineCount = _document.LineCount;

            using (Graphics g = CreateGraphics())
            {
                for (int lineNumber = 1; lineNumber <= lineCount; lineNumber++)
                {
                    SqlFoldSection enclosing;
                    if (_document.IsLineHiddenByFold(lineNumber, out enclosing))
                        continue;

                    SqlDocumentLine line = _document.GetLineByNumber(lineNumber);
                    SqlFoldSection fold = _document.GetFoldStartingAtLine(lineNumber);

                    if (line.Length == 0)
                    {
                        _visualLines.Add(new VisualLine(lineNumber, line.Offset, 0, true, fold));
                        continue;
                    }

                    // 快速路径：按估算字符宽度明显未超宽，避免子串测量
                    if (line.Length * _charWidthEstimate * 1.15 < codeWidth)
                    {
                        _visualLines.Add(new VisualLine(lineNumber, line.Offset, line.Length, true, fold));
                        continue;
                    }

                    int pos = 0;
                    bool first = true;
                    while (pos < line.Length)
                    {
                        int fit = FindWrapFitLength(g, text, line.Offset + pos, line.Length - pos, codeWidth);
                        _visualLines.Add(new VisualLine(lineNumber, line.Offset + pos, fit, first, first ? fold : null));
                        pos += fit;
                        first = false;
                    }
                }
            }

            UpdateScrollBarBounds();
        }

        private int FindWrapFitLength(Graphics g, string text, int startOffset, int remainingLength, int maxWidth)
        {
            if (remainingLength <= 1 || maxWidth <= _charWidthEstimate)
                return Math.Max(1, Math.Min(1, remainingLength));

            int fullWidth = MeasureSubstringWidth(g, text, startOffset, remainingLength);
            if (fullWidth <= maxWidth)
                return remainingLength;

            int lo = 1;
            int hi = remainingLength;
            int best = 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int w = MeasureSubstringWidth(g, text, startOffset, mid);
                if (w <= maxWidth)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (best < remainingLength && best > 1)
            {
                // 优先在空白或分隔符处折行，避免把单词从中间劈开
                int searchLimit = Math.Max(1, best - 24);
                for (int i = best; i > searchLimit; i--)
                {
                    char c = text[startOffset + i - 1];
                    if (c == ' ' || c == '\t' || c == ',' || c == '(' || c == ')')
                    {
                        best = i;
                        break;
                    }
                }
            }

            return Math.Max(1, best);
        }

        private void UpdateGutterMetrics()
        {
            int digits = Math.Max(2, _document.LineCount.ToString(CultureInfo.CurrentCulture).Length);
            using (Graphics g = CreateGraphics())
            {
                _lineNumberWidth = TextRenderer.MeasureText(
                    g,
                    new string('8', digits),
                    _codeFont,
                    new Size(int.MaxValue, _lineHeight),
                    MeasureFlags).Width + 8;
            }
            _foldMarginWidth = Math.Max(14, (int)Math.Ceiling(14 * DeviceDpi / 96D));
            _gutterWidth = 4 + _lineNumberWidth + _foldMarginWidth + 2;
        }

        private int ComputeCodeAreaWidth()
        {
            int scrollW = _vScroll.Visible ? _vScroll.Width : 0;
            return Math.Max(40, ClientSize.Width - scrollW - _gutterWidth - CodeLeftPadding - CodeRightPadding);
        }

        private void UpdateScrollBarBounds()
        {
            int contentHeight = _visualLines.Count * _lineHeight;
            int viewport = Math.Max(1, ClientSize.Height);
            bool needScroll = contentHeight > viewport;
            if (_vScroll.Visible != needScroll)
            {
                _vScroll.Visible = needScroll;
                // 滚动条显隐变化会影响可用宽度，标记下次按需重排
                _layoutDirty = true;
            }

            if (!needScroll)
            {
                _vScroll.Value = 0;
                _document.VerticalScrollPixels = 0;
                return;
            }

            _vScroll.Minimum = 0;
            _vScroll.Maximum = Math.Max(0, contentHeight - 1);
            _vScroll.LargeChange = viewport;
            _vScroll.SmallChange = _lineHeight;
            int maxVal = Math.Max(0, contentHeight - viewport);
            int clamped = Math.Max(0, Math.Min(_document.VerticalScrollPixels, maxVal));
            _vScroll.Value = clamped;
            _document.VerticalScrollPixels = clamped;
        }

        private void RestoreScrollFromDocument()
        {
            if (!_vScroll.Visible)
            {
                _document.VerticalScrollPixels = 0;
                return;
            }

            int maxVal = Math.Max(0, _visualLines.Count * _lineHeight - ClientSize.Height);
            int clamped = Math.Max(0, Math.Min(_document.VerticalScrollPixels, maxVal));
            _vScroll.Value = clamped;
            _document.VerticalScrollPixels = clamped;
        }

        private void SetScrollOffset(int value)
        {
            if (!_vScroll.Visible) return;
            int maxVal = Math.Max(0, _visualLines.Count * _lineHeight - ClientSize.Height);
            int clamped = Math.Max(0, Math.Min(value, maxVal));
            if (_vScroll.Value == clamped) return;
            _vScroll.Value = clamped;
            _document.VerticalScrollPixels = clamped;
            UpdateImePosition();
            Invalidate();
        }

        private void VScrollScrolled(object sender, ScrollEventArgs e)
        {
            _document.VerticalScrollPixels = e.NewValue;
            UpdateImePosition();
            Invalidate();
        }

        private bool TryHandleGutterClick(Point pt)
        {
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;
            int vIdx = (pt.Y + scrollY) / _lineHeight;
            if (vIdx < 0 || vIdx >= _visualLines.Count) return false;

            VisualLine vline = _visualLines[vIdx];
            if (pt.X >= _gutterWidth - _foldMarginWidth - 2 && vline.IsFirstOfLogicalLine && vline.Fold != null)
            {
                _document.ToggleFoldAtLine(vline.LineNumber);
                _layoutDirty = true;
                EnsureVisualLines();
                Invalidate();
                return true;
            }

            return false;
        }

        private int HitTestOffset(Point pt)
        {
            if (_visualLines.Count == 0) return 0;
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;
            int vIdx = (pt.Y + scrollY) / _lineHeight;
            if (vIdx < 0) vIdx = 0;
            if (vIdx >= _visualLines.Count) vIdx = _visualLines.Count - 1;

            VisualLine vline = _visualLines[vIdx];
            int codeLeft = _gutterWidth + CodeLeftPadding;
            int targetX = pt.X - codeLeft;
            if (targetX <= 0 || vline.Length == 0) return vline.StartOffset;

            string slice = _document.Text.Substring(vline.StartOffset, vline.Length);
            using (Graphics g = CreateGraphics())
            {
                int totalW = MeasurePrefixWidth(g, slice, slice.Length);
                if (targetX >= totalW) return vline.StartOffset + vline.Length;

                int lo = 0;
                int hi = slice.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) >> 1;
                    if (MeasurePrefixWidth(g, slice, mid) <= targetX)
                        lo = mid;
                    else
                        hi = mid - 1;
                }

                int wLo = MeasurePrefixWidth(g, slice, lo);
                if (lo + 1 <= slice.Length)
                {
                    int wNext = MeasurePrefixWidth(g, slice, lo + 1);
                    if (targetX - wLo > (wNext - wLo) / 2)
                        lo++;
                }

                return vline.StartOffset + lo;
            }
        }

        private int FindVisualLineForOffset(int offset)
        {
            if (_visualLines.Count == 0) return -1;
            int clamped = Math.Max(0, Math.Min(offset, _document.TextLength));
            int result = 0;
            for (int i = 0; i < _visualLines.Count; i++)
            {
                VisualLine v = _visualLines[i];
                if (clamped < v.StartOffset) break;
                result = i;
                if (clamped <= v.StartOffset + v.Length)
                    return i;
            }

            return result;
        }

        private Point GetCaretClientPosition()
        {
            int codeLeft = _gutterWidth + CodeLeftPadding;
            if (_visualLines.Count == 0)
                return new Point(codeLeft, 0);

            int vIdx = FindVisualLineForOffset(_document.CaretOffset);
            if (vIdx < 0) vIdx = 0;
            VisualLine vline = _visualLines[vIdx];
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;
            int y = vIdx * _lineHeight - scrollY;
            int local = Math.Max(0, Math.Min(_document.CaretOffset - vline.StartOffset, vline.Length));
            int x = codeLeft;
            if (local > 0)
            {
                string slice = _document.Text.Substring(vline.StartOffset, local);
                using (Graphics g = CreateGraphics())
                    x += MeasurePrefixWidth(g, slice, slice.Length);
            }

            return new Point(x, y);
        }

        private void HandleNavigationKey(Keys key, bool ctrl, bool shift)
        {
            EnsureVisualLines();
            int prevStart = _document.SelectionStart;
            int prevLen = _document.SelectionLength;
            int prevCaret = _document.CaretOffset;

            int caret = prevCaret;
            switch (key)
            {
                case Keys.Left:
                    if (!shift && prevLen > 0)
                        caret = prevStart;
                    else
                        caret = ctrl ? MoveWordLeft(caret) : Math.Max(0, caret - 1);
                    break;
                case Keys.Right:
                    if (!shift && prevLen > 0)
                        caret = prevStart + prevLen;
                    else
                        caret = ctrl ? MoveWordRight(caret) : Math.Min(_document.TextLength, caret + 1);
                    break;
                case Keys.Home:
                    if (ctrl) caret = 0;
                    else
                    {
                        SqlDocumentLine line = _document.GetLineByOffset(caret);
                        caret = line.Offset;
                    }
                    break;
                case Keys.End:
                    if (ctrl) caret = _document.TextLength;
                    else
                    {
                        SqlDocumentLine line = _document.GetLineByOffset(caret);
                        caret = line.EndOffset;
                    }
                    break;
                case Keys.Up:
                    caret = MoveVertical(caret, -1);
                    break;
                case Keys.Down:
                    caret = MoveVertical(caret, 1);
                    break;
                case Keys.PageUp:
                    caret = MoveVertical(caret, -Math.Max(1, ClientSize.Height / _lineHeight));
                    break;
                case Keys.PageDown:
                    caret = MoveVertical(caret, Math.Max(1, ClientSize.Height / _lineHeight));
                    break;
            }

            if (shift)
                _document.SetSelection(_document.SelectionAnchor, caret);
            else
                _document.CaretOffset = caret;

            BringCaretToView();
            ResetCaretBlink();
            NotifySelectionAndCaret(prevStart, prevLen, prevCaret);
        }

        private int MoveVertical(int caret, int deltaLines)
        {
            if (_visualLines.Count == 0) return caret;
            int currentVIdx = FindVisualLineForOffset(caret);
            int targetVIdx = Math.Max(0, Math.Min(_visualLines.Count - 1, currentVIdx + deltaLines));
            if (targetVIdx == currentVIdx) return caret;

            Point currentPt = GetCaretClientPosition();
            int scrollY = _vScroll.Visible ? _vScroll.Value : 0;
            int targetY = targetVIdx * _lineHeight - scrollY + _lineHeight / 2;
            return HitTestOffset(new Point(currentPt.X, targetY));
        }

        private int MoveWordLeft(int offset)
        {
            string text = _document.Text;
            int i = Math.Max(0, offset);
            while (i > 0 && char.IsWhiteSpace(text[i - 1])) i--;
            if (i > 0 && IsWordChar(text[i - 1]))
            {
                while (i > 0 && IsWordChar(text[i - 1])) i--;
            }
            else if (i > 0)
            {
                i--;
            }

            return i;
        }

        private int MoveWordRight(int offset)
        {
            string text = _document.Text;
            int len = text.Length;
            int i = Math.Min(len, offset);
            if (i < len && IsWordChar(text[i]))
            {
                while (i < len && IsWordChar(text[i])) i++;
            }
            else if (i < len && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            while (i < len && char.IsWhiteSpace(text[i])) i++;
            return i;
        }

        private void SelectWordAt(int offset)
        {
            string text = _document.Text;
            if (text.Length == 0) return;
            int probe = Math.Min(Math.Max(0, offset), text.Length - 1);
            if (!IsWordChar(text[probe]) && probe > 0 && IsWordChar(text[probe - 1]))
                probe--;

            int start = probe;
            int end = probe + 1;
            if (IsWordChar(text[probe]))
            {
                while (start > 0 && IsWordChar(text[start - 1])) start--;
                while (end < text.Length && IsWordChar(text[end])) end++;
            }

            Select(start, end - start);
        }

        private void HandleBackspace(bool ctrl)
        {
            if (_document.SelectionLength > 0)
            {
                _document.Replace(_document.SelectionStart, _document.SelectionLength, string.Empty);
                BringCaretToView();
                ResetCaretBlink();
                return;
            }

            int caret = _document.CaretOffset;
            if (caret <= 0) return;
            int start = ctrl ? MoveWordLeft(caret) : caret - 1;
            _document.Replace(start, caret - start, string.Empty, coalesceTyping: !ctrl);
            BringCaretToView();
            ResetCaretBlink();
        }

        private void HandleDelete(bool ctrl)
        {
            if (_document.SelectionLength > 0)
            {
                _document.Replace(_document.SelectionStart, _document.SelectionLength, string.Empty);
                BringCaretToView();
                ResetCaretBlink();
                return;
            }

            int caret = _document.CaretOffset;
            if (caret >= _document.TextLength) return;
            int end = ctrl ? MoveWordRight(caret) : caret + 1;
            _document.Replace(caret, end - caret, string.Empty);
            BringCaretToView();
            ResetCaretBlink();
        }

        private void InsertNewLineWithAutoIndent()
        {
            int start = _document.SelectionStart;
            int len = _document.SelectionLength;
            SqlDocumentLine line = _document.GetLineByOffset(start);
            string text = _document.Text;
            int indentEnd = line.Offset;
            int maxIndent = Math.Min(start, line.EndOffset);
            while (indentEnd < maxIndent && (text[indentEnd] == ' ' || text[indentEnd] == '\t'))
                indentEnd++;
            string indent = indentEnd > line.Offset ? text.Substring(line.Offset, indentEnd - line.Offset) : string.Empty;
            _document.Replace(start, len, "\n" + indent);
            BringCaretToView();
            ResetCaretBlink();
        }

        private void ExtendSelectionToPoint(Point pt)
        {
            EnsureVisualLines();
            int prevStart = _document.SelectionStart;
            int prevLen = _document.SelectionLength;
            int prevCaret = _document.CaretOffset;
            int offset = HitTestOffset(pt);
            _document.SetSelection(_document.SelectionAnchor, offset);
            NotifySelectionAndCaret(prevStart, prevLen, prevCaret);
        }

        private void DragScrollTick(object sender, EventArgs e)
        {
            if (!_draggingSelection || !_vScroll.Visible) return;
            if (_dragLastY < 0)
            {
                SetScrollOffset(_vScroll.Value - _lineHeight);
                ExtendSelectionToPoint(new Point(_dragLastX, 0));
            }
            else if (_dragLastY > ClientSize.Height)
            {
                SetScrollOffset(_vScroll.Value + _lineHeight);
                ExtendSelectionToPoint(new Point(_dragLastX, Math.Max(0, ClientSize.Height - 1)));
            }
        }

        private void NotifySelectionAndCaret(int prevStart, int prevLen, int prevCaret)
        {
            Invalidate();
            UpdateImePosition();
            if (_document.SelectionStart != prevStart || _document.SelectionLength != prevLen)
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            if (_document.CaretOffset != prevCaret)
                CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ResetCaretBlink()
        {
            _caretVisible = true;
            if (Focused)
            {
                _caretTimer.Stop();
                _caretTimer.Start();
            }

            InvalidateCaretArea();
        }

        private void InvalidateCaretArea()
        {
            if (!IsHandleCreated || IsDisposed) return;
            Point pt = GetCaretClientPosition();
            Invalidate(new Rectangle(Math.Max(0, pt.X - 2), Math.Max(0, pt.Y - 2), 6, _lineHeight + 4));
        }

        private int MeasureSubstringWidth(Graphics g, string text, int startOffset, int length)
        {
            if (length <= 0) return 0;
            string sub = text.Substring(startOffset, length);
            if (sub.IndexOf('\t') >= 0) sub = sub.Replace("\t", "    ");
            return TextRenderer.MeasureText(
                g,
                sub,
                _codeFont,
                new Size(int.MaxValue, int.MaxValue),
                MeasureFlags).Width;
        }

        private int MeasurePrefixWidth(Graphics g, string slice, int count)
        {
            if (count <= 0 || string.IsNullOrEmpty(slice)) return 0;
            int len = Math.Min(count, slice.Length);
            string sub = slice.Substring(0, len);
            if (sub.IndexOf('\t') >= 0) sub = sub.Replace("\t", "    ");
            return TextRenderer.MeasureText(
                g,
                sub,
                _codeFont,
                new Size(int.MaxValue, int.MaxValue),
                MeasureFlags).Width;
        }

        private void UpdateImePosition()
        {
            if (!IsHandleCreated || IsDisposed) return;
            IntPtr himc = ImmGetContext(Handle);
            if (himc == IntPtr.Zero) return;
            try
            {
                Point pt = GetCaretClientPosition();
                COMPOSITIONFORM form = new COMPOSITIONFORM
                {
                    dwStyle = CfsPoint,
                    ptCurrentPos = new POINT { x = Math.Max(_gutterWidth, pt.X), y = Math.Max(0, pt.Y) }
                };
                ImmSetCompositionWindow(himc, ref form);

                LOGFONT logFont = new LOGFONT();
                _codeFont.ToLogFont(logFont);
                ImmSetCompositionFont(himc, ref logFont);
            }
            finally
            {
                ImmReleaseContext(Handle, himc);
            }
        }

        private static bool IsWordChar(char ch)
        {
            return ch == '_' || ch == '$' || char.IsLetterOrDigit(ch);
        }

        private struct VisualLine
        {
            public VisualLine(int lineNumber, int startOffset, int length, bool isFirstOfLogicalLine, SqlFoldSection fold)
            {
                LineNumber = lineNumber;
                StartOffset = startOffset;
                Length = length;
                IsFirstOfLogicalLine = isFirstOfLogicalLine;
                Fold = fold;
            }

            public int LineNumber { get; }
            public int StartOffset { get; }
            public int Length { get; }
            public bool IsFirstOfLogicalLine { get; }
            public SqlFoldSection Fold { get; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COMPOSITIONFORM
        {
            public int dwStyle;
            public POINT ptCurrentPos;
            public RECT rcArea;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct LOGFONT
        {
            public int lfHeight;
            public int lfWidth;
            public int lfEscapement;
            public int lfOrientation;
            public int lfWeight;
            public byte lfItalic;
            public byte lfUnderline;
            public byte lfStrikeOut;
            public byte lfCharSet;
            public byte lfOutPrecision;
            public byte lfClipPrecision;
            public byte lfQuality;
            public byte lfPitchAndFamily;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string lfFaceName;
        }

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll")]
        private static extern bool ImmSetCompositionWindow(IntPtr hIMC, ref COMPOSITIONFORM lpCompForm);

        [DllImport("imm32.dll", CharSet = CharSet.Auto)]
        private static extern bool ImmSetCompositionFont(IntPtr hIMC, ref LOGFONT lplf);

        [DllImport("imm32.dll")]
        private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);
    }
}
