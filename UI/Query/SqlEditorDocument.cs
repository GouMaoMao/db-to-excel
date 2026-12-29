using System;
using System.Collections.Generic;
using System.Text;
using DB2Sheet.Services;

namespace DB2Sheet.UI.Query
{
    /// <summary>描述文档内一行的起止偏移与长度。</summary>
    internal struct SqlDocumentLine
    {
        /// <summary>创建行描述。</summary>
        public SqlDocumentLine(int lineNumber, int offset, int length, int totalLength)
        {
            LineNumber = lineNumber;
            Offset = offset;
            Length = length;
            TotalLength = totalLength;
        }

        /// <summary>1 基行号。</summary>
        public int LineNumber { get; }

        /// <summary>该行第一个字符在整份文档中的偏移。</summary>
        public int Offset { get; }

        /// <summary>不含换行符的内容长度。</summary>
        public int Length { get; }

        /// <summary>含末尾换行符的总长度。</summary>
        public int TotalLength { get; }

        /// <summary>该行内容结束偏移（不含换行符）。</summary>
        public int EndOffset => Offset + Length;
    }

    /// <summary>文档单次增删事件参数。</summary>
    internal sealed class SqlDocumentChangeEventArgs : EventArgs
    {
        /// <summary>创建文本变更描述。</summary>
        public SqlDocumentChangeEventArgs(int offset, int removalLength, int insertionLength)
        {
            Offset = offset;
            RemovalLength = removalLength;
            InsertionLength = insertionLength;
        }

        /// <summary>变更起始偏移。</summary>
        public int Offset { get; }

        /// <summary>删除字符数。</summary>
        public int RemovalLength { get; }

        /// <summary>插入字符数。</summary>
        public int InsertionLength { get; }
    }

    /// <summary>文档内的可折叠区间与展开状态。</summary>
    internal sealed class SqlFoldSection
    {
        /// <summary>创建折叠区间。</summary>
        public SqlFoldSection(int startOffset, int endOffset, int startLine, int endLine, bool isFolded)
        {
            StartOffset = startOffset;
            EndOffset = endOffset;
            StartLine = startLine;
            EndLine = endLine;
            IsFolded = isFolded;
        }

        /// <summary>开启记号偏移。</summary>
        public int StartOffset { get; }

        /// <summary>关闭记号之后偏移。</summary>
        public int EndOffset { get; }

        /// <summary>起始 1 基行号。</summary>
        public int StartLine { get; }

        /// <summary>结束 1 基行号。</summary>
        public int EndLine { get; }

        /// <summary>当前是否处于收起状态。</summary>
        public bool IsFolded { get; set; }
    }

    /// <summary>
    /// 承载单个查询页签的纯内存 SQL 文档状态（文本、行索引、增量块注释深度、选区、滚动、执行竖条、折叠及撤销栈）。
    /// </summary>
    /// <remarks>
    /// 不持有任何 WinForms 句柄或 GDI 资源，供全窗唯一共享编辑器视图在页签切换时瞬间挂载复用。
    /// 内部统一以 LF（\n）作为换行符，保证与 <see cref="SqlStatementBounds"/> 及补全词法偏移完全一致。
    /// </remarks>
    internal sealed class SqlEditorDocument
    {
        private readonly StringBuilder _buffer = new StringBuilder();
        private readonly List<int> _lineStarts = new List<int> { 0 };
        private readonly List<byte> _lineCommentDepths = new List<byte> { 0 };
        private readonly List<SqlFoldSection> _folds = new List<SqlFoldSection>();
        private readonly Stack<UndoStep> _undoStack = new Stack<UndoStep>();
        private readonly Stack<UndoStep> _redoStack = new Stack<UndoStep>();
        private readonly List<TextEdit> _activeGroupEdits = new List<TextEdit>();

        private string _cachedText = string.Empty;
        private int _caretOffset;
        private int _selectionAnchor;
        private int _verticalScrollPixels;
        private int _executedStart;
        private int _executedLength;
        private int _undoGroupDepth;
        private int _groupStartCaret;
        private int _groupStartAnchor;
        private bool _isUndoingOrRedoing;
        private int _textVersion;

        /// <summary>文档正文发生更改时触发。</summary>
        public event EventHandler<SqlDocumentChangeEventArgs> Changed;

