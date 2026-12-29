using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>SQL 编辑器代码区上沿的查找替换栏。只改当前活动文档，不访问数据库。</summary>
    /// <remarks>
    /// 默认隐藏，全窗共享编辑器持有一份，选项不写入设置。使用普通文本匹配（不支持正则），$ 按字面值替换。
    /// 全部命中由代码视图绘制淡黄底色，当前一处用选区标出。全部替换包进一次撤销，单次替换各自撤销一步。
    /// 查找框左侧用细线折角展开替换行，收起朝右，展开朝下。已输入的查找文字和替换文字都不因此清掉。
    /// 必须在界面线程使用。
    /// </remarks>
    internal sealed class SqlEditorSearch : Panel
    {
        private readonly SqlCodeView _editor;
        private readonly Action _focusEditor;
        private readonly List<SqlSearchHitRange> _hits = new List<SqlSearchHitRange>();
        private readonly ToolTip _tip = new ToolTip();
        private readonly Font _uiFont;
        private readonly Font _codeFont;
        private readonly Panel _findRow;
        private readonly Panel _replaceRow;
        private readonly FlowLayoutPanel _findTools;
        private readonly FlowLayoutPanel _replaceTools;
        private readonly TextBox _find;
        private readonly TextBox _replace;
        private readonly InputFrame _findFrame;
        private readonly InputFrame _replaceFrame;
        private readonly ChevronMark _toggle;
        private readonly Panel _replacePad;
        private readonly Panel _stack;
        private readonly CheckBox _matchCase;
        private readonly CheckBox _wholeWord;
        private readonly Label _status;
        private bool _updating;
        private bool _arranging;

        /// <summary>创建查找栏并绑定原生代码视图。此时栏是隐藏的。</summary>
        /// <param name="editor">共享的 SQL 代码视图。调用方持有，本栏不释放它。</param>
        /// <param name="focusEditor">关闭栏后把焦点还给代码。</param>
        public SqlEditorSearch(SqlCodeView editor, Action focusEditor)
        {
            _editor = editor ?? throw new ArgumentNullException(nameof(editor));
            _focusEditor = focusEditor ?? throw new ArgumentNullException(nameof(focusEditor));
            _uiFont = AppPresentation.CreateUiFont();
            _codeFont = AppPresentation.CreateCodeFont();

            BackColor = AppPresentation.SoftBorderColor;
            Padding = new Padding(0, 0, 0, 1);
            Visible = false;

            _find = CreateInput(AppPresentation.SqlFindPatternTip);
            _replace = CreateInput(AppPresentation.SqlReplacePatternTip);
            _findFrame = new InputFrame(_find) { AutoSize = false, Dock = DockStyle.None };
            _replaceFrame = new InputFrame(_replace) { AutoSize = false, Dock = DockStyle.None };
            _toggle = CreateChevron();
            _replacePad = new Panel
            {
                Width = _toggle.Width,
                Height = _toggle.Height,
                BackColor = SystemColors.Control,
                Margin = Padding.Empty
            };
            _find.KeyDown += InputKeyDown;
            _replace.KeyDown += InputKeyDown;
            _find.TextChanged += (sender, args) => RefreshHits();

            _matchCase = CreateCheck(AppPresentation.SqlFindMatchCaseAction, AppPresentation.SqlFindMatchCaseTip);
            _wholeWord = CreateCheck(AppPresentation.SqlFindWholeWordAction, AppPresentation.SqlFindWholeWordTip);
            _matchCase.CheckedChanged += (sender, args) => RefreshHits();
            _wholeWord.CheckedChanged += (sender, args) => RefreshHits();
            _status = new Label
            {
                AutoSize = true,
                Font = _uiFont,
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(8, 6, 4, 0),
                TextAlign = ContentAlignment.MiddleLeft
            };

            _findTools = CreateTools();
            _findTools.Controls.Add(CreateButton(AppPresentation.SqlFindPreviousAction, AppPresentation.SqlFindPreviousTip, (sender, args) => StepTo(false)));
            _findTools.Controls.Add(CreateButton(AppPresentation.SqlFindNextAction, AppPresentation.SqlFindNextTip, (sender, args) => StepTo(true)));
            _findTools.Controls.Add(_matchCase);
            _findTools.Controls.Add(_wholeWord);
            _findTools.Controls.Add(_status);
            _findTools.Controls.Add(CreateButton(AppPresentation.SqlFindCloseAction, AppPresentation.SqlFindCloseTip, (sender, args) => CloseBar()));
            _findRow = CreateRow(_findFrame, _findTools, _toggle);

            _replaceTools = CreateTools();
            _replaceTools.Controls.Add(CreateButton(AppPresentation.SqlReplaceAction, AppPresentation.SqlReplaceOneTip, (sender, args) => ReplaceOne()));
            _replaceTools.Controls.Add(CreateButton(AppPresentation.SqlReplaceAllAction, AppPresentation.SqlReplaceAllTip, (sender, args) => ReplaceAll()));
            _replaceRow = CreateRow(_replaceFrame, _replaceTools, _replacePad);
            _replaceRow.Visible = false;
            SyncChevron();

            _stack = new Panel { BackColor = SystemColors.Control, Margin = Padding.Empty };
            _stack.Controls.Add(_replaceRow);
            _stack.Controls.Add(_findRow);
            Controls.Add(_stack);
            Height = _findRow.Height + Padding.Vertical;
            ArrangeRows();
        }

        /// <summary>打开查找栏。栏关着时，单行选区作为查找文字；多行或没有选区时保留上次的文字。</summary>
        /// <param name="replace">为 true 时展开替换行。栏已经打开时，为 false 不把替换行收起。</param>
        /// <param name="seed">栏关着时填入查找框的文字。为空，或栏已经打开时，不覆盖。</param>
        /// <remarks>展开替换且查找框已有文字时，焦点放在替换框，否则仍在查找框。</remarks>
        public void Open(bool replace, string seed)
        {
            bool already = Visible;
            if (!already && seed != null) _find.Text = seed;
            if (!already) _replaceRow.Visible = replace;
            else if (replace) _replaceRow.Visible = true;
            Visible = true;
            SyncChevron();
            ArrangeRows();
            RefreshHits();
            TextBox target = replace && _find.Text.Length > 0 ? _replace : _find;
            target.Focus();
            target.SelectAll();
        }

        /// <summary>跳到下一处或上一处。栏关着时用上次的查找文字重新打开。</summary>
        /// <param name="forward">为 true 时向后，为 false 时向前。</param>
        /// <remarks>没有查找文字时只打开栏并聚焦查找框，不改文档。焦点留在代码里，除非查找文字是空的。</remarks>
        public void FindAgain(bool forward)
        {
            bool wasClosed = !Visible;
            if (wasClosed)
            {
                Visible = true;
                SyncChevron();
                ArrangeRows();
            }

            if (string.IsNullOrEmpty(_find.Text))
            {
                ArrangeRows();
                _find.Focus();
                _find.SelectAll();
                return;
            }

            StepTo(forward);
            if (wasClosed) _focusEditor();
        }

        /// <summary>文档改动后重算命中，不移动光标。栏关着或正在替换时什么也不做。</summary>
        public void NoteDocumentChanged()
        {
            if (_updating || !Visible) return;
            RefreshHits();
        }

        /// <summary>页签切换导致共享编辑器更换绑定文档时，按需刷新或清除命中标记。</summary>
        public void OnDocumentSwitched()
        {
            if (!Visible)
            {
                _hits.Clear();
                _editor.SetSearchHits(null);
                return;
            }

            RefreshHits();
        }

        /// <summary>关掉栏、清掉高亮，并把焦点还给代码。查找文字留着。</summary>
        public void CloseBar()
        {
            if (!Visible) return;
            Visible = false;
            _hits.Clear();
            _editor.SetSearchHits(null);
            _focusEditor();
        }

        /// <summary>释放字体和提示资源。编辑器由调用方释放。</summary>
        /// <param name="disposing">是否释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _tip.Dispose();
                _uiFont.Dispose();
                _codeFont.Dispose();
            }
        }

        /// <summary>Esc 关闭。F3 在栏里跳到下一处，不冒泡到代码区再跳一次。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                CloseBar();
                return true;
            }

            if (keyData == Keys.F3)
            {
                StepTo(true);
                return true;
            }

            if (keyData == (Keys.Shift | Keys.F3))
            {
                StepTo(false);
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>查找框和替换框里 Enter 跳下一处，Shift+Enter 跳上一处。</summary>
        private void InputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            StepTo(!e.Shift);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        /// <summary>按当前选项重算全部普通文本命中。没有查找文字时清掉高亮。</summary>
        private void RefreshHits()
        {
            _hits.Clear();
            string pattern = _find.Text ?? string.Empty;
            if (pattern.Length == 0)
            {
                _editor.SetSearchHits(null);
                SetStatus(string.Empty);
                return;
            }

            string text = _editor.Document.Text ?? string.Empty;
            StringComparison comparison = _matchCase.Checked ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            bool wholeWord = _wholeWord.Checked;
            int searchStart = 0;

            while (searchStart <= text.Length - pattern.Length)
            {
                int found = text.IndexOf(pattern, searchStart, comparison);
                if (found < 0) break;

                if (!wholeWord || IsWholeWordMatch(text, found, pattern.Length))
                    _hits.Add(new SqlSearchHitRange(found, pattern.Length));

                searchStart = found + Math.Max(1, pattern.Length);
            }

            _editor.SetSearchHits(_hits);
            SetStatus(_hits.Count == 0
                ? AppPresentation.SqlFindNone
                : string.Format(AppPresentation.SqlFindCount, _hits.Count));
        }

        private static bool IsWholeWordMatch(string text, int start, int length)
        {
            if (start > 0 && IsWordBoundaryChar(text[start - 1]) && IsWordBoundaryChar(text[start]))
                return false;
            int end = start + length;
            if (end < text.Length && IsWordBoundaryChar(text[end - 1]) && IsWordBoundaryChar(text[end]))
                return false;
            return true;
        }

        private static bool IsWordBoundaryChar(char value)
        {
            return value == '_' || value == '$' || char.IsLetterOrDigit(value);
        }

        /// <summary>选中下一处或上一处。到头后绕回，并在状态里说明。</summary>
        private void StepTo(bool forward)
        {
            RefreshHits();
            if (_hits.Count == 0) return;
            bool wrapped;
            int index = Pick(forward, out wrapped);
            SelectHit(_hits[index]);
            SetStatus(PositionText(index, wrapped, forward));
        }

        /// <summary>替换当前命中或全部命中完成时触发，供宿主展示非阻塞顶部轻提示。</summary>
        internal event EventHandler<string> ActionNoticeRequested;

        /// <summary>替换当前命中并选中下一处。选区不是命中时只跳到下一处，不改文档。</summary>
        private void ReplaceOne()
        {
            if (string.IsNullOrEmpty(_find.Text)) return;
            RefreshHits();
            int current = IndexOfSelection();
            if (current < 0)
            {
                if (_hits.Count > 0) StepTo(true);
                return;
            }

            SqlSearchHitRange hit = _hits[current];
            string replacement = _replace.Text ?? string.Empty;
            int after = hit.Start + replacement.Length;
            _updating = true;
            try
            {
                _editor.Document.Replace(hit.Start, hit.Length, replacement);
            }
            finally
            {
                _updating = false;
            }

            ActionNoticeRequested?.Invoke(this, "已替换 1 处");
            RefreshHits();
            if (_hits.Count == 0) return;
            int next = 0;
            bool wrapped = true;
            for (int index = 0; index < _hits.Count; index++)
            {
                if (_hits[index].Start >= after)
                {
                    next = index;
                    wrapped = false;
                    break;
                }
            }

            SelectHit(_hits[next]);
            SetStatus(PositionText(next, wrapped, true));
        }

        /// <summary>从后往前替换全部命中，合成一次撤销。</summary>
        private void ReplaceAll()
        {
            if (string.IsNullOrEmpty(_find.Text)) return;
            RefreshHits();
            if (_hits.Count == 0) return;
            string replacement = _replace.Text ?? string.Empty;
            int count = _hits.Count;
            int[] starts = new int[count];
            int[] lengths = new int[count];
            for (int index = 0; index < count; index++)
            {
                starts[index] = _hits[index].Start;
                lengths[index] = _hits[index].Length;
            }

            _updating = true;
            using (_editor.Document.BeginUndoGroup())
            {
                try
                {
                    for (int index = count - 1; index >= 0; index--)
                        _editor.Document.Replace(starts[index], lengths[index], replacement);
                }
                finally
                {
                    _updating = false;
                }
            }

            RefreshHits();
            string message = string.Format(AppPresentation.SqlFindReplaced, count);
            SetStatus(message);
            ActionNoticeRequested?.Invoke(this, message);
        }

        /// <summary>从当前选区或光标挑下一处。</summary>
        private int Pick(bool forward, out bool wrapped)
        {
            wrapped = false;
            int current = IndexOfSelection();
            if (current >= 0)
            {
                int step = forward ? current + 1 : current - 1;
                if (step >= 0 && step < _hits.Count) return step;
                wrapped = true;
                return forward ? 0 : _hits.Count - 1;
            }

            int origin = _editor.SelectionLength > 0 ? _editor.SelectionStart : _editor.CaretOffset;
            if (forward)
            {
                for (int index = 0; index < _hits.Count; index++)
                {
                    if (_hits[index].Start >= origin) return index;
                }

                wrapped = true;
                return 0;
            }

            int end = _editor.SelectionLength > 0 ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset;
            for (int index = _hits.Count - 1; index >= 0; index--)
            {
                if (_hits[index].End <= end) return index;
            }

            wrapped = true;
            return _hits.Count - 1;
        }

        /// <summary>当前选区是否正好盖住某一处命中。</summary>
        private int IndexOfSelection()
        {
            if (_editor.SelectionLength <= 0) return -1;
            int start = _editor.SelectionStart;
            int length = _editor.SelectionLength;
            for (int index = 0; index < _hits.Count; index++)
            {
                if (_hits[index].Start == start && _hits[index].Length == length) return index;
            }

            return -1;
        }

        /// <summary>展开包住命中的折叠，并选中这段文字。</summary>
        private void SelectHit(SqlSearchHitRange hit)
        {
            if (hit.Length <= 0) return;
            _editor.Select(hit.Start, hit.Length);
        }

        private string PositionText(int index, bool wrapped, bool forward)
        {
            int number = index + 1;
            int count = _hits.Count;
            if (wrapped)
            {
                string note = forward ? AppPresentation.SqlFindWrappedFromStart : AppPresentation.SqlFindWrappedFromEnd;
                return string.Format(AppPresentation.SqlFindPositionNote, number, count, note);
            }

            return string.Format(AppPresentation.SqlFindPosition, number, count);
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            ArrangeRows();
        }

        private void ArrangeRows()
        {
            if (_arranging || _findRow == null || _replaceRow == null || _stack == null) return;
            _arranging = true;
            try
            {
                ArrangeInputRow(_findRow, _findFrame, _findTools, _toggle);
                if (_replaceRow.Visible) ArrangeInputRow(_replaceRow, _replaceFrame, _replaceTools, _replacePad);
                int content = _findRow.Height + (_replaceRow.Visible ? _replaceRow.Height : 0);
                Rectangle bounds = new Rectangle(Padding.Left, Padding.Top,
                    Math.Max(0, ClientSize.Width - Padding.Horizontal), content);
                if (_stack.Bounds != bounds) _stack.Bounds = bounds;
                int height = content + Padding.Vertical;
                if (Height != height) Height = height;
            }
            finally { _arranging = false; }
        }

        private void SetStatus(string text)
        {
            _status.Text = text ?? string.Empty;
            ArrangeInputRow(_findRow, _findFrame, _findTools, _toggle);
        }

        private static void ArrangeInputRow(Panel row, InputFrame input, FlowLayoutPanel tools, Control leading)
        {
            if (row == null || row.IsDisposed || input == null || tools == null) return;
            int width = tools.GetPreferredSize(Size.Empty).Width;
            int inputHeight = input.GetPreferredSize(Size.Empty).Height;
            int toolHeight = 0;
            foreach (Control tool in tools.Controls)
                toolHeight = Math.Max(toolHeight, tool.GetPreferredSize(Size.Empty).Height + tool.Margin.Vertical);
            int height = Math.Max(AppForm.ScaleLogical(row, 34), Math.Max(inputHeight, toolHeight) + row.Padding.Vertical);
            if (row.Height != height) row.Height = height;
            Rectangle area = row.ClientRectangle;
            int left = area.X + row.Padding.Left;
            int top = area.Y + row.Padding.Top;
            int innerWidth = Math.Max(0, area.Width - row.Padding.Horizontal);
            int innerHeight = Math.Max(0, area.Height - row.Padding.Vertical);
            tools.SetBounds(left + Math.Max(0, innerWidth - width), top, width, innerHeight);
            int lead = leading == null ? 0 : leading.Width;
            if (leading != null)
            {
                int leadTop = top + Math.Max(0, (innerHeight - inputHeight) / 2);
                leading.SetBounds(left, leadTop, leading.Width, inputHeight);
            }

            int boxWidth = Math.Max(0, innerWidth - width - 4 - lead);
            int boxTop = top + Math.Max(0, (innerHeight - inputHeight) / 2);
            input.SetBounds(left + lead, boxTop, boxWidth, inputHeight);
        }

        private Panel CreateRow(InputFrame input, FlowLayoutPanel tools, Control leading)
        {
            Panel row = new Panel
            {
                Dock = DockStyle.Top,
                Height = 34,
                Padding = new Padding(4, 4, 4, 2),
                BackColor = SystemColors.Control
            };
            row.Controls.Add(tools);
            row.Controls.Add(input);
            if (leading != null) row.Controls.Add(leading);
            row.Resize += (sender, args) => ArrangeInputRow(row, input, tools, leading);
            input.FontChanged += (sender, args) => ArrangeRows();
            foreach (Control tool in tools.Controls)
                tool.FontChanged += (sender, args) => ArrangeRows();
            return row;
        }

        private FlowLayoutPanel CreateTools()
        {
            return new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = SystemColors.Control
            };
        }

        private ChevronMark CreateChevron()
        {
            ChevronMark mark = new ChevronMark(_find.PreferredHeight);
            mark.Click += (sender, args) => ToggleReplaceRow();
            _tip.SetToolTip(mark, AppPresentation.SqlFindExpandReplaceTip);
            return mark;
        }

        private void ToggleReplaceRow()
        {
            _replaceRow.Visible = !_replaceRow.Visible;
            SyncChevron();
            ArrangeRows();
            if (_replaceRow.Visible)
            {
                _replace.Focus();
                _replace.SelectAll();
                return;
            }

            _find.Focus();
            _find.SelectAll();
        }

        private void SyncChevron()
        {
            bool open = _replaceRow.Visible;
            _toggle.Expanded = open;
            _tip.SetToolTip(_toggle, open ? AppPresentation.SqlFindCollapseReplaceTip : AppPresentation.SqlFindExpandReplaceTip);
        }

        private TextBox CreateInput(string tip)
        {
            TextBox box = new TextBox
            {
                Font = _codeFont
            };
            _tip.SetToolTip(box, tip);
            return box;
        }

        private Button CreateButton(string text, string tip, EventHandler click)
        {
            Button button = new ActionButton(text, false)
            {
                Compact = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Font = _uiFont,
                Margin = new Padding(2, 1, 2, 1)
            };
            button.Click += click;
            _tip.SetToolTip(button, tip);
            return button;
        }

        private CheckBox CreateCheck(string text, string tip)
        {
            CheckBox box = new CheckBox
            {
                Text = text,
                AutoSize = true,
                UseVisualStyleBackColor = true,
                Font = _uiFont,
                Margin = new Padding(6, 5, 2, 0)
            };
            _tip.SetToolTip(box, tip);
            return box;
        }

        /// <summary>查找框左侧的细线折角。收起朝右，展开朝下。</summary>
        private sealed class ChevronMark : Control
        {
            private const float Half = 3.5f;
            private bool _expanded;
            private bool _hover;

            public ChevronMark(int height)
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,
                    true);
                TabStop = false;
                Cursor = Cursors.Hand;
                BackColor = SystemColors.Control;
                Width = 18;
                Height = height;
                Margin = Padding.Empty;
            }

            public bool Expanded
            {
                get { return _expanded; }
                set
                {
                    if (_expanded == value) return;
                    _expanded = value;
                    Invalidate();
                }
            }

            protected override void OnMouseEnter(EventArgs e)
            {
                _hover = true;
                Invalidate();
                base.OnMouseEnter(e);
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                _hover = false;
                Invalidate();
                base.OnMouseLeave(e);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (e == null) return;
                Graphics graphics = e.Graphics;
                graphics.Clear(BackColor);
                if (_hover)
                {
                    using (SolidBrush plate = new SolidBrush(AppPresentation.WorkspaceAccentColor))
                        graphics.FillRectangle(plate, ClientRectangle);
                }

                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color color = _hover ? AppPresentation.LinkColor : SystemColors.GrayText;
                using (Pen pen = new Pen(color, 1f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    graphics.DrawLines(pen, Points());
                }
            }

            private PointF[] Points()
            {
                float cx = ClientSize.Width / 2f;
                float cy = ClientSize.Height / 2f;
                if (_expanded)
                {
                    return new[]
                    {
                        new PointF(cx - Half, cy - 1.5f),
                        new PointF(cx, cy + 2f),
                        new PointF(cx + Half, cy - 1.5f)
                    };
                }

                return new[]
                {
                    new PointF(cx - 1.5f, cy - Half),
                    new PointF(cx + 2f, cy),
                    new PointF(cx - 1.5f, cy + Half)
                };
            }
        }
    }
}
