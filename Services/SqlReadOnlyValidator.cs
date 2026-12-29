using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DB2Sheet.Contracts;

namespace DB2Sheet.Services
{
    /// <summary>通过词法清理和关键字规则检查 SQL 是否为单条只读查询或元数据命令。</summary>
    /// <remarks>
    /// 校验会忽略注释、字符串和带引号标识符，以减少误判；它不是完整 SQL 解析器，也不能替代数据库只读账号和只读会话。
    /// SHOW、DESCRIBE 和 DESC 的语法由数据库决定，实际执行仍由对应驱动处理。
    /// </remarks>
    public sealed class SqlReadOnlyValidator : ISqlReadOnlyValidator
    {
        private const string AllowedStatementMessage = "仅允许 SELECT、只读 WITH、SHOW、DESCRIBE 或 DESC 查询。";

        /// <summary>在整段 SQL 的词元中检查的写入、管理和锁定关键字，不限于语句首词。</summary>
        private static readonly HashSet<string> ForbiddenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "insert", "update", "delete", "merge", "upsert", "replace",
            "create", "alter", "drop", "truncate", "rename",
            "grant", "revoke", "deny", "execute", "exec", "call", "do",
            "copy", "load", "backup", "restore", "vacuum", "reindex",
            "attach", "detach", "pragma", "lock", "unlock"
        };

