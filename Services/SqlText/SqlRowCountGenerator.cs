using System;
using System.Collections.Generic;
using System.Text;

namespace DB2Sheet.Services
{
    /// <summary>表示行数统计 SQL 生成结果；不持有外部资源。</summary>
    public sealed class SqlRowCountResult
    {
        private SqlRowCountResult(bool success, string sql, string errorMessage, bool strippedOrderBy)
        {
            Success = success;
            Sql = sql ?? string.Empty;
            ErrorMessage = errorMessage ?? string.Empty;
            StrippedOrderBy = strippedOrderBy;
        }

        /// <summary>是否成功生成行数统计 SQL。</summary>
        public bool Success { get; }

        /// <summary>生成的完整 SQL（使用 CRLF 换行）；失败时为空字符串。</summary>
        public string Sql { get; }

        /// <summary>失败时的用户友好原因说明；成功时为空字符串。</summary>
        public string ErrorMessage { get; }

        /// <summary>是否移除了最外层纯尾部 <c>ORDER BY</c> 子句。</summary>
        public bool StrippedOrderBy { get; }

        /// <summary>创建成功结果。</summary>
        /// <param name="sql">生成的 SQL。</param>
        /// <param name="strippedOrderBy">是否移除了最外层纯尾部 <c>ORDER BY</c>。</param>
        public static SqlRowCountResult Ok(string sql, bool strippedOrderBy)
        {
            return new SqlRowCountResult(true, sql, string.Empty, strippedOrderBy);
        }

        /// <summary>创建失败结果。</summary>
        /// <param name="errorMessage">面向用户的提示信息。</param>
        public static SqlRowCountResult Fail(string errorMessage)
        {
            return new SqlRowCountResult(false, string.Empty, errorMessage, false);
        }
    }

    /// <summary>基于纯托管多方言词法分析生成跨数据库兼容的 <c>SELECT COUNT(*)</c> 查询 SQL。</summary>
    /// <remarks>
    /// 不连接数据库、不依赖 WinForms 或 Excel COM，无外部副作用。
    /// 支持剥离前置六行方案说明与尾部分号、外提 JDBC 前置 <c>SET</c> / DuckDB 临时 <c>CREATE SECRET</c> 与顶层 <c>WITH</c> CTE，
    /// 并保守移除无 <c>LIMIT</c>/<c>OFFSET</c>/<c>FETCH</c>/<c>TOP</c> 伴随的最外层纯尾部 <c>ORDER BY</c>；
    /// 保留原有 <c>LIMIT</c>/<c>TOP</c> 供用户核对或删改。
    /// </remarks>
    public static class SqlRowCountGenerator
    {
        private static readonly HashSet<string> TrailingClauseBlockers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LIMIT", "OFFSET", "FETCH", "FOR", "INTO", "OPTION", "SETTINGS", "FORMAT",
            "UNION", "INTERSECT", "EXCEPT", "MINUS", "WINDOW", "QUALIFY",
            "HAVING", "GROUP", "WHERE", "FROM"
        };

