using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>封装支持格式化、行注释、折叠、查找替换和按语句执行的纯原生 SQL 编辑器容器。</summary>
    /// <remarks>
    /// 内部以纯 WinForms 虚拟化画布 <see cref="SqlCodeView"/> 实现，不依赖 WPF 或 ElementHost。
    /// 支持单编辑器多文档模型：全查询窗仅持有一份本控件与一份查找栏，通过 <see cref="BindDocument"/> 毫秒级切换页签文档。
    /// 控件不直接连接数据库。调用方负责响应 <see cref="ExecuteSelectionRequested"/> 并执行只读校验及查询。
    /// </remarks>
    public sealed class SqlEditorControl : UserControl
    {
        private readonly ISqlFormattingService _formattingService;
        private readonly SqlCodeView _editor;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _copyItem;
        private readonly ToolStripMenuItem _pasteItem;
        private readonly ToolStripMenuItem _executeItem;
        private readonly ToolStripMenuItem _rowCountItem;
        private readonly ToolStripMenuItem _formatItem;
        private readonly ToolStripMenuItem _formatCompactItem;
        private readonly ToolStripMenuItem _commentItem;
        private readonly ToolStripMenuItem _findItem;
        private readonly ToolStripMenuItem _replaceItem;
        private readonly SqlEditorSearch _search;
        private readonly SqlCompletionPopup _completion;

        private Func<string, int, IReadOnlyList<SqlCompletionCandidate>> _suggest;
        private Func<string, int, SqlCompletionHint> _describe;
        private bool _completionForced;
        private string _completionDotPrefix = string.Empty;
        private bool _suspendCompletion;

        /// <summary>创建纯原生 SQL 编辑器控件。</summary>
        /// <param name="formattingService">共享的 SQL 格式化服务。只用于排版，不负责上色。</param>
        public SqlEditorControl(ISqlFormattingService formattingService)
        {
            _formattingService = formattingService ?? throw new ArgumentNullException(nameof(formattingService));

            _editor = new SqlCodeView { Dock = DockStyle.Fill };
            Panel border = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = AppPresentation.SoftBorderColor,
                Padding = new Padding(1)
            };
            border.Controls.Add(_editor);
            Controls.Add(border);

            _executeItem = new ToolStripMenuItem("执行");
            _rowCountItem = new ToolStripMenuItem(AppPresentation.RowCountSqlAction) { ShortcutKeyDisplayString = "Ctrl+Shift+R" };
            _copyItem = new ToolStripMenuItem("复制");
            _pasteItem = new ToolStripMenuItem("粘贴") { ShortcutKeyDisplayString = "Ctrl+V" };
            _findItem = new ToolStripMenuItem(AppPresentation.SqlFindAction) { ShortcutKeyDisplayString = "Ctrl+F" };
            _replaceItem = new ToolStripMenuItem(AppPresentation.SqlReplaceAction) { ShortcutKeyDisplayString = "Ctrl+H" };
            _formatItem = new ToolStripMenuItem(AppPresentation.FormatSqlAction);
            _formatCompactItem = new ToolStripMenuItem(AppPresentation.FormatSqlCompactMenuAction);
            _commentItem = new ToolStripMenuItem(AppPresentation.SqlCommentAction);
            _menu = new ContextMenuStrip { ShowImageMargin = false };
            _menu.Items.Add(_executeItem);
            _menu.Items.Add(_rowCountItem);
            _menu.Items.Add(_copyItem);
            _menu.Items.Add(_pasteItem);
            _menu.Items.Add(_findItem);
            _menu.Items.Add(_replaceItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_formatItem);
            _menu.Items.Add(_formatCompactItem);
            _menu.Items.Add(_commentItem);
            _menu.Opening += (sender, args) => UpdateMenuState();

            _completion = new SqlCompletionPopup(
                AcceptCompletionCandidates,
                () =>
                {
                    if (!_editor.IsDisposed)
                        _editor.Focus();
                });
            _completion.IncludeColumnCommentsChanged += OnIncludeCompletionCommentsChanged;

            _editor.DocumentTextChanged += EditorTextChanged;
            _editor.DocumentSegmentChanged += EditorDocumentChanged;
            _editor.TextEntered += EditorTextEntered;
            _editor.PreviewEditorKeyDown += EditorPreviewKeyDown;
            _editor.RightMousePressed += EditorRightMousePressed;
            _editor.SelectionChanged += EditorSelectionChanged;
            _editor.CaretPositionChanged += EditorCaretMoved;
            _editor.ImeCompositionChanged += EditorImeCompositionChanged;
            _editor.LostFocus += EditorLostFocus;

            _copyItem.Click += (sender, args) => _editor.Copy();
            _pasteItem.Click += (sender, args) => _editor.Paste();
            _executeItem.Click += (sender, args) => ExecuteSelectionRequested?.Invoke(this, EventArgs.Empty);
            _rowCountItem.Click += (sender, args) => RowCountRequested?.Invoke(this, EventArgs.Empty);
            _formatItem.Click += (sender, args) => FormatSelectionOrAll(false);
            _formatCompactItem.Click += (sender, args) => FormatSelectionOrAll(true);
            _commentItem.Click += (sender, args) => ToggleLineComments();
            _findItem.Click += (sender, args) => ShowFind(false);
            _replaceItem.Click += (sender, args) => ShowFind(true);

            _search = new SqlEditorSearch(_editor, FocusEditor) { Dock = DockStyle.Top };
            _search.ActionNoticeRequested += (sender, message) => ActionNoticeRequested?.Invoke(this, message);
            border.Controls.Add(_search);
        }

        /// <summary>用户从右键菜单要求执行。有选区时执行选区，否则执行光标所在语句。</summary>
        public event EventHandler ExecuteSelectionRequested;

        /// <summary>用户从右键菜单要求针对选区或光标所在语句生成行数统计 SQL。</summary>
        public event EventHandler RowCountRequested;

        /// <summary>选区或光标变化时触发，供按钮和菜单同步当前执行范围及文字。</summary>
        public event EventHandler ExecutionContextChanged;

        /// <summary>用户在补全弹窗底部切换「附带注释」开关时触发。</summary>
        internal event EventHandler IncludeCompletionCommentsChanged;

        /// <summary>编辑器内命令产生需要在底栏展示的状态提示时触发。</summary>
        public event EventHandler<string> StatusMessageRequested;

        /// <summary>格式化、注释切换或查找替换完成后触发，供宿主展示非阻塞顶部轻提示。</summary>
        public event EventHandler<string> ActionNoticeRequested;

        /// <summary>获取或设置补全插入字段时是否附带行尾注释。</summary>
        internal bool IncludeCompletionComments
        {
            get => _completion.IncludeColumnComments;
            set => _completion.IncludeColumnComments = value;
        }

        /// <summary>编辑器文本变化时触发，供页签刷新未保存标记。</summary>
        public event EventHandler SqlTextChanged;

        /// <summary>获取或设置编辑器中的 SQL 文本。</summary>
        /// <remarks>读取时把内部换行符收成回车换行。写入时由文档模型规范化换行为 LF。</remarks>
        public string SqlText
        {
            get => ToExternalNewlines(_editor.Document.Text);
            set
            {
                _suspendCompletion = true;
                try
                {
                    _editor.Document.Text = value ?? string.Empty;
                }
                finally
                {
                    _suspendCompletion = false;
                }
            }
        }

        /// <summary>获取当前是否有选区。空白选区也算，用来切换执行与格式化文案。</summary>
        public bool HasTextSelection => _editor.SelectionLength > 0;

        /// <summary>获取当前是否存在包含非空白字符的选区。</summary>
        public bool HasNonBlankSelection => _editor.SelectionLength > 0 && !string.IsNullOrWhiteSpace(_editor.SelectedText);

        /// <summary>执行命令的当前文字。有选区时是「执行已选择的」。</summary>
        public string ExecuteCommandText => HasTextSelection ? "执行已选择的" : "执行";

        /// <summary>获取当前内部绑定的活动文档模型。</summary>
        internal SqlEditorDocument ActiveDocument => _editor.Document;

        /// <summary>毫秒级切换当前共享编辑器所绑定的文档模型（不重建控件句柄）。</summary>
        /// <param name="document">目标页签文档。</param>
        /// <param name="readOnly">是否为只读结构页。</param>
        internal void BindDocument(SqlEditorDocument document, bool readOnly)
        {
            CloseCompletion();
            _suspendCompletion = true;
            try
            {
                _editor.BindDocument(document, readOnly);
                _search.OnDocumentSwitched();
            }
            finally
            {
                _suspendCompletion = false;
            }
        }

        /// <summary>设置补全候选项及读取状态的来源。候选来源为空时不弹出补全。</summary>
        /// <param name="suggest">按文档和光标返回候选项，可在后台启动目录读取。</param>
        /// <param name="describe">按文档和光标返回读取状态，只观察内存。</param>
        internal void SetCompletionSource(
            Func<string, int, IReadOnlyList<SqlCompletionCandidate>> suggest,
            Func<string, int, SqlCompletionHint> describe)
        {
            _suggest = suggest;
            _describe = describe;
        }

        /// <summary>目录换新后，若补全窗还开着，按当前光标重新填列表。</summary>
        internal void RefreshOpenCompletion()
        {
            if (!_completion.Visible) return;
            ShowCompletion(_completionForced);
        }

        /// <summary>目录读取状态变化后更新开着的补全窗；有候选时只换提示行，保留选中和勾选。</summary>
        internal void RefreshCompletionHint()
        {
            if (!_completion.Visible) return;
            if (!_completion.HasCandidates)
            {
                // 读取完成的通知先于候选刷新到达，直接关窗会丢掉刚读到的候选。
                ShowCompletion(_completionForced);
                return;
            }

            SqlEditorDocument doc = _editor.Document;
            _completion.SetHint(_describe == null ? null : _describe(doc.Text, doc.CaretOffset).Text);
        }

        /// <summary>清空 SQL 并将输入焦点移入编辑器。</summary>
        public void ClearAndFocus()
        {
            _editor.Document.Text = string.Empty;
            FocusEditor();
        }

        /// <summary>以单步可撤销编辑替换当前文档全文（可按 Ctrl+Z 撤销），并清除旧执行标记。</summary>
        /// <param name="sql">要写入的新 SQL 文本，允许为空。</param>
        /// <remarks>仅在 UI 线程调用。只读文档（例如表结构页签）直接忽略。</remarks>
        public void ReplaceSql(string sql)
        {
            if (_editor.IsReadOnly) return;
            CloseCompletion();
            SqlEditorDocument doc = _editor.Document;
            _suspendCompletion = true;
            try
            {
                doc.ClearExecuted();
                doc.Replace(0, doc.TextLength, ToDocumentNewlines(sql));
                _editor.Select(0, 0);
                doc.VerticalScrollPixels = 0;
                _editor.Invalidate();
            }
            finally
            {
                _suspendCompletion = false;
            }
        }

        /// <summary>打开查找栏。栏关着时，单行选区填入查找文字；多行选区保留上次的文字。</summary>
        public void ShowFind(bool replace)
        {
            CloseCompletion();
            _search.Open(replace, SingleLineSeed());
        }

        /// <summary>将输入焦点移入内部代码画布。</summary>
        public void FocusEditor()
        {
            _editor.Focus();
        }

        /// <summary>取出这次要执行的 SQL。有选区时用选区，否则用光标所在、按分号切开的那一条。</summary>
        public bool TryGetExecutionSlice(out string sql, out int start, out int length)
        {
            return TryGetExecutionSlice(_editor.Document, out sql, out start, out length);
        }

        /// <summary>从指定纯内存文档取出这次要执行的 SQL（不要求文档当前正挂载到编辑器视图）。</summary>
        internal static bool TryGetExecutionSlice(SqlEditorDocument document, out string sql, out int start, out int length)
        {
            if (document == null)
            {
                sql = string.Empty;
                start = 0;
                length = 0;
                return false;
            }

            string text = document.Text ?? string.Empty;
            if (document.SelectionLength > 0)
            {
                start = document.SelectionStart;
                length = document.SelectionLength;
            }
            else
            {
                SqlStatementBounds.Find(text, document.CaretOffset, out start, out int end);
                length = end > start ? end - start : 0;
            }

            if (start < 0) start = 0;
            if (start + length > text.Length) length = Math.Max(0, text.Length - start);
            if (SqlStatementBounds.IsBlank(text, start, start + length))
            {
                sql = string.Empty;
                start = 0;
                length = 0;
                return false;
            }

            sql = ToExternalNewlines(document.GetText(start, length));
            return true;
        }

        /// <summary>标出刚送去执行的那段。成功、失败或取消都留着，直到下次执行或这段文字被改掉。</summary>
        public void MarkExecuted(int start, int length)
        {
            _editor.Document.MarkExecuted(start, length);
            _editor.InvalidateGutter();
        }

        /// <summary>清掉执行竖条。没有标记时什么也不做。</summary>
        public void ClearExecuted()
        {
            if (_editor.Document.ExecutedLength <= 0) return;
            _editor.Document.ClearExecuted();
            _editor.InvalidateGutter();
        }

        /// <summary>无选区时格式化全部 SQL（默认一行一个字段）；有选区时按顶层逗号展开为多行。</summary>
        public void FormatSql()
        {
            FormatSql(false);
        }

        /// <summary>无选区时按所选松紧格式化全部 SQL；有选区时执行展开（<paramref name="compact"/> 为 false）或折叠为1行（true）。</summary>
        public void FormatSql(bool compact)
        {
            FormatSelectionOrAll(compact);
        }

        /// <summary>对当前行或所选行执行注释/取消注释切换。</summary>
        public void ToggleComment()
        {
            ToggleLineComments();
        }

        /// <summary>把编辑器内部的换行符收成对外的回车换行。</summary>
        internal static string ToExternalNewlines(string value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            return ToDocumentNewlines(value).Replace("\n", "\r\n");
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _editor.DocumentTextChanged -= EditorTextChanged;
                _editor.DocumentSegmentChanged -= EditorDocumentChanged;
                _editor.TextEntered -= EditorTextEntered;
                _editor.PreviewEditorKeyDown -= EditorPreviewKeyDown;
                _editor.RightMousePressed -= EditorRightMousePressed;
                _editor.SelectionChanged -= EditorSelectionChanged;
                _editor.CaretPositionChanged -= EditorCaretMoved;
                _editor.ImeCompositionChanged -= EditorImeCompositionChanged;
                _editor.LostFocus -= EditorLostFocus;
                CloseCompletion();
                _completion.IncludeColumnCommentsChanged -= OnIncludeCompletionCommentsChanged;
                _completion.Dispose();
                _menu.Dispose();
                _search.Dispose();
                _editor.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>焦点在这份编辑器里时接住查找快捷键，避免和查询菜单各打开一次。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.F))
            {
                ShowFind(false);
                return true;
            }

            if (keyData == (Keys.Control | Keys.H))
            {
                ShowFind(true);
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void EditorTextChanged(object sender, EventArgs e)
        {
            SqlTextChanged?.Invoke(this, EventArgs.Empty);
        }

        private void EditorImeCompositionChanged(object sender, EventArgs e)
        {
            if (_editor.IsImeComposing)
                CloseCompletion();
        }

        private void EditorLostFocus(object sender, EventArgs e)
        {
            if (!_completion.Visible) return;
            if (_completion.ContainsFocus) return;
            CloseCompletion();
        }

        private void EditorTextEntered(object sender, SqlTextEnteredEventArgs e)
        {
            if (_suspendCompletion || _editor.IsImeComposing || string.IsNullOrEmpty(e.Text)) return;
            char last = e.Text[e.Text.Length - 1];
            if (last == '.' || IsCompletionChar(last))
                ShowCompletion(false);
            else
                CloseCompletion();
        }

        private void EditorDocumentChanged(object sender, SqlDocumentChangeEventArgs e)
        {
            _editor.InvalidateGutter();
            _search?.NoteDocumentChanged();
            if (_suspendCompletion || !_completion.Visible) return;
            if (e.RemovalLength > 0 && e.InsertionLength == 0)
                ShowCompletion(false);
        }

        private void EditorSelectionChanged(object sender, EventArgs e)
        {
            ExecutionContextChanged?.Invoke(this, EventArgs.Empty);
        }

        private void EditorCaretMoved(object sender, EventArgs e)
        {
            ExecutionContextChanged?.Invoke(this, EventArgs.Empty);
            if (_completion.Visible)
            {
                int caret = _editor.CaretOffset;
                if (caret < _completion.StartOffset || caret > _completion.EndOffset + 1)
                    CloseCompletion();
            }

            SqlEditorDocument doc = _editor.Document;
            if (doc.ExecutedLength <= 0) return;
            int offset = doc.CaretOffset;
            if (offset < doc.ExecutedStart || offset > doc.ExecutedStart + doc.ExecutedLength)
                ClearExecuted();
        }

        private void EditorPreviewKeyDown(object sender, KeyEventArgs e)
        {
            bool control = e.Control && !e.Alt;
            bool shift = e.Shift;
            bool alt = e.Alt;

            if (control && !shift && !alt && e.KeyCode == Keys.F)
            {
                ShowFind(false);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (control && !shift && !alt && e.KeyCode == Keys.H)
            {
                ShowFind(true);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (!control && !alt && e.KeyCode == Keys.F3)
            {
                CloseCompletion();
                _search.FindAgain(!shift);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (control && !shift && (e.KeyCode == Keys.OemQuestion || e.KeyCode == Keys.Divide))
            {
                ToggleLineComments();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (control && !shift && e.KeyCode == Keys.Space)
            {
                ShowCompletion(true);
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }

            if (_editor.IsImeComposing && e.KeyCode == Keys.Enter) return;

            // 只有读取状态、没有候选时不占用导航和确认键。
            if (_completion.Visible && !_completion.HasCandidates &&
                (e.KeyCode == Keys.Down || e.KeyCode == Keys.Up || e.KeyCode == Keys.PageDown || e.KeyCode == Keys.PageUp ||
                 e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab))
                CloseCompletion();

            if (_completion.Visible)
            {
                if (e.KeyCode == Keys.Down)
                {
                    _completion.MoveSelection(1);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.Up)
                {
                    _completion.MoveSelection(-1);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.PageDown)
                {
                    _completion.MoveSelection(5);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.PageUp)
                {
                    _completion.MoveSelection(-5);
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.Escape)
                {
                    CloseCompletion();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Tab) && !control && !shift)
                {
                    if (_completion.AcceptCurrent())
                    {
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                    }
                    return;
                }
            }

            if (e.KeyCode != Keys.Tab || control) return;
            ChangeSelectionIndent(shift);
            e.Handled = true;
            e.SuppressKeyPress = true;
        }

        private void EditorRightMousePressed(object sender, MouseEventArgs e)
        {
            _menu.Show(Cursor.Position);
        }

        private void ShowCompletion(bool force)
        {
            if (_suggest == null || _suspendCompletion || _editor.IsImeComposing || _editor.IsReadOnly)
            {
                CloseCompletion();
                return;
            }

            SqlEditorDocument doc = _editor.Document;
            int caret = doc.CaretOffset;
            SqlDocumentLine line = doc.GetLineByOffset(caret);
            int depth = doc.GetLineCommentDepth(line.LineNumber);
            string text = doc.Text;
            if (SqlSyntax.IsInsideLiteralOrComment(text, line.Offset, caret, depth))
            {
                CloseCompletion();
                return;
            }

            SqlCompletionToken token = SqlCompletionMatcher.ReadToken(text, caret);
            if (!force && !token.AfterDot && token.Text.Length == 0)
            {
                CloseCompletion();
                return;
            }

            IReadOnlyList<SqlCompletionCandidate> candidates = _suggest(text, caret);
            SqlCompletionHint hint = _describe == null ? default(SqlCompletionHint) : _describe(text, caret);
            bool hintAlone = !string.IsNullOrEmpty(hint.Text) && (force || hint.Loading || (hint.Failed && token.AfterDot));
            if ((candidates == null || candidates.Count == 0) && !hintAlone)
            {
                CloseCompletion();
                return;
            }

            if (_completion.Visible && _completion.StartOffset != token.Start)
                CloseCompletion();

            _completionForced = force;
            _completionDotPrefix = ExtractDotPrefix(text, line.Offset, token);
            _completion.StartOffset = token.Start;
            _completion.EndOffset = caret;
            bool allowSelectFeatures = SqlCompletionMatcher.IsSelectProjectionContext(text, caret, SqlSyntax.Keywords);
            Point screenBottomLeft = _editor.GetCaretScreenBottomLeft();
            _completion.ShowCandidates(candidates, screenBottomLeft, _editor.LineHeight, _editor.CodeFont, FindForm(), allowSelectFeatures, hint.Text);
        }

        private void OnIncludeCompletionCommentsChanged(object sender, EventArgs e)
        {
            IncludeCompletionCommentsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void AcceptCompletionCandidates(IReadOnlyList<SqlCompletionCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0 || _editor.IsReadOnly) return;
            _suspendCompletion = true;
            try
            {
                SqlEditorDocument doc = _editor.Document;
                int start = Math.Max(0, Math.Min(_completion.StartOffset, doc.TextLength));
                int end = Math.Max(start, Math.Min(doc.CaretOffset, doc.TextLength));

                bool isSelectContext = SqlCompletionMatcher.IsSelectProjectionContext(doc.Text, end, SqlSyntax.Keywords);
                bool includeComments = isSelectContext && _completion.IncludeColumnComments;
                bool hasTrailing = HasTrailingCodeOnSameLine(doc.Text, end);
                bool allowSingle = candidates.Count == 1 && includeComments && !hasTrailing;
                string prefix = _completionDotPrefix ?? string.Empty;
                string continuationIndent = candidates.Count > 1
                    ? ComputeContinuationIndent(doc, start, prefix.Length)
                    : string.Empty;
                string insertion = BuildCompletionInsertion(
                    candidates, prefix, continuationIndent, includeComments, allowSingle, hasTrailing);

                doc.Replace(start, end - start, insertion);
                _editor.BringCaretToView();
                _editor.Focus();
            }
            finally
            {
                _suspendCompletion = false;
                _completionDotPrefix = string.Empty;
            }
        }

        /// <summary>将字段注释压平为单行文本，避免换行或制表符破坏 SQL 行尾注释边界。</summary>
        /// <param name="comment">目录提供的原始字段注释。</param>
        /// <returns>去首尾空白后的单行注释；无有效内容时返回空字符串。</returns>
        internal static string FlattenCompletionComment(string comment)
        {
            if (string.IsNullOrWhiteSpace(comment)) return string.Empty;
            return comment.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        }

        /// <summary>检查指定偏移后同一行内是否存在非空白字符，防止行尾注释吞掉后续 SQL。</summary>
        /// <param name="text">编辑器内部 LF 文档。</param>
        /// <param name="endOffset">被替换词的结束偏移。</param>
        /// <returns>同行后面存在任意非空白字符时返回 true。</returns>
        internal static bool HasTrailingCodeOnSameLine(string text, int endOffset)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int index = Math.Max(0, endOffset);
            while (index < text.Length && text[index] != '\n')
            {
                char ch = text[index];
                if (ch != '\r' && !char.IsWhiteSpace(ch))
                    return true;
                index++;
            }

            return false;
        }

        /// <summary>根据单选/多选候选列表与安全标志拼装实际写入编辑器的 SQL 文本。</summary>
        /// <param name="candidates">确认插入的候选项（单项或已按展示序排列的多项）。</param>
        /// <param name="dotPrefix">多选批量插入时延续的点号限定前缀（如 <c>t.</c>）。</param>
        /// <param name="continuationIndent">多选批量插入时后续行的缩进。</param>
        /// <param name="includeColumnComments">用户是否开启「附带注释」。</param>
        /// <param name="allowSingleInlineComment">单项插入时当前子句是否允许附带行尾注释。</param>
        /// <param name="hasTrailingCodeOnSameLine">替换位置后同行是否还有非空白代码。</param>
        /// <returns>待写入编辑器的 LF 文本。</returns>
        internal static string BuildCompletionInsertion(
            IReadOnlyList<SqlCompletionCandidate> candidates,
            string dotPrefix,
            string continuationIndent,
            bool includeColumnComments,
            bool allowSingleInlineComment,
            bool hasTrailingCodeOnSameLine)
        {
            if (candidates == null || candidates.Count == 0) return string.Empty;

            if (candidates.Count == 1)
            {
                SqlCompletionCandidate item = candidates[0];
                string text = item == null ? string.Empty : (item.InsertText ?? string.Empty);
                if (text.Length == 0) return string.Empty;
                if (includeColumnComments && allowSingleInlineComment && !hasTrailingCodeOnSameLine && item.Kind == SqlCompletionKind.Column)
                {
                    string flat = FlattenCompletionComment(item.Comment);
                    if (flat.Length > 0)
                        return text + " -- " + flat;
                }

                return text;
            }

            List<SqlCompletionCandidate> valid = new List<SqlCompletionCandidate>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                SqlCompletionCandidate item = candidates[i];
                if (item != null && !string.IsNullOrEmpty(item.InsertText))
                    valid.Add(item);
            }

            if (valid.Count == 0) return string.Empty;

            string prefix = dotPrefix ?? string.Empty;
            string indent = continuationIndent ?? string.Empty;
            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < valid.Count; i++)
            {
                if (i > 0)
                    builder.Append('\n').Append(indent).Append(prefix);

                SqlCompletionCandidate item = valid[i];
                builder.Append(item.InsertText);
                bool isLast = i == valid.Count - 1;
                if (!isLast)
                    builder.Append(',');

                if (includeColumnComments && item.Kind == SqlCompletionKind.Column && (!isLast || !hasTrailingCodeOnSameLine))
                {
                    string flat = FlattenCompletionComment(item.Comment);
                    if (flat.Length > 0)
                        builder.Append(" -- ").Append(flat);
                }
            }

            return builder.ToString();
        }

        private static string ExtractDotPrefix(string text, int lineOffset, SqlCompletionToken token)
        {
            if (!token.AfterDot || string.IsNullOrEmpty(text)) return string.Empty;
            int dotEnd = token.Start;
            if (dotEnd <= lineOffset || dotEnd > text.Length || text[dotEnd - 1] != '.')
                return string.Empty;

            int index = dotEnd - 1;
            while (index > lineOffset)
            {
                char ch = text[index - 1];
                if (ch == '.' || ch == '_' || ch == '$' || ch == '#' || ch == '[' || ch == ']' || ch == '"' || ch == '`' || char.IsLetterOrDigit(ch))
                {
                    index--;
                    continue;
                }
                break;
            }

            return text.Substring(index, dotEnd - index);
        }

        private static string ComputeContinuationIndent(SqlEditorDocument doc, int tokenStart, int dotPrefixLength)
        {
            SqlDocumentLine line = doc.GetLineByOffset(tokenStart);
            string text = doc.Text;
            int indentEnd = line.Offset;
            int lineContentEnd = Math.Min(line.EndOffset, text.Length);
            while (indentEnd < lineContentEnd && (text[indentEnd] == ' ' || text[indentEnd] == '\t'))
                indentEnd++;

            string leadingIndent = indentEnd > line.Offset ? text.Substring(line.Offset, indentEnd - line.Offset) : string.Empty;
            int effectivePrefixStart = Math.Max(line.Offset, tokenStart - dotPrefixLength);
            for (int i = indentEnd; i < effectivePrefixStart && i < text.Length; i++)
            {
                if (text[i] != ' ' && text[i] != '\t')
                    return leadingIndent + "  ";
            }

            return leadingIndent;
        }

        /// <summary>关闭已打开的补全窗；没有打开时不操作。宿主改变编辑器位置前也会调用。</summary>
        internal void CloseCompletion()
        {
            _completionDotPrefix = string.Empty;
            if (_completion != null && _completion.Visible)
                _completion.HidePopup();
        }

        private static bool IsCompletionChar(char value)
        {
            return value == '_' || char.IsLetterOrDigit(value);
        }

        private void FormatSelectionOrAll(bool compact)
        {
            if (_editor.IsReadOnly) return;
            SqlEditorDocument doc = _editor.Document;
            if (doc.SelectionLength > 0)
            {
                int start = doc.SelectionStart;
                int length = doc.SelectionLength;
                string segment = doc.SelectedText;
                if (string.IsNullOrWhiteSpace(segment))
                    return;

                if (!compact)
                {
                    string leadingIndent = GetLineLeadingIndent(doc, start);
                    string expanded = SqlSelectionTransform.ExpandByComma(segment, leadingIndent, "\n");
                    bool expandedChanged = !string.Equals(expanded, segment, StringComparison.Ordinal);
                    if (expandedChanged)
                    {
                        doc.Replace(start, length, expanded);
                        _editor.Select(start, expanded.Length);
                    }
                    ActionNoticeRequested?.Invoke(this, expandedChanged ? "已按逗号展开为多行" : "选区内容无需展开");
                    return;
                }

                SqlFoldResult folded = SqlSelectionTransform.FoldToSingleLine(segment, "\n");
                if (folded.Changed)
                {
                    doc.Replace(start, length, folded.Text);
                    _editor.Select(start, folded.Text.Length);
                }

                if (folded.SkippedLineComments)
                {
                    string notice = folded.Changed
                        ? AppPresentation.FoldSqlSkippedCommentsNotice
                        : AppPresentation.FoldSqlAllCommentsNotice;
                    StatusMessageRequested?.Invoke(this, notice);
                    ActionNoticeRequested?.Invoke(this, notice);
                }
                else
                {
                    ActionNoticeRequested?.Invoke(this, folded.Changed ? "已折叠为 1 行" : "选区已是单行");
                }
                return;
            }

            string formatted = ToDocumentNewlines(_formattingService.Format(doc.Text, compact));
            bool changed = !string.Equals(formatted, doc.Text, StringComparison.Ordinal);
            if (changed)
            {
                doc.Replace(0, doc.TextLength, formatted);
                _editor.Select(0, formatted.Length);
            }
            ActionNoticeRequested?.Invoke(
                this,
                changed
                    ? (compact ? "已格式化 SQL（紧凑型）" : "已格式化 SQL")
                    : "SQL 已是规范格式");
        }

        private static string GetLineLeadingIndent(SqlEditorDocument doc, int offset)
        {
            SqlDocumentLine line = doc.GetLineByOffset(offset);
            string text = doc.Text;
            int index = line.Offset;
            int end = Math.Min(line.EndOffset, text.Length);
            while (index < end && (text[index] == ' ' || text[index] == '\t'))
                index++;
            return index > line.Offset ? text.Substring(line.Offset, index - line.Offset) : string.Empty;
        }

        private void ToggleLineComments()
        {
            if (_editor.IsReadOnly) return;
            GetAffectedLineRange(out int start, out int end);
            string block = _editor.Document.GetText(start, end - start);
            string[] lines = SplitLinesPreservingTrailingBreak(block);
            bool uncomment = true;
            foreach (string line in lines)
            {
                if (line.Length > 0 && !line.TrimStart().StartsWith("--", StringComparison.Ordinal))
                {
                    uncomment = false;
                    break;
                }
            }

            for (int index = 0; index < lines.Length; index++)
            {
                if (lines[index].Length == 0) continue;
                int content = lines[index].Length - lines[index].TrimStart().Length;
                if (uncomment)
                {
                    if (lines[index].Substring(content).StartsWith("-- ", StringComparison.Ordinal))
                        lines[index] = lines[index].Remove(content, 3);
                    else if (lines[index].Substring(content).StartsWith("--", StringComparison.Ordinal))
                        lines[index] = lines[index].Remove(content, 2);
                }
                else
                {
                    lines[index] = lines[index].Insert(content, "-- ");
                }
            }

            ReplaceDocument(start, end - start, string.Join("\n", lines));
            ActionNoticeRequested?.Invoke(this, uncomment ? "已取消注释" : "已注释代码");
        }

        private void ChangeSelectionIndent(bool outdent)
        {
            if (_editor.IsReadOnly) return;
            GetAffectedLineRange(out int start, out int end);
            int blockLength = Math.Max(0, end - start);
            string block = _editor.Document.GetText(start, blockLength);
            string[] lines = SplitLinesPreservingTrailingBreak(block);
            for (int index = 0; index < lines.Length; index++)
            {
                if (lines[index].Length == 0) continue;

                if (outdent)
                {
                    if (lines[index].StartsWith("\t", StringComparison.Ordinal)) lines[index] = lines[index].Substring(1);
                    else if (lines[index].StartsWith("    ", StringComparison.Ordinal)) lines[index] = lines[index].Substring(4);
                }
                else
                {
                    lines[index] = "\t" + lines[index];
                }
            }

            ReplaceDocument(start, end - start, string.Join("\n", lines));
        }

        private void ReplaceDocument(int start, int length, string value)
        {
            string replacement = ToDocumentNewlines(value);
            _editor.Document.Replace(start, length, replacement);
            _editor.Select(start, SelectionLengthWithoutTrailingBreak(replacement));
        }

        private string SingleLineSeed()
        {
            if (_editor.SelectionLength <= 0) return null;
            string selected = _editor.SelectedText ?? string.Empty;
            if (selected.IndexOf('\n') >= 0 || selected.IndexOf('\r') >= 0) return null;
            return selected;
        }

        private static string ToDocumentNewlines(string value)
        {
            if (string.IsNullOrEmpty(value)) return value ?? string.Empty;
            return value.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static int SelectionLengthWithoutTrailingBreak(string replacement)
        {
            if (string.IsNullOrEmpty(replacement)) return 0;
            int length = replacement.Length;
            if (length >= 2 && replacement[length - 2] == '\r' && replacement[length - 1] == '\n') return length - 2;
            if (replacement[length - 1] == '\n' || replacement[length - 1] == '\r') return length - 1;
            return length;
        }

        private void GetAffectedLineRange(out int start, out int end)
        {
            SqlEditorDocument document = _editor.Document;
            int textLength = document.TextLength;
            if (textLength <= 0)
            {
                start = 0;
                end = 0;
                return;
            }

            int selectionStart = document.SelectionStart;
            int selectionLength = document.SelectionLength;
            SqlDocumentLine startLine = document.GetLineByOffset(selectionStart);
            int endIndex;
            if (selectionLength <= 0)
            {
                endIndex = selectionStart;
            }
            else
            {
                int selectionEnd = selectionStart + selectionLength;
                int lastIncluded = Math.Min(selectionEnd, textLength) - 1;
                if (lastIncluded < selectionStart) lastIncluded = selectionStart;
                SqlDocumentLine endLine = document.GetLineByOffset(lastIncluded);
                if (selectionEnd == endLine.Offset && selectionEnd > selectionStart && endLine.LineNumber > startLine.LineNumber)
                    endIndex = selectionEnd - 1;
                else
                    endIndex = lastIncluded;
            }

            SqlDocumentLine lastLine = document.GetLineByOffset(Math.Min(Math.Max(endIndex, 0), textLength - 1));
            start = startLine.Offset;
            end = lastLine.Offset + lastLine.TotalLength;
        }

        private static string[] SplitLinesPreservingTrailingBreak(string block)
        {
            if (string.IsNullOrEmpty(block)) return new[] { string.Empty };
            return block.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        private void UpdateMenuState()
        {
            bool readOnly = _editor.IsReadOnly;
            _copyItem.Enabled = _editor.SelectionLength > 0;
            _pasteItem.Enabled = !readOnly && _editor.CanPaste;
            _executeItem.Text = ExecuteCommandText;
            string slice;
            int sliceStart;
            int sliceLength;
            _executeItem.Enabled = !readOnly && TryGetExecutionSlice(out slice, out sliceStart, out sliceLength);
            _rowCountItem.Enabled = _executeItem.Enabled;
            bool hasSelection = HasTextSelection;
            _formatItem.Text = hasSelection ? AppPresentation.ExpandByCommaAction : AppPresentation.FormatSqlAction;
            _formatCompactItem.Text = hasSelection ? AppPresentation.FoldToSingleLineAction : AppPresentation.FormatSqlCompactMenuAction;
            bool canFormat = !readOnly && (hasSelection ? HasNonBlankSelection : _editor.Document.TextLength > 0);
            _formatItem.Enabled = canFormat;
            _formatCompactItem.Enabled = canFormat;
            _commentItem.Enabled = !readOnly && _editor.Document.TextLength > 0;
        }
    }
}
