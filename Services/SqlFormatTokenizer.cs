using System;
using System.Collections.Generic;

namespace DB2Sheet.Services
{
    /// <summary>SQL 格式化词法单元类别。</summary>
    internal enum SqlFormatTokenKind
    {
        /// <summary>未加引号的标识符或关键字。</summary>
        Word,

        /// <summary>整数、小数、科学计数法或十六进制数值字面量。</summary>
        Number,

        /// <summary>单引号、前缀引号、q 引用或美元符号字符串字面量。</summary>
        StringLiteral,

        /// <summary>双引号、反引号或 T-SQL 方括号引号标识符。</summary>
        QuotedIdentifier,

        /// <summary>模板变量或参数占位符（如 <c>${bizdate}</c>、<c>@p</c>、<c>:p</c>、<c>$1</c>）。</summary>
        Variable,

        /// <summary>单行注释（<c>-- ...</c>，不含行尾换行）。</summary>
        LineComment,

        /// <summary>块注释（<c>/* ... */</c>，支持嵌套与优化器 Hint）。</summary>
        BlockComment,

        /// <summary>单字符或多字符运算符及无法归类的原始符号。</summary>
        Operator,

        /// <summary>左圆括号 <c>(</c>。</summary>
        LeftParen,

        /// <summary>右圆括号 <c>)</c>。</summary>
        RightParen,

        /// <summary>数组下标左方括号 <c>[</c>。</summary>
        LeftBracket,

        /// <summary>数组下标右方括号 <c>]</c>。</summary>
        RightBracket,

        /// <summary>逗号 <c>,</c>。</summary>
        Comma,

        /// <summary>分号 <c>;</c>。</summary>
        Semicolon,

        /// <summary>点号 <c>.</c>。</summary>
        Dot
    }

    /// <summary>保留原始文本与前导空白统计的不可变 SQL 词法单元。</summary>
    internal sealed class SqlFormatToken
    {
        /// <summary>构造一个词法单元。</summary>
        /// <param name="kind">词法类别。</param>
        /// <param name="text">源 SQL 中的原始文本片段。</param>
        /// <param name="newlinesBefore">该单元前连续空白中的换行个数。</param>
        /// <param name="hadWhitespaceBefore">该单元前是否存在任意空白字符。</param>
        /// <param name="isHint">是否为以 <c>/*+</c> 开头的优化器 Hint 块注释。</param>
        /// <param name="startOffset">该单元在源 SQL 字符串中的起始字符偏移。</param>
        public SqlFormatToken(
            SqlFormatTokenKind kind,
            string text,
            int newlinesBefore,
            bool hadWhitespaceBefore,
            bool isHint = false,
            int startOffset = 0)
        {
            Kind = kind;
            Text = text;
            NewlinesBefore = newlinesBefore;
            HadWhitespaceBefore = hadWhitespaceBefore;
            IsHint = isHint;
            StartOffset = startOffset;
        }

        /// <summary>词法类别。</summary>
        public SqlFormatTokenKind Kind { get; }

        /// <summary>原始文本片段，格式化时非关键字部分原样输出。</summary>
        public string Text { get; }

        /// <summary>当前单元之前的换行数：0 表示同行，1 表示换行，≥2 表示前面有空行。</summary>
        public int NewlinesBefore { get; }

        /// <summary>当前单元之前是否存在空白字符。</summary>
        public bool HadWhitespaceBefore { get; }

        /// <summary>是否为优化器 Hint（<c>/*+ ... */</c>）。</summary>
        public bool IsHint { get; }

        /// <summary>该单元在源 SQL 字符串中的 0-based 起始字符偏移。</summary>
        public int StartOffset { get; }

        /// <summary>该单元在源 SQL 字符串中的独占结束字符偏移。</summary>
        public int EndOffset
        {
            get { return StartOffset + (Text == null ? 0 : Text.Length); }
        }