        /// <summary>获取内部文档文本（仅含 \n 换行）。</summary>
        public string Text
        {
            get
            {
                if (_cachedText == null)
                    _cachedText = _buffer.ToString();
                return _cachedText;
            }
            set
            {
                string normalized = NormalizeNewlines(value);
                if (string.Equals(Text, normalized, StringComparison.Ordinal))
                    return;

                _undoStack.Clear();
                _redoStack.Clear();
                _buffer.Clear();
                _buffer.Append(normalized);
                _cachedText = normalized;
                _textVersion++;
                _caretOffset = 0;
                _selectionAnchor = 0;
                _verticalScrollPixels = 0;
                _executedStart = 0;
                _executedLength = 0;
                RebuildLineIndex(0);
                RebuildFolds(preserveState: false);
                Changed?.Invoke(this, new SqlDocumentChangeEventArgs(0, 0, normalized.Length));
            }
        }

        /// <summary>获取当前字符总长度。</summary>
        public int TextLength => _buffer.Length;

        /// <summary>获取总行数（至少为 1）。</summary>
        public int LineCount => _lineStarts.Count;

        /// <summary>获取每次正文变化自增的版本号。</summary>
        public int TextVersion => _textVersion;

        /// <summary>获取或设置插入符偏移。</summary>
        public int CaretOffset
        {
            get => _caretOffset;
            set
            {
                int clamped = ClampOffset(value);
                _caretOffset = clamped;
                _selectionAnchor = clamped;
            }
        }

        /// <summary>获取当前选区锚点。</summary>
        public int SelectionAnchor => _selectionAnchor;

        /// <summary>获取选区起点。</summary>
        public int SelectionStart => Math.Min(_caretOffset, _selectionAnchor);

        /// <summary>获取选区长度。</summary>
        public int SelectionLength => Math.Abs(_caretOffset - _selectionAnchor);

        /// <summary>获取当前选区文本。</summary>
        public string SelectedText => SelectionLength == 0 ? string.Empty : Text.Substring(SelectionStart, SelectionLength);

        /// <summary>获取或设置当前垂直滚动像素位置。</summary>
        public int VerticalScrollPixels
        {
            get => _verticalScrollPixels;
            set => _verticalScrollPixels = Math.Max(0, value);
        }

        /// <summary>获取最近执行范围起点。</summary>
        public int ExecutedStart => _executedStart;

        /// <summary>获取最近执行范围长度。</summary>
        public int ExecutedLength => _executedLength;

        /// <summary>获取当前折叠节列表。</summary>
        public IReadOnlyList<SqlFoldSection> Folds => _folds;

        /// <summary>是否可以撤销。</summary>
        public bool CanUndo => _undoStack.Count > 0;

        /// <summary>是否可以重做。</summary>
        public bool CanRedo => _redoStack.Count > 0;

        /// <summary>同时设置选区锚点与活动光标，并夹取到合法范围。</summary>
        /// <param name="anchor">选区锚点偏移。</param>
        /// <param name="caret">活动光标偏移。</param>
        public void SetSelection(int anchor, int caret)
        {
            _selectionAnchor = ClampOffset(anchor);
            _caretOffset = ClampOffset(caret);
        }

        /// <summary>按起点和长度选中文本（光标置于结尾）。</summary>
        /// <param name="start">起点偏移。</param>
        /// <param name="length">长度。</param>
        public void Select(int start, int length)
        {
            int clampedStart = ClampOffset(start);
            int clampedEnd = ClampOffset(clampedStart + Math.Max(0, length));
            _selectionAnchor = clampedStart;
            _caretOffset = clampedEnd;
        }

        /// <summary>取出指定范围文本。</summary>
        public string GetText(int start, int length)
        {
            if (length <= 0 || start >= _buffer.Length) return string.Empty;
            int s = Math.Max(0, start);
            int len = Math.Min(length, _buffer.Length - s);
            return Text.Substring(s, len);
        }

