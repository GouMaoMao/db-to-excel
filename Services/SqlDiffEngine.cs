using System;
using System.Collections.Generic;
using System.Text;

namespace DB2Sheet.Services
{
    /// <summary>双栏 SQL 对比中单行的差异类型。</summary>
    public enum SqlDiffRowKind
    {
        /// <summary>两侧语义一致（或在忽略空白与大小写模式下视作无差异噪声）。</summary>
        Unchanged = 0,

        /// <summary>仅右侧（AI 建议）新增的行。</summary>
        Added = 1,

        /// <summary>仅左侧（当前编辑区）删除的行。</summary>
        Removed = 2,

        /// <summary>相邻删除与新增配对后的修改行，附带词级行内高亮区间。</summary>
        Modified = 3
    }

    /// <summary>单行文本内的词级高亮片段。</summary>
    public sealed class SqlDiffSpan
    {
        /// <summary>创建词级片段。</summary>
        /// <param name="text">原始文本片段。</param>
        /// <param name="highlighted">是否属于变更区间。</param>
        public SqlDiffSpan(string text, bool highlighted)
        {
            Text = text ?? string.Empty;
            Highlighted = highlighted;
        }

        /// <summary>原始文本片段。</summary>
        public string Text { get; }

        /// <summary>是否需要以加深底色高亮。</summary>
        public bool Highlighted { get; }
    }

    /// <summary>双栏 SQL 对比输出的一行对齐结果。</summary>
    public sealed class SqlDiffRow
    {
        /// <summary>创建一行双栏对齐结果。</summary>
        public SqlDiffRow(
            int? leftLineNumber,
            string leftText,
            IReadOnlyList<SqlDiffSpan> leftSpans,
            int? rightLineNumber,
            string rightText,
            IReadOnlyList<SqlDiffSpan> rightSpans,
            SqlDiffRowKind kind,
            bool ignoredNoise)
        {
            LeftLineNumber = leftLineNumber;
            LeftText = leftText;
            LeftSpans = leftSpans;
            RightLineNumber = rightLineNumber;
            RightText = rightText;
            RightSpans = rightSpans;
            Kind = kind;
            IgnoredNoise = ignoredNoise;
        }

        /// <summary>左侧 1 基行号；占位空槽时为 null。</summary>
        public int? LeftLineNumber { get; }

        /// <summary>左侧原文；占位空槽时为 null。</summary>
        public string LeftText { get; }

        /// <summary>左侧词级高亮片段；非修改行时可能为空。</summary>
        public IReadOnlyList<SqlDiffSpan> LeftSpans { get; }

        /// <summary>右侧 1 基行号；占位空槽时为 null。</summary>
        public int? RightLineNumber { get; }

        /// <summary>右侧原文；占位空槽时为 null。</summary>
        public string RightText { get; }

        /// <summary>右侧词级高亮片段；非修改行时可能为空。</summary>
        public IReadOnlyList<SqlDiffSpan> RightSpans { get; }

        /// <summary>本行的差异类别。</summary>
        public SqlDiffRowKind Kind { get; }

        /// <summary>在忽略空白与大小写模式下被视作无差异噪声的单侧纯空行或格式差异行。</summary>
        public bool IgnoredNoise { get; }
    }

    /// <summary>一次双栏 SQL 差异对比的完整结果与统计摘要。</summary>
    public sealed class SqlDiffResult
    {
        /// <summary>创建对比结果。</summary>
        public SqlDiffResult(
            IReadOnlyList<SqlDiffRow> rows,
            int addedLineCount,
            int removedLineCount,
            int modifiedLineCount,
            bool isRawIdentical,
            bool ignoreWhitespaceAndCase)
        {
            Rows = rows ?? new SqlDiffRow[0];
            AddedLineCount = addedLineCount;
            RemovedLineCount = removedLineCount;
            ModifiedLineCount = modifiedLineCount;
            IsRawIdentical = isRawIdentical;
            IgnoreWhitespaceAndCase = ignoreWhitespaceAndCase;
        }

        /// <summary>按顺序对齐的双栏结果行集合。</summary>
        public IReadOnlyList<SqlDiffRow> Rows { get; }

