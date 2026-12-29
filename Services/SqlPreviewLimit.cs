using System;
using System.Collections.Generic;
using System.Globalization;
using DB2Sheet.Models;
using DB2Sheet.Providers;

namespace DB2Sheet.Services
{
    /// <summary>保存预览执行副本及服务端限行状态；不修改请求、连接或原始 SQL。</summary>
    internal sealed class SqlPreviewLimitResult
    {
        /// <summary>创建准备结果；失败原因不包含连接信息或 SQL 内容。</summary>
        internal SqlPreviewLimitResult(string queryText, bool applied, string reason)
        {
            QueryText = queryText;
            Applied = applied;
            Reason = reason;
        }

        /// <summary>获取应提交给提供程序的 SQL。</summary>
        public string QueryText { get; }
        /// <summary>获取是否已有可确认的服务端上限，包含内置 SQL Server 会话上限。</summary>
        public bool Applied { get; }
        /// <summary>获取未施加上限的原因；成功时为空。</summary>
        public string Reason { get; }
    }

    /// <summary>以保守词法定位生成预览专用执行副本；无数据库、文件及线程副作用。</summary>
    /// <remarks>不是 SQL 校验器。调用方必须先校验原 SQL，并对执行副本继续执行提供程序校验。</remarks>
    internal static class SqlPreviewLimit
    {
        /// <summary>区分明确支持的语法，不根据驱动名称片段推测方言。</summary>
        private enum Dialect { Unknown, MySql, PostgreSql, Sqlite, DuckDb, MaxCompute, SqlServer }

        /// <summary>记录词元原文范围和括号深度；注释不产生词元。</summary>
        private sealed class Token
        {
            internal string Text;
            internal int Start;
            internal int End;
            internal int Depth;
            internal bool Word;
            internal bool Number;
            internal bool Identifier;

