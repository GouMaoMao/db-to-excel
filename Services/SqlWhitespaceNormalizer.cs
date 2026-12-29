using System;
using System.Globalization;

namespace DB2Sheet.Services
{
    /// <summary>仅规范化 SQL 正文中的 Unicode 空格分隔符，避免复制的排版空格被驱动拒绝。</summary>
    /// <remarks>纯文本操作，不修改源文档；引号和注释原文保留，未闭合区域留给既有校验或驱动报错。</remarks>
    internal static class SqlWhitespaceNormalizer
    {
        /// <summary>创建等长的执行文本；没有替换时返回原字符串。</summary>
        /// <param name="sql">原始 SQL，空值保持为空值。</param>
        /// <param name="providerId">用于识别方言转义规则的提供程序标识。</param>
        /// <returns>仅将受保护区域外的 Zs 字符换成 ASCII 空格的文本。</returns>
        public static string Normalize(string sql, string providerId)
        {
            if (string.IsNullOrEmpty(sql)) return sql;
            bool mysql = string.Equals(providerId, "mysql", StringComparison.OrdinalIgnoreCase);
            bool postgres = string.Equals(providerId, "postgresql", StringComparison.OrdinalIgnoreCase);
            bool jdbc = string.Equals(providerId, "jdbc", StringComparison.OrdinalIgnoreCase);
            char[] result = null;
            int index = 0;
            while (index < sql.Length)
            {
                char current = sql[index];
                char next = index + 1 < sql.Length ? sql[index + 1] : '\0';
                if ((current == '-' && next == '-') || ((mysql || jdbc) && current == '#'))
                {
                    while (index < sql.Length && sql[index] != '\r' && sql[index] != '\n') index++;
                    continue;
                }
                if (current == '/' && next == '*')
                {
                    int depth = 1;
                    index += 2;
                    while (index < sql.Length && depth > 0)
                    {
                        if (index + 1 < sql.Length && sql[index] == '/' && sql[index + 1] == '*')
                        {
                            depth++;
                            index += 2;
                        }
                        else if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
                        {
                            depth--;
                            index += 2;
                        }
                        else index++;
                    }
                    continue;
                }
                if (jdbc && (current == 'q' || current == 'Q') && next == '\''
                    && index + 2 < sql.Length && (index == 0 || !IsIdentifierPart(sql[index - 1])))
                {
                    char opening = sql[index + 2];
                    char closing = opening == '[' ? ']' : opening == '(' ? ')' : opening == '{' ? '}' : opening == '<' ? '>' : opening;
                    index += 3;
                    while (index < sql.Length && !(sql[index] == closing && index + 1 < sql.Length && sql[index + 1] == '\'')) index++;
                    index = Math.Min(index + 2, sql.Length);
                    continue;
                }
                if (current == '\'' || current == '"' || current == '`' || current == '[')
                {
                    char closing = current == '[' ? ']' : current;
                    bool backslash = (mysql || jdbc) && current != '[';
                    if (postgres && current == '\'' && index > 0
                        && (sql[index - 1] == 'e' || sql[index - 1] == 'E')
                        && (index < 2 || !IsIdentifierPart(sql[index - 2]))) backslash = true;
                    index++;
                    while (index < sql.Length)
                    {
                        if (backslash && sql[index] == '\\')
                            index = Math.Min(index + 2, sql.Length);
                        else if (sql[index++] == closing)
                        {
                            if (index < sql.Length && sql[index] == closing) index++;
                            else break;
                        }
                    }
                    continue;
                }
                if ((postgres || jdbc) && current == '$' && (index == 0 || !IsIdentifierPart(sql[index - 1])))
                {
                    int end = index + 1;
                    if (end < sql.Length && (char.IsLetter(sql[end]) || sql[end] == '_'))
                    {
                        end++;
                        while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
                    }
                    if (end < sql.Length && sql[end] == '$')
                    {
                        string delimiter = sql.Substring(index, end - index + 1);
                        int close = sql.IndexOf(delimiter, end + 1, StringComparison.Ordinal);
                        index = close < 0 ? sql.Length : close + delimiter.Length;
                        continue;
                    }
                }
                if (current != ' ' && char.GetUnicodeCategory(current) == UnicodeCategory.SpaceSeparator)
                {
                    if (result == null) result = sql.ToCharArray();
                    result[index] = ' ';
                }
                index++;
            }
            return result == null ? sql : new string(result);
        }

        /// <summary>识别引号前缀边界，避免把标识符内部字符当作方言字符串起点。</summary>
        private static bool IsIdentifierPart(char value)
        {
            return char.IsLetterOrDigit(value) || value == '_' || value == '$';
        }
    }
}