        /// <summary>判断是否为与指定关键字大小写无关匹配的 <see cref="SqlFormatTokenKind.Word"/>。</summary>
        /// <param name="keyword">大写或任意大小写的关键字。</param>
        public bool IsKeyword(string keyword)
        {
            return Kind == SqlFormatTokenKind.Word
                && string.Equals(Text, keyword, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断是否为注释单元。</summary>
        public bool IsComment
        {
            get { return Kind == SqlFormatTokenKind.LineComment || Kind == SqlFormatTokenKind.BlockComment; }
        }
    }

    /// <summary>零依赖、无损的多方言 SQL 词法分析器。</summary>
    /// <remarks>
    /// 仅在内存中顺序扫描字符串，不产生外部副作用；未闭合的字符串或块注释安全消费至输入末尾，不抛异常、不丢失字符。
    /// </remarks>
    internal sealed class SqlFormatTokenizer
    {
        private static readonly string[] ThreeCharOperators =
        {
            "->>", "#>>", "<=>", "!~*", "||/"
        };

        private static readonly string[] TwoCharOperators =
        {
            "->", "#>", "::", "||", "!=", "<>", "<=", ">=", ":=", "=>",
            "~*", "!~", "@>", "<@", "?&", "?|", "<<", ">>", "&&",
            "+=", "-=", "*=", "/="
        };

        /// <summary>将 SQL 文本切分为无损词法单元序列（不含纯空白单元）。</summary>
        /// <param name="sql">待切分 SQL。</param>
        /// <returns>按源顺序排列的词法单元列表。</returns>
        public static List<SqlFormatToken> Tokenize(string sql)
        {
            List<SqlFormatToken> tokens = new List<SqlFormatToken>();
            if (string.IsNullOrEmpty(sql))
                return tokens;

            int length = sql.Length;
            int index = 0;

            while (index < length)
            {
                bool hadWhitespace = false;
                int newlines = 0;

                while (index < length && char.IsWhiteSpace(sql[index]))
                {
                    hadWhitespace = true;
                    char ws = sql[index];
                    if (ws == '\r')
                    {
                        newlines++;
                        if (index + 1 < length && sql[index + 1] == '\n')
                            index++;
                    }
                    else if (ws == '\n')
                    {
                        newlines++;
                    }
                    index++;
                }

                if (index >= length)
                    break;

                int tokenStart = index;
                SqlFormatToken prev = tokens.Count > 0 ? tokens[tokens.Count - 1] : null;
                char current = sql[index];
                char next = index + 1 < length ? sql[index + 1] : '\0';

                // 单行注释 --
                if (current == '-' && next == '-')
                {
                    int start = index;
                    index += 2;
                    while (index < length && sql[index] != '\r' && sql[index] != '\n')
                        index++;
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.LineComment, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // 块注释 /* ... */（支持嵌套）
                if (current == '/' && next == '*')
                {
                    int start = index;
                    bool isHint = index + 2 < length && sql[index + 2] == '+';
                    int depth = 1;
                    index += 2;
                    while (index < length && depth > 0)
                    {
                        if (sql[index] == '/' && index + 1 < length && sql[index + 1] == '*')
                        {
                            depth++;
                            index += 2;
                        }
                        else if (sql[index] == '*' && index + 1 < length && sql[index + 1] == '/')
                        {
                            depth--;
                            index += 2;
                        }
                        else
                        {
                            index++;
                        }
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.BlockComment, sql.Substring(start, index - start), newlines, hadWhitespace, isHint, tokenStart));
                    continue;
                }

                // 模板变量 ${...}
                if (current == '$' && next == '{')
                {
                    int start = index;
                    int braceDepth = 1;
                    index += 2;
                    while (index < length && braceDepth > 0)
                    {
                        if (sql[index] == '{') braceDepth++;
                        else if (sql[index] == '}') braceDepth--;
                        index++;
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Variable, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // PostgreSQL / DuckDB 美元引号字符串 $$...$$ 或 $tag$...$tag$
                if (current == '$' && TryReadDollarQuoted(sql, index, out int dollarEnd))
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.StringLiteral, sql.Substring(index, dollarEnd - index), newlines, hadWhitespace, false, tokenStart));
                    index = dollarEnd;
                    continue;
                }

                // 参数变量 $1 / $name
                if (current == '$' && index + 1 < length && (char.IsDigit(next) || IsIdentifierStart(next)))
                {
                    int start = index;
                    index++;
                    if (char.IsDigit(sql[index]))
                    {
                        while (index < length && char.IsDigit(sql[index]))
                            index++;
                    }
                    else
                    {
                        while (index < length && IsIdentifierPart(sql[index]))
                            index++;
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Variable, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // 参数变量 @@var / @var（避免吞掉 @> / @< 运算符）
                if (current == '@')
                {
                    if (next == '@' && index + 2 < length && IsIdentifierStart(sql[index + 2]))
                    {
                        int start = index;
                        index += 2;
                        while (index < length && IsIdentifierPart(sql[index]))
                            index++;
                        tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Variable, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                        continue;
                    }
                    if (index + 1 < length && IsIdentifierStart(next))
                    {
                        int start = index;
                        index++;
                        while (index < length && IsIdentifierPart(sql[index]))
                            index++;
                        tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Variable, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                        continue;
                    }
                }

                // 参数变量 :param（排除 ::、:= 及紧贴前一个值后的冒号）
                if (current == ':' && next != ':' && next != '=' && index + 1 < length && IsIdentifierStart(next)
                    && (hadWhitespace || prev == null || !IsValueLikeEnding(prev)))
                {
                    int start = index;
                    index++;
                    while (index < length && IsIdentifierPart(sql[index]))
                    {
                        if (sql[index] == '#' && index + 1 < length && sql[index + 1] == '>')
                            break;
                        index++;
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Variable, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // Oracle / JDBC q'[...]' 字符串
                if ((current == 'q' || current == 'Q') && next == '\'' && index + 2 < length)
                {
                    int start = index;
                    char open = sql[index + 2];
                    char close = GetQQuoteClosing(open);
                    index += 3;
                    while (index < length)
                    {
                        if (sql[index] == close && index + 1 < length && sql[index + 1] == '\'')
                        {
                            index += 2;
                            break;
                        }
                        index++;
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.StringLiteral, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // 带前缀单引号字符串 N'...' / E'...' / B'...' / X'...' / R'...' / U&'...'
                if (TryReadPrefixedString(sql, index, out int prefStringEnd))
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.StringLiteral, sql.Substring(index, prefStringEnd - index), newlines, hadWhitespace, false, tokenStart));
                    index = prefStringEnd;
                    continue;
                }

                // 普通单引号字符串 '...'
                if (current == '\'')
                {
                    int end = ScanSingleQuoted(sql, index);
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.StringLiteral, sql.Substring(index, end - index), newlines, hadWhitespace, false, tokenStart));
                    index = end;
                    continue;
                }

                // 双引号标识符 "..."
                if (current == '"')
                {
                    int end = ScanDelimited(sql, index, '"');
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.QuotedIdentifier, sql.Substring(index, end - index), newlines, hadWhitespace, false, tokenStart));
                    index = end;
                    continue;
                }

                // 反引号标识符 `...`
                if (current == '`')
                {
                    int end = ScanDelimited(sql, index, '`');
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.QuotedIdentifier, sql.Substring(index, end - index), newlines, hadWhitespace, false, tokenStart));
                    index = end;
                    continue;
                }

