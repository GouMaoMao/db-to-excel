using System;
using System.Collections.Generic;
using System.Text;

namespace DB2Sheet.Services
{
    /// <summary>表示选区「折叠为1行」变换的结果。</summary>
    internal sealed class SqlFoldResult
    {
        /// <summary>构造折叠结果。</summary>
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
        public bool SkippedLineComments => SkippedLineCommentCount > 0;

        /// <summary>因包含 <c>--</c> 单行注释而跳过折叠的行数。</summary>
        public int SkippedLineCommentCount { get; }
    }

    /// <summary>提供 SQL 编辑器选区的纯托管「按逗号展开为多行」与「折叠为1行」变换。</summary>
    /// <remarks>
    /// 共用单套词法受保护片段扫描逻辑（注释、单/双引号、反引号、方括号标识符），
    /// 不连接数据库、不改变大小写或关键字，选区末尾的单个换行符会原样保留。
    /// </remarks>
    internal static class SqlSelectionTransform
    {
        /// <summary>按选区内的顶层英文逗号展开为多行，保持原大小写与表达式不变。</summary>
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
                if (TryScanProtected(body, i, out int protectedEnd))
                {
                    output.Append(body, i, protectedEnd - i);
                    i = protectedEnd - 1;
                    continue;
                }

                char current = body[i];
                if (current == '(')
                {
                    parenDepth++;
                    output.Append(current);
                    continue;
                }

                if (current == ')')
                {
                    if (parenDepth > 0) parenDepth--;
                    output.Append(current);
                    continue;
                }

                if (current == ',' && parenDepth == 0)
                {
                    hasTopLevelComma = true;
                    output.Append(',');

                    int wsStart = i + 1;
                    int wsEnd = SkipHorizontalWhitespace(body, wsStart);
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

            if (!hasTopLevelComma) return selection;
            output.Append(trailingBreak);
            string result = output.ToString();
            return string.Equals(result, selection, StringComparison.Ordinal) ? selection : result;
        }

        /// <summary>将选区内的非注释行折叠为单行；包含 <c>--</c> 单行注释的整行独立保留原样。</summary>
        public static SqlFoldResult FoldToSingleLine(string selection, string lineBreak = "\n")
        {
            if (string.IsNullOrWhiteSpace(selection))
                return new SqlFoldResult(selection ?? string.Empty, false, 0);

            string eol = string.IsNullOrEmpty(lineBreak) ? "\n" : lineBreak;
            SplitTrailingBreak(selection, out string body, out string trailingBreak);

            // 单遍扫描找出包含真实 -- 行注释的物理行区间，同时保持跨行字面量/块注释不被拆开
            List<string> segments = new List<string>();
            int skippedComments = 0;
            int length = body.Length;
            int groupStart = 0;
            int lineStart = 0;
            int i = 0;
            while (i <= length)
            {
                if (i == length || body[i] == '\r' || body[i] == '\n')
                {
                    int nextStart = i < length && body[i] == '\r' && i + 1 < length && body[i + 1] == '\n' ? i + 2 : i + 1;
                    if (i == length) break;
                    i = nextStart;
                    lineStart = i;
                    continue;
                }

                if (body[i] == '-' && i + 1 < length && body[i + 1] == '-')
                {
                    // 先折叠此前不含 -- 注释的连续区间
                    if (lineStart > groupStart)
                    {
                        int prevEnd = TrimTrailingLineBreak(body, groupStart, lineStart);
                        segments.Add(FoldGroup(body.Substring(groupStart, prevEnd - groupStart)));
                    }

                    int commentEnd = ScanLineComment(body, i);
                    skippedComments++;
                    segments.Add(body.Substring(lineStart, commentEnd - lineStart));
                    int nextAfterBreak = SkipSingleLineBreak(body, commentEnd);
                    groupStart = nextAfterBreak;
                    lineStart = nextAfterBreak;
                    i = nextAfterBreak;
                    continue;
                }

                if (TryScanProtected(body, i, out int protectedEnd))
                {
                    i = protectedEnd;
                    continue;
                }

                i++;
            }

            if (groupStart < length || (segments.Count == 0 && length == 0))
                segments.Add(FoldGroup(body.Substring(groupStart, length - groupStart)));

            string result = string.Join(eol, segments) + trailingBreak;
            bool changed = !string.Equals(result, selection, StringComparison.Ordinal);
            return new SqlFoldResult(changed ? result : selection, changed, skippedComments);
        }