        /// <summary>按 1 基行号取得行信息。</summary>
        public SqlDocumentLine GetLineByNumber(int lineNumber)
        {
            int index = Math.Max(0, Math.Min(lineNumber - 1, _lineStarts.Count - 1));
            int start = _lineStarts[index];
            int nextStart = index + 1 < _lineStarts.Count ? _lineStarts[index + 1] : _buffer.Length;
            bool hasBreak = nextStart > start && _buffer[nextStart - 1] == '\n';
            int contentLength = hasBreak ? (nextStart - start - 1) : (nextStart - start);
            return new SqlDocumentLine(index + 1, start, contentLength, nextStart - start);
        }

        /// <summary>根据字符偏移定位所在的 1 基行信息。</summary>
        public SqlDocumentLine GetLineByOffset(int offset)
        {
            int lineNumber = GetLineNumberByOffset(offset);
            return GetLineByNumber(lineNumber);
        }

        /// <summary>根据字符偏移二分查找所在的 1 基行号。</summary>
        public int GetLineNumberByOffset(int offset)
        {
            int clamped = ClampOffset(offset);
            int lo = 0;
            int hi = _lineStarts.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int start = _lineStarts[mid];
                if (start == clamped)
                    return mid + 1;
                if (start < clamped)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }

            return Math.Max(1, hi + 1);
        }

        /// <summary>获取指定 1 基行号行首进入时的块注释嵌套深度。</summary>
        public int GetLineCommentDepth(int lineNumber)
        {
            int index = Math.Max(0, Math.Min(lineNumber - 1, _lineCommentDepths.Count - 1));
            return _lineCommentDepths[index];
        }

        /// <summary>标记最近执行过的文档范围。</summary>
        public void MarkExecuted(int start, int length)
        {
            if (length < 1 || start < 0)
            {
                _executedStart = 0;
                _executedLength = 0;
                return;
            }

            int clampedStart = Math.Min(start, _buffer.Length);
            int clampedLength = Math.Min(length, _buffer.Length - clampedStart);
            _executedStart = clampedStart;
            _executedLength = clampedLength;
        }

        /// <summary>清除最近执行过的竖条标记。</summary>
        public void ClearExecuted()
        {
            _executedStart = 0;
            _executedLength = 0;
        }

        /// <summary>判断指定 1 基行是否落入最近执行范围内。</summary>
        public bool LineIsExecuted(int lineNumber)
        {
            if (_executedLength <= 0) return false;
            SqlDocumentLine line = GetLineByNumber(lineNumber);
            int markEnd = _executedStart + _executedLength;
            return line.Offset < markEnd && line.EndOffset > _executedStart;
        }

        /// <summary>开始一次复合撤销组，直到返回对象释放为止合并为单步撤销。</summary>
        public IDisposable BeginUndoGroup()
        {
            if (_undoGroupDepth == 0)
            {
                _groupStartCaret = _caretOffset;
                _groupStartAnchor = _selectionAnchor;
                _activeGroupEdits.Clear();
            }

            _undoGroupDepth++;
            return new UndoGroupToken(this);
        }

        /// <summary>替换指定区间文本，自动规范化换行为 LF、更新行索引/注释状态/折叠并记录撤销。</summary>
        public void Replace(int start, int length, string newText)
        {
            Replace(start, length, newText, false);
        }

        /// <summary>替换指定区间文本，自动规范化换行为 LF、更新行索引/注释状态/折叠并记录撤销。</summary>
        /// <param name="start">替换起始偏移。</param>
        /// <param name="length">删除长度。</param>
        /// <param name="newText">插入文本。</param>
        /// <param name="coalesceTyping">连续单字符输入/退格是否尝试与栈顶步合并。</param>
        public void Replace(int start, int length, string newText, bool coalesceTyping)
        {
            int clampedStart = ClampOffset(start);
            int clampedLength = Math.Max(0, Math.Min(length, _buffer.Length - clampedStart));
            string normalized = NormalizeNewlines(newText);
            if (clampedLength == 0 && normalized.Length == 0)
                return;

            string oldText = clampedLength > 0 ? Text.Substring(clampedStart, clampedLength) : string.Empty;
            if (string.Equals(oldText, normalized, StringComparison.Ordinal))
                return;

            int beforeCaret = _caretOffset;
            int beforeAnchor = _selectionAnchor;

            ApplyRawReplace(clampedStart, clampedLength, normalized);

            int afterCaret = ClampOffset(clampedStart + normalized.Length);
            _caretOffset = afterCaret;
            _selectionAnchor = afterCaret;

            if (!_isUndoingOrRedoing)
            {
                _redoStack.Clear();
                TextEdit edit = new TextEdit(clampedStart, oldText, normalized);
                if (_undoGroupDepth > 0)
                {
                    _activeGroupEdits.Add(edit);
                }
                else if (coalesceTyping && TryCoalesceTyping(edit, afterCaret))
                {
                    // 已合并到栈顶 UndoStep
                }
                else
                {
                    UndoStep step = new UndoStep(beforeCaret, beforeAnchor, afterCaret, afterCaret, new[] { edit });
                    step.CanCoalesce = coalesceTyping && IsSimpleTypingEdit(edit);
                    _undoStack.Push(step);
                }
            }

            Changed?.Invoke(this, new SqlDocumentChangeEventArgs(clampedStart, clampedLength, normalized.Length));
        }