        /// <summary>净新增行数量（不含已配对为修改的行及被忽略的纯空行）。</summary>
        public int AddedLineCount { get; }

        /// <summary>净删除行数量（不含已配对为修改的行及被忽略的纯空行）。</summary>
        public int RemovedLineCount { get; }

        /// <summary>配对后的修改行数量。</summary>
        public int ModifiedLineCount { get; }

        /// <summary>仅统一换行符后两份 SQL 原文是否完全相同。</summary>
        public bool IsRawIdentical { get; }

        /// <summary>本次对比是否启用了「忽略空白与大小写差异」。</summary>
        public bool IgnoreWhitespaceAndCase { get; }

        /// <summary>当前模式下是否存在可见的增、删、改差异行。</summary>
        public bool HasVisibleDifferences
        {
            get { return AddedLineCount > 0 || RemovedLineCount > 0 || ModifiedLineCount > 0; }
        }
    }

    /// <summary>无 UI 与 COM 依赖的纯托管 SQL 差异对比引擎。</summary>
    /// <remarks>
    /// 支持严格逐字模式与「忽略空白与大小写差异」模式：后者保留单引号字符串字面量（含 '' 转义）内的大小写与空格，
    /// 仅对字符串之外的 ASCII 字母转小写、合并连续空白（含 Unicode 空白）并忽略单侧纯空行噪声。
    /// 常规 SQL 使用 DP LCS，超长文本自动切换为线性空间/有界前向 Myers O(ND) 算法以避免内存峰值。
    /// </remarks>
    public static class SqlDiffEngine
    {
        private const int MaxLcsMatrixCells = 2000000;
        private const int MaxWordLcsCells = 65536;

        /// <summary>比较当前编辑区 SQL 与 AI 建议 SQL，返回并排对齐的行级与词级差异。</summary>
        /// <param name="currentSql">当前编辑区 SQL 原文，允许为 null。</param>
        /// <param name="suggestedSql">AI 建议的 SQL 原文，允许为 null。</param>
        /// <param name="ignoreWhitespaceAndCase">是否忽略字符串字面量之外的空白、纯空行与大小写差异。</param>
        /// <returns>包含对齐行与统计信息的对比结果。</returns>
        public static SqlDiffResult Compare(string currentSql, string suggestedSql, bool ignoreWhitespaceAndCase = true)
        {
            string leftNormalized = NormalizeNewlines(currentSql);
            string rightNormalized = NormalizeNewlines(suggestedSql);
            bool rawIdentical = string.Equals(leftNormalized, rightNormalized, StringComparison.Ordinal);

            string[] leftLines = SplitLines(leftNormalized);
            string[] rightLines = SplitLines(rightNormalized);
            string[] leftKeys = BuildKeys(leftLines, ignoreWhitespaceAndCase);
            string[] rightKeys = BuildKeys(rightLines, ignoreWhitespaceAndCase);

            List<EditOp> ops = ComputeDiffOps(leftKeys, rightKeys);

            List<SqlDiffRow> rows = new List<SqlDiffRow>();
            int added = 0;
            int removed = 0;
            int modified = 0;

            int leftIndex = 0;
            int rightIndex = 0;
            int opIndex = 0;

            while (opIndex < ops.Count)
            {
                EditOp op = ops[opIndex];
                if (op == EditOp.Equal)
                {
                    string lText = leftLines[leftIndex];
                    string rText = rightLines[rightIndex];
                    bool noise = ignoreWhitespaceAndCase && !string.Equals(lText, rText, StringComparison.Ordinal);
                    rows.Add(new SqlDiffRow(
                        leftIndex + 1, lText, SingleSpan(lText, false),
                        rightIndex + 1, rText, SingleSpan(rText, false),
                        SqlDiffRowKind.Unchanged, noise));
                    leftIndex++;
                    rightIndex++;
                    opIndex++;
                    continue;
                }

                List<int> deletes = new List<int>();
                List<int> inserts = new List<int>();
                while (opIndex < ops.Count && ops[opIndex] != EditOp.Equal)
                {
                    if (ops[opIndex] == EditOp.Delete)
                    {
                        deletes.Add(leftIndex);
                        leftIndex++;
                    }
                    else
                    {
                        inserts.Add(rightIndex);
                        rightIndex++;
                    }
                    opIndex++;
                }

                AppendChangedBlock(
                    rows, leftLines, leftKeys, deletes,
                    rightLines, rightKeys, inserts,
                    ignoreWhitespaceAndCase,
                    ref added, ref removed, ref modified);
            }

            return new SqlDiffResult(rows, added, removed, modified, rawIdentical, ignoreWhitespaceAndCase);
        }