        private static string FoldGroup(string rawGroup)
        {
            if (string.IsNullOrEmpty(rawGroup)) return string.Empty;

            int indentEnd = SkipHorizontalWhitespace(rawGroup, 0);
            StringBuilder output = new StringBuilder(rawGroup.Length);
            output.Append(rawGroup, 0, indentEnd);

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

                bool isBracketIndex = current == '[' && !pendingSpace && hasContent && lastWasValueEnding;
                if (!isBracketIndex && TryScanProtected(rawGroup, i, out int end))
                {
                    if (pendingSpace && hasContent && !SuppressSpaceAfter(lastSignificant, lastWasLiteral))
                        output.Append(' ');
                    output.Append(rawGroup, i, end - i);
                    pendingSpace = false;
                    hasContent = true;
                    lastWasLiteral = true;
                    lastSignificant = '\0';
                    lastWasValueEnding = current == '"' || current == '`' || current == '[';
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

        private static bool SuppressSpaceBefore(char c)
        {
            return c == ',' || c == ')' || c == ']' || c == ';';
        }

        private static bool SuppressSpaceAfter(char lastSignificant, bool lastWasLiteral)
        {
            return !lastWasLiteral && (lastSignificant == '(' || lastSignificant == '[');
        }

        /// <summary>尝试扫描行注释、嵌套块注释、引号字面量或方括号标识符。</summary>
        private static bool TryScanProtected(string text, int start, out int end)
        {
            char current = text[start];
            char next = start + 1 < text.Length ? text[start + 1] : '\0';
            if (current == '-' && next == '-')
            {
                end = ScanLineComment(text, start);
                return true;
            }
            if (current == '/' && next == '*')
            {
                end = ScanBlockComment(text, start);
                return true;
            }
            if (current == '\'' || current == '"' || current == '`')
            {
                end = ScanDelimited(text, start, current, current);
                return true;
            }
            if (current == '[')
            {
                end = ScanDelimited(text, start, '[', ']');
                return true;
            }

            end = start;
            return false;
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

        private static int ScanDelimited(string text, int start, char open, char close)
        {
            int index = start + 1;
            while (index < text.Length)
            {
                if (text[index] == close)
                {
                    if (index + 1 < text.Length && text[index + 1] == close)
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

        private static int TrimTrailingLineBreak(string text, int start, int end)
        {
            if (end - 2 >= start && text[end - 2] == '\r' && text[end - 1] == '\n') return end - 2;
            if (end - 1 >= start && (text[end - 1] == '\n' || text[end - 1] == '\r')) return end - 1;
            return end;
        }

        private static int SkipSingleLineBreak(string text, int index)
        {
            if (index >= text.Length) return index;
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') return index + 2;
            if (text[index] == '\r' || text[index] == '\n') return index + 1;
            return index;
        }

        private static void SplitTrailingBreak(string text, out string body, out string trailingBreak)
        {
            int length = text.Length;
            int trimmed = TrimTrailingLineBreak(text, 0, length);
            body = trimmed == length ? text : text.Substring(0, trimmed);
            trailingBreak = trimmed == length ? string.Empty : text.Substring(trimmed, length - trimmed);
        }

        private static int SkipHorizontalWhitespace(string text, int index)
        {
            while (index < text.Length && (text[index] == ' ' || text[index] == '\t')) index++;
            return index;
        }

        private static int SkipAllWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            return index;
        }
    }
}