        /// <summary>针对输入 SQL 片段生成 <c>select count(*) as total_count from (...) t</c> 查询。</summary>
        /// <param name="rawSql">选区或光标所在语句的原始 SQL。</param>
        /// <returns>生成结果；为空、多语句或非查询语句时返回失败说明。</returns>
        public static SqlRowCountResult Generate(string rawSql)
        {
            string withoutNote = QuerySchemeNote.WithoutLeadingNote(rawSql ?? string.Empty);
            if (string.IsNullOrWhiteSpace(withoutNote))
                return SqlRowCountResult.Fail("当前没有可用于统计行数的 SQL 语句。");

            string body = withoutNote.Replace("\r\n", "\n").Replace('\r', '\n');
            List<SqlFormatToken> allTokens = SqlFormatTokenizer.Tokenize(body);
            List<IndexedToken> tokens = BuildCodeTokens(allTokens);
            if (tokens.Count == 0)
                return SqlRowCountResult.Fail("当前没有可用于统计行数的 SQL 语句。");

            // 剥离尾部一个或多个顶层分号，并保留分号前的原文及分号前后的注释边界。
            body = StripTrailingSemicolons(body, tokens);
            if (tokens.Count == 0)
                return SqlRowCountResult.Fail("当前没有可用于统计行数的 SQL 语句。");

            List<string> leadingSetSegments = new List<string>();
            int mainTokenStart = 0;
            int mainCharStart = 0;

            for (int i = 0; i < tokens.Count; i++)
            {
                IndexedToken item = tokens[i];
                if (item.Depth != 0 || item.Token.Kind != SqlFormatTokenKind.Semicolon)
                    continue;

                if (IsLeadingSessionStatement(tokens, mainTokenStart, i))
                {
                    string setSql = body.Substring(mainCharStart, item.Token.EndOffset - mainCharStart).Trim();
                    if (setSql.Length > 0)
                        leadingSetSegments.Add(setSql);
                    mainTokenStart = i + 1;
                    mainCharStart = item.Token.EndOffset;
                    continue;
                }

                // 若主查询之后仍有非注释词元，说明包含多条非 SET 语句。
                if (i + 1 < tokens.Count)
                    return SqlRowCountResult.Fail("仅支持对单条查询语句生成行数统计 SQL。");
            }

            if (mainTokenStart >= tokens.Count)
                return SqlRowCountResult.Fail("当前没有可用于统计行数的 SQL 语句。");

            SqlFormatToken firstToken = tokens[mainTokenStart].Token;
            bool isValidStart = firstToken.IsKeyword("SELECT")
                || firstToken.IsKeyword("WITH")
                || firstToken.Kind == SqlFormatTokenKind.LeftParen;
            if (!isValidStart)
                return SqlRowCountResult.Fail("仅支持对 SELECT 或 WITH 查询生成行数统计 SQL。");

            string mainSql = body.Substring(mainCharStart).Trim();
            if (mainSql.Length == 0)
                return SqlRowCountResult.Fail("当前没有可用于统计行数的 SQL 语句。");

            // 重新基于主查询切片定位 CTE，避免偏移错位。
            List<IndexedToken> mainTokens = BuildCodeTokens(SqlFormatTokenizer.Tokenize(mainSql));
            string ctePrefix = string.Empty;
            string innerQuery = mainSql;

            if (mainTokens.Count > 0 && mainTokens[0].Token.IsKeyword("WITH"))
            {
                int finalQueryIndex = FindFinalQueryAfterCte(mainTokens);
                if (finalQueryIndex > 0 && finalQueryIndex < mainTokens.Count)
                {
                    int splitOffset = mainTokens[finalQueryIndex].Token.StartOffset;
                    ctePrefix = mainSql.Substring(0, splitOffset).TrimEnd();
                    innerQuery = mainSql.Substring(splitOffset).Trim();
                }
            }

            bool strippedOrderBy = false;
            innerQuery = TryStripTrailingOrderBy(innerQuery, out strippedOrderBy);

            string composed = ComposeSql(leadingSetSegments, ctePrefix, innerQuery);
            return SqlRowCountResult.Ok(composed, strippedOrderBy);
        }