        /// <summary>生成单行比较键；忽略模式下保留单引号字符串字面量内部的大小写和空白。</summary>
        /// <param name="line">原始单行文本。</param>
        /// <param name="ignoreWhitespaceAndCase">为 false 时直接返回原文。</param>
        /// <returns>用于行级等价判定的比较键。</returns>
        internal static string NormalizeLineKey(string line, bool ignoreWhitespaceAndCase)
        {
            string text = line ?? string.Empty;
            if (!ignoreWhitespaceAndCase) return text;

            StringBuilder builder = new StringBuilder(text.Length);
            bool inSingleQuote = false;
            bool pendingSpace = false;

            for (int index = 0; index < text.Length; index++)
            {
                char ch = text[index];
                if (inSingleQuote)
                {
                    builder.Append(ch);
                    if (ch == '\'')
                    {
                        if (index + 1 < text.Length && text[index + 1] == '\'')
                        {
                            builder.Append('\'');
                            index++;
                        }
                        else
                        {
                            inSingleQuote = false;
                        }
                    }
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (builder.Length > 0)
                        pendingSpace = true;
                    continue;
                }

                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                if (ch == '\'')
                {
                    inSingleQuote = true;
                    builder.Append(ch);
                    continue;
                }

                builder.Append(ToAsciiLower(ch));
            }

            return builder.ToString();
        }

        private static void AppendChangedBlock(
            List<SqlDiffRow> rows,
            string[] leftLines,
            string[] leftKeys,
            List<int> deletes,
            string[] rightLines,
            string[] rightKeys,
            List<int> inserts,
            bool ignoreWhitespaceAndCase,
            ref int added,
            ref int removed,
            ref int modified)
        {
            if (ignoreWhitespaceAndCase)
            {
                int delCursor = 0;
                int insCursor = 0;
                while (delCursor < deletes.Count || insCursor < inserts.Count)
                {
                    while (delCursor < deletes.Count && leftKeys[deletes[delCursor]].Length == 0)
                    {
                        int lIdx = deletes[delCursor++];
                        string lText = leftLines[lIdx];
                        rows.Add(new SqlDiffRow(
                            lIdx + 1, lText, SingleSpan(lText, false),
                            null, null, null,
                            SqlDiffRowKind.Unchanged, true));
                    }

                    while (insCursor < inserts.Count && rightKeys[inserts[insCursor]].Length == 0)
                    {
                        int rIdx = inserts[insCursor++];
                        string rText = rightLines[rIdx];
                        rows.Add(new SqlDiffRow(
                            null, null, null,
                            rIdx + 1, rText, SingleSpan(rText, false),
                            SqlDiffRowKind.Unchanged, true));
                    }

                    if (delCursor < deletes.Count && insCursor < inserts.Count)
                    {
                        int lIdx = deletes[delCursor++];
                        int rIdx = inserts[insCursor++];
                        AppendModifiedRow(rows, lIdx, leftLines[lIdx], rIdx, rightLines[rIdx], true);
                        modified++;
                    }
                    else if (delCursor < deletes.Count)
                    {
                        int lIdx = deletes[delCursor++];
                        string lText = leftLines[lIdx];
                        rows.Add(new SqlDiffRow(
                            lIdx + 1, lText, SingleSpan(lText, false),
                            null, null, null,
                            SqlDiffRowKind.Removed, false));
                        removed++;
                    }
                    else if (insCursor < inserts.Count)
                    {
                        int rIdx = inserts[insCursor++];
                        string rText = rightLines[rIdx];
                        rows.Add(new SqlDiffRow(
                            null, null, null,
                            rIdx + 1, rText, SingleSpan(rText, false),
                            SqlDiffRowKind.Added, false));
                        added++;
                    }
                }
                return;
            }

            int pairCount = Math.Min(deletes.Count, inserts.Count);
            for (int index = 0; index < pairCount; index++)
            {
                int lIdx = deletes[index];
                int rIdx = inserts[index];
                AppendModifiedRow(rows, lIdx, leftLines[lIdx], rIdx, rightLines[rIdx], false);
                modified++;
            }

            for (int index = pairCount; index < deletes.Count; index++)
            {
                int lIdx = deletes[index];
                string lText = leftLines[lIdx];
                rows.Add(new SqlDiffRow(
                    lIdx + 1, lText, SingleSpan(lText, false),
                    null, null, null,
                    SqlDiffRowKind.Removed, false));
                removed++;
            }

            for (int index = pairCount; index < inserts.Count; index++)
            {
                int rIdx = inserts[index];
                string rText = rightLines[rIdx];
                rows.Add(new SqlDiffRow(
                    null, null, null,
                    rIdx + 1, rText, SingleSpan(rText, false),
                    SqlDiffRowKind.Added, false));
                added++;
            }
        }