                // 方括号：紧贴前值时视为数组下标，否则视为 T-SQL 引号标识符
                if (current == '[')
                {
                    bool isArraySubscript = !hadWhitespace && prev != null && IsValueLikeEnding(prev);
                    if (isArraySubscript)
                    {
                        tokens.Add(new SqlFormatToken(SqlFormatTokenKind.LeftBracket, "[", newlines, hadWhitespace, false, tokenStart));
                        index++;
                    }
                    else
                    {
                        int end = ScanDelimited(sql, index, ']');
                        tokens.Add(new SqlFormatToken(SqlFormatTokenKind.QuotedIdentifier, sql.Substring(index, end - index), newlines, hadWhitespace, false, tokenStart));
                        index = end;
                    }
                    continue;
                }

                if (current == ']')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.RightBracket, "]", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }

                // 基础分隔符
                if (current == '(')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.LeftParen, "(", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }
                if (current == ')')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.RightParen, ")", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }
                if (current == ',')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Comma, ",", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }
                if (current == ';')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Semicolon, ";", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }

                // 数值字面量（含 0x1A、123.45、1e-5、独立 .5）
                if (char.IsDigit(current)
                    || (current == '.' && char.IsDigit(next) && (hadWhitespace || prev == null || !IsValueLikeEnding(prev))))
                {
                    int end = ScanNumber(sql, index);
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Number, sql.Substring(index, end - index), newlines, hadWhitespace, false, tokenStart));
                    index = end;
                    continue;
                }

                if (current == '.')
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Dot, ".", newlines, hadWhitespace, false, tokenStart));
                    index++;
                    continue;
                }

                // 多字符运算符（必须在 Word 与单字符运算符前检查）
                if (TryMatchOperator(sql, index, ThreeCharOperators, out string op3))
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Operator, op3, newlines, hadWhitespace, false, tokenStart));
                    index += op3.Length;
                    continue;
                }
                if (TryMatchOperator(sql, index, TwoCharOperators, out string op2))
                {
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Operator, op2, newlines, hadWhitespace, false, tokenStart));
                    index += op2.Length;
                    continue;
                }

                // 标识符或关键字（允许 # 开头的临时表名）
                if (IsIdentifierStart(current) || current == '#')
                {
                    int start = index;
                    index++;
                    while (index < length && IsIdentifierPart(sql[index]))
                    {
                        if (sql[index] == '#' && index + 1 < length && sql[index + 1] == '>')
                            break;
                        index++;
                    }
                    tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Word, sql.Substring(start, index - start), newlines, hadWhitespace, false, tokenStart));
                    continue;
                }

                // 单字符运算符或其他未识别符号，原样保留确保 100% 无损
                tokens.Add(new SqlFormatToken(SqlFormatTokenKind.Operator, current.ToString(), newlines, hadWhitespace, false, tokenStart));
                index++;
            }

            return tokens;
        }

        private static bool TryReadDollarQuoted(string sql, int start, out int end)
        {
            end = start;
            int pos = start + 1;
            if (pos < sql.Length && (char.IsLetter(sql[pos]) || sql[pos] == '_'))
            {
                pos++;
                while (pos < sql.Length && (char.IsLetterOrDigit(sql[pos]) || sql[pos] == '_'))
                    pos++;
            }

            if (pos < sql.Length && sql[pos] == '$')
            {
                string delimiter = sql.Substring(start, pos - start + 1);
                int close = sql.IndexOf(delimiter, pos + 1, StringComparison.Ordinal);
                end = close < 0 ? sql.Length : close + delimiter.Length;
                return true;
            }

            return false;
        }

        private static bool TryReadPrefixedString(string sql, int start, out int end)
        {
            end = start;
            char c = sql[start];
            char next = start + 1 < sql.Length ? sql[start + 1] : '\0';
            if ((c == 'n' || c == 'N' || c == 'e' || c == 'E' || c == 'b' || c == 'B'
                 || c == 'x' || c == 'X' || c == 'r' || c == 'R') && next == '\'')
            {
                end = ScanSingleQuoted(sql, start + 1);
                return true;
            }
            if ((c == 'u' || c == 'U') && next == '&' && start + 2 < sql.Length && sql[start + 2] == '\'')
            {
                end = ScanSingleQuoted(sql, start + 2);
                return true;
            }
            return false;
        }

        private static int ScanSingleQuoted(string sql, int quoteStart)
        {
            int length = sql.Length;
            int i = quoteStart + 1;
            while (i < length)
            {
                char ch = sql[i];
                if (ch == '\\' && i + 1 < length && (sql[i + 1] == '\'' || sql[i + 1] == '\\'))
                {
                    i += 2;
                    continue;
                }
                if (ch == '\'')
                {
                    if (i + 1 < length && sql[i + 1] == '\'')
                    {
                        i += 2;
                        continue;
                    }
                    return i + 1;
                }
                i++;
            }
            return length;
        }

        private static int ScanDelimited(string sql, int openStart, char closing)
        {
            int length = sql.Length;
            int i = openStart + 1;
            while (i < length)
            {
                if (sql[i] == closing)
                {
                    if (i + 1 < length && sql[i + 1] == closing)
                    {
                        i += 2;
                        continue;
                    }
                    return i + 1;
                }
                i++;
            }
            return length;
        }

        private static int ScanNumber(string sql, int start)
        {
            int length = sql.Length;
            int i = start;

            if (sql[i] == '0' && i + 1 < length && (sql[i + 1] == 'x' || sql[i + 1] == 'X'))
            {
                i += 2;
                while (i < length && IsHexDigit(sql[i]))
                    i++;
                return i;
            }

            while (i < length && char.IsDigit(sql[i]))
                i++;

            if (i < length && sql[i] == '.' && (i + 1 >= length || sql[i + 1] != '.'))
            {
                // 若前面已读取数字，仅在后续为数字时把小数点并入数值；否则保留点号给后续逻辑
                if (i == start || (i + 1 < length && char.IsDigit(sql[i + 1])))
                {
                    i++;
                    while (i < length && char.IsDigit(sql[i]))
                        i++;
                }
            }

            if (i < length && (sql[i] == 'e' || sql[i] == 'E'))
            {
                int expPos = i + 1;
                if (expPos < length && (sql[expPos] == '+' || sql[expPos] == '-'))
                    expPos++;
                if (expPos < length && char.IsDigit(sql[expPos]))
                {
                    i = expPos;
                    while (i < length && char.IsDigit(sql[i]))
                        i++;
                }
            }

            return i;
        }

        private static bool TryMatchOperator(string sql, int start, string[] candidates, out string matched)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                string op = candidates[i];
                if (start + op.Length <= sql.Length
                    && string.CompareOrdinal(sql, start, op, 0, op.Length) == 0)
                {
                    matched = op;
                    return true;
                }
            }
            matched = null;
            return false;
        }

        private static char GetQQuoteClosing(char open)
        {
            switch (open)
            {
                case '[': return ']';
                case '(': return ')';
                case '{': return '}';
                case '<': return '>';
                default: return open;
            }
        }

        private static bool IsValueLikeEnding(SqlFormatToken token)
        {
            switch (token.Kind)
            {
                case SqlFormatTokenKind.Word:
                case SqlFormatTokenKind.QuotedIdentifier:
                case SqlFormatTokenKind.Number:
                case SqlFormatTokenKind.Variable:
                case SqlFormatTokenKind.RightParen:
                case SqlFormatTokenKind.RightBracket:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsIdentifierStart(char ch)
        {
            return char.IsLetter(ch) || ch == '_' || ch > 127;
        }

        private static bool IsIdentifierPart(char ch)
        {
            return char.IsLetterOrDigit(ch) || ch == '_' || ch == '$' || ch == '#' || ch > 127;
        }

        private static bool IsHexDigit(char ch)
        {
            return (ch >= '0' && ch <= '9')
                || (ch >= 'a' && ch <= 'f')
                || (ch >= 'A' && ch <= 'F');
        }
    }
}