        /// <summary>撤销最近一次编辑。</summary>
        public bool Undo()
        {
            if (_undoStack.Count == 0) return false;
            UndoStep step = _undoStack.Pop();
            _isUndoingOrRedoing = true;
            try
            {
                for (int index = step.Edits.Length - 1; index >= 0; index--)
                {
                    TextEdit edit = step.Edits[index];
                    ApplyRawReplace(edit.Offset, edit.Inserted.Length, edit.Removed);
                    Changed?.Invoke(this, new SqlDocumentChangeEventArgs(edit.Offset, edit.Inserted.Length, edit.Removed.Length));
                }

                _selectionAnchor = ClampOffset(step.BeforeAnchor);
                _caretOffset = ClampOffset(step.BeforeCaret);
                step.CanCoalesce = false;
                _redoStack.Push(step);
                return true;
            }
            finally
            {
                _isUndoingOrRedoing = false;
            }
        }

        /// <summary>重做最近一次撤销的编辑。</summary>
        public bool Redo()
        {
            if (_redoStack.Count == 0) return false;
            UndoStep step = _redoStack.Pop();
            _isUndoingOrRedoing = true;
            try
            {
                for (int index = 0; index < step.Edits.Length; index++)
                {
                    TextEdit edit = step.Edits[index];
                    ApplyRawReplace(edit.Offset, edit.Removed.Length, edit.Inserted);
                    Changed?.Invoke(this, new SqlDocumentChangeEventArgs(edit.Offset, edit.Removed.Length, edit.Inserted.Length));
                }

                _selectionAnchor = ClampOffset(step.AfterAnchor);
                _caretOffset = ClampOffset(step.AfterCaret);
                _undoStack.Push(step);
                return true;
            }
            finally
            {
                _isUndoingOrRedoing = false;
            }
        }

        /// <summary>切换指定 1 基起始行上的折叠状态。</summary>
        public bool ToggleFoldAtLine(int startLine)
        {
            for (int index = 0; index < _folds.Count; index++)
            {
                if (_folds[index].StartLine == startLine)
                {
                    _folds[index].IsFolded = !_folds[index].IsFolded;
                    return true;
                }
            }

            return false;
        }