        private static void AppendModifiedRow(
            List<SqlDiffRow> rows,
            int leftIndex,
            string leftText,
            int rightIndex,
            string rightText,
            bool ignoreWhitespaceAndCase)
        {
            IReadOnlyList<SqlDiffSpan> leftSpans;
            IReadOnlyList<SqlDiffSpan> rightSpans;
            ComputeInlineSpans(leftText, rightText, ignoreWhitespaceAndCase, out leftSpans, out rightSpans);
            rows.Add(new SqlDiffRow(
                leftIndex + 1, leftText, leftSpans,
                rightIndex + 1, rightText, rightSpans,
                SqlDiffRowKind.Modified, false));
        }

        private static void ComputeInlineSpans(
            string leftText,
            string rightText,
            bool ignoreWhitespaceAndCase,
            out IReadOnlyList<SqlDiffSpan> leftSpans,
            out IReadOnlyList<SqlDiffSpan> rightSpans)
        {
            List<InlineToken> leftTokens = TokenizeInline(leftText ?? string.Empty);
            List<InlineToken> rightTokens = TokenizeInline(rightText ?? string.Empty);

            if ((long)leftTokens.Count * rightTokens.Count > MaxWordLcsCells)
            {
                leftSpans = SingleSpan(leftText ?? string.Empty, true);
                rightSpans = SingleSpan(rightText ?? string.Empty, true);
                return;
            }

            if (ignoreWhitespaceAndCase)
            {
                ComputeIgnoredInlineSpans(leftTokens, rightTokens, out leftSpans, out rightSpans);
                return;
            }

            string[] leftKeys = new string[leftTokens.Count];
            for (int i = 0; i < leftTokens.Count; i++) leftKeys[i] = leftTokens[i].Text;
            string[] rightKeys = new string[rightTokens.Count];
            for (int j = 0; j < rightTokens.Count; j++) rightKeys[j] = rightTokens[j].Text;

            List<EditOp> ops = ComputeLcsOps(leftKeys, rightKeys);
            BuildSpansFromOps(leftTokens, rightTokens, ops, out leftSpans, out rightSpans);
        }

