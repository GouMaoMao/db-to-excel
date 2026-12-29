using System;
using System.Collections.Generic;
using System.Drawing;

namespace DB2Sheet.UI.Query
{
    /// <summary>词法记号类型，供编辑器视口高亮与 Excel 着色共用。</summary>
    internal enum SqlTokenKind : byte
    {
        Plain = 0,
        Keyword = 1,
        Comment = 2,
        String = 3,
        Number = 4,
        Variable = 5,
        Identifier = 6
    }

    /// <summary>单行内的一段词法着色记号，起点相对于整份文档。</summary>
    internal struct SqlTokenSpan
    {
        /// <summary>创建词法着色记号。</summary>
        /// <param name="start">整份文档中的起始字符偏移。</param>
        /// <param name="length">字符长度，大于 0。</param>
        /// <param name="kind">词法类别。</param>
        public SqlTokenSpan(int start, int length, SqlTokenKind kind)
        {
            Start = start;
            Length = length;
            Kind = kind;
        }

        /// <summary>获取起始偏移。</summary>
        public int Start { get; }

        /// <summary>获取字符长度。</summary>
        public int Length { get; }

        /// <summary>获取词法类别。</summary>
        public SqlTokenKind Kind { get; }
    }

    /// <summary>提供纯托管 T-SQL 关键字表、行级增量词法状态机及着色区间拆分。</summary>
    /// <remarks>
    /// 查询编辑器与 SQL 工作表美化共用这一份词法规则与关键字表，不依赖 WPF 或 AvalonEdit 程序集。
    /// 支持跨行块注释 /* ... */ 嵌套状态传递、单行注释 --、单引号字符串（含 '' 转义与 N'...'）、
    /// 方括号/双引号/反引号限定标识符及 @/@@ 变量识别。
    /// </remarks>
    internal static class SqlSyntax
    {
        /// <summary>关键字前景色。</summary>
        public static readonly Color KeywordColor = Color.Blue;

        /// <summary>注释前景色。</summary>
        public static readonly Color CommentColor = Color.FromArgb(0, 128, 0);

        /// <summary>字符串字面量前景色。</summary>
        public static readonly Color StringColor = Color.FromArgb(163, 21, 21);

        /// <summary>数字字面量前景色。</summary>
        public static readonly Color NumberColor = Color.FromArgb(9, 134, 88);

        /// <summary>变量与系统变量前景色。</summary>
        public static readonly Color VariableColor = Color.FromArgb(0, 112, 193);

        private static readonly object InitGate = new object();
        private static IReadOnlyList<string> _keywords;
        private static HashSet<string> _keywordSet;

        /// <summary>获取已排序的 T-SQL 关键字只读集合，供代码补全与语法高亮共用。</summary>
        public static IReadOnlyList<string> Keywords
        {
            get
            {
                EnsureInitialized();
                return _keywords;
            }
        }

        /// <summary>预先构建只读关键字集合与哈希索引，可在后台线程调用。</summary>
        public static void WarmUp()
        {
            EnsureInitialized();
        }

        /// <summary>判断文本是否为已登记的 SQL 关键字（忽略大小写）。</summary>
        /// <param name="word">待检查标识符。</param>
        /// <returns>是关键字时为 true。</returns>
        public static bool IsKeyword(string word)
        {
            if (string.IsNullOrEmpty(word)) return false;
            EnsureInitialized();
            return _keywordSet.Contains(word);
        }

