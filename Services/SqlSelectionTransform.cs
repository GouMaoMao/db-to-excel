using System;
using System.Collections.Generic;
using System.Text;

namespace DB2Sheet.Services
{
    /// <summary>表示选区「折叠为1行」变换的结果。</summary>
    internal sealed class SqlFoldResult
    {
        /// <summary>构造折叠结果。</summary>
        /// <param name="text">处理后的文本。</param>
        /// <param name="changed">输出文本是否与输入不同。</param>
        /// <param name="skippedLineCommentCount">因包含 <c>--</c> 单行注释而保留原样的行数。</param>
        public SqlFoldResult(string text, bool changed, int skippedLineCommentCount)
        {
            Text = text ?? string.Empty;
            Changed = changed;
            SkippedLineCommentCount = skippedLineCommentCount;
        }

        /// <summary>处理后的文本。</summary>
        public string Text { get; }

        /// <summary>是否实际修改了选区文本。</summary>
        public bool Changed { get; }

        /// <summary>是否存在因包含 <c>--</c> 单行注释而跳过折叠的行。</summary>
        public bool SkippedLineComments
        {
            get { return SkippedLineCommentCount > 0; }
        }

        /// <summary>因包含 <c>--</c> 单行注释而跳过折叠的行数。</summary>
        public int SkippedLineCommentCount { get; }
    }