            /// <summary>仅将未引用词元与关键字比较，避免把字符串或标识符当作语法。</summary>
            internal bool Is(string value) { return Word && string.Equals(Text, value, StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>为正数预览上限准备最多 N+1 行的执行副本；不适用或不能确认时原样返回。</summary>
        /// <param name="request">不可变执行请求；为空时抛出参数异常。</param>
        /// <returns>执行 SQL、是否施加服务端限制及安全回退原因。</returns>
        public static SqlPreviewLimitResult Prepare(DataSourceRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string sql = request.QueryText;
            if (request.Purpose != ExecutionPurpose.Preview || request.RowLimit <= 0)
                return Fallback(sql, "非正数上限预览请求。");

            bool jdbc = string.Equals(request.Connection.ProviderId, JdbcConnectionComposer.ProviderId, StringComparison.OrdinalIgnoreCase);
            Dialect dialect = GetDialect(request, jdbc);
            if (dialect == Dialect.Unknown) return Fallback(sql, "未支持的提供程序或 JDBC 驱动类。");
            List<Token> tokens;
            if (!Lex(sql, dialect, out tokens)) return Fallback(sql, "引号、注释或括号存在歧义。");
            if (tokens.Count == 0) return Fallback(sql, "没有可限制的查询。");

            int start = 0;
            int end = tokens.Count;
            while (end > 0 && tokens[end - 1].Text == ";") end--;
            for (int i = 0; i < end; i++)
            {
                if (tokens[i].Text != ";") continue;
                if (i == start || !IsAllowedLeadingStatement(tokens, start, i, jdbc, dialect))
                    return Fallback(sql, "仅支持单个查询及许可的前置会话语句。");
                // 前置会话语句只作不透明前缀保留；不能让无分隔的查询隐藏在前缀内。
                for (int j = start + 1; j < i; j++)
                    if (tokens[j].Depth == 0 && (tokens[j].Is("SELECT") || tokens[j].Is("WITH")))
                        return Fallback(sql, "不能确认前置语句的边界。");
                start = i + 1;
            }
            int select = FindSelect(tokens, start, end, 0);
            if (select < 0) return Fallback(sql, "仅支持可确认的 SELECT 或只读 CTE 最终查询。");
            for (int i = start; i < end; i++)
            {
                if (tokens[i].Is("INTO") || tokens[i].Is("INSERT") || tokens[i].Is("UPDATE") ||
                    tokens[i].Is("DELETE") || tokens[i].Is("MERGE") || tokens[i].Is("SET"))
                    return Fallback(sql, "查询包含不能安全限行的关键字。");
            }
            if (!jdbc && dialect == Dialect.SqlServer)
            {
                if (request.RowLimit == int.MaxValue)
                    return Fallback(sql, "SQL Server 会话上限无法表示 N+1（超过 Int32）。");
                return Applied(sql);
            }

            long limit = (long)request.RowLimit + 1;
            if (dialect == Dialect.MaxCompute && limit > int.MaxValue)
                return Fallback(sql, "MaxCompute LIMIT 无法表示 N+1（超过 Int32）。");
            var outer = new List<Token>();
            for (int i = select; i < end; i++) if (tokens[i].Depth == 0) outer.Add(tokens[i]);
            if (dialect == Dialect.SqlServer) return PrepareTop(sql, outer, limit);
            return PrepareLimit(sql, outer, dialect, limit);
        }

        /// <summary>判断是否允许在最终查询之前出现的前置会话语句（JDBC 的 SET，或 DuckDB 的 SET / 临时 CREATE SECRET）。</summary>
        private static bool IsAllowedLeadingStatement(List<Token> tokens, int start, int end, bool jdbc, Dialect dialect)
        {
            if (jdbc) return tokens[start].Is("SET");
            if (dialect != Dialect.DuckDb) return false;
            if (tokens[start].Is("SET")) return true;
            if (!tokens[start].Is("CREATE")) return false;

            int p = start + 1;
            if (p + 1 < end && tokens[p].Is("OR") && tokens[p + 1].Is("REPLACE")) p += 2;
            if (p < end && tokens[p].Is("PERSISTENT")) return false;
            if (p < end && tokens[p].Is("TEMPORARY")) p++;
            return p < end && tokens[p].Is("SECRET");
        }

        /// <summary>使用项目提供程序标识及 JDBC 精确驱动白名单选择方言。</summary>
        private static Dialect GetDialect(DataSourceRequest request, bool jdbc)
        {
            if (!jdbc)
            {
                switch (request.Connection.ProviderId.ToLowerInvariant())
                {
                    case "sqlserver": return Dialect.SqlServer;
                    case "mysql": return Dialect.MySql;
                    case "postgresql": return Dialect.PostgreSql;
                    case "sqlite": return Dialect.Sqlite;
                    case "duckdb": return Dialect.DuckDb;
                    default: return Dialect.Unknown;
                }
            }
            switch (request.Connection.GetValue(JdbcParameterKeys.DriverClass))
            {
                case "com.mysql.cj.jdbc.Driver":
                case "com.mysql.jdbc.Driver":
                case "org.mariadb.jdbc.Driver": return Dialect.MySql;
                case "org.postgresql.Driver": return Dialect.PostgreSql;
                case "org.sqlite.JDBC": return Dialect.Sqlite;
                case "org.duckdb.DuckDBDriver": return Dialect.DuckDb;
                case "com.aliyun.odps.jdbc.OdpsDriver": return Dialect.MaxCompute;
                case "com.microsoft.sqlserver.jdbc.SQLServerDriver": return Dialect.SqlServer;
                default: return Dialect.Unknown;
            }
        }

        /// <summary>识别 WITH 名称、列清单及括号体，只接受最终 SELECT；递归有深度上限。</summary>
        private static int FindSelect(List<Token> tokens, int start, int end, int depth)
        {
            if (start >= end || depth > 64 || tokens[start].Depth != depth) return -1;
            if (tokens[start].Is("SELECT")) return start;
            if (!tokens[start].Is("WITH")) return -1;
            int p = start + 1;
            if (p < end && tokens[p].Is("RECURSIVE")) p++;
            while (p < end)
            {
                if (!tokens[p].Identifier || tokens[p].Depth != depth) return -1;
                p++;
                if (p < end && tokens[p].Text == "(")
                {
                    int close = Close(tokens, p, end);
                    if (close < 0) return -1;
                    bool name = true;
                    for (int j = p + 1; j < close; j++)
                    {
                        if (name ? !tokens[j].Identifier : tokens[j].Text != ",") return -1;
                        name = !name;
                    }
                    if (name) return -1;
                    p = close + 1;
                }
                if (p >= end || !tokens[p++].Is("AS")) return -1;
                if (p < end && tokens[p].Is("NOT"))
                {
                    p++;
                    if (p >= end || !tokens[p].Is("MATERIALIZED")) return -1;
                }
                if (p < end && tokens[p].Is("MATERIALIZED")) p++;
                if (p >= end || tokens[p].Text != "(") return -1;
                int bodyEnd = Close(tokens, p, end);
                if (bodyEnd < 0 || FindSelect(tokens, p + 1, bodyEnd, depth + 1) < 0) return -1;
                p = bodyEnd + 1;
                if (p < end && tokens[p].Text == ",") { p++; continue; }
                return p < end && tokens[p].Depth == depth && tokens[p].Is("SELECT") ? p : -1;
            }
            return -1;
        }

        /// <summary>寻找与左括号同深度的右括号，保留内部词元而不尝试解析表达式。</summary>
        private static int Close(List<Token> tokens, int open, int end)
        {
            for (int i = open + 1; i < end; i++)
                if (tokens[i].Text == ")" && tokens[i].Depth == tokens[open].Depth) return i;
            return -1;
        }

        /// <summary>只接受简单整数 LIMIT 尾部，保留明确支持的偏移形式和所有原文。</summary>
        private static SqlPreviewLimitResult PrepareLimit(string sql, List<Token> tokens, Dialect dialect, long limit)
        {
            int found = -1;
            int offset = -1;
            for (int i = 1; i < tokens.Count; i++)
            {
                Token t = tokens[i];
                // MaxCompute 集合尾部 LIMIT 的作用域依赖 odps2 会话模式，不能据文本猜测整体上限。
                if (dialect == Dialect.MaxCompute &&
                    (t.Is("UNION") || t.Is("INTERSECT") || t.Is("EXCEPT") || t.Is("MINUS")))
                    return Fallback(sql, "MaxCompute 集合查询的 LIMIT 作用域依赖会话模式。");
                if (t.Is("LIMIT")) { if (found >= 0) return Fallback(sql, "外层 LIMIT 不唯一。"); found = i; }
                if (t.Is("OFFSET")) { if (offset >= 0) return Fallback(sql, "外层 OFFSET 不唯一。"); offset = i; }
                if (t.Is("TOP") || t.Is("FETCH") || t.Is("FOR") || t.Is("LOCK") ||
                    t.Is("PROCEDURE") || t.Is("INTO") || t.Is("OUTFILE") || t.Is("SETTINGS") ||
                    t.Is("FORMAT") || t.Is("OPTION") || t.Is("QUALIFY") || t.Is("WINDOW") ||
                    t.Is("DISTRIBUTE") || t.Is("SORT") || t.Is("CLUSTER") || t.Is("SAMPLE") ||
                    t.Is("TABLESAMPLE") || t.Is("PIVOT") || t.Is("UNPIVOT") || t.Is("RETURNING") ||
                    t.Is("EMIT") || t.Is("CONNECT") || t.Is("START") || t.Is("MODEL") ||
                    t.Is("MATCH_RECOGNIZE") || t.Is("OUTPUT") || t.Is("GO") || t.Is("USE") ||
                    t.Is("TRANSFORM") || t.Is("REDUCE") || t.Is("MAP") || t.Is("LATERAL") ||
                    t.Is("SERDE") || t.Is("RECORDREADER") || t.Is("RECORDWRITER"))
                    return Fallback(sql, "存在不支持或有歧义的外层子句。");
                if (t.Is("SELECT"))
                {
                    int previous = i - 1;
                    if (tokens[previous].Is("ALL") || tokens[previous].Is("DISTINCT")) previous--;
                    if (previous < 0 || !(tokens[previous].Is("UNION") || tokens[previous].Is("INTERSECT") || tokens[previous].Is("EXCEPT")))
                        return Fallback(sql, "外层 SELECT 的语句或集合边界不明确。");
                }
            }
            if (found >= 0)
            {
                if (found <= 1 || found + 1 >= tokens.Count) return Fallback(sql, "不能确认 LIMIT 子句。");
                int count = found + 1;
                long value;
                if (!Integer(tokens[count], out value)) return Fallback(sql, "LIMIT 不是非负整数字面量。");
                int next = count + 1;
                if (next < tokens.Count && tokens[next].Text == ",")
                {
                    if (dialect != Dialect.MySql && dialect != Dialect.Sqlite)
                        return Fallback(sql, "当前方言不支持 LIMIT 偏移逗号形式。");
                    count = next + 1;
                    if (count >= tokens.Count || !Integer(tokens[count], out value))
                        return Fallback(sql, "LIMIT 计数不是非负整数字面量。");
                    next = count + 1;
                }
                else if (next < tokens.Count && tokens[next].Is("OFFSET"))
                {
                    if (dialect == Dialect.MaxCompute || next + 1 >= tokens.Count || !Integer(tokens[next + 1], out _))
                        return Fallback(sql, "不能确认 LIMIT OFFSET 形式。");
                    next += 2;
                }
                if (next != tokens.Count || (offset >= 0 && offset != count + 1))
                    return Fallback(sql, "LIMIT 尾部存在表达式或其他子句。");
                return Applied(value <= limit ? sql : Replace(sql, tokens[count], limit));
            }
            if (offset >= 0)
            {
                if ((dialect != Dialect.PostgreSql && dialect != Dialect.DuckDb) ||
                    offset <= 1 || offset + 2 != tokens.Count || !Integer(tokens[offset + 1], out _))
                    return Fallback(sql, "不支持独立 OFFSET 形式。");
                return Applied(sql.Insert(tokens[offset].Start, "LIMIT " + Number(limit) + " "));
            }
            Token last = tokens[tokens.Count - 1];
            if (last.Text == "," || last.Text == "(" || last.Is("SELECT") || last.Is("BY") ||
                last.Is("FROM") || last.Is("WHERE") || last.Is("UNION") || last.Is("ALL") || last.Is("AS"))
                return Fallback(sql, "查询尾部结构不完整。");
            return Applied(sql.Insert(last.End, " LIMIT " + Number(limit)));
        }

        /// <summary>对 JDBC SQL Server 的单个 SELECT 添加或收紧 TOP；集合及特殊 TOP 原样回退。</summary>
        private static SqlPreviewLimitResult PrepareTop(string sql, List<Token> outer, long limit)
        {
            for (int i = 1; i < outer.Count; i++)
                if (outer[i].Is("UNION") || outer[i].Is("EXCEPT") || outer[i].Is("INTERSECT") ||
                    outer[i].Is("SELECT") || outer[i].Is("OFFSET") || outer[i].Is("FETCH") ||
                    outer[i].Is("FOR") || outer[i].Is("OPTION") || outer[i].Is("LIMIT") ||
                    outer[i].Is("PERCENT") || outer[i].Is("TIES"))
                    return Fallback(sql, "JDBC SQL Server 集合、分页、特殊 TOP 或尾部不支持安全改写。");
            int p = 1;
            if (p < outer.Count && (outer[p].Is("DISTINCT") || outer[p].Is("ALL"))) p++;
            int insertion = outer[p - 1].End;
            if (p < outer.Count && outer[p].Is("TOP"))
            {
                p++;
                // 外层词元不含括号体内的整数；此处直接定位原文的 TOP 参数。
                int finish;
                long value;
                Token number;
                if (p < outer.Count && outer[p].Number)
                {
                    number = outer[p];
                    finish = p + 1;
                }
                else if (p + 1 < outer.Count && outer[p].Text == "(" && outer[p + 1].Text == ")")
                {
                    string inner = sql.Substring(outer[p].End, outer[p + 1].Start - outer[p].End);
                    List<Token> argument;
                    if (!Lex(inner, Dialect.SqlServer, out argument) || argument.Count != 1 || !argument[0].Number)
                        return Fallback(sql, "TOP 参数不是整数字面量。");
                    number = argument[0];
                    number.Start += outer[p].End;
                    number.End += outer[p].End;
                    finish = p + 2;
                }
                else return Fallback(sql, "不能确认 TOP 参数。");
                if (!Integer(number, out value) || finish >= outer.Count || outer[finish].Is("WITH") ||
                    outer[finish].Text == "," || outer[finish].Text == "+" || outer[finish].Text == "-" ||
                    outer[finish].Text == "/" || outer[finish].Text == "%")
                    return Fallback(sql, "TOP 参数或投影存在歧义。");
                if (outer[finish].Text == "*" && finish + 1 < outer.Count &&
                    !outer[finish + 1].Is("FROM") && outer[finish + 1].Text != ",")
                    return Fallback(sql, "TOP 后的星号投影存在歧义。");
                for (int i = finish; i < outer.Count; i++) if (outer[i].Is("TOP")) return Fallback(sql, "TOP 关键字存在歧义。");
                return Applied(value <= limit ? sql : Replace(sql, number, limit));
            }
            for (int i = p; i < outer.Count; i++) if (outer[i].Is("TOP")) return Fallback(sql, "TOP 关键字存在歧义。");
            if (p >= outer.Count) return Fallback(sql, "SELECT 缺少投影。");
            return Applied(sql.Insert(insertion, " TOP (" + Number(limit) + ")"));
        }

        /// <summary>按原位置替换数字，不改变其周围注释、空白及其他文本。</summary>
        private static string Replace(string sql, Token token, long value)
        {
            return sql.Substring(0, token.Start) + Number(value) + sql.Substring(token.End);
        }

        /// <summary>只解析可表示的无符号十进制整数，表达式、参数及溢出均回退。</summary>
        private static bool Integer(Token token, out long value)
        {
            value = 0;
            return token.Number && long.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>使用固定文化输出 SQL 整数。</summary>
        private static string Number(long value) { return value.ToString(CultureInfo.InvariantCulture); }
        /// <summary>创建保持原文的安全回退结果。</summary>
        private static SqlPreviewLimitResult Fallback(string sql, string reason) { return new SqlPreviewLimitResult(sql, false, reason); }
        /// <summary>创建已确认限行的结果。</summary>
        private static SqlPreviewLimitResult Applied(string sql) { return new SqlPreviewLimitResult(sql, true, string.Empty); }

        /// <summary>保留词元原位置，跟踪引号、注释、美元引用与括号；对依赖会话转义模式的写法回退。</summary>
        private static bool Lex(string sql, Dialect dialect, out List<Token> tokens)
        {
            tokens = new List<Token>();
            int depth = 0;
            int i = 0;
            while (i < sql.Length)
            {
                char c = sql[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
                {
                    // MySQL 的 -- 只有后接空白才是注释，其他形式不猜测。
                    if (dialect == Dialect.MySql && i + 2 < sql.Length && !char.IsWhiteSpace(sql[i + 2])) return false;
                    i += 2;
                    while (i < sql.Length && sql[i] != '\r' && sql[i] != '\n') i++;
                    continue;
                }
                if (c == '#' && dialect == Dialect.MySql)
                {
                    while (i < sql.Length && sql[i] != '\r' && sql[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    if (i + 2 < sql.Length && (sql[i + 2] == '!' ||
                        (i + 3 < sql.Length && sql[i + 2] == 'M' && sql[i + 3] == '!'))) return false;
                    i += 2;
                    int nesting = 1;
                    while (i < sql.Length && nesting > 0)
                    {
                        if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
                        {
                            if (dialect != Dialect.PostgreSql && dialect != Dialect.SqlServer && dialect != Dialect.DuckDb) return false;
                            nesting++; i += 2;
                        }
                        else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/') { nesting--; i += 2; }
                        else i++;
                    }
                    if (nesting != 0) return false;
                    continue;
                }
                int start = i;
                bool quotedIdentifier = c == '[' || c == '`' || c == '"';
                if (c == '\'' || quotedIdentifier)
                {
                    char close = c == '[' ? ']' : c;
                    i++;
                    bool closed = false;
                    while (i < sql.Length)
                    {
                        if (sql[i] == '\\') return false;
                        if (sql[i++] != close) continue;
                        if (i < sql.Length && sql[i] == close) { i++; continue; }
                        closed = true; break;
                    }
                    if (!closed) return false;
                }
                else if (c == '$')
                {
                    int tagEnd = i + 1;
                    while (tagEnd < sql.Length && (char.IsLetterOrDigit(sql[tagEnd]) || sql[tagEnd] == '_')) tagEnd++;
                    if (tagEnd < sql.Length && sql[tagEnd] == '$')
                    {
                        if (dialect != Dialect.PostgreSql && dialect != Dialect.DuckDb) return false;
                        string tag = sql.Substring(i, tagEnd - i + 1);
                        int close = sql.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                        if (close < 0) return false;
                        i = close + tag.Length;
                    }
                    else return false;
                }
                else if (char.IsLetter(c) || c == '_')
                {
                    i++;
                    while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_' || sql[i] == '$')) i++;
                    tokens.Add(new Token { Text = sql.Substring(start, i - start), Start = start, End = i, Depth = depth, Word = true, Identifier = true });
                    continue;
                }
                else if (c >= '0' && c <= '9')
                {
                    i++;
                    while (i < sql.Length && sql[i] >= '0' && sql[i] <= '9') i++;
                    tokens.Add(new Token { Text = sql.Substring(start, i - start), Start = start, End = i, Depth = depth, Number = true });
                    continue;
                }
                else
                {
                    if (c == ')') { if (--depth < 0) return false; }
                    if (c == ';' && depth != 0) return false;
                    i++;
                }
                tokens.Add(new Token { Text = sql.Substring(start, i - start), Start = start, End = i, Depth = depth, Identifier = quotedIdentifier });
                if (c == '(') depth++;
            }
            return depth == 0;
        }
    }
}