        /// <summary>展开包含指定偏移的所有已折叠区块。</summary>
        public bool ExpandFoldingsContaining(int offset)
        {
            bool changed = false;
            for (int index = 0; index < _folds.Count; index++)
            {
                SqlFoldSection fold = _folds[index];
                if (fold.IsFolded && offset > fold.StartOffset && offset < fold.EndOffset)
                {
                    fold.IsFolded = false;
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>查询某 1 基行是否被上级折叠隐藏。</summary>
        public bool IsLineHiddenByFold(int lineNumber, out SqlFoldSection enclosingFold)
        {
            for (int index = 0; index < _folds.Count; index++)
            {
                SqlFoldSection fold = _folds[index];
                if (fold.IsFolded && lineNumber > fold.StartLine && lineNumber <= fold.EndLine)
                {
                    enclosingFold = fold;
                    return true;
                }
            }

            enclosingFold = null;
            return false;
        }

        /// <summary>查找以指定 1 基行号开始的折叠节。</summary>
        public SqlFoldSection GetFoldStartingAtLine(int lineNumber)
        {
            for (int index = 0; index < _folds.Count; index++)
            {
                if (_folds[index].StartLine == lineNumber)
                    return _folds[index];
            }

            return null;
        }

        private void ApplyRawReplace(int start, int removalLength, string inserted)
        {
            int affectedStartLine = GetLineNumberByOffset(start) - 1;
            if (removalLength > 0)
                _buffer.Remove(start, removalLength);
            if (!string.IsNullOrEmpty(inserted))
                _buffer.Insert(start, inserted);

            _cachedText = _buffer.ToString();
            _textVersion++;
            AdjustExecutedRange(start, removalLength, inserted.Length);
            RebuildLineIndex(affectedStartLine);
            RebuildFolds(preserveState: true);
        }

        private void AdjustExecutedRange(int offset, int removalLength, int insertionLength)
        {
            if (_executedLength <= 0) return;
            int markEnd = _executedStart + _executedLength;
            int changeEnd = offset + removalLength;
            if (changeEnd <= _executedStart)
            {
                _executedStart += insertionLength - removalLength;
            }
            else if (offset >= markEnd)
            {
                return;
            }
            else
            {
                _executedStart = 0;
                _executedLength = 0;
            }
        }

        private void RebuildLineIndex(int fromLineIndex)
        {
            string text = Text;
            if (fromLineIndex <= 0 || fromLineIndex >= _lineStarts.Count)
            {
                _lineStarts.Clear();
                _lineStarts.Add(0);
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\n')
                        _lineStarts.Add(i + 1);
                }

                _lineCommentDepths.Clear();
                int depth = 0;
                for (int lineIdx = 0; lineIdx < _lineStarts.Count; lineIdx++)
                {
                    _lineCommentDepths.Add((byte)Math.Min(255, depth));
                    int start = _lineStarts[lineIdx];
                    int next = lineIdx + 1 < _lineStarts.Count ? _lineStarts[lineIdx + 1] : text.Length;
                    int len = next > start && text[next - 1] == '\n' ? (next - start - 1) : (next - start);
                    depth = SqlSyntax.TokenizeLine(text, start, len, depth, null);
                }
                return;
            }

            // 局部重建变更行之后的偏移和增量传播块注释深度
            int lineStart = _lineStarts[fromLineIndex];
            _lineStarts.RemoveRange(fromLineIndex + 1, _lineStarts.Count - (fromLineIndex + 1));
            for (int i = lineStart; i < text.Length; i++)
            {
                if (text[i] == '\n')
                    _lineStarts.Add(i + 1);
            }

            while (_lineCommentDepths.Count > _lineStarts.Count)
                _lineCommentDepths.RemoveAt(_lineCommentDepths.Count - 1);

            int currentDepth = _lineCommentDepths[fromLineIndex];
            for (int lineIdx = fromLineIndex; lineIdx < _lineStarts.Count; lineIdx++)
            {
                if (lineIdx < _lineCommentDepths.Count)
                    _lineCommentDepths[lineIdx] = (byte)Math.Min(255, currentDepth);
                else
                    _lineCommentDepths.Add((byte)Math.Min(255, currentDepth));

                int start = _lineStarts[lineIdx];
                int next = lineIdx + 1 < _lineStarts.Count ? _lineStarts[lineIdx + 1] : text.Length;
                int len = next > start && text[next - 1] == '\n' ? (next - start - 1) : (next - start);
                currentDepth = SqlSyntax.TokenizeLine(text, start, len, currentDepth, null);
            }
        }

        private void RebuildFolds(bool preserveState)
        {
            HashSet<int> previousCollapsedStarts = null;
            if (preserveState && _folds.Count > 0)
            {
                for (int i = 0; i < _folds.Count; i++)
                {
                    if (!_folds[i].IsFolded) continue;
                    if (previousCollapsedStarts == null) previousCollapsedStarts = new HashSet<int>();
                    previousCollapsedStarts.Add(_folds[i].StartLine);
                }
            }

            _folds.Clear();
            List<SqlFoldSpan> spans = SqlStatementBounds.CollectFolds(Text);
            for (int i = 0; i < spans.Count; i++)
            {
                SqlFoldSpan span = spans[i];
                int startLine = GetLineNumberByOffset(span.Start);
                int endLine = GetLineNumberByOffset(Math.Max(span.Start, span.End - 1));
                if (endLine <= startLine) continue;
                bool folded = previousCollapsedStarts != null && previousCollapsedStarts.Contains(startLine);
                _folds.Add(new SqlFoldSection(span.Start, span.End, startLine, endLine, folded));
            }
        }

        private bool TryCoalesceTyping(TextEdit edit, int afterCaret)
        {
            if (_undoStack.Count == 0 || !IsSimpleTypingEdit(edit))
                return false;

            UndoStep top = _undoStack.Peek();
            if (!top.CanCoalesce || top.Edits.Length != 1)
                return false;

            TextEdit prev = top.Edits[0];
            // 连续输入非空白/换行单字符
            if (prev.Removed.Length == 0 && edit.Removed.Length == 0
                && prev.Inserted.Length > 0 && edit.Inserted.Length == 1
                && edit.Offset == prev.Offset + prev.Inserted.Length
                && !char.IsWhiteSpace(edit.Inserted[0])
                && prev.Inserted.Length < 64)
            {
                top.Edits[0] = new TextEdit(prev.Offset, string.Empty, prev.Inserted + edit.Inserted);
                top.AfterCaret = afterCaret;
                top.AfterAnchor = afterCaret;
                return true;
            }

            // 连续向前退格
            if (prev.Inserted.Length == 0 && edit.Inserted.Length == 0
                && prev.Removed.Length > 0 && edit.Removed.Length == 1
                && edit.Offset + 1 == prev.Offset
                && prev.Removed.Length < 64)
            {
                top.Edits[0] = new TextEdit(edit.Offset, edit.Removed + prev.Removed, string.Empty);
                top.AfterCaret = afterCaret;
                top.AfterAnchor = afterCaret;
                return true;
            }

            return false;
        }

        private static bool IsSimpleTypingEdit(TextEdit edit)
        {
            if (edit.Inserted.Length == 1 && edit.Removed.Length == 0)
                return edit.Inserted[0] != '\n';
            if (edit.Removed.Length == 1 && edit.Inserted.Length == 0)
                return edit.Removed[0] != '\n';
            return false;
        }

        private void EndUndoGroup()
        {
            if (_undoGroupDepth <= 0) return;
            _undoGroupDepth--;
            if (_undoGroupDepth > 0) return;
            if (_activeGroupEdits.Count == 0) return;

            UndoStep step = new UndoStep(
                _groupStartCaret,
                _groupStartAnchor,
                _caretOffset,
                _selectionAnchor,
                _activeGroupEdits.ToArray());
            _activeGroupEdits.Clear();
            _undoStack.Push(step);
        }

        private int ClampOffset(int offset)
        {
            if (offset < 0) return 0;
            if (offset > _buffer.Length) return _buffer.Length;
            return offset;
        }

        private static string NormalizeNewlines(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (value.IndexOf('\r') < 0) return value;
            return value.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private sealed class UndoGroupToken : IDisposable
        {
            private SqlEditorDocument _owner;

            public UndoGroupToken(SqlEditorDocument owner)
            {
                _owner = owner;
            }

            public void Dispose()
            {
                if (_owner == null) return;
                SqlEditorDocument owner = _owner;
                _owner = null;
                owner.EndUndoGroup();
            }
        }

        private struct TextEdit
        {
            public TextEdit(int offset, string removed, string inserted)
            {
                Offset = offset;
                Removed = removed ?? string.Empty;
                Inserted = inserted ?? string.Empty;
            }

            public int Offset { get; }
            public string Removed { get; }
            public string Inserted { get; }
        }

        private sealed class UndoStep
        {
            public UndoStep(int beforeCaret, int beforeAnchor, int afterCaret, int afterAnchor, TextEdit[] edits)
            {
                BeforeCaret = beforeCaret;
                BeforeAnchor = beforeAnchor;
                AfterCaret = afterCaret;
                AfterAnchor = afterAnchor;
                Edits = edits;
            }

            public int BeforeCaret { get; }
            public int BeforeAnchor { get; }
            public int AfterCaret { get; set; }
            public int AfterAnchor { get; set; }
            public TextEdit[] Edits { get; }
            public bool CanCoalesce { get; set; }
        }
    }
}
