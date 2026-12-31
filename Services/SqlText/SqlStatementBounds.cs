using System;
using System.Collections.Generic;

namespace DB2Sheet.Services
{
    /// <summary>一条可折叠区域在文档中的起止偏移。</summary>
    internal struct SqlFoldSpan
    {
        /// <summary>创建一段折叠范围。起点含在打开记号上，终点在关闭记号之后。</summary>
        /// <param name="start">打开记号的偏移。</param>
        /// <param name="end">关闭记号之后的偏移。</param>
        public SqlFoldSpan(int start, int end)
        {
            Start = start;
            End = end;
        }

        /// <summary>打开记号的偏移。</summary>
        public int Start { get; }

        /// <summary>关闭记号之后的偏移。</summary>
        public int End { get; }
    }

    /// <summary>按分号划定光标所在的一条 SQL，并找出跨行括号和块注释。</summary>
    /// <remarks>
    /// 分号、括号在 <c>--</c> 注释、<c>/* */</c> 或引号字符串里时不当结构符号。
    /// 光标在分号后面、又还没换行，且中间只有空白或注释时，这段收在该分号，用分号前面的语句。
    /// 已经换行，或同一行在分号后面写出了下一条正文时，才从分号后面另起一段。
    /// 补全和执行共用这一份扫描，避免两处对「当前语句」理解不一致。
    /// </remarks>
    internal static class SqlStatementBounds
    {
        /// <summary>找出包含光标的那一段，不含两侧的分号。</summary>
        /// <param name="text">编辑器文档。为空时当成空文本。</param>
        /// <param name="caret">光标偏移。超出文本时按末尾处理。</param>
        /// <param name="start">这段的起点，含前导空白。</param>
        /// <param name="end">这段的终点，不含结尾分号。后面没有分号时为文本长度。</param>
        /// <remarks>光标紧挨在分号后面且仍在同一行时，终点就是这个分号，不把起点挪到它后面。</remarks>
        public static void Find(string text, int caret, out int start, out int end)
        {
            if (text == null) text = string.Empty;
            if (caret < 0) caret = 0;
            if (caret > text.Length) caret = text.Length;
            start = 0;
            end = text.Length;
            int index = 0;
            while (index < text.Length)
            {
                char current = text[index];
                if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    index += 2;
                    while (index < text.Length && text[index] != '\n') index++;
                    continue;
                }

                if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    index += 2;
                    while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/')) index++;
                    index = index + 1 < text.Length ? index + 2 : text.Length;
                    continue;
                }

                if (current == '\'' || current == '"')
                {
                    index = SkipQuoted(text, index, current);
                    continue;
                }

                if (current == ';')
                {
                    if (index < caret && !CaretStaysWithStatement(text, index, caret))
                        start = index + 1;
                    else
                    {
                        end = index;
                        return;
                    }
                }