        private static void ComputeIgnoredInlineSpans(
            List<InlineToken> leftTokens,
            List<InlineToken> rightTokens,
            out IReadOnlyList<SqlDiffSpan> leftSpans,
            out IReadOnlyList<SqlDiffSpan> rightSpans)
        {
            List<int> leftNonWs = new List<int>();
            List<string> leftKeys = new List<string>();
            for (int i = 0; i < leftTokens.Count; i++)
            {
                if (leftTokens[i].IsWhitespace) continue;
                leftNonWs.Add(i);
                leftKeys.Add(leftTokens[i].IsStringLiteral ? leftTokens[i].Text : ToAsciiLowerString(leftTokens[i].Text));
            }

            List<int> rightNonWs = new List<int>();
            List<string> rightKeys = new List<string>();
            for (int j = 0; j < rightTokens.Count; j++)
            {
                if (rightTokens[j].IsWhitespace) continue;
                rightNonWs.Add(j);
                rightKeys.Add(rightTokens[j].IsStringLiteral ? rightTokens[j].Text : ToAsciiLowerString(rightTokens[j].Text));
            }

            bool[] leftHit = new bool[leftTokens.Count];
            bool[] rightHit = new bool[rightTokens.Count];

            List<EditOp> ops = ComputeLcsOps(leftKeys.ToArray(), rightKeys.ToArray());
            int lPos = 0;
            int rPos = 0;
            for (int k = 0; k < ops.Count; k++)
            {
                EditOp op = ops[k];
                if (op == EditOp.Equal)
                {
                    lPos++;
                    rPos++;
                }
                else if (op == EditOp.Delete)
                {
                    leftHit[leftNonWs[lPos++]] = true;
                }
                else
                {
                    rightHit[rightNonWs[rPos++]] = true;
                }
            }

            leftSpans = MergeSpans(leftTokens, leftHit);
            rightSpans = MergeSpans(rightTokens, rightHit);
        }

        private static void BuildSpansFromOps(
            List<InlineToken> leftTokens,
            List<InlineToken> rightTokens,
            List<EditOp> ops,
            out IReadOnlyList<SqlDiffSpan> leftSpans,
            out IReadOnlyList<SqlDiffSpan> rightSpans)
        {
            bool[] leftHit = new bool[leftTokens.Count];
            bool[] rightHit = new bool[rightTokens.Count];
            int lPos = 0;
            int rPos = 0;
            for (int k = 0; k < ops.Count; k++)
            {
                EditOp op = ops[k];
                if (op == EditOp.Equal)
                {
                    lPos++;
                    rPos++;
                }
                else if (op == EditOp.Delete)
                {
                    leftHit[lPos++] = true;
                }
                else
                {
                    rightHit[rPos++] = true;
                }
            }

            leftSpans = MergeSpans(leftTokens, leftHit);
            rightSpans = MergeSpans(rightTokens, rightHit);
        }

        private static IReadOnlyList<SqlDiffSpan> MergeSpans(List<InlineToken> tokens, bool[] highlighted)
        {
            List<SqlDiffSpan> spans = new List<SqlDiffSpan>();
            if (tokens.Count == 0) return spans;

            StringBuilder current = new StringBuilder();
            bool currentHighlight = highlighted[0];
            for (int i = 0; i < tokens.Count; i++)
            {
                if (highlighted[i] != currentHighlight)
                {
                    if (current.Length > 0)
                        spans.Add(new SqlDiffSpan(current.ToString(), currentHighlight));
                    current.Clear();
                    currentHighlight = highlighted[i];
                }
                current.Append(tokens[i].Text);
            }

            if (current.Length > 0)
                spans.Add(new SqlDiffSpan(current.ToString(), currentHighlight));
            return spans;
        }

        private static List<InlineToken> TokenizeInline(string text)
        {
            List<InlineToken> tokens = new List<InlineToken>();
            int index = 0;
            while (index < text.Length)
            {
                char ch = text[index];
                if (ch == '\'')
                {
                    int start = index++;
                    while (index < text.Length)
                    {
                        if (text[index] == '\'')
                        {
                            index++;
                            if (index < text.Length && text[index] == '\'')
                            {
                                index++;
                                continue;
                            }
                            break;
                        }
                        index++;
                    }
                    tokens.Add(new InlineToken(text.Substring(start, index - start), false, true));
                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    int start = index++;
                    while (index < text.Length && char.IsWhiteSpace(text[index]))
                        index++;
                    tokens.Add(new InlineToken(text.Substring(start, index - start), true, false));
                    continue;
                }

                if (IsWordChar(ch))
                {
                    int start = index++;
                    while (index < text.Length && IsWordChar(text[index]))
                        index++;
                    tokens.Add(new InlineToken(text.Substring(start, index - start), false, false));
                    continue;
                }

                tokens.Add(new InlineToken(text.Substring(index, 1), false, false));
                index++;
            }

            return tokens;
        }

        private static bool IsWordChar(char ch)
        {
            return ch == '_' || char.IsLetterOrDigit(ch);
        }