        /// <summary>生成不与现有页签冲突的新页签名称，形如「行数统计_&lt;原名&gt;」。</summary>
        /// <param name="sourceName">来源页签名称。</param>
        /// <param name="existingTabNames">当前已打开的页签名称集合。</param>
        /// <returns>唯一的页签名称。</returns>
        public static string BuildTabName(string sourceName, IEnumerable<string> existingTabNames)
        {
            string baseName = StripSqlExtension(NormalizeSingleLine(sourceName));
            if (baseName.Length == 0)
                baseName = "查询";

            string candidate = "行数统计_" + baseName;
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingTabNames != null)
            {
                foreach (string name in existingTabNames)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        used.Add(name.Trim());
                }
            }

            if (!used.Contains(candidate))
                return candidate;

            int index = 2;
            while (used.Contains(candidate + "_" + index))
                index++;
            return candidate + "_" + index;
        }

        private static string StripTrailingSemicolons(string body, List<IndexedToken> tokens)
        {
            string current = body;
            while (tokens.Count > 0)
            {
                IndexedToken last = tokens[tokens.Count - 1];
                if (last.Depth != 0 || last.Token.Kind != SqlFormatTokenKind.Semicolon)
                    break;

                current = current.Remove(last.Token.StartOffset, last.Token.Text.Length);
                tokens.RemoveAt(tokens.Count - 1);
            }

            return current.TrimEnd();
        }

        /// <summary>识别可外提的前置会话语句：SET 或 DuckDB 临时 CREATE [OR REPLACE] [TEMPORARY] SECRET（禁止 PERSISTENT）。</summary>
        private static bool IsLeadingSessionStatement(List<IndexedToken> tokens, int start, int semicolonIndex)
        {
            if (start >= semicolonIndex)
                return false;

            bool isSet = tokens[start].Token.IsKeyword("SET");
            bool isSecret = IsLeadingTemporarySecret(tokens, start, semicolonIndex);
            if (!isSet && !isSecret)
                return false;

            for (int i = start + 1; i < semicolonIndex; i++)
            {
                if (tokens[i].Depth == 0 && (tokens[i].Token.IsKeyword("SELECT") || tokens[i].Token.IsKeyword("WITH")))
                    return false;
            }

            return true;
        }

        private static bool IsLeadingTemporarySecret(List<IndexedToken> tokens, int start, int semicolonIndex)
        {
            if (!tokens[start].Token.IsKeyword("CREATE"))
                return false;

            int p = start + 1;
            if (p + 1 < semicolonIndex && tokens[p].Token.IsKeyword("OR") && tokens[p + 1].Token.IsKeyword("REPLACE"))
                p += 2;
            if (p < semicolonIndex && tokens[p].Token.IsKeyword("PERSISTENT"))
                return false;
            if (p < semicolonIndex && tokens[p].Token.IsKeyword("TEMPORARY"))
                p++;
            return p < semicolonIndex && tokens[p].Token.IsKeyword("SECRET");
        }

        private static int FindFinalQueryAfterCte(List<IndexedToken> tokens)
        {
            if (tokens.Count == 0 || !tokens[0].Token.IsKeyword("WITH"))
                return -1;

            int p = 1;
            if (p < tokens.Count && tokens[p].Token.IsKeyword("RECURSIVE"))
                p++;

            while (p < tokens.Count)
            {
                if (tokens[p].Depth != 0 || !IsCteNameToken(tokens[p].Token))
                    return -1;
                p++;

                if (p < tokens.Count && tokens[p].Depth == 0 && tokens[p].Token.Kind == SqlFormatTokenKind.LeftParen)
                {
                    int closeCols = FindMatchingCloseParen(tokens, p);
                    if (closeCols < 0)
                        return -1;
                    p = closeCols + 1;
                }

                if (p >= tokens.Count || tokens[p].Depth != 0 || !tokens[p].Token.IsKeyword("AS"))
                    return -1;
                p++;

                if (p < tokens.Count && tokens[p].Depth == 0 && tokens[p].Token.IsKeyword("NOT"))
                {
                    p++;
                    if (p >= tokens.Count || tokens[p].Depth != 0 || !tokens[p].Token.IsKeyword("MATERIALIZED"))
                        return -1;
                    p++;
                }
                else if (p < tokens.Count && tokens[p].Depth == 0 && tokens[p].Token.IsKeyword("MATERIALIZED"))
                {
                    p++;
                }

                if (p >= tokens.Count || tokens[p].Depth != 0 || tokens[p].Token.Kind != SqlFormatTokenKind.LeftParen)
                    return -1;

                int closeBody = FindMatchingCloseParen(tokens, p);
                if (closeBody < 0)
                    return -1;
                p = closeBody + 1;

                if (p < tokens.Count && tokens[p].Depth == 0 && tokens[p].Token.Kind == SqlFormatTokenKind.Comma)
                {
                    p++;
                    continue;
                }

                if (p < tokens.Count && tokens[p].Depth == 0
                    && (tokens[p].Token.IsKeyword("SELECT") || tokens[p].Token.Kind == SqlFormatTokenKind.LeftParen))
                    return p;

                return -1;
            }

            return -1;
        }

        private static bool IsCteNameToken(SqlFormatToken token)
        {
            return token.Kind == SqlFormatTokenKind.Word || token.Kind == SqlFormatTokenKind.QuotedIdentifier;
        }

        private static int FindMatchingCloseParen(List<IndexedToken> tokens, int openIndex)
        {
            int targetDepth = tokens[openIndex].Depth;
            for (int i = openIndex + 1; i < tokens.Count; i++)
            {
                if (tokens[i].Depth == targetDepth && tokens[i].Token.Kind == SqlFormatTokenKind.RightParen)
                    return i;
            }

            return -1;
        }

        private static string TryStripTrailingOrderBy(string innerQuery, out bool stripped)
        {
            stripped = false;
            List<IndexedToken> tokens = BuildCodeTokens(SqlFormatTokenizer.Tokenize(innerQuery));
            if (tokens.Count == 0)
                return innerQuery;

            if (HasOuterTop(tokens))
                return innerQuery;

            int lastOrderIndex = -1;
            for (int i = 0; i < tokens.Count; i++)
            {
                IndexedToken item = tokens[i];
                if (item.Depth != 0)
                    continue;

                if (item.Token.IsKeyword("LIMIT") || item.Token.IsKeyword("OFFSET") || item.Token.IsKeyword("FETCH"))
                    return innerQuery;

                if (item.Token.IsKeyword("ORDER") && i + 1 < tokens.Count
                    && tokens[i + 1].Depth == 0 && tokens[i + 1].Token.IsKeyword("BY"))
                {
                    lastOrderIndex = i;
                }
            }

            if (lastOrderIndex < 0)
                return innerQuery;

            for (int i = lastOrderIndex + 2; i < tokens.Count; i++)
            {
                IndexedToken item = tokens[i];
                if (item.Depth != 0)
                    continue;

                if (item.Token.Kind == SqlFormatTokenKind.Word && TrailingClauseBlockers.Contains(item.Token.Text))
                    return innerQuery;
            }

            string trimmed = innerQuery.Substring(0, tokens[lastOrderIndex].Token.StartOffset).TrimEnd();
            if (trimmed.Length == 0)
                return innerQuery;

            stripped = true;
            return trimmed;
        }

        private static bool HasOuterTop(List<IndexedToken> tokens)
        {
            if (tokens.Count == 0 || tokens[0].Depth != 0 || !tokens[0].Token.IsKeyword("SELECT"))
                return false;

            int p = 1;
            if (p < tokens.Count && tokens[p].Depth == 0
                && (tokens[p].Token.IsKeyword("DISTINCT") || tokens[p].Token.IsKeyword("ALL")))
                p++;

            return p < tokens.Count && tokens[p].Depth == 0 && tokens[p].Token.IsKeyword("TOP");
        }

        private static string ComposeSql(List<string> leadingSetSegments, string ctePrefix, string innerQuery)
        {
            StringBuilder builder = new StringBuilder();
            if (leadingSetSegments.Count > 0)
            {
                for (int i = 0; i < leadingSetSegments.Count; i++)
                {
                    if (i > 0)
                        builder.Append("\r\n");
                    builder.Append(leadingSetSegments[i].Replace("\n", "\r\n"));
                }
                builder.Append("\r\n\r\n");
            }

            if (!string.IsNullOrEmpty(ctePrefix))
            {
                builder.Append(ctePrefix.Replace("\n", "\r\n"));
                builder.Append("\r\n");
            }

            builder.Append("select count(*) as total_count\r\n");
            builder.Append("from (\r\n");
            AppendIndented(builder, innerQuery, "  ");
            builder.Append("\r\n) t");
            return builder.ToString();
        }

        private static void AppendIndented(StringBuilder builder, string text, string indent)
        {
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                    builder.Append("\r\n");
                if (lines[i].Length > 0)
                {
                    builder.Append(indent);
                    builder.Append(lines[i]);
                }
            }
        }

        private static List<IndexedToken> BuildCodeTokens(List<SqlFormatToken> allTokens)
        {
            List<IndexedToken> result = new List<IndexedToken>(allTokens.Count);
            int depth = 0;
            for (int i = 0; i < allTokens.Count; i++)
            {
                SqlFormatToken token = allTokens[i];
                if (token.IsComment)
                    continue;

                if (token.Kind == SqlFormatTokenKind.RightParen)
                {
                    if (depth > 0)
                        depth--;
                    result.Add(new IndexedToken(token, depth));
                }
                else if (token.Kind == SqlFormatTokenKind.LeftParen)
                {
                    result.Add(new IndexedToken(token, depth));
                    depth++;
                }
                else
                {
                    result.Add(new IndexedToken(token, depth));
                }
            }

            return result;
        }

        internal static string NormalizeSingleLine(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;
            return value.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        }

        internal static string StripSqlExtension(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;
            return name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4).Trim()
                : name;
        }

        private struct IndexedToken
        {
            public readonly SqlFormatToken Token;
            public readonly int Depth;

            public IndexedToken(SqlFormatToken token, int depth)
            {
                Token = token;
                Depth = depth;
            }
        }
    }
}