        /// <summary>按行进行确定性词法扫描，并输出行末剩余的块注释嵌套深度。</summary>
        /// <param name="text">整份文档文本。</param>
        /// <param name="lineStart">当前行在 <paramref name="text"/> 中的起始偏移。</param>
        /// <param name="lineLength">当前行长度（不含换行符）。</param>
        /// <param name="initialBlockCommentDepth">行首进入时的块注释深度（0 表示正常代码，大于 0 表示处于 /* ... */ 中）。</param>
        /// <param name="output">可选输出容器，追加本行着色记号（仅收集非普通黑色文本）。</param>
        /// <returns>行末退出时的块注释深度（上限 255）。</returns>
        public static int TokenizeLine(
            string text,
            int lineStart,
            int lineLength,
            int initialBlockCommentDepth,
            List<SqlTokenSpan> output)
        {
            if (string.IsNullOrEmpty(text) || lineLength <= 0)
                return Math.Max(0, initialBlockCommentDepth);

            EnsureInitialized();
            int end = Math.Min(text.Length, lineStart + lineLength);
            int index = lineStart;
            int depth = Math.Max(0, initialBlockCommentDepth);

            while (index < end)
            {
                if (depth > 0)
                {
                    int commentStart = index;
                    while (index < end && depth > 0)
                    {
                        if (text[index] == '/' && index + 1 < end && text[index + 1] == '*')
                        {
                            depth = Math.Min(255, depth + 1);
                            index += 2;
                        }
                        else if (text[index] == '*' && index + 1 < end && text[index + 1] == '/')
                        {
                            depth--;
                            index += 2;
                        }
                        else
                        {
                            index++;
                        }
                    }

                    if (output != null && index > commentStart)
                        output.Add(new SqlTokenSpan(commentStart, index - commentStart, SqlTokenKind.Comment));
                    continue;
                }

                char ch = text[index];
                if (char.IsWhiteSpace(ch))
                {
                    index++;
                    continue;
                }

                // 单行注释 --
                if (ch == '-' && index + 1 < end && text[index + 1] == '-')
                {
                    output?.Add(new SqlTokenSpan(index, end - index, SqlTokenKind.Comment));
                    index = end;
                    break;
                }

                // 块注释起始 /*
                if (ch == '/' && index + 1 < end && text[index + 1] == '*')
                {
                    int commentStart = index;
                    depth = 1;
                    index += 2;
                    while (index < end && depth > 0)
                    {
                        if (text[index] == '/' && index + 1 < end && text[index + 1] == '*')
                        {
                            depth = Math.Min(255, depth + 1);
                            index += 2;
                        }
                        else if (text[index] == '*' && index + 1 < end && text[index + 1] == '/')
                        {
                            depth--;
                            index += 2;
                        }
                        else
                        {
                            index++;
                        }
                    }

                    output?.Add(new SqlTokenSpan(commentStart, index - commentStart, SqlTokenKind.Comment));
                    continue;
                }

                // N'...' 或 '...' 字符串字面量
                if (ch == '\'' || ((ch == 'N' || ch == 'n') && index + 1 < end && text[index + 1] == '\''))
                {
                    int strStart = index;
                    index += (ch == '\'') ? 1 : 2;
                    while (index < end)
                    {
                        if (text[index] == '\'')
                        {
                            if (index + 1 < end && text[index + 1] == '\'')
                            {
                                index += 2;
                                continue;
                            }

                            index++;
                            break;
                        }

                        index++;
                    }

                    output?.Add(new SqlTokenSpan(strStart, index - strStart, SqlTokenKind.String));
                    continue;
                }

                // [方括号]、"双引号"、`反引号` 限定标识符（不高亮为关键字）
                if (ch == '[' || ch == '"' || ch == '`')
                {
                    char close = ch == '[' ? ']' : ch;
                    index++;
                    while (index < end)
                    {
                        if (text[index] == close)
                        {
                            if (index + 1 < end && text[index + 1] == close)
                            {
                                index += 2;
                                continue;
                            }

                            index++;
                            break;
                        }

                        index++;
                    }
                    continue;
                }

                // @变量 / @@系统变量
                if (ch == '@')
                {
                    int varStart = index;
                    index++;
                    if (index < end && text[index] == '@') index++;
                    while (index < end && IsWordPart(text[index])) index++;
                    if (index > varStart + 1)
                        output?.Add(new SqlTokenSpan(varStart, index - varStart, SqlTokenKind.Variable));
                    continue;
                }

                // 数字字面量
                if (char.IsDigit(ch))
                {
                    int numStart = index;
                    if (ch == '0' && index + 1 < end && (text[index + 1] == 'x' || text[index + 1] == 'X'))
                    {
                        index += 2;
                        while (index < end && IsHexDigit(text[index])) index++;
                    }
                    else
                    {
                        while (index < end && char.IsDigit(text[index])) index++;
                        if (index < end && text[index] == '.' && index + 1 < end && char.IsDigit(text[index + 1]))
                        {
                            index++;
                            while (index < end && char.IsDigit(text[index])) index++;
                        }
                        if (index < end && (text[index] == 'e' || text[index] == 'E'))
                        {
                            int exp = index + 1;
                            if (exp < end && (text[exp] == '+' || text[exp] == '-')) exp++;
                            if (exp < end && char.IsDigit(text[exp]))
                            {
                                index = exp;
                                while (index < end && char.IsDigit(text[index])) index++;
                            }
                        }
                    }

                    output?.Add(new SqlTokenSpan(numStart, index - numStart, SqlTokenKind.Number));
                    continue;
                }

                // 普通单词（关键字或标识符）
                if (IsWordStart(ch))
                {
                    int wordStart = index;
                    index++;
                    while (index < end && IsWordPart(text[index])) index++;
                    int wordLength = index - wordStart;
                    string word = text.Substring(wordStart, wordLength);
                    if (_keywordSet.Contains(word))
                        output?.Add(new SqlTokenSpan(wordStart, wordLength, SqlTokenKind.Keyword));
                    continue;
                }

                index++;
            }

            return depth;
        }

