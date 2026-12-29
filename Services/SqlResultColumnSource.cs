using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>为不提供来源元数据的 JDBC 驱动解析保守的单表 SELECT 投影。</summary>
    /// <remarks>
    /// 仅从语法中确定直接字段的来源，不查询数据库、不修改 SQL。
    /// 不处理 CTE、连接、集合查询、多语句、派生表或混合星号；计算列保持未知。
    /// WHERE 内的子查询不改变外层投影来源。最终注释仍须由目录确认。
    /// </remarks>
    internal static class SqlResultColumnSource
    {
        private static readonly Regex Lexeme = new Regex(
            @"\G(?:\s+|--[^\r\n]*|/\*(?:[^*]|\*(?!/))*\*/|'(?:''|[^'])*'|""(?:""""|[^""])*""|`(?:``|[^`])*`|\[(?:\]\]|[^\]])*\]|[\p{L}_][\p{L}\p{N}_$]*|[0-9]+|.)",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> TailClauses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "where", "group", "having", "order", "limit", "offset", "fetch"
        };
        private static readonly HashSet<string> ExpressionWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "null", "true", "false", "not", "binary", "current", "user", "session_user", "system_user",
            "localtime", "localtimestamp", "sysdate", "systimestamp", "utc_date", "utc_time", "utc_timestamp"
        };

        /// <summary>返回补全了确定来源的结果列；不支持的语法原样返回。</summary>
        /// <param name="sql">实际执行的完整语句，含原始换行。</param>
        /// <param name="columns">驱动返回的有序结果列。</param>
        /// <param name="defaultScope">活动目录或架构，不从 JDBC URL 推测。</param>
        public static IReadOnlyList<ResultColumn> Resolve(
            string sql, IReadOnlyList<ResultColumn> columns, string defaultScope)
        {
            List<Token> tokens = Tokenize(sql);
            if (tokens == null || tokens.Count < 4 || !tokens[0].Is("select")) return columns;
            int depth = 0;
            int from = -1;
            for (int i = 1; i < tokens.Count; i++)
            {
                if (tokens[i].Is("union") || tokens[i].Is("intersect") || tokens[i].Is("except")) return columns;
                if (tokens[i].Text == "(") depth++;
                else if (tokens[i].Text == ")") { if (--depth < 0) return columns; }
                else if (depth == 0 && tokens[i].Is("from") && from < 0) from = i;
            }
            if (depth != 0 || from < 2) return columns;

            int cursor = from + 1;
            List<string> table = ReadName(tokens, ref cursor, false);
            if (table.Count == 0 || table.Count > 3) return columns;
            string alias = null;
            if (cursor < tokens.Count && tokens[cursor].Is("as"))
            {
                cursor++;
                if (cursor >= tokens.Count || !tokens[cursor].Identifier) return columns;
                alias = tokens[cursor++].Text;
            }
            else if (cursor < tokens.Count && tokens[cursor].Identifier && !TailClauses.Contains(tokens[cursor].Text))
            {
                alias = tokens[cursor++].Text;
            }
            if (cursor < tokens.Count && !TailClauses.Contains(tokens[cursor].Text)) return columns;

            int start = tokens.Count > 1 && (tokens[1].Is("distinct") || tokens[1].Is("all")) ? 2 : 1;
            var projections = new List<List<Token>>();
            var current = new List<Token>();
            depth = 0;
            for (int i = start; i < from; i++)
            {
                if (tokens[i].Text == "," && depth == 0)
                {
                    if (current.Count == 0) return columns;
                    projections.Add(current);
                    current = new List<Token>();
                }
                else
                {
                    current.Add(tokens[i]);
                    if (tokens[i].Text == "(") depth++;
                    if (tokens[i].Text == ")") depth--;
                }
            }
            if (current.Count == 0) return columns;
            projections.Add(current);

            var names = projections.Select(p => DirectColumn(p, table, alias)).ToList();
            bool star = names.Count == 1 && names[0] == "*";
            if ((!star && names.Count != columns.Count) || (!star && names.Contains("*"))) return columns;
            string scope = table.Count >= 2 ? table[0] : defaultScope;
            if (string.IsNullOrWhiteSpace(scope)) return columns;
            string schema = table.Count == 3 ? table[1] : string.Empty;
            var resolved = new List<ResultColumn>(columns.Count);
            for (int i = 0; i < columns.Count; i++)
            {
                ResultColumn column = columns[i];
                string source = star ? column?.Name : names[i];
                resolved.Add(column == null || column.HasSourceColumn || column.CommentMetadataAvailable || source == null
                    ? column
                    : new ResultColumn(column.Name, column.GetDataType(), sourceCatalog: scope,
                        sourceSchema: schema, sourceTable: table[table.Count - 1], sourceColumn: source));
            }
            return resolved.AsReadOnly();
        }

        /// <summary>只接受直接字段及可选别名；函数、运算及字符串投影不继承字段注释。</summary>
        private static string DirectColumn(List<Token> tokens, List<string> table, string alias)
        {
            int cursor = 0;
            List<string> name = ReadName(tokens, ref cursor, true);
            if (name.Count == 0) return null;
            if (cursor < tokens.Count && tokens[cursor].Is("as")) cursor++;
            if (cursor < tokens.Count && tokens[cursor].Identifier) cursor++;
            if (cursor != tokens.Count) return null;
            if (name.Count > 1)
            {
                var qualifier = name.Take(name.Count - 1).ToList();
                bool matches = qualifier.Count == 1
                    && (string.Equals(qualifier[0], alias, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(qualifier[0], table.Last(), StringComparison.OrdinalIgnoreCase));
                if (!matches && !qualifier.SequenceEqual(table, StringComparer.OrdinalIgnoreCase)) return null;
            }
            return name.Last();
        }

        /// <summary>读取带引用符的限定名；点号只连接标识符，不拆解引号内的名称。</summary>
        private static List<string> ReadName(List<Token> tokens, ref int cursor, bool allowStar)
        {
            var parts = new List<string>();
            while (cursor < tokens.Count)
            {
                Token token = tokens[cursor];
                if (!token.Identifier && !(allowStar && token.Text == "*")) return new List<string>();
                parts.Add(token.Text);
                cursor++;
                if (token.Text == "*" || cursor >= tokens.Count || tokens[cursor].Text != ".") break;
                cursor++;
                if (cursor == tokens.Count) return new List<string>();
            }
            return parts;
        }

        /// <summary>保留标识符、字符串和括号边界；不完整引用、嵌套块注释或多语句直接拒绝。</summary>
        private static List<Token> Tokenize(string sql)
        {
            var tokens = new List<Token>();
            if (string.IsNullOrWhiteSpace(sql)) return tokens;
            foreach (Match match in Lexeme.Matches(sql))
            {
                string text = match.Value;
                if (string.IsNullOrWhiteSpace(text) || text.StartsWith("--", StringComparison.Ordinal)) continue;
                if (text.StartsWith("/*", StringComparison.Ordinal))
                {
                    if (text.IndexOf("/*", 2, StringComparison.Ordinal) >= 0) return null;
                    continue;
                }
                char first = text[0];
                bool quoted = first == '"' || first == '`' || first == '[';
                if ((quoted || first == '\'') && text.Length < 2) return null;
                bool identifier = quoted || char.IsLetter(first) || first == '_';
                if (!quoted && (ExpressionWords.Contains(text)
                    || text.StartsWith("current_", StringComparison.OrdinalIgnoreCase))) identifier = false;
                if (quoted)
                {
                    string end = first == '[' ? "]" : first.ToString();
                    text = text.Substring(1, text.Length - 2).Replace(end + end, end);
                }
                tokens.Add(new Token(text, identifier, quoted));
            }
            if (tokens.Count > 0 && tokens.Last().Text == ";") tokens.RemoveAt(tokens.Count - 1);
            return tokens.Any(t => t.Text == ";") ? null : tokens;
        }

        /// <summary>区分真实关键字与带引用符的同名标识符。</summary>
        private sealed class Token
        {
            public Token(string text, bool identifier, bool quoted)
            {
                Text = text;
                Identifier = identifier;
                Quoted = quoted;
            }
            public string Text { get; }
            public bool Identifier { get; }
            public bool Quoted { get; }
            public bool Is(string keyword) => !Quoted && Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);
        }
    }
}