        private static List<EditOp> ComputeDiffOps(string[] left, string[] right)
        {
            int prefix = 0;
            int minLength = Math.Min(left.Length, right.Length);
            while (prefix < minLength && string.Equals(left[prefix], right[prefix], StringComparison.Ordinal))
                prefix++;

            int leftRemaining = left.Length - prefix;
            int rightRemaining = right.Length - prefix;
            int suffix = 0;
            int maxSuffix = Math.Min(leftRemaining, rightRemaining);
            while (suffix < maxSuffix
                && string.Equals(left[left.Length - 1 - suffix], right[right.Length - 1 - suffix], StringComparison.Ordinal))
                suffix++;

            int midLeftCount = left.Length - prefix - suffix;
            int midRightCount = right.Length - prefix - suffix;

            List<EditOp> result = new List<EditOp>(left.Length + right.Length);
            for (int i = 0; i < prefix; i++)
                result.Add(EditOp.Equal);

            if (midLeftCount == 0)
            {
                for (int j = 0; j < midRightCount; j++)
                    result.Add(EditOp.Insert);
            }
            else if (midRightCount == 0)
            {
                for (int i = 0; i < midLeftCount; i++)
                    result.Add(EditOp.Delete);
            }
            else
            {
                string[] midLeft = SliceArray(left, prefix, midLeftCount);
                string[] midRight = SliceArray(right, prefix, midRightCount);
                if ((long)midLeftCount * midRightCount <= MaxLcsMatrixCells)
                    result.AddRange(ComputeLcsOps(midLeft, midRight));
                else
                    result.AddRange(ComputeMyersOps(midLeft, midRight));
            }

            for (int i = 0; i < suffix; i++)
                result.Add(EditOp.Equal);

            return result;
        }

        private static List<EditOp> ComputeLcsOps(string[] left, string[] right)
        {
            int n = left.Length;
            int m = right.Length;
            if (n == 0)
            {
                List<EditOp> inserts = new List<EditOp>(m);
                for (int j = 0; j < m; j++) inserts.Add(EditOp.Insert);
                return inserts;
            }
            if (m == 0)
            {
                List<EditOp> deletes = new List<EditOp>(n);
                for (int i = 0; i < n; i++) deletes.Add(EditOp.Delete);
                return deletes;
            }

            int width = m + 1;
            int[] dp = new int[(n + 1) * width];
            for (int i = n - 1; i >= 0; i--)
            {
                int rowOffset = i * width;
                int nextRowOffset = (i + 1) * width;
                string li = left[i];
                for (int j = m - 1; j >= 0; j--)
                {
                    if (string.Equals(li, right[j], StringComparison.Ordinal))
                        dp[rowOffset + j] = dp[nextRowOffset + j + 1] + 1;
                    else
                    {
                        int down = dp[nextRowOffset + j];
                        int rightVal = dp[rowOffset + j + 1];
                        dp[rowOffset + j] = down >= rightVal ? down : rightVal;
                    }
                }
            }

            List<EditOp> ops = new List<EditOp>(n + m);
            int x = 0;
            int y = 0;
            while (x < n && y < m)
            {
                if (string.Equals(left[x], right[y], StringComparison.Ordinal))
                {
                    ops.Add(EditOp.Equal);
                    x++;
                    y++;
                }
                else if (dp[(x + 1) * width + y] >= dp[x * width + y + 1])
                {
                    ops.Add(EditOp.Delete);
                    x++;
                }
                else
                {
                    ops.Add(EditOp.Insert);
                    y++;
                }
            }

            while (x < n) { ops.Add(EditOp.Delete); x++; }
            while (y < m) { ops.Add(EditOp.Insert); y++; }
            return ops;
        }