        /// <inheritdoc/>
        /// <remarks>
        /// 先遮蔽注释和引号内容，再按提供程序检查语句数量和命令类型，最后扫描整段 SQL 的关键字和受限子句。
        /// 词法清理发现未闭合内容时直接返回该错误，不再继续分析不完整的词元。
        /// </remarks>
        public IReadOnlyList<string> Validate(string sql, string providerId)
        {
            List<string> errors = new List<string>();
            if (string.IsNullOrWhiteSpace(sql))
            {
                errors.Add("查询内容不能为空。");
                return errors;
            }

            string cleaned;
            try
            {
                cleaned = RemoveCommentsAndLiterals(sql);
            }
            catch (FormatException exception)
            {
                errors.Add(exception.Message);
                return errors;
            }

            string trimmed = cleaned.Trim();
            bool isJdbc = string.Equals(providerId, "jdbc", StringComparison.OrdinalIgnoreCase);
            bool isDuckDb = string.Equals(providerId, "duckdb", StringComparison.OrdinalIgnoreCase);
            if (isJdbc)
            {
                errors.AddRange(ValidateJdbcStatements(trimmed));
            }
            else if (isDuckDb)
            {
                errors.AddRange(ValidateDuckDbStatements(trimmed));
            }
            else
            {
                errors.AddRange(ValidateSingleStatement(trimmed));
            }

            string analyzed = trimmed.TrimEnd(';').Trim();
            List<string> tokens = ExtractTokens(analyzed);
            if (!isJdbc && !isDuckDb &&
                (tokens.Count == 0 || !IsReadOnlyCommand(tokens[0])))
            {
                errors.Add(AllowedStatementMessage);
            }

            if (isDuckDb)
            {
                string forbidden = FindDuckDbForbiddenToken(trimmed);
                if (forbidden != null)
                {
                    errors.Add("查询包含不允许的关键字：" + forbidden.ToUpperInvariant());
                }
            }
            else
            {
                string forbidden = FindForbiddenToken(tokens);
                if (forbidden != null)
                {
                    errors.Add("查询包含不允许的关键字：" + forbidden.ToUpperInvariant());
                }
            }

            if (tokens.Any(token => token.Equals("into", StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add("只读查询不允许 INTO 子句。");
            }

            if (ContainsSequence(tokens, "for", "update") ||
                ContainsSequence(tokens, "for", "share"))
            {
                errors.Add("只读查询不允许行锁定子句。");
            }

            if (string.Equals(providerId, "postgresql", StringComparison.OrdinalIgnoreCase) &&
                tokens.Any(token => token.Equals("returning", StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add("PostgreSQL 只读查询不允许 RETURNING 子句。");
            }

            return errors.Distinct().ToList().AsReadOnly();
        }

        /// <summary>检查清理后的非 JDBC 文本是否含有语句分隔符；允许末尾空语句，但不允许第二条正文。</summary>
        /// <remarks>此处只检查分号位置，命令类型由后续词元检查判定。</remarks>
        private static IReadOnlyList<string> ValidateSingleStatement(string trimmed)
        {
            List<string> errors = new List<string>();
            string body = trimmed.TrimEnd(';', ' ', '\t', '\r', '\n');
            if (body.IndexOf(';') >= 0)
            {
                errors.Add("仅允许执行单条查询语句。");
            }

            return errors;
        }

        /// <summary>
        /// JDBC 允许若干条前置 SET，最后必须是一条只读查询或元数据命令。
        /// </summary>
        /// <remarks>
        /// SET 与查询之间用分号分隔；切分后忽略空片段。
        /// 此处只判定非空语句的首词与顺序，各片段仍受后续关键字规则约束。
        /// </remarks>
        private static IReadOnlyList<string> ValidateJdbcStatements(string trimmed)
        {
            List<string> errors = new List<string>();
            List<string> statements = trimmed
                .Split(';')
                .Select(statement => statement.Trim())
                .Where(statement => statement.Length > 0)
                .ToList();
            if (statements.Count == 0)
            {
                errors.Add(AllowedStatementMessage);
                return errors;
            }

            bool sawQuery = false;
            bool sawInvalid = false;
            foreach (string statement in statements)
            {
                string first = FirstToken(statement);
                bool isSet = first.Equals("set", StringComparison.OrdinalIgnoreCase);
                bool isQuery = IsReadOnlyCommand(first);
                if (isSet)
                {
                    if (sawQuery)
                    {
                        errors.Add("SET 只能出现在查询之前。");
                    }

                    continue;
                }

                if (!isQuery)
                {
                    sawInvalid = true;
                    errors.Add(AllowedStatementMessage);
                    continue;
                }

                if (sawQuery)
                {
                    errors.Add("仅允许执行单条查询语句。");
                    continue;
                }

                sawQuery = true;
            }

            if (!sawQuery && !sawInvalid)
            {
                errors.Add("JDBC 允许在查询前使用 SET，但最后必须是一条只读查询或元数据命令。SET 与查询之间请用分号分开。");
            }

            return errors;
        }

        /// <summary>
        /// DuckDB 允许在最终只读查询前使用若干条 <c>SET</c> 或临时 <c>CREATE [OR REPLACE] [TEMPORARY] SECRET</c> 语句（例如配置 OSS/S3 凭据）。
        /// </summary>
        /// <remarks>
        /// 仅豁免前置 <c>CREATE [OR REPLACE] [TEMPORARY] SECRET</c> 语句，禁止 <c>PERSISTENT</c> 持久化密钥，
        /// 也禁止 <c>CREATE TABLE</c> 等其他任何写入或 DDL 语句。
        /// </remarks>
        private static IReadOnlyList<string> ValidateDuckDbStatements(string trimmed)
        {
            List<string> errors = new List<string>();
            List<string> statements = SplitTopLevelStatements(trimmed);
            if (statements.Count == 0)
            {
                errors.Add(AllowedStatementMessage);
                return errors;
            }

            bool sawQuery = false;
            bool sawInvalid = false;
            foreach (string statement in statements)
            {
                List<string> tokens = ExtractTokens(statement);
                if (tokens.Count == 0)
                {
                    sawInvalid = true;
                    errors.Add(AllowedStatementMessage);
                    continue;
                }

                string first = tokens[0];
                bool isSet = first.Equals("set", StringComparison.OrdinalIgnoreCase);
                bool isSecret = IsDuckDbTemporarySecretPrefix(tokens, out _);
                bool isQuery = IsReadOnlyCommand(first);
                if (isSet || isSecret)
                {
                    if (sawQuery)
                    {
                        errors.Add("SET 或 CREATE SECRET 只能出现在查询之前。");
                    }

                    continue;
                }

                if (!isQuery)
                {
                    sawInvalid = true;
                    errors.Add(AllowedStatementMessage);
                    continue;
                }

                if (sawQuery)
                {
                    errors.Add("仅允许执行单条查询语句。");
                    continue;
                }

                sawQuery = true;
            }

            if (!sawQuery && !sawInvalid)
            {
                errors.Add("DuckDB 允许在查询前使用 SET 或临时 CREATE SECRET，但最后必须是一条只读查询或元数据命令。语句之间请用分号分开。");
            }

            return errors;
        }

        /// <summary>按括号深度 0 处的分号切分清理后的语句列表，忽略末尾空片段。</summary>
        private static List<string> SplitTopLevelStatements(string cleaned)
        {
            List<string> statements = new List<string>();
            int depth = 0;
            int start = 0;
            for (int index = 0; index < cleaned.Length; index++)
            {
                char ch = cleaned[index];
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')' && depth > 0)
                {
                    depth--;
                }
                else if (ch == ';' && depth == 0)
                {
                    string part = cleaned.Substring(start, index - start).Trim();
                    if (part.Length > 0) statements.Add(part);
                    start = index + 1;
                }
            }

            if (start < cleaned.Length)
            {
                string tail = cleaned.Substring(start).Trim();
                if (tail.Length > 0) statements.Add(tail);
            }

            return statements;
        }

        /// <summary>提取清理后文本中的标识符与关键字词元。</summary>
        private static List<string> ExtractTokens(string text)
        {
            MatchCollection matches = Regex.Matches(text ?? string.Empty, @"[A-Za-z_][A-Za-z0-9_$]*");
            return matches.Cast<Match>().Select(match => match.Value).ToList();
        }

        /// <summary>
        /// 判断语句是否以 <c>CREATE [OR REPLACE] [TEMPORARY] SECRET</c> 开头；禁止 <c>PERSISTENT</c> 写入磁盘。
        /// </summary>
        private static bool IsDuckDbTemporarySecretPrefix(IReadOnlyList<string> tokens, out int exemptPrefixCount)
        {
            exemptPrefixCount = 0;
            if (tokens == null || tokens.Count < 2) return false;
            if (!tokens[0].Equals("create", StringComparison.OrdinalIgnoreCase)) return false;

            int index = 1;
            if (index + 1 < tokens.Count &&
                tokens[index].Equals("or", StringComparison.OrdinalIgnoreCase) &&
                tokens[index + 1].Equals("replace", StringComparison.OrdinalIgnoreCase))
            {
                index += 2;
            }

            if (index < tokens.Count && tokens[index].Equals("persistent", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (index < tokens.Count && tokens[index].Equals("temporary", StringComparison.OrdinalIgnoreCase))
            {
                index++;
            }

            if (index >= tokens.Count || !tokens[index].Equals("secret", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // 仅豁免开头的 CREATE [OR REPLACE]；SECRET 之后的任何禁用关键字仍照常拦截。
            exemptPrefixCount = index;
            return true;
        }

        /// <summary>逐句检查 DuckDB 禁用关键字，仅对合法前置 <c>CREATE [OR REPLACE] [TEMPORARY] SECRET</c> 豁免句首前缀。</summary>
        private static string FindDuckDbForbiddenToken(string trimmed)
        {
            List<string> statements = SplitTopLevelStatements(trimmed);
            for (int stmtIndex = 0; stmtIndex < statements.Count; stmtIndex++)
            {
                List<string> tokens = ExtractTokens(statements[stmtIndex]);
                if (tokens.Count == 0) continue;

                int startIndex = 0;
                if (stmtIndex < statements.Count - 1 && IsDuckDbTemporarySecretPrefix(tokens, out int exemptCount))
                {
                    startIndex = exemptCount;
                }
                else if (tokens.Count > 1 &&
                    tokens[0].Equals("show", StringComparison.OrdinalIgnoreCase) &&
                    tokens[1].Equals("create", StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = 2;
                }

                for (int index = startIndex; index < tokens.Count; index++)
                {
                    if (ForbiddenTokens.Contains(tokens[index]))
                    {
                        return tokens[index];
                    }
                }
            }

            return null;
        }

        /// <summary>提取清理后语句中第一个符合词元规则的单词；找不到时返回空字符串。</summary>
        private static string FirstToken(string statement)
        {
            Match match = Regex.Match(statement ?? string.Empty, @"[A-Za-z_][A-Za-z0-9_$]*");
            return match.Success ? match.Value : string.Empty;
        }

        /// <summary>判断语句首词是否属于校验器允许的只读命令。</summary>
        private static bool IsReadOnlyCommand(string token)
        {
            return token.Equals("select", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("with", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("show", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("describe", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("desc", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>查找整段 SQL 中首个禁止的词元；没有匹配时返回 <see langword="null"/>。</summary>
        /// <remarks>仅当全局词元列表以 SHOW CREATE 开头时，才豁免用于描述对象的 CREATE；后续词元照常检查。</remarks>
        private static string FindForbiddenToken(IReadOnlyList<string> tokens)
        {
            bool isShowCreate = tokens.Count > 1 &&
                tokens[0].Equals("show", StringComparison.OrdinalIgnoreCase) &&
                tokens[1].Equals("create", StringComparison.OrdinalIgnoreCase);
            for (int index = isShowCreate ? 2 : 0; index < tokens.Count; index++)
            {
                if (ForbiddenTokens.Contains(tokens[index]))
                {
                    return tokens[index];
                }
            }

            return null;
        }

        /// <summary>按给定顺序匹配两个相邻词元，忽略大小写；相邻指词元列表中的位置，而非原始字符位置。</summary>
        private static bool ContainsSequence(IReadOnlyList<string> tokens, string first, string second)
        {
            for (int index = 0; index < tokens.Count - 1; index++)
            {
                if (tokens[index].Equals(first, StringComparison.OrdinalIgnoreCase) &&
                    tokens[index + 1].Equals(second, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>用空白遮蔽注释、字符串和带引号的标识符，保留其他 SQL 字符供后续分析。</summary>
        /// <param name="sql">待清理的原始 SQL；此操作不会修改用于执行的文本。</param>
        /// <returns>供校验使用的文本。以空格遮蔽而非删除，避免原本分隔的词元拼接。</returns>
        /// <exception cref="FormatException">块注释、字符串或带引号的标识符未闭合。</exception>
        private static string RemoveCommentsAndLiterals(string sql)
        {
            StringBuilder result = new StringBuilder(sql.Length);
            for (int index = 0; index < sql.Length; index++)
            {
                char current = sql[index];
                char next = index + 1 < sql.Length ? sql[index + 1] : '\0';

                // 行注释在换行或输入末尾结束；遇到换行时保留该字符。
                if (current == '-' && next == '-')
                {
                    result.Append("  ");
                    index += 2;
                    while (index < sql.Length && sql[index] != '\r' && sql[index] != '\n')
                    {
                        result.Append(' ');
                        index++;
                    }
                    if (index < sql.Length) result.Append(sql[index]);
                    continue;
                }

                // 在首个结束标记处关闭块注释，不解析嵌套块注释。
                if (current == '/' && next == '*')
                {
                    result.Append("  ");
                    index += 2;
                    bool closed = false;
                    while (index < sql.Length)
                    {
                        if (index + 1 < sql.Length && sql[index] == '*' && sql[index + 1] == '/')
                        {
                            result.Append("  ");
                            index++;
                            closed = true;
                            break;
                        }
                        result.Append(char.IsWhiteSpace(sql[index]) ? sql[index] : ' ');
                        index++;
                    }
                    if (!closed) throw new FormatException("SQL 块注释未闭合。");
                    continue;
                }

                if (current == '\'' || current == '"' || current == '`' || current == '[')
                {
                    char closing = current == '[' ? ']' : current;
                    result.Append(' ');
                    bool closed = false;
                    for (index++; index < sql.Length; index++)
                    {
                        if (sql[index] == closing)
                        {
                            // 单引号、双引号和反引号支持成对转义；方括号在首个右括号处结束。
                            if (closing != ']' && index + 1 < sql.Length && sql[index + 1] == closing)
                            {
                                result.Append("  ");
                                index++;
                                continue;
                            }
                            result.Append(' ');
                            closed = true;
                            break;
                        }
                        result.Append(char.IsWhiteSpace(sql[index]) ? sql[index] : ' ');
                    }
                    if (!closed) throw new FormatException("SQL 字符串或标识符未闭合。");
                    continue;
                }

                result.Append(current);
            }

            return result.ToString();
        }
    }
}