                index++;
            }
        }

        /// <summary>分号和光标之间是否还停在这一条上。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="semicolon">分号的偏移。</param>
        /// <param name="caret">光标偏移，已经在分号之后。</param>
        /// <returns>没换行，且中间只有空白或注释时为 true。出现换行或下一条正文时为 false。</returns>
        private static bool CaretStaysWithStatement(string text, int semicolon, int caret)
        {
            int index = semicolon + 1;
            while (index < caret)
            {
                char current = text[index];
                if (current == '\n' || current == '\r') return false;
                if (char.IsWhiteSpace(current))
                {
                    index++;
                    continue;
                }

                if (current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    index += 2;
                    while (index < text.Length && text[index] != '\n' && text[index] != '\r')
                    {
                        if (index >= caret) return true;
                        index++;
                    }

                    if (index >= caret) return true;
                    return false;
                }

                if (current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    index += 2;
                    while (index + 1 < text.Length && !(text[index] == '*' && text[index + 1] == '/'))
                    {
                        if (index >= caret) return true;
                        if (text[index] == '\n' || text[index] == '\r') return false;
                        index++;
                    }

                    if (index >= caret) return true;
                    index = index + 1 < text.Length ? index + 2 : text.Length;
                    continue;
                }

                return false;
            }

            return true;
        }

        /// <summary>这段去掉注释后是否只剩空白。这样的段不送去执行。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="start">段起点。</param>
        /// <param name="end">段终点，不含该位置。</param>
        /// <returns>没有可执行文字时为 true。引号字符串算有内容。</returns>
        public static bool IsBlank(string text, int start, int end)
        {
            if (string.IsNullOrEmpty(text) || end <= start) return true;
            if (start < 0) start = 0;
            if (end > text.Length) end = text.Length;
            int index = start;
            while (index < end)
            {
                char current = text[index];
                if (current == '-' && index + 1 < end && text[index + 1] == '-')
                {
                    index += 2;
                    while (index < end && text[index] != '\n') index++;
                    continue;
                }

                if (current == '/' && index + 1 < end && text[index + 1] == '*')
                {
                    index += 2;
                    while (index + 1 < end && !(text[index] == '*' && text[index + 1] == '/')) index++;
                    index = index + 1 < end ? index + 2 : end;
                    continue;
                }

                if (current == '\'' || current == '"')
                    return false;
                if (!char.IsWhiteSpace(current))
                    return false;
                index++;
            }

            return true;
        }

        /// <summary>收集跨行的圆括号和块注释，供编辑器折叠。同一行内的不收。</summary>
        /// <param name="text">编辑器文档。为空时没有折叠。</param>
        /// <returns>按起点排序的折叠范围。不成对的括号不收。</returns>
        public static List<SqlFoldSpan> CollectFolds(string text)
        {
            List<SqlFoldSpan> folds = new List<SqlFoldSpan>();
            if (string.IsNullOrEmpty(text)) return folds;
            Stack<int> parens = new Stack<int>();
            int commentStart = -1;
            int index = 0;
            while (index < text.Length)
            {
                char current = text[index];
                if (commentStart < 0 && current == '-' && index + 1 < text.Length && text[index + 1] == '-')
                {
                    index += 2;
                    while (index < text.Length && text[index] != '\n') index++;
                    continue;
                }

                if (commentStart < 0 && current == '/' && index + 1 < text.Length && text[index + 1] == '*')
                {
                    commentStart = index;
                    index += 2;
                    continue;
                }

                if (commentStart >= 0)
                {
                    if (current == '*' && index + 1 < text.Length && text[index + 1] == '/')
                    {
                        AddFold(folds, text, commentStart, index + 2);
                        commentStart = -1;
                        index += 2;
                        continue;
                    }

                    index++;
                    continue;
                }

                if (current == '\'' || current == '"')
                {
                    index = SkipQuoted(text, index, current);
                    continue;
                }

                if (current == '(')
                {
                    parens.Push(index);
                    index++;
                    continue;
                }

                if (current == ')' && parens.Count > 0)
                {
                    AddFold(folds, text, parens.Pop(), index + 1);
                    index++;
                    continue;
                }

                index++;
            }

            folds.Sort(CompareFold);
            return folds;
        }

        private static void AddFold(List<SqlFoldSpan> folds, string text, int start, int end)
        {
            if (end <= start + 1) return;
            if (LineAt(text, start) == LineAt(text, end - 1)) return;
            folds.Add(new SqlFoldSpan(start, end));
        }

        private static int LineAt(string text, int offset)
        {
            int line = 1;
            int limit = offset < text.Length ? offset : text.Length;
            for (int index = 0; index < limit; index++)
            {
                if (text[index] == '\n') line++;
            }

            return line;
        }

        private static int CompareFold(SqlFoldSpan left, SqlFoldSpan right)
        {
            return left.Start.CompareTo(right.Start);
        }

        private static int SkipQuoted(string text, int index, char quote)
        {
            index++;
            while (index < text.Length)
            {
                if (text[index] != quote)
                {
                    index++;
                    continue;
                }

                if (index + 1 < text.Length && text[index + 1] == quote)
                {
                    index += 2;
                    continue;
                }

                return index + 1;
            }

            return text.Length;
        }
    }
}