        /// <summary>判断光标前一个字符是否落在单行注释、块注释或单引号字符串字面量中。</summary>
        /// <param name="text">整份文档文本。</param>
        /// <param name="lineStart">光标所在行的起始偏移。</param>
        /// <param name="caretOffset">当前光标偏移。</param>
        /// <param name="initialBlockCommentDepth">该行行首的块注释深度。</param>
        /// <returns>处于注释或字符串内时返回 true，不弹出补全。</returns>
        public static bool IsInsideLiteralOrComment(
            string text,
            int lineStart,
            int caretOffset,
            int initialBlockCommentDepth)
        {
            if (string.IsNullOrEmpty(text) || caretOffset <= 0 || caretOffset <= lineStart)
                return initialBlockCommentDepth > 0;

            int probe = Math.Min(caretOffset, text.Length) - 1;
            int length = Math.Max(0, probe - lineStart + 1);
            if (length == 0) return initialBlockCommentDepth > 0;

            List<SqlTokenSpan> tokens = new List<SqlTokenSpan>();
            TokenizeLine(text, lineStart, length, initialBlockCommentDepth, tokens);
            for (int index = tokens.Count - 1; index >= 0; index--)
            {
                SqlTokenSpan span = tokens[index];
                if (probe >= span.Start && probe < span.Start + span.Length)
                    return span.Kind == SqlTokenKind.Comment || span.Kind == SqlTokenKind.String;
            }

            return false;
        }

        /// <summary>按 T-SQL 词法定义标出需要改颜色或加粗的区间，供 Excel 工作表美化使用。</summary>
        /// <param name="sql">待着色文本。换行用换行符。为空时不产生区间。</param>
        /// <returns>按出现顺序排列的区间。普通黑色文本不包含在内。</returns>
        public static IReadOnlyList<SqlHighlightSpan> Highlight(string sql)
        {
            if (string.IsNullOrEmpty(sql))
                return Array.Empty<SqlHighlightSpan>();

            List<SqlHighlightSpan> spans = new List<SqlHighlightSpan>();
            List<SqlTokenSpan> lineTokens = new List<SqlTokenSpan>();
            int depth = 0;
            int lineStart = 0;
            int length = sql.Length;

            while (lineStart <= length)
            {
                int lineEnd = sql.IndexOf('\n', lineStart);
                if (lineEnd < 0) lineEnd = length;
                int lineLength = lineEnd - lineStart;
                if (lineLength > 0 && sql[lineEnd - 1] == '\r')
                    lineLength--;

                lineTokens.Clear();
                depth = TokenizeLine(sql, lineStart, lineLength, depth, lineTokens);
                for (int index = 0; index < lineTokens.Count; index++)
                {
                    SqlTokenSpan token = lineTokens[index];
                    Color color;
                    bool bold;
                    if (!TryGetHighlightStyle(token.Kind, out color, out bold)) continue;
                    spans.Add(new SqlHighlightSpan(token.Start, token.Length, color, bold));
                }

                if (lineEnd >= length) break;
                lineStart = lineEnd + 1;
            }

            return spans;
        }