        /// <summary>超长输入回退的 Myers O(ND) 最短编辑脚本；超过预算时退化为整块替换。</summary>
        private static List<EditOp> ComputeMyersOps(string[] left, string[] right)
        {
            int n = left.Length;
            int m = right.Length;
            int max = Math.Min(n + m, 4096);
            int offset = max;
            int[] v = new int[2 * max + 1];
            List<int[]> trace = new List<int[]>();

            for (int d = 0; d <= max; d++)
            {
                int[] snapshot = new int[2 * d + 1];
                for (int k = -d; k <= d; k += 2)
                {
                    int x;
                    if (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                        x = v[offset + k + 1];
                    else
                        x = v[offset + k - 1] + 1;

                    int y = x - k;
                    while (x < n && y < m && string.Equals(left[x], right[y], StringComparison.Ordinal))
                    {
                        x++;
                        y++;
                    }

                    v[offset + k] = x;
                    snapshot[k + d] = x;
                    if (x >= n && y >= m)
                    {
                        trace.Add(snapshot);
                        return BacktrackMyers(trace, n, m);
                    }
                }
                trace.Add(snapshot);
            }

            List<EditOp> fallback = new List<EditOp>(n + m);
            for (int i = 0; i < n; i++) fallback.Add(EditOp.Delete);
            for (int j = 0; j < m; j++) fallback.Add(EditOp.Insert);
            return fallback;
        }

        private static List<EditOp> BacktrackMyers(List<int[]> trace, int n, int m)
        {
            List<EditOp> reversed = new List<EditOp>(n + m);
            int x = n;
            int y = m;

            for (int d = trace.Count - 1; d > 0; d--)
            {
                int[] prev = trace[d - 1];
                int k = x - y;
                int prevD = d - 1;
                int prevK;
                if (k == -d || (k != d && GetV(prev, prevD, k - 1) < GetV(prev, prevD, k + 1)))
                    prevK = k + 1;
                else
                    prevK = k - 1;

                int prevX = GetV(prev, prevD, prevK);
                int prevY = prevX - prevK;

                while (x > prevX && y > prevY)
                {
                    reversed.Add(EditOp.Equal);
                    x--;
                    y--;
                }

                if (x == prevX)
                    reversed.Add(EditOp.Insert);
                else
                    reversed.Add(EditOp.Delete);

                x = prevX;
                y = prevY;
            }

            while (x > 0 && y > 0)
            {
                reversed.Add(EditOp.Equal);
                x--;
                y--;
            }

            reversed.Reverse();
            return reversed;
        }

        private static int GetV(int[] snapshot, int d, int k)
        {
            int idx = k + d;
            if (idx < 0 || idx >= snapshot.Length) return 0;
            return snapshot[idx];
        }

        private static string[] SliceArray(string[] source, int start, int count)
        {
            string[] slice = new string[count];
            Array.Copy(source, start, slice, 0, count);
            return slice;
        }

        private static string[] BuildKeys(string[] lines, bool ignoreWhitespaceAndCase)
        {
            string[] keys = new string[lines.Length];
            for (int i = 0; i < lines.Length; i++)
                keys[i] = NormalizeLineKey(lines[i], ignoreWhitespaceAndCase);
            return keys;
        }

        private static string NormalizeNewlines(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        private static string[] SplitLines(string normalized)
        {
            if (string.IsNullOrEmpty(normalized)) return new string[0];
            return normalized.Split('\n');
        }

        private static IReadOnlyList<SqlDiffSpan> SingleSpan(string text, bool highlighted)
        {
            return new[] { new SqlDiffSpan(text ?? string.Empty, highlighted) };
        }

        private static char ToAsciiLower(char ch)
        {
            return ch >= 'A' && ch <= 'Z' ? (char)(ch + 32) : ch;
        }

        private static string ToAsciiLowerString(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            StringBuilder builder = null;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                char lower = ToAsciiLower(ch);
                if (lower != ch)
                {
                    if (builder == null)
                    {
                        builder = new StringBuilder(text.Length);
                        builder.Append(text, 0, i);
                    }
                    builder.Append(lower);
                }
                else if (builder != null)
                {
                    builder.Append(ch);
                }
            }

            return builder == null ? text : builder.ToString();
        }

        private enum EditOp
        {
            Equal = 0,
            Delete = 1,
            Insert = 2
        }

        private struct InlineToken
        {
            public InlineToken(string text, bool isWhitespace, bool isStringLiteral)
            {
                Text = text;
                IsWhitespace = isWhitespace;
                IsStringLiteral = isStringLiteral;
            }

            public string Text { get; }
            public bool IsWhitespace { get; }
            public bool IsStringLiteral { get; }
        }
    }
}