    /// <summary>提供 SQL 编辑器选区的纯托管「按逗号展开为多行」与「折叠为1行」变换。</summary>
    /// <remarks>
    /// 仅在内存中按词法状态扫描文本，不连接数据库、不改变大小写或关键字，也不修改字符串与注释内容。
    /// 选区末尾的单个换行符会原样保留，避免影响未选中的下一行。
    /// </remarks>
    internal static class SqlSelectionTransform
    {
        /// <summary>按选区内的顶层英文逗号展开为多行，保持原大小写与表达式不变。</summary>
        /// <param name="selection">用户选中的文本片段。</param>
        /// <param name="lineLeadingIndent">选区首行的前导缩进，用于后续新行对齐。</param>
        /// <param name="lineBreak">换行符，默认使用编辑器内部换行 <c>\n</c>。</param>
        /// <returns>展开后的文本；空白文本或不含顶层逗号时原样返回。</returns>
        public static string ExpandByComma(string selection, string lineLeadingIndent, string lineBreak = "\n")
        {
            if (string.IsNullOrWhiteSpace(selection))
                return selection ?? string.Empty;

            string indent = lineLeadingIndent ?? string.Empty;
            string eol = string.IsNullOrEmpty(lineBreak) ? "\n" : lineBreak;

            SplitTrailingBreak(selection, out string body, out string trailingBreak);
            StringBuilder output = new StringBuilder(body.Length + 32);
            int length = body.Length;
            int parenDepth = 0;
            bool hasTopLevelComma = false;

            for (int i = 0; i < length; i++)
            {
                char current = body[i];
                char next = i + 1 < length ? body[i + 1] : '\0';

                // 跳过单行注释 -- ...
                if (current == '-' && next == '-')
                {
                    int end = ScanLineComment(body, i);
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                // 跳过块注释 /* ... */（支持嵌套）
                if (current == '/' && next == '*')
                {
                    int end = ScanBlockComment(body, i);
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                // 跳过单引号字符串（含 '' 转义）
                if (current == '\'')
                {
                    int end = ScanDelimited(body, i, '\'');
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                // 跳过双引号标识符（含 "" 转义）
                if (current == '"')
                {
                    int end = ScanDelimited(body, i, '"');
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                // 跳过反引号标识符（含 `` 转义）
                if (current == '`')
                {
                    int end = ScanDelimited(body, i, '`');
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                // 跳过方括号标识符（含 ]] 转义）
                if (current == '[')
                {
                    int end = ScanBracketIdentifier(body, i);
                    output.Append(body, i, end - i);
                    i = end - 1;
                    continue;
                }

                if (current == '(')
                {
                    parenDepth++;
                    output.Append(current);
                    continue;
                }

                if (current == ')')
                {
                    if (parenDepth > 0)
                        parenDepth--;
                    output.Append(current);
                    continue;
                }

                if (current == ',' && parenDepth == 0)
                {
                    hasTopLevelComma = true;
                    output.Append(',');

                    int wsStart = i + 1;
                    int wsEnd = SkipHorizontalWhitespace(body, wsStart);

                    // 逗号后同行紧跟 -- 注释：注释留在行尾
                    if (wsEnd + 1 < length && body[wsEnd] == '-' && body[wsEnd + 1] == '-')
                    {
                        output.Append(body, wsStart, wsEnd - wsStart);
                        int commentEnd = ScanLineComment(body, wsEnd);
                        output.Append(body, wsEnd, commentEnd - wsEnd);

                        int nextNonWs = SkipAllWhitespace(body, commentEnd);
                        if (nextNonWs < length)
                        {
                            output.Append(eol).Append(indent);
                            i = nextNonWs - 1;
                        }
                        else
                        {
                            output.Append(body, commentEnd, length - commentEnd);
                            i = length - 1;
                        }
                        continue;
                    }

                    if (wsEnd >= length)
                    {
                        output.Append(body, wsStart, length - wsStart);
                        i = length - 1;
                        continue;
                    }

                    if (body[wsEnd] == '\r' || body[wsEnd] == '\n')
                    {
                        int nextNonWs = SkipAllWhitespace(body, wsEnd);
                        if (nextNonWs < length)
                        {
                            output.Append(eol).Append(indent);
                            i = nextNonWs - 1;
                        }
                        else
                        {
                            output.Append(body, wsStart, length - wsStart);
                            i = length - 1;
                        }
                        continue;
                    }

                    output.Append(eol).Append(indent);
                    i = wsEnd - 1;
                    continue;
                }

                output.Append(current);
            }

            if (!hasTopLevelComma)
                return selection;

            output.Append(trailingBreak);
            string result = output.ToString();
            return string.Equals(result, selection, StringComparison.Ordinal) ? selection : result;
        }

        /// <summary>将选区内的非注释行折叠为单行；包含 <c>--</c> 单行注释的整行独立保留原样。</summary>
        /// <param name="selection">用户选中的文本片段。</param>
        /// <param name="lineBreak">换行符，默认使用编辑器内部换行 <c>\n</c>。</param>
        /// <returns>包含折叠文本、变更标记与跳过注释行统计的结果。</returns>
        public static SqlFoldResult FoldToSingleLine(string selection, string lineBreak = "\n")
        {
            if (string.IsNullOrWhiteSpace(selection))
                return new SqlFoldResult(selection ?? string.Empty, false, 0);

            string eol = string.IsNullOrEmpty(lineBreak) ? "\n" : lineBreak;
            SplitTrailingBreak(selection, out string body, out string trailingBreak);

            List<PhysicalLine> lines = SplitPhysicalLinesWithLexState(body);
            List<string> segments = new List<string>();
            int skippedComments = 0;

            int index = 0;
            while (index < lines.Count)
            {
                // 识别跨越行边界的未闭合字面量/块注释，避免把多行字符串或块注释拆成两段
                int unitEnd = index;
                bool unitHasLineComment = lines[index].HasLineComment;
                while (unitEnd + 1 < lines.Count && !lines[unitEnd].EndState.IsNormal)
                {
                    unitEnd++;
                    if (lines[unitEnd].HasLineComment)
                        unitHasLineComment = true;
                }

                if (unitHasLineComment)
                {
                    skippedComments++;
                    segments.Add(JoinRawLines(lines, index, unitEnd));
                    index = unitEnd + 1;
                    continue;
                }

                // 收集相邻不含真实 -- 注释的物理行/完整多行字面量单元，统一折叠为 1 行
                int groupStart = index;
                int groupEnd = unitEnd;
                index = unitEnd + 1;

                while (index < lines.Count)
                {
                    int nextUnitEnd = index;
                    bool nextHasLineComment = lines[index].HasLineComment;
                    while (nextUnitEnd + 1 < lines.Count && !lines[nextUnitEnd].EndState.IsNormal)
                    {
                        nextUnitEnd++;
                        if (lines[nextUnitEnd].HasLineComment)
                            nextHasLineComment = true;
                    }

                    if (nextHasLineComment)
                        break;

                    groupEnd = nextUnitEnd;
                    index = nextUnitEnd + 1;
                }

                segments.Add(FoldGroup(JoinRawLines(lines, groupStart, groupEnd)));
            }

            string result = string.Join(eol, segments) + trailingBreak;
            bool changed = !string.Equals(result, selection, StringComparison.Ordinal);
            return new SqlFoldResult(changed ? result : selection, changed, skippedComments);
        }

        private static string FoldGroup(string rawGroup)
        {
            if (string.IsNullOrEmpty(rawGroup))
                return string.Empty;

            int indentEnd = SkipHorizontalWhitespace(rawGroup, 0);
            string leadingIndent = indentEnd > 0 ? rawGroup.Substring(0, indentEnd) : string.Empty;

            StringBuilder output = new StringBuilder(rawGroup.Length);
            output.Append(leadingIndent);

            int length = rawGroup.Length;
            bool pendingSpace = false;
            bool hasContent = false;
            bool lastWasLiteral = false;
            bool lastWasValueEnding = false;
            char lastSignificant = '\0';

            for (int i = indentEnd; i < length; i++)
            {
                char current = rawGroup[i];
                if (char.IsWhiteSpace(current))
                {
                    pendingSpace = true;
                    continue;
                }

                char next = i + 1 < length ? rawGroup[i + 1] : '\0';

                // 块注释 /* ... */ 内容原样保留
                if (current == '/' && next == '*')
                {
                    int end = ScanBlockComment(rawGroup, i);
                    AppendLiteralToken(output, rawGroup, i, end, ref pendingSpace, ref hasContent, ref lastWasLiteral, ref lastSignificant);
                    lastWasValueEnding = false;
                    i = end - 1;
                    continue;
                }

                // 字符串与引号标识符内容原样保留
                if (current == '\'' || current == '"' || current == '`')
                {
                    int end = ScanDelimited(rawGroup, i, current);
                    AppendLiteralToken(output, rawGroup, i, end, ref pendingSpace, ref hasContent, ref lastWasLiteral, ref lastSignificant);
                    lastWasValueEnding = current != '\'';
                    i = end - 1;
                    continue;
                }

                // 区分数组下标（紧贴值表达式后的 [）与 T-SQL 方括号标识符（保留内部空白）
                if (current == '[' && !(!pendingSpace && hasContent && lastWasValueEnding))
                {
                    int end = ScanBracketIdentifier(rawGroup, i);
                    AppendLiteralToken(output, rawGroup, i, end, ref pendingSpace, ref hasContent, ref lastWasLiteral, ref lastSignificant);
                    lastWasValueEnding = true;
                    i = end - 1;
                    continue;
                }

                if (pendingSpace && hasContent && !SuppressSpaceBefore(current) && !SuppressSpaceAfter(lastSignificant, lastWasLiteral))
                    output.Append(' ');

                output.Append(current);
                pendingSpace = false;
                hasContent = true;
                lastWasLiteral = false;
                lastSignificant = current;
                lastWasValueEnding = char.IsLetterOrDigit(current) || current == '_' || current == ')' || current == ']';
            }

            return hasContent ? output.ToString() : string.Empty;
        }

        private static void AppendLiteralToken(
            StringBuilder output,
            string text,
            int start,
            int end,
            ref bool pendingSpace,
            ref bool hasContent,
            ref bool lastWasLiteral,
            ref char lastSignificant)
        {
            if (pendingSpace && hasContent && !SuppressSpaceAfter(lastSignificant, lastWasLiteral))
                output.Append(' ');

            output.Append(text, start, end - start);
            pendingSpace = false;
            hasContent = true;
            lastWasLiteral = true;
            lastSignificant = '\0';
        }

        private static bool SuppressSpaceBefore(char c)
        {
            return c == ',' || c == ')' || c == ']' || c == ';';
        }

        private static bool SuppressSpaceAfter(char lastSignificant, bool lastWasLiteral)
        {
            if (lastWasLiteral)
                return false;
            return lastSignificant == '(' || lastSignificant == '[';
        }

        private static List<PhysicalLine> SplitPhysicalLinesWithLexState(string body)
        {
            List<PhysicalLine> lines = new List<PhysicalLine>();
            LexState state = new LexState();
            int length = body.Length;
            int lineStart = 0;

            while (lineStart <= length)
            {
                int lineEnd = lineStart;
                while (lineEnd < length && body[lineEnd] != '\r' && body[lineEnd] != '\n')
                    lineEnd++;

                string lineEnding = string.Empty;
                int nextStart = lineEnd;
                if (lineEnd < length)
                {
                    if (body[lineEnd] == '\r' && lineEnd + 1 < length && body[lineEnd + 1] == '\n')
                    {
                        lineEnding = "\r\n";
                        nextStart = lineEnd + 2;
                    }
                    else
                    {
                        lineEnding = body[lineEnd].ToString();
                        nextStart = lineEnd + 1;
                    }
                }

                string rawText = body.Substring(lineStart, lineEnd - lineStart);
                bool hasLineComment = AdvanceLexState(rawText, ref state);
                lines.Add(new PhysicalLine(rawText, lineEnding, hasLineComment, state));

                if (lineEnd >= length)
                    break;
                lineStart = nextStart;
            }

            return lines;
        }

        private static bool AdvanceLexState(string lineText, ref LexState state)
        {
            int length = lineText.Length;
            for (int i = 0; i < length; i++)
            {
                char current = lineText[i];
                char next = i + 1 < length ? lineText[i + 1] : '\0';

                if (state.InSingleQuote)
                {
                    if (current == '\'')
                    {
                        if (next == '\'') i++;
                        else state.InSingleQuote = false;
                    }
                    continue;
                }

                if (state.InDoubleQuote)
                {
                    if (current == '"')
                    {
                        if (next == '"') i++;
                        else state.InDoubleQuote = false;
                    }
                    continue;
                }

                if (state.InBacktick)
                {
                    if (current == '`')
                    {
                        if (next == '`') i++;
                        else state.InBacktick = false;
                    }
                    continue;
                }

                if (state.InBracket)
                {
                    if (current == ']')
                    {
                        if (next == ']') i++;
                        else state.InBracket = false;
                    }
                    continue;
                }

                if (state.BlockCommentDepth > 0)
                {
                    if (current == '/' && next == '*')
                    {
                        state.BlockCommentDepth++;
                        i++;
                    }
                    else if (current == '*' && next == '/')
                    {
                        state.BlockCommentDepth--;
                        i++;
                    }
                    continue;
                }

                if (current == '-' && next == '-')
                    return true;

                if (current == '/' && next == '*')
                {
                    state.BlockCommentDepth = 1;
                    i++;
                    continue;
                }

                if (current == '\'')
                    state.InSingleQuote = true;
                else if (current == '"')
                    state.InDoubleQuote = true;
                else if (current == '`')
                    state.InBacktick = true;
                else if (current == '[')
                    state.InBracket = true;
            }

            return false;
        }

        private static string JoinRawLines(List<PhysicalLine> lines, int start, int end)
        {
            if (start == end)
                return lines[start].RawText;

            StringBuilder builder = new StringBuilder();
            for (int i = start; i <= end; i++)
            {
                builder.Append(lines[i].RawText);
                if (i < end)
                    builder.Append(lines[i].LineEnding);
            }
            return builder.ToString();
        }

        private static void SplitTrailingBreak(string text, out string body, out string trailingBreak)
        {
            int length = text.Length;
            if (length >= 2 && text[length - 2] == '\r' && text[length - 1] == '\n')
            {
                body = text.Substring(0, length - 2);
                trailingBreak = "\r\n";
                return;
            }

            if (length >= 1 && (text[length - 1] == '\n' || text[length - 1] == '\r'))
            {
                body = text.Substring(0, length - 1);
                trailingBreak = text.Substring(length - 1, 1);
                return;
            }

            body = text;
            trailingBreak = string.Empty;
        }

        private static int SkipHorizontalWhitespace(string text, int index)
        {
            while (index < text.Length && (text[index] == ' ' || text[index] == '\t'))
                index++;
            return index;
        }

        private static int SkipAllWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static int ScanLineComment(string text, int start)
        {
            int index = start + 2;
            while (index < text.Length && text[index] != '\r' && text[index] != '\n')
                index++;
            return index;
        }

        private static int ScanBlockComment(string text, int start)
        {
            int depth = 1;
            int index = start + 2;
            while (index < text.Length && depth > 0)
            {
                if (text[index] == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    depth++;
                    index += 2;
                }
                else if (text[index] == '*' && index + 1 < text.Length && text[index + 1] == '/')
                {
                    depth--;
                    index += 2;
                }
                else
                {
                    index++;
                }
            }
            return index;
        }

        private static int ScanDelimited(string text, int start, char quote)
        {
            int index = start + 1;
            while (index < text.Length)
            {
                if (text[index] == quote)
                {
                    if (index + 1 < text.Length && text[index + 1] == quote)
                    {
                        index += 2;
                        continue;
                    }
                    return index + 1;
                }
                index++;
            }
            return text.Length;
        }

        private static int ScanBracketIdentifier(string text, int start)
        {
            int index = start + 1;
            while (index < text.Length)
            {
                if (text[index] == ']')
                {
                    if (index + 1 < text.Length && text[index + 1] == ']')
                    {
                        index += 2;
                        continue;
                    }
                    return index + 1;
                }
                index++;
            }
            return text.Length;
        }

        private struct LexState
        {
            public bool InSingleQuote;
            public bool InDoubleQuote;
            public bool InBacktick;
            public bool InBracket;
            public int BlockCommentDepth;

            public bool IsNormal
            {
                get { return !InSingleQuote && !InDoubleQuote && !InBacktick && !InBracket && BlockCommentDepth == 0; }
            }
        }

        private struct PhysicalLine
        {
            public PhysicalLine(string rawText, string lineEnding, bool hasLineComment, LexState endState)
            {
                RawText = rawText;
                LineEnding = lineEnding;
                HasLineComment = hasLineComment;
                EndState = endState;
            }

            public string RawText { get; }
            public string LineEnding { get; }
            public bool HasLineComment { get; }
            public LexState EndState { get; }
        }
    }
}