        /// <summary>将词法类型映射为前景颜色与粗体标记。</summary>
        internal static bool TryGetHighlightStyle(SqlTokenKind kind, out Color color, out bool bold)
        {
            switch (kind)
            {
                case SqlTokenKind.Keyword:
                    color = KeywordColor;
                    bold = false;
                    return true;
                case SqlTokenKind.Comment:
                    color = CommentColor;
                    bold = false;
                    return true;
                case SqlTokenKind.String:
                    color = StringColor;
                    bold = false;
                    return true;
                case SqlTokenKind.Number:
                    color = NumberColor;
                    bold = false;
                    return true;
                case SqlTokenKind.Variable:
                    color = VariableColor;
                    bold = false;
                    return true;
                default:
                    color = Color.Black;
                    bold = false;
                    return false;
            }
        }

        private static bool IsWordStart(char ch)
        {
            return ch == '_' || ch == '#' || char.IsLetter(ch);
        }

        private static bool IsWordPart(char ch)
        {
            return ch == '_' || ch == '$' || ch == '#' || char.IsLetterOrDigit(ch);
        }

        private static bool IsHexDigit(char ch)
        {
            return (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
        }

        private static void EnsureInitialized()
        {
            if (_keywords != null && _keywordSet != null) return;
            lock (InitGate)
            {
                if (_keywords != null && _keywordSet != null) return;
                HashSet<string> set = new HashSet<string>(RawKeywords, StringComparer.OrdinalIgnoreCase);
                List<string> list = new List<string>(set);
                list.Sort(StringComparer.OrdinalIgnoreCase);
                _keywordSet = set;
                _keywords = list.AsReadOnly();
            }
        }

        private static readonly string[] RawKeywords =
        {
            "ABS", "ACTION", "ADD", "AFTER", "ALL", "ALTER", "ANALYZE", "AND", "ANY", "APPLY",
            "AS", "ASC", "AUTHORIZATION", "AUTO", "AVG", "BACKUP", "BEGIN", "BETWEEN", "BIGINT",
            "BINARY", "BIT", "BREAK", "BROWSE", "BULK", "BY", "CASCADE", "CASE", "CAST", "CATCH",
            "CEILING", "CHAR", "CHARINDEX", "CHECK", "CHECKPOINT", "CLOSE", "CLUSTERED", "COALESCE",
            "COLLATE", "COLUMN", "COMMIT", "COMPUTE", "CONSTRAINT", "CONTAINS", "CONTAINSTABLE",
            "CONTINUE", "CONVERT", "COUNT", "CREATE", "CROSS", "CURRENT", "CURRENT_DATE",
            "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER", "CURSOR", "DATABASE", "DATE",
            "DATEADD", "DATEDIFF", "DATENAME", "DATEPART", "DATETIME", "DATETIME2", "DAY", "DBCC",
            "DEALLOCATE", "DECIMAL", "DECLARE", "DEFAULT", "DELETE", "DENSE_RANK", "DENY", "DESC",
            "DESCRIBE", "DISK", "DISTINCT", "DISTRIBUTED", "DOUBLE", "DROP", "DUMP", "ELSE", "END",
            "ERRLVL", "ESCAPE", "EXCEPT", "EXEC", "EXECUTE", "EXISTS", "EXIT", "EXPLAIN", "EXPLICIT",
            "EXTERNAL", "FALSE", "FETCH", "FILE", "FILLFACTOR", "FLOAT", "FLOOR", "FOR", "FOREIGN",
            "FREETEXT", "FREETEXTTABLE", "FROM", "FULL", "FUNCTION", "GETDATE", "GETUTCDATE", "GO",
            "GOTO", "GRANT", "GROUP", "HAVING", "HOLDLOCK", "IDENTITY", "IDENTITY_INSERT",
            "IDENTITYCOL", "IF", "IN", "INCLUDE", "INDEX", "INNER", "INSERT", "INT", "INTEGER",
            "INTERSECT", "INTO", "IS", "ISNULL", "JOIN", "JSON", "KEY", "KILL", "LEFT", "LEN",
            "LIKE", "LIMIT", "LINENO", "LOAD", "LOWER", "LTRIM", "MAX", "MERGE", "MIN", "MONEY",
            "MONTH", "NATIONAL", "NCHAR", "NEXT", "NOCHECK", "NOCOUNT", "NONCLUSTERED", "NOT",
            "NULL", "NULLIF", "NUMERIC", "NVARCHAR", "OF", "OFF", "OFFSET", "OFFSETS", "ON", "ONLY",
            "OPEN", "OPENDATASOURCE", "OPENQUERY", "OPENROWSET", "OPENXML", "OPTION", "OR", "ORDER",
            "OUTER", "OUTPUT", "OVER", "PARTITION", "PATH", "PERCENT", "PIVOT", "PLAN", "PRECISION",
            "PRIMARY", "PRINT", "PROC", "PROCEDURE", "PUBLIC", "RAISERROR", "RANK", "READ",
            "READTEXT", "REAL", "RECONFIGURE", "RECURSIVE", "REFERENCES", "REPLICATION", "REPLACE",
            "RESTORE", "RESTRICT", "RETURN", "REVERT", "REVOKE", "RIGHT", "ROLLBACK", "ROOT",
            "ROUND", "ROW_NUMBER", "ROWCOUNT", "ROWGUIDCOL", "ROWS", "RTRIM", "RULE", "SAVE",
            "SCHEMA", "SECURITYAUDIT", "SELECT", "SEMANTICKEYPHRASETABLE",
            "SEMANTICSIMILARITYDETAILSTABLE", "SEMANTICSIMILARITYTABLE", "SESSION_USER", "SET",
            "SETUSER", "SHOW", "SHUTDOWN", "SMALLINT", "SOME", "STATISTICS", "SUBSTRING", "SUM",
            "SYSTEM_USER", "TABLE", "TABLESAMPLE", "TEXT", "TEXTSIZE", "THEN", "THROW", "TIES",
            "TIME", "TINYINT", "TO", "TOP", "TRAN", "TRANSACTION", "TRIGGER", "TRIM", "TRUE",
            "TRUNCATE", "TRY", "TRY_CAST", "TRY_CONVERT", "TSEQUAL", "UNION", "UNIQUE",
            "UNIQUEIDENTIFIER", "UNPIVOT", "UPDATE", "UPDATETEXT", "UPPER", "USE", "USER", "USING",
            "VALUES", "VARBINARY", "VARCHAR", "VARYING", "VIEW", "WAITFOR", "WHEN", "WHERE",
            "WHILE", "WITH", "WITHIN", "WRITETEXT", "XML", "YEAR"
        };
    }

    /// <summary>T-SQL 定义标出的一段原文。起点从 0 开始，长度含该段全部字符。</summary>
    internal struct SqlHighlightSpan
    {
        /// <summary>创建一段着色区间。</summary>
        /// <param name="start">在源文本中的起点，从 0 开始。</param>
        /// <param name="length">字符数。调用方保证大于 0。</param>
        /// <param name="color">字体颜色，不含透明度。</param>
        /// <param name="bold">该段是否加粗。</param>
        public SqlHighlightSpan(int start, int length, Color color, bool bold)
        {
            Start = start;
            Length = length;
            Color = color;
            Bold = bold;
        }

        /// <summary>获取起点，从 0 开始。</summary>
        public int Start { get; }

        /// <summary>获取字符数。</summary>
        public int Length { get; }

        /// <summary>获取字体颜色。</summary>
        public Color Color { get; }

        /// <summary>获取该段是否加粗。</summary>
        public bool Bold { get; }
    }
}
