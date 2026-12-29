using System;
using System.Collections.Generic;
using System.Text;

namespace DB2Sheet.Services
{
    /// <summary>基于无损词法序列的多方言 SQL 结构化排版引擎。</summary>
    /// <remarks>
    /// 仅调整空白字符与上下文安全的 SQL 关键字大小写，不增删或改写字符串、注释、引号标识符、变量与运算符。
    /// 支持展开（默认）与紧凑两种模式；所有多行括号块与 <c>CASE ... END</c> 均保证收尾标记对齐且无行尾空格。
    /// </remarks>
    internal sealed class SqlFormatLayout
    {
        private const int IndentSize = 2;
        private const int ShortCaseMaxWidth = 60;
        private const int WhenThenSameLineMaxWidth = 90;
        private const int ShortInMaxItems = 5;
        private const int ShortInMaxWidth = 80;
        private const int InWrapMaxWidth = 96;
        private const int ShortGroupMaxWidth = 80;
        private const int ShortGroupMaxBoolOps = 2;
        private const int ShortOverMaxWidth = 80;
        private const int ShortFilterMaxWidth = 60;

        /// <summary>不含常见列名（如 name/status/date/time/level/index 等）的核心 SQL 关键字集合。</summary>
        private static readonly HashSet<string> CoreKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SELECT", "DISTINCT", "ALL", "TOP", "PERCENT", "WITH", "TIES", "RECURSIVE", "MATERIALIZED",
            "FROM", "AS", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "NATURAL",
            "SEMI", "ANTI", "STRAIGHT_JOIN", "APPLY", "ON", "USING",
            "WHERE", "AND", "OR", "NOT", "IN", "EXISTS", "BETWEEN", "LIKE", "ILIKE", "RLIKE",
            "REGEXP", "SIMILAR", "TO", "ESCAPE", "IS", "NULL", "TRUE", "FALSE", "UNKNOWN",
            "CASE", "WHEN", "THEN", "ELSE", "END",
            "GROUP", "BY", "GROUPING", "SETS", "ROLLUP", "CUBE", "HAVING",
            "ORDER", "ASC", "DESC", "NULLS",
            "LIMIT", "OFFSET", "FETCH", "QUALIFY",
            "WINDOW", "OVER", "PARTITION", "FILTER", "LATERAL", "VIEW",
            "UNION", "INTERSECT", "EXCEPT",
            "DISTRIBUTE", "SORT", "CLUSTER",
            "INTO", "VALUES", "SET", "UPDATE", "INSERT", "DELETE",
            "CREATE", "ALTER", "DROP", "TABLE", "SHOW", "DESCRIBE", "EXPLAIN", "USE", "PRAGMA",
            "CAST", "TRY_CAST", "CONVERT", "COLLATE", "PIVOT", "UNPIVOT"
        };

        /// <summary>允许在 <c>CAST(... AS type)</c> 上下文中大写的 SQL 数据类型关键字。</summary>
        private static readonly HashSet<string> DataTypeKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DECIMAL", "NUMERIC", "DEC", "NUMBER", "INT", "INTEGER", "BIGINT", "SMALLINT", "TINYINT",
            "VARCHAR", "NVARCHAR", "CHAR", "NCHAR", "TEXT", "STRING", "CLOB", "BLOB",
            "DATE", "DATETIME", "DATETIME2", "TIMESTAMP", "TIMESTAMPTZ", "TIME",
            "BOOLEAN", "BOOL", "BIT", "FLOAT", "DOUBLE", "REAL", "MONEY", "SMALLMONEY",
            "JSON", "JSONB", "UUID", "UNIQUEIDENTIFIER", "BINARY", "VARBINARY",
            "ARRAY", "MAP", "STRUCT", "GEOGRAPHY", "GEOMETRY", "INTERVAL", "PRECISION"
        };

        /// <summary>后接 <c>(</c> 时仍视为 SQL 关键字（并在左括号前加空格）而非函数名的关键字。</summary>
        private static readonly HashSet<string> KeywordsBeforeParen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "IN", "EXISTS", "NOT", "AND", "OR", "ON", "WHERE", "HAVING", "QUALIFY",
            "WHEN", "THEN", "ELSE", "AS", "OVER", "FILTER", "FROM", "JOIN", "USING",
            "VALUES", "CASE", "SETS", "SELECT", "LIMIT", "OFFSET", "FETCH", "WITH",
            "UNION", "INTERSECT", "EXCEPT", "GROUP", "ORDER", "PARTITION", "BY",
            "DISTINCT", "ALL", "BETWEEN", "LIKE", "ILIKE", "IS", "SET", "INTO", "TO", "APPLY"
        };

        private static readonly HashSet<string> UnaryPrefixKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SELECT", "WHERE", "AND", "OR", "NOT", "ON", "WHEN", "THEN", "ELSE", "CASE",
            "IN", "BETWEEN", "HAVING", "QUALIFY", "LIMIT", "OFFSET", "SET", "VALUES",
            "RETURN", "BY", "FROM", "DISTINCT", "ALL", "TO", "IS"
        };

        private static readonly HashSet<string> TightOperators = new HashSet<string>(StringComparer.Ordinal)
        {
            "::", "->", "->>", "#>", "#>>"
        };

        private static readonly HashSet<string> WindowFrameKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ROWS", "RANGE", "GROUPS", "CURRENT", "ROW", "UNBOUNDED", "PRECEDING", "FOLLOWING"
        };

        private static readonly HashSet<string> DateLiteralPrefixKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DATE", "TIME", "TIMESTAMP", "INTERVAL"
        };

        private readonly IReadOnlyList<SqlFormatToken> _tokens;
        private readonly bool _compact;
        private readonly SqlFormatWriter _writer;
        private int _pos;

        private SqlFormatLayout(IReadOnlyList<SqlFormatToken> tokens, bool compact, string lineBreak)
        {
            _tokens = tokens;
            _compact = compact;
            _writer = new SqlFormatWriter(lineBreak);
        }

        /// <summary>执行 SQL 词法序列排版。</summary>
        /// <param name="tokens">由 <see cref="SqlFormatTokenizer.Tokenize"/> 生成的无损词法序列。</param>
        /// <param name="compact">为 true 时使用紧凑模式（字段尽量同行，不拆 <c>CASE</c> 内布尔条件）。</param>
        /// <param name="lineBreak">输出换行符（<c>\r\n</c> 或 <c>\n</c>）。</param>
        /// <returns>排版后的 SQL 文本；无有效词法单元时返回空字符串。</returns>
        public static string Format(IReadOnlyList<SqlFormatToken> tokens, bool compact, string lineBreak)
        {
            if (tokens == null || tokens.Count == 0)
                return string.Empty;

            SqlFormatLayout layout = new SqlFormatLayout(tokens, compact, string.IsNullOrEmpty(lineBreak) ? "\r\n" : lineBreak);
            layout.FormatRange(tokens.Count, 0, ContextKind.TopLevel);
            return layout._writer.ToString();
        }

        private enum ContextKind
        {
            TopLevel,
            Subquery,
            FunctionArgs,
            InList,
            WindowOver,
            FilterWhere,
            GroupExpr,
            CastArgs
        }

        private enum ClauseKind
        {
            None,
            Select,
            From,
            Join,
            Where,
            GroupBy,
            Having,
            Qualify,
            OrderBy,
            Limit,
            Offset,
            Fetch,
            Window,
            SetOp,
            LateralView,
            DistributeSortClusterBy,
            SetClause
        }

        private struct CaseInfo
        {
            public int EndIndex;
            public int WhenCount;
            public bool IsSimple;
            public bool HasBooleanOpInWhen;
            public bool HasNestedCaseOrSubquery;
            public bool HasComment;
            public bool ShouldExpand;
            public int SingleLineWidth;
        }

        private struct ParenInfo
        {
            public int CloseIndex;
            public int ItemCount;
            public int BoolOpCount;
            public bool HasNestedParen;
            public bool HasComment;
            public bool HasSubquery;
            public bool HasCase;
            public int SingleLineWidth;
        }

        private void FormatRange(int endExclusive, int baseIndent, ContextKind context)
        {
            ClauseKind clause = ClauseKind.None;
            bool inFetch = false;
            bool inWindowSpec = context == ContextKind.WindowOver;
            bool inBetween = false;
            bool inSelectHeader = false;
            bool inGroupCommaWrap = false;
            bool inSetArgs = false;
            int itemIndent = baseIndent + IndentSize;
            int bracketDepth = 0;

            // IN 长列表宽折行状态
            int inLineCurrentWidth = 0;
            bool inLineHasItem = false;

            while (_pos < endExclusive)
            {
                SqlFormatToken token = _tokens[_pos];

                // 处理注释
                if (token.IsComment)
                {
                    EmitComment(token, clause, inSelectHeader, baseIndent, itemIndent, context);
                    _pos++;
                    continue;
                }

                // 处理分号（多语句分隔）
                if (token.Kind == SqlFormatTokenKind.Semicolon)
                {
                    _writer.EmitTight(";");
                    _pos++;
                    clause = ClauseKind.None;
                    inFetch = false;
                    inBetween = false;
                    inSelectHeader = false;
                    inSetArgs = false;
                    if (HasMoreNonTrivia(_pos, endExclusive))
                    {
                        _writer.EnsureBlankLine(baseIndent);
                    }
                    continue;
                }

                // 处理方括号数组下标
                if (token.Kind == SqlFormatTokenKind.LeftBracket)
                {
                    bracketDepth++;
                    _writer.EmitTight("[");
                    _pos++;
                    continue;
                }
                if (token.Kind == SqlFormatTokenKind.RightBracket)
                {
                    if (bracketDepth > 0) bracketDepth--;
                    _writer.EmitTight("]");
                    _pos++;
                    continue;
                }

                // 处理 WITH ... AS (...) CTE 块
                if (context == ContextKind.TopLevel || context == ContextKind.Subquery)
                {
                    if (token.IsKeyword("WITH") && !inSelectHeader && IsCteStart(_pos, endExclusive))
                    {
                        if (_writer.HasContent)
                            _writer.EnsureNewline(baseIndent);
                        FormatCteBlock(endExclusive, baseIndent);
                        clause = ClauseKind.None;
                        inFetch = false;
                        inBetween = false;
                        inSelectHeader = false;
                        continue;
                    }
                }

                // 结束 SELECT 头部状态：进入首项
                if (inSelectHeader && !IsSelectHeaderToken(token))
                {
                    inSelectHeader = false;
                    if (!_compact && (context == ContextKind.TopLevel || context == ContextKind.Subquery))
                    {
                        _writer.EnsureNewline(itemIndent);
                    }
                }

                // 处理子句起始关键字（仅在非函数参数/非 IN 列表/非括号普通表达式或适当上下文）
                if (context == ContextKind.TopLevel || context == ContextKind.Subquery || context == ContextKind.FilterWhere)
                {
                    if (TryHandleClauseStart(endExclusive, baseIndent, itemIndent, ref clause, ref inFetch, ref inBetween, ref inSelectHeader, ref inSetArgs))
                    {
                        continue;
                    }
                }

                // 处理窗口函数 OVER (...) 内部子句换行
                if (context == ContextKind.WindowOver && inGroupCommaWrap)
                {
                    if (IsTwoWordClause(_pos, endExclusive, "PARTITION", "BY")
                        || IsTwoWordClause(_pos, endExclusive, "ORDER", "BY"))
                    {
                        if (_writer.HasContent && !_writer.AtLineStart)
                            _writer.EnsureNewline(baseIndent);
                        _writer.EmitWord(UpperText(_tokens[_pos]));
                        _pos++;
                        SkipAndEmitInlineCommentIfAny(endExclusive, baseIndent);
                        _writer.EmitWord(UpperText(_tokens[_pos]));
                        _pos++;
                        inBetween = false;
                        continue;
                    }
                    if (!inBetween && (token.IsKeyword("ROWS") || token.IsKeyword("RANGE") || token.IsKeyword("GROUPS"))
                        && IsWindowFrameStart(_pos, endExclusive))
                    {
                        _writer.EnsureNewline(baseIndent);
                        _writer.EmitWord(UpperText(token));
                        _pos++;
                        continue;
                    }
                }

                // 处理 CASE ... END
                if (token.IsKeyword("CASE"))
                {
                    CaseInfo info = AnalyzeCase(_pos, endExclusive);
                    FormatCase(info, context == ContextKind.WindowOver || inWindowSpec);
                    continue;
                }

                // 处理括号 (...)
                if (token.Kind == SqlFormatTokenKind.LeftParen)
                {
                    HandleLeftParen(endExclusive, baseIndent, context, clause, inSelectHeader, inFetch, inWindowSpec);
                    if (context == ContextKind.InList && inGroupCommaWrap)
                    {
                        inLineCurrentWidth = _writer.CurrentLineLength;
                        inLineHasItem = true;
                    }
                    continue;
                }

                // 处理 BETWEEN ... AND ...
                if (token.IsKeyword("BETWEEN"))
                {
                    inBetween = true;
                    EmitFormattedWord(token, context, inFetch, inWindowSpec);
                    _pos++;
                    continue;
                }

                // 处理顶层布尔运算符 AND / OR
                if ((token.IsKeyword("AND") || token.IsKeyword("OR"))
                    && ShouldBreakBooleanOp(context, clause, inBetween))
                {
                    inBetween = false;
                    _writer.EnsureNewline(itemIndent);
                    EmitFormattedWord(token, context, inFetch, inWindowSpec);
                    _pos++;
                    continue;
                }

                if (token.IsKeyword("AND") && inBetween)
                {
                    inBetween = false;
                    EmitFormattedWord(token, context, inFetch, inWindowSpec);
                    _pos++;
                    continue;
                }

                // 处理逗号
                if (token.Kind == SqlFormatTokenKind.Comma)
                {
                    inBetween = false;
                    _writer.EmitTight(",");
                    _pos++;

                    // 若逗号后紧跟同行行注释，先输出该注释再换行
                    if (_pos < endExclusive && _tokens[_pos].IsComment && _tokens[_pos].NewlinesBefore == 0)
                    {
                        EmitComment(_tokens[_pos], clause, inSelectHeader, baseIndent, itemIndent, context);
                        _pos++;
                    }

                    if (ShouldBreakAfterComma(context, clause, inGroupCommaWrap, inSetArgs))
                    {
                        _writer.EnsureNewline(itemIndent);
                        inLineHasItem = false;
                    }
                    else if (context == ContextKind.InList && !_compact && _writer.HasNewlineSinceOpen)
                    {
                        // 长 IN 列表：按目标行宽自动折行
                        int nextItemWidth = MeasureNextListItemWidth(_pos, endExclusive, inFetch, inWindowSpec);
                        if (_writer.CurrentLineLength + 1 + nextItemWidth > InWrapMaxWidth && inLineHasItem)
                        {
                            _writer.EnsureNewline(itemIndent);
                            inLineCurrentWidth = itemIndent;
                            inLineHasItem = false;
                        }
                    }
                    continue;
                }

                // 处理点号与运算符
                if (token.Kind == SqlFormatTokenKind.Dot)
                {
                    _writer.EmitTight(".");
                    _pos++;
                    continue;
                }

                if (token.Kind == SqlFormatTokenKind.Operator)
                {
                    EmitOperator(token, bracketDepth);
                    _pos++;
                    continue;
                }

                // 处理普通单词、数字、字符串、引号标识符、变量
                if (token.Kind == SqlFormatTokenKind.Word)
                {
                    // 在 IN 长列表中测量当前项前换行状态
                    if (context == ContextKind.InList && !_compact && !_writer.AtLineStart && inLineHasItem == false)
                    {
                        // 已在新行首
                    }
                    EmitFormattedWord(token, context, inFetch, inWindowSpec);
                }
                else
                {
                    _writer.EmitValue(token.Text);
                }

                if (context == ContextKind.InList)
                {
                    inLineHasItem = true;
                    inLineCurrentWidth = _writer.CurrentLineLength;
                }

                _pos++;
            }

            // 防止未使用变量警告
            if (inLineCurrentWidth < 0)
                inGroupCommaWrap = false;
        }

        private void FormatCteBlock(int endExclusive, int baseIndent)
        {
            // WITH [RECURSIVE]
            _writer.EmitWord(UpperText(_tokens[_pos]));
            _pos++;
            EmitInlineCommentsBeforeNext(endExclusive, baseIndent);

            if (_pos < endExclusive && _tokens[_pos].IsKeyword("RECURSIVE"))
            {
                _writer.EmitWord(UpperText(_tokens[_pos]));
                _pos++;
                EmitInlineCommentsBeforeNext(endExclusive, baseIndent);
            }

            bool firstCte = true;
            while (_pos < endExclusive)
            {
                if (!firstCte)
                {
                    _writer.EnsureNewline(baseIndent);
                }
                firstCte = false;

                // cte_name [(col1, col2)] AS [NOT] [MATERIALIZED] (
                while (_pos < endExclusive)
                {
                    SqlFormatToken cur = _tokens[_pos];
                    if (cur.IsComment)
                    {
                        EmitComment(cur, ClauseKind.None, false, baseIndent, baseIndent + IndentSize, ContextKind.TopLevel);
                        _pos++;
                        continue;
                    }
                    if (cur.Kind == SqlFormatTokenKind.LeftParen)
                    {
                        // 若前面刚出现 AS / MATERIALIZED，则是 CTE 主体；否则是列名列表 cte(col1, col2)
                        SqlFormatToken prevSig = FindPrevSignificant(_pos);
                        if (prevSig != null && (prevSig.IsKeyword("AS") || prevSig.IsKeyword("MATERIALIZED")))
                        {
                            break;
                        }
                        int colClose = FindMatchingParen(_pos, endExclusive);
                        _writer.EmitTight("(");
                        _pos++;
                        FormatRange(colClose, baseIndent + IndentSize, ContextKind.FunctionArgs);
                        if (_pos < endExclusive && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                        {
                            _writer.EmitTight(")");
                            _pos++;
                        }
                        continue;
                    }
                    if (cur.IsKeyword("AS") || cur.IsKeyword("NOT") || cur.IsKeyword("MATERIALIZED"))
                    {
                        _writer.EmitWord(UpperText(cur));
                    }
                    else if (cur.Kind == SqlFormatTokenKind.Word)
                    {
                        // CTE 名称保持原大小写
                        _writer.EmitValue(cur.Text);
                    }
                    else
                    {
                        _writer.EmitValue(cur.Text);
                    }
                    _pos++;
                }

                // 格式化 CTE 主体 (...)
                if (_pos < endExclusive && _tokens[_pos].Kind == SqlFormatTokenKind.LeftParen)
                {
                    int closeIdx = FindMatchingParen(_pos, endExclusive);
                    _writer.EmitOpenParenWithSpace();
                    _pos++;
                    _writer.EnsureNewline(baseIndent + IndentSize);
                    FormatRange(closeIdx, baseIndent + IndentSize, ContextKind.Subquery);
                    if (_pos < endExclusive && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EnsureNewline(baseIndent);
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }

                // 判断是否还有下一个 CTE（逗号分隔）
                int nextSig = FindNextNonComment(_pos, endExclusive);
                if (nextSig < endExclusive && _tokens[nextSig].Kind == SqlFormatTokenKind.Comma)
                {
                    // 如果 ) 和 , 之间有注释，先输出注释
                    while (_pos < nextSig)
                    {
                        EmitComment(_tokens[_pos], ClauseKind.None, false, baseIndent, baseIndent + IndentSize, ContextKind.TopLevel);
                        _pos++;
                    }
                    _writer.EmitTight(",");
                    _pos++;
                    EmitInlineCommentsBeforeNext(endExclusive, baseIndent);
                    continue;
                }

                break;
            }

            EmitInlineCommentsBeforeNext(endExclusive, baseIndent);
            _writer.EnsureNewline(baseIndent);
        }

        private bool TryHandleClauseStart(
            int endExclusive,
            int baseIndent,
            int itemIndent,
            ref ClauseKind clause,
            ref bool inFetch,
            ref bool inBetween,
            ref bool inSelectHeader,
            ref bool inSetArgs)
        {
            SqlFormatToken token = _tokens[_pos];
            if (token.Kind != SqlFormatTokenKind.Word)
                return false;

            // SELECT
            if (token.IsKeyword("SELECT"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("SELECT");
                _pos++;
                clause = ClauseKind.Select;
                inFetch = false;
                inBetween = false;
                inSetArgs = false;
                inSelectHeader = true;
                ConsumeSelectHeader(endExclusive, baseIndent, itemIndent);
                return true;
            }

            // 集合运算：UNION [ALL|DISTINCT] / INTERSECT [ALL|DISTINCT] / EXCEPT [ALL|DISTINCT]
            if (token.IsKeyword("UNION") || token.IsKeyword("INTERSECT") || token.IsKeyword("EXCEPT"))
            {
                _writer.EnsureBlankLine(baseIndent);
                _writer.EmitWord(UpperText(token));
                _pos++;
                int nextSig = FindNextNonComment(_pos, endExclusive);
                if (nextSig < endExclusive && (_tokens[nextSig].IsKeyword("ALL") || _tokens[nextSig].IsKeyword("DISTINCT")))
                {
                    while (_pos < nextSig)
                    {
                        EmitComment(_tokens[_pos], ClauseKind.SetOp, false, baseIndent, itemIndent, ContextKind.TopLevel);
                        _pos++;
                    }
                    _writer.EmitWord(UpperText(_tokens[_pos]));
                    _pos++;
                }
                EmitInlineCommentsBeforeNext(endExclusive, baseIndent);
                _writer.EnsureBlankLine(baseIndent);
                clause = ClauseKind.SetOp;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // FROM
            if (token.IsKeyword("FROM"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("FROM");
                _pos++;
                clause = ClauseKind.From;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // JOIN / APPLY（排除 LEFT(...)、RIGHT(...) 等函数调用）
            if (TryMatchJoinClause(_pos, endExclusive, out int joinEnd))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                while (_pos < joinEnd)
                {
                    SqlFormatToken jt = _tokens[_pos];
                    if (jt.IsComment)
                        EmitComment(jt, ClauseKind.Join, false, baseIndent, itemIndent, ContextKind.TopLevel);
                    else
                        _writer.EmitWord(UpperText(jt));
                    _pos++;
                }
                clause = ClauseKind.Join;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // WHERE / HAVING / QUALIFY
            if (token.IsKeyword("WHERE"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("WHERE");
                _pos++;
                clause = ClauseKind.Where;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }
            if (token.IsKeyword("HAVING"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("HAVING");
                _pos++;
                clause = ClauseKind.Having;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }
            if (token.IsKeyword("QUALIFY"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("QUALIFY");
                _pos++;
                clause = ClauseKind.Qualify;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // GROUP BY / ORDER BY / DISTRIBUTE BY / SORT BY / CLUSTER BY
            if (IsTwoWordClause(_pos, endExclusive, "GROUP", "BY"))
            {
                EmitTwoWordClause(endExclusive, baseIndent, itemIndent, ClauseKind.GroupBy, ref clause, ref inFetch, ref inBetween, ref inSelectHeader, ref inSetArgs);
                return true;
            }
            if (IsTwoWordClause(_pos, endExclusive, "ORDER", "BY"))
            {
                EmitTwoWordClause(endExclusive, baseIndent, itemIndent, ClauseKind.OrderBy, ref clause, ref inFetch, ref inBetween, ref inSelectHeader, ref inSetArgs);
                return true;
            }
            if (IsTwoWordClause(_pos, endExclusive, "DISTRIBUTE", "BY")
                || IsTwoWordClause(_pos, endExclusive, "SORT", "BY")
                || IsTwoWordClause(_pos, endExclusive, "CLUSTER", "BY"))
            {
                EmitTwoWordClause(endExclusive, baseIndent, itemIndent, ClauseKind.DistributeSortClusterBy, ref clause, ref inFetch, ref inBetween, ref inSelectHeader, ref inSetArgs);
                return true;
            }

            // LATERAL VIEW
            if (IsTwoWordClause(_pos, endExclusive, "LATERAL", "VIEW"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("LATERAL");
                _pos++;
                SkipAndEmitInlineCommentIfAny(endExclusive, baseIndent);
                _writer.EmitWord("VIEW");
                _pos++;
                clause = ClauseKind.LateralView;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // WINDOW
            if (token.IsKeyword("WINDOW"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("WINDOW");
                _pos++;
                clause = ClauseKind.Window;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // LIMIT
            if (token.IsKeyword("LIMIT"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("LIMIT");
                _pos++;
                clause = ClauseKind.Limit;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // OFFSET：紧跟 LIMIT N 后保持同行；独立出现时换行
            if (token.IsKeyword("OFFSET"))
            {
                if (clause != ClauseKind.Limit && _writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("OFFSET");
                _pos++;
                clause = ClauseKind.Offset;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // FETCH FIRST/NEXT ... ROWS ONLY
            if (token.IsKeyword("FETCH"))
            {
                if (_writer.HasContent)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("FETCH");
                _pos++;
                clause = ClauseKind.Fetch;
                inFetch = true;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = false;
                return true;
            }

            // SET（支持前置会话 SET ...; 以及 UPDATE ... SET ...）
            if (token.IsKeyword("SET"))
            {
                if (_writer.HasContent && clause != ClauseKind.None)
                    _writer.EnsureNewline(baseIndent);
                _writer.EmitWord("SET");
                _pos++;
                clause = ClauseKind.SetClause;
                inFetch = false;
                inBetween = false;
                inSelectHeader = false;
                inSetArgs = true;
                return true;
            }

            return false;
        }

        private void ConsumeSelectHeader(int endExclusive, int baseIndent, int itemIndent)
        {
            // 处理紧跟 SELECT 的 /*+ hint */
            while (_pos < endExclusive && _tokens[_pos].Kind == SqlFormatTokenKind.BlockComment && _tokens[_pos].IsHint && _tokens[_pos].NewlinesBefore == 0)
            {
                _writer.EmitWord(_tokens[_pos].Text);
                _pos++;
            }

            // DISTINCT / ALL
            if (_pos < endExclusive && (_tokens[_pos].IsKeyword("DISTINCT") || _tokens[_pos].IsKeyword("ALL")))
            {
                _writer.EmitWord(UpperText(_tokens[_pos]));
                _pos++;
            }

            // TOP N / TOP (N) [PERCENT] [WITH TIES]
            if (_pos < endExclusive && _tokens[_pos].IsKeyword("TOP"))
            {
                _writer.EmitWord("TOP");
                _pos++;
                if (_pos < endExclusive)
                {
                    if (_tokens[_pos].Kind == SqlFormatTokenKind.LeftParen)
                    {
                        int closeIdx = FindMatchingParen(_pos, endExclusive);
                        _writer.EmitOpenParenWithSpace();
                        _pos++;
                        FormatRange(closeIdx, baseIndent + IndentSize, ContextKind.FunctionArgs);
                        if (_pos < endExclusive && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                        {
                            _writer.EmitTight(")");
                            _pos++;
                        }
                    }
                    else if (_tokens[_pos].Kind == SqlFormatTokenKind.Number || _tokens[_pos].Kind == SqlFormatTokenKind.Variable)
                    {
                        _writer.EmitValue(_tokens[_pos].Text);
                        _pos++;
                    }
                }
                if (_pos < endExclusive && _tokens[_pos].IsKeyword("PERCENT"))
                {
                    _writer.EmitWord("PERCENT");
                    _pos++;
                }
                if (IsTwoWordClause(_pos, endExclusive, "WITH", "TIES"))
                {
                    _writer.EmitWord("WITH");
                    _pos++;
                    _writer.EmitWord("TIES");
                    _pos++;
                }
            }

            // 头部后面的同行注释留在 SELECT 行上
            EmitInlineCommentsBeforeNext(endExclusive, baseIndent);

            // 展开模式：SELECT 首字段另起一行并缩进两空格
            if (!_compact && _pos < endExclusive && _tokens[_pos].Kind != SqlFormatTokenKind.Semicolon && !_tokens[_pos].IsComment)
            {
                _writer.EnsureNewline(itemIndent);
            }
        }

        private void EmitTwoWordClause(
            int endExclusive,
            int baseIndent,
            int itemIndent,
            ClauseKind newClause,
            ref ClauseKind clause,
            ref bool inFetch,
            ref bool inBetween,
            ref bool inSelectHeader,
            ref bool inSetArgs)
        {
            if (_writer.HasContent)
                _writer.EnsureNewline(baseIndent);
            _writer.EmitWord(UpperText(_tokens[_pos]));
            _pos++;
            SkipAndEmitInlineCommentIfAny(endExclusive, baseIndent);
            _writer.EmitWord(UpperText(_tokens[_pos]));
            _pos++;

            clause = newClause;
            inFetch = false;
            inBetween = false;
            inSelectHeader = false;
            inSetArgs = false;

            EmitInlineCommentsBeforeNext(endExclusive, baseIndent);
            if (!_compact && _pos < endExclusive && _tokens[_pos].Kind != SqlFormatTokenKind.Semicolon && !_tokens[_pos].IsComment)
            {
                _writer.EnsureNewline(itemIndent);
            }
        }

        private void FormatCase(CaseInfo info, bool inWindowSpec)
        {
            int caseBaseIndent = _writer.CurrentLineEffectiveIndent;
            int whenIndent = caseBaseIndent + IndentSize;
            int condIndent = whenIndent + IndentSize;

            _writer.EmitWord("CASE");
            _pos++;

            if (!info.ShouldExpand)
            {
                // 紧凑模式或极短单分支 CASE：尽量单行输出
                bool between = false;
                while (_pos <= info.EndIndex && _pos < _tokens.Count)
                {
                    SqlFormatToken tok = _tokens[_pos];
                    if (tok.IsComment)
                    {
                        EmitComment(tok, ClauseKind.None, false, caseBaseIndent, whenIndent, ContextKind.FunctionArgs);
                        _pos++;
                        continue;
                    }
                    if (tok.IsKeyword("CASE") && _pos < info.EndIndex)
                    {
                        CaseInfo nested = AnalyzeCase(_pos, info.EndIndex + 1);
                        FormatCase(nested, inWindowSpec);
                        continue;
                    }
                    if (tok.Kind == SqlFormatTokenKind.LeftParen)
                    {
                        HandleLeftParen(info.EndIndex + 1, caseBaseIndent, ContextKind.FunctionArgs, ClauseKind.None, false, false, inWindowSpec);
                        continue;
                    }
                    if (tok.IsKeyword("BETWEEN"))
                    {
                        between = true;
                        _writer.EmitWord("BETWEEN");
                        _pos++;
                        continue;
                    }
                    if (tok.IsKeyword("AND") && between)
                    {
                        between = false;
                        _writer.EmitWord("AND");
                        _pos++;
                        continue;
                    }
                    if (tok.Kind == SqlFormatTokenKind.Dot)
                    {
                        _writer.EmitTight(".");
                        _pos++;
                        continue;
                    }
                    if (tok.Kind == SqlFormatTokenKind.Comma)
                    {
                        _writer.EmitTight(",");
                        _pos++;
                        continue;
                    }
                    if (tok.Kind == SqlFormatTokenKind.Operator)
                    {
                        EmitOperator(tok, 0);
                        _pos++;
                        continue;
                    }
                    if (tok.Kind == SqlFormatTokenKind.Word)
                    {
                        EmitFormattedWord(tok, ContextKind.FunctionArgs, false, inWindowSpec);
                    }
                    else
                    {
                        _writer.EmitValue(tok.Text);
                    }
                    _pos++;
                    if (tok.IsKeyword("END"))
                        break;
                }
                return;
            }

            // 展开模式：结构化 CASE ... WHEN ... THEN ... ELSE ... END
            bool inWhenCondition = false;
            bool currentWhenMultiline = false;
            bool inBetween = false;
            int whenLineStartLength = 0;

            while (_pos <= info.EndIndex && _pos < _tokens.Count)
            {
                SqlFormatToken tok = _tokens[_pos];

                if (tok.IsComment)
                {
                    EmitComment(tok, ClauseKind.None, false, caseBaseIndent, inWhenCondition ? condIndent : whenIndent, ContextKind.FunctionArgs);
                    _pos++;
                    continue;
                }

                if (tok.IsKeyword("WHEN"))
                {
                    inWhenCondition = true;
                    currentWhenMultiline = false;
                    inBetween = false;
                    _writer.EnsureNewline(whenIndent);
                    whenLineStartLength = whenIndent;
                    _writer.EmitWord("WHEN");
                    _pos++;
                    continue;
                }

                if (tok.IsKeyword("THEN"))
                {
                    inWhenCondition = false;
                    inBetween = false;

                    int nextSig = FindNextNonComment(_pos + 1, info.EndIndex + 1);
                    bool nextIsExpandingCase = false;
                    if (nextSig <= info.EndIndex && _tokens[nextSig].IsKeyword("CASE"))
                    {
                        CaseInfo nestedCheck = AnalyzeCase(nextSig, info.EndIndex + 1);
                        nextIsExpandingCase = nestedCheck.ShouldExpand;
                    }

                    int thenResultWidth = MeasureThenResultWidth(_pos + 1, info.EndIndex + 1, inWindowSpec);
                    bool shouldBreakThen = currentWhenMultiline
                        || nextIsExpandingCase
                        || (_writer.CurrentLineLength + 6 + thenResultWidth > WhenThenSameLineMaxWidth);

                    if (shouldBreakThen)
                    {
                        _writer.EnsureNewline(whenIndent);
                    }
                    _writer.EmitWord("THEN");
                    _pos++;

                    if (nextIsExpandingCase)
                    {
                        EmitInlineCommentsBeforeNext(info.EndIndex + 1, whenIndent);
                        _writer.EnsureNewline(whenIndent + IndentSize);
                    }
                    continue;
                }

                if (tok.IsKeyword("ELSE"))
                {
                    inWhenCondition = false;
                    inBetween = false;
                    _writer.EnsureNewline(whenIndent);
                    _writer.EmitWord("ELSE");
                    _pos++;

                    int nextSig = FindNextNonComment(_pos, info.EndIndex + 1);
                    if (nextSig <= info.EndIndex && _tokens[nextSig].IsKeyword("CASE"))
                    {
                        CaseInfo nestedCheck = AnalyzeCase(nextSig, info.EndIndex + 1);
                        if (nestedCheck.ShouldExpand)
                        {
                            EmitInlineCommentsBeforeNext(info.EndIndex + 1, whenIndent);
                            _writer.EnsureNewline(whenIndent + IndentSize);
                        }
                    }
                    continue;
                }

                if (tok.IsKeyword("END") && _pos == info.EndIndex)
                {
                    inWhenCondition = false;
                    inBetween = false;
                    _writer.EnsureNewline(caseBaseIndent);
                    _writer.EmitWord("END");
                    _pos++;
                    break;
                }

                if (tok.IsKeyword("CASE") && _pos < info.EndIndex)
                {
                    CaseInfo nested = AnalyzeCase(_pos, info.EndIndex + 1);
                    FormatCase(nested, inWindowSpec);
                    continue;
                }

                if (tok.Kind == SqlFormatTokenKind.LeftParen)
                {
                    HandleLeftParen(info.EndIndex + 1, inWhenCondition ? condIndent : whenIndent, ContextKind.FunctionArgs, ClauseKind.None, false, false, inWindowSpec);
                    continue;
                }

                if (tok.IsKeyword("BETWEEN"))
                {
                    inBetween = true;
                    _writer.EmitWord("BETWEEN");
                    _pos++;
                    continue;
                }

                if (inWhenCondition && (tok.IsKeyword("AND") || tok.IsKeyword("OR")))
                {
                    if (tok.IsKeyword("AND") && inBetween)
                    {
                        inBetween = false;
                        _writer.EmitWord("AND");
                        _pos++;
                        continue;
                    }
                    currentWhenMultiline = true;
                    _writer.EnsureNewline(condIndent);
                    _writer.EmitWord(UpperText(tok));
                    _pos++;
                    continue;
                }

                if (tok.Kind == SqlFormatTokenKind.Dot)
                {
                    _writer.EmitTight(".");
                    _pos++;
                    continue;
                }

                if (tok.Kind == SqlFormatTokenKind.Comma)
                {
                    _writer.EmitTight(",");
                    _pos++;
                    continue;
                }

                if (tok.Kind == SqlFormatTokenKind.Operator)
                {
                    EmitOperator(tok, 0);
                    _pos++;
                    continue;
                }

                if (tok.Kind == SqlFormatTokenKind.Word)
                {
                    EmitFormattedWord(tok, ContextKind.FunctionArgs, false, inWindowSpec);
                }
                else
                {
                    _writer.EmitValue(tok.Text);
                }
                _pos++;
            }

            if (whenLineStartLength < 0)
                inWhenCondition = false;
        }

        private void HandleLeftParen(
            int outerEnd,
            int baseIndent,
            ContextKind outerContext,
            ClauseKind clause,
            bool inSelectHeader,
            bool inFetch,
            bool inWindowSpec)
        {
            ParenInfo info = AnalyzeParen(_pos, outerEnd);
            int openLineIndent = _writer.CurrentLineEffectiveIndent;
            int innerIndent = openLineIndent + IndentSize;

            SqlFormatToken prevSig = FindPrevSignificant(_pos);
            bool isCast = prevSig != null && (prevSig.IsKeyword("CAST") || prevSig.IsKeyword("TRY_CAST") || prevSig.IsKeyword("CONVERT"));
            bool isFunctionCall = IsFunctionCallOpenParen(prevSig);
            bool isOver = prevSig != null && prevSig.IsKeyword("OVER");
            bool isFilter = prevSig != null && prevSig.IsKeyword("FILTER");
            bool isInList = prevSig != null && prevSig.IsKeyword("IN") && !info.HasSubquery;
            bool isSubquery = StartsWithSubquery(_pos + 1, info.CloseIndex);

            // 左括号前的空格策略
            if (isFunctionCall)
            {
                _writer.EmitTight("(");
            }
            else if (prevSig != null && prevSig.Kind == SqlFormatTokenKind.LeftParen)
            {
                _writer.EmitTight("(");
            }
            else if (prevSig != null && prevSig.Kind == SqlFormatTokenKind.Operator && TightOperators.Contains(prevSig.Text))
            {
                _writer.EmitTight("(");
            }
            else if (_writer.AtLineStart || !_writer.HasContent)
            {
                _writer.EmitTight("(");
            }
            else
            {
                _writer.EmitOpenParenWithSpace();
            }

            _pos++; // 消费 '('

            // 空括号 ()
            if (FindNextNonComment(_pos, info.CloseIndex) >= info.CloseIndex && !info.HasComment)
            {
                _writer.EmitTight(")");
                if (_pos <= info.CloseIndex) _pos = info.CloseIndex + 1;
                return;
            }

            // 1. 子查询 (SELECT ...) / (WITH ...)
            if (isSubquery)
            {
                _writer.EnsureNewline(innerIndent);
                FormatRange(info.CloseIndex, innerIndent, ContextKind.Subquery);
                if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                {
                    _writer.EnsureNewline(openLineIndent);
                    _writer.EmitTight(")");
                    _pos++;
                }
                return;
            }

            // 2. 窗口函数 OVER (...)
            if (isOver)
            {
                bool expandOver = !_compact
                    && (info.SingleLineWidth > ShortOverMaxWidth || info.HasComment || info.HasCase || info.HasSubquery);
                if (expandOver)
                {
                    _writer.EnsureNewline(innerIndent);
                    FormatWindowOverBody(info.CloseIndex, innerIndent);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EnsureNewline(openLineIndent);
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                else
                {
                    FormatWindowOverSingleLine(info.CloseIndex);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                return;
            }

            // 3. 聚合过滤 FILTER (WHERE ...)
            if (isFilter)
            {
                bool expandFilter = !_compact
                    && (info.SingleLineWidth > ShortFilterMaxWidth || info.HasComment || info.HasSubquery || info.HasCase);
                if (expandFilter)
                {
                    _writer.EnsureNewline(innerIndent);
                    FormatRange(info.CloseIndex, innerIndent, ContextKind.FilterWhere);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EnsureNewline(openLineIndent);
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                else
                {
                    FormatSingleLineSequence(info.CloseIndex, false, false);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                return;
            }

            // 4. IN (...) 值列表（方案 A：短单行，长按宽度自动折行且 ')' 对齐）
            if (isInList)
            {
                bool expandIn = !_compact
                    && (info.ItemCount > ShortInMaxItems || info.SingleLineWidth > ShortInMaxWidth || info.HasComment || info.HasCase);
                if (expandIn)
                {
                    _writer.EnsureNewline(innerIndent);
                    FormatInListWrapped(info.CloseIndex, innerIndent, inFetch, inWindowSpec);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EnsureNewline(openLineIndent);
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                else
                {
                    FormatSingleLineSequence(info.CloseIndex, inFetch, inWindowSpec);
                    if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                    {
                        _writer.EmitTight(")");
                        _pos++;
                    }
                }
                return;
            }

            // 5. CAST / 函数调用参数（保持函数参数不乱折行，内部若含展开 CASE/子查询则正常嵌套）
            if (isCast || isFunctionCall)
            {
                ContextKind argContext = isCast ? ContextKind.CastArgs : ContextKind.FunctionArgs;
                FormatRange(info.CloseIndex, openLineIndent, argContext);
                if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                {
                    _writer.EmitTight(")");
                    _pos++;
                }
                return;
            }

            // 6. 布尔 / 表达式分组 (...)
            bool expandGroup = !_compact
                && (info.SingleLineWidth > ShortGroupMaxWidth
                    || info.HasComment
                    || info.HasSubquery
                    || info.HasCase
                    || (info.HasNestedParen && info.BoolOpCount > 0)
                    || info.BoolOpCount > ShortGroupMaxBoolOps);
            if (expandGroup && !inSelectHeader)
            {
                _writer.EnsureNewline(innerIndent);
                FormatRange(info.CloseIndex, innerIndent, ContextKind.GroupExpr);
                if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                {
                    _writer.EnsureNewline(openLineIndent);
                    _writer.EmitTight(")");
                    _pos++;
                }
            }
            else
            {
                FormatSingleLineSequence(info.CloseIndex, inFetch, inWindowSpec);
                if (_pos <= info.CloseIndex && _pos < _tokens.Count && _tokens[_pos].Kind == SqlFormatTokenKind.RightParen)
                {
                    _writer.EmitTight(")");
                    _pos++;
                }
            }

            if (outerContext == ContextKind.TopLevel && clause == ClauseKind.None && inFetch)
                return;
        }

        private void FormatInListWrapped(int closeIndex, int itemIndent, bool inFetch, bool inWindowSpec)
        {
            bool lineHasItem = false;
            while (_pos < closeIndex)
            {
                SqlFormatToken tok = _tokens[_pos];
                if (tok.IsComment)
                {
                    EmitComment(tok, ClauseKind.None, false, itemIndent, itemIndent, ContextKind.InList);
                    _pos++;
                    lineHasItem = false;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Comma)
                {
                    _writer.EmitTight(",");
                    _pos++;
                    if (_pos < closeIndex && _tokens[_pos].IsComment && _tokens[_pos].NewlinesBefore == 0)
                    {
                        EmitComment(_tokens[_pos], ClauseKind.None, false, itemIndent, itemIndent, ContextKind.InList);
                        _pos++;
                        lineHasItem = false;
                        continue;
                    }
                    int nextWidth = MeasureNextListItemWidth(_pos, closeIndex, inFetch, inWindowSpec);
                    if (lineHasItem && _writer.CurrentLineLength + 1 + nextWidth > InWrapMaxWidth)
                    {
                        _writer.EnsureNewline(itemIndent);
                        lineHasItem = false;
                    }
                    continue;
                }
                if (tok.IsKeyword("CASE"))
                {
                    CaseInfo c = AnalyzeCase(_pos, closeIndex);
                    FormatCase(c, inWindowSpec);
                    lineHasItem = true;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.LeftParen)
                {
                    HandleLeftParen(closeIndex, itemIndent, ContextKind.FunctionArgs, ClauseKind.None, false, inFetch, inWindowSpec);
                    lineHasItem = true;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Dot)
                {
                    _writer.EmitTight(".");
                }
                else if (tok.Kind == SqlFormatTokenKind.Operator)
                {
                    EmitOperator(tok, 0);
                }
                else if (tok.Kind == SqlFormatTokenKind.Word)
                {
                    EmitFormattedWord(tok, ContextKind.InList, inFetch, inWindowSpec);
                }
                else
                {
                    _writer.EmitValue(tok.Text);
                }
                lineHasItem = true;
                _pos++;
            }
        }

        private void FormatWindowOverBody(int closeIndex, int bodyIndent)
        {
            bool between = false;
            while (_pos < closeIndex)
            {
                SqlFormatToken tok = _tokens[_pos];
                if (tok.IsComment)
                {
                    EmitComment(tok, ClauseKind.None, false, bodyIndent, bodyIndent, ContextKind.WindowOver);
                    _pos++;
                    continue;
                }
                if (IsTwoWordClause(_pos, closeIndex, "PARTITION", "BY"))
                {
                    if (_writer.HasContent && !_writer.AtLineStart)
                        _writer.EnsureNewline(bodyIndent);
                    _writer.EmitWord("PARTITION");
                    _pos++;
                    SkipAndEmitInlineCommentIfAny(closeIndex, bodyIndent);
                    _writer.EmitWord("BY");
                    _pos++;
                    between = false;
                    continue;
                }
                if (IsTwoWordClause(_pos, closeIndex, "ORDER", "BY"))
                {
                    if (_writer.HasContent && !_writer.AtLineStart)
                        _writer.EnsureNewline(bodyIndent);
                    _writer.EmitWord("ORDER");
                    _pos++;
                    SkipAndEmitInlineCommentIfAny(closeIndex, bodyIndent);
                    _writer.EmitWord("BY");
                    _pos++;
                    between = false;
                    continue;
                }
                if (!between && (tok.IsKeyword("ROWS") || tok.IsKeyword("RANGE") || tok.IsKeyword("GROUPS"))
                    && IsWindowFrameStart(_pos, closeIndex))
                {
                    if (_writer.HasContent && !_writer.AtLineStart)
                        _writer.EnsureNewline(bodyIndent);
                    _writer.EmitWord(UpperText(tok));
                    _pos++;
                    continue;
                }
                if (tok.IsKeyword("BETWEEN"))
                {
                    between = true;
                    _writer.EmitWord("BETWEEN");
                    _pos++;
                    continue;
                }
                if (tok.IsKeyword("AND") && between)
                {
                    between = false;
                    _writer.EmitWord("AND");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Comma)
                {
                    _writer.EmitTight(",");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Dot)
                {
                    _writer.EmitTight(".");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Operator)
                {
                    EmitOperator(tok, 0);
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.LeftParen)
                {
                    HandleLeftParen(closeIndex, bodyIndent, ContextKind.FunctionArgs, ClauseKind.None, false, false, true);
                    continue;
                }
                if (tok.IsKeyword("CASE"))
                {
                    CaseInfo c = AnalyzeCase(_pos, closeIndex);
                    FormatCase(c, true);
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Word)
                {
                    EmitFormattedWord(tok, ContextKind.WindowOver, false, true);
                }
                else
                {
                    _writer.EmitValue(tok.Text);
                }
                _pos++;
            }
        }

        private void FormatWindowOverSingleLine(int closeIndex)
        {
            FormatSingleLineSequence(closeIndex, false, true);
        }

        private void FormatSingleLineSequence(int endExclusive, bool inFetch, bool inWindowSpec)
        {
            int bracketDepth = 0;
            while (_pos < endExclusive)
            {
                SqlFormatToken tok = _tokens[_pos];
                if (tok.IsComment)
                {
                    EmitComment(tok, ClauseKind.None, false, _writer.CurrentLineEffectiveIndent, _writer.CurrentLineEffectiveIndent, ContextKind.FunctionArgs);
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.LeftBracket)
                {
                    bracketDepth++;
                    _writer.EmitTight("[");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.RightBracket)
                {
                    if (bracketDepth > 0) bracketDepth--;
                    _writer.EmitTight("]");
                    _pos++;
                    continue;
                }
                if (tok.IsKeyword("CASE"))
                {
                    CaseInfo c = AnalyzeCase(_pos, endExclusive);
                    FormatCase(c, inWindowSpec);
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.LeftParen)
                {
                    HandleLeftParen(endExclusive, _writer.CurrentLineEffectiveIndent, ContextKind.FunctionArgs, ClauseKind.None, false, inFetch, inWindowSpec);
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Comma)
                {
                    _writer.EmitTight(",");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Dot)
                {
                    _writer.EmitTight(".");
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Operator)
                {
                    EmitOperator(tok, bracketDepth);
                    _pos++;
                    continue;
                }
                if (tok.Kind == SqlFormatTokenKind.Word)
                {
                    EmitFormattedWord(tok, inWindowSpec ? ContextKind.WindowOver : ContextKind.FunctionArgs, inFetch, inWindowSpec);
                }
                else
                {
                    _writer.EmitValue(tok.Text);
                }
                _pos++;
            }
        }

        private void EmitComment(
            SqlFormatToken comment,
            ClauseKind clause,
            bool inSelectHeader,
            int baseIndent,
            int itemIndent,
            ContextKind context)
        {
            if (comment.Kind == SqlFormatTokenKind.LineComment)
            {
                if (comment.NewlinesBefore == 0 && _writer.HasContent && !_writer.AtLineStart)
                {
                    // 行尾注释：留在当前行末尾并强制下一个 Token 另起一行
                    _writer.EmitInlineComment(comment.Text);
                }
                else
                {
                    // 独立行注释
                    if (_writer.HasContent)
                    {
                        int targetIndent = (clause == ClauseKind.None || inSelectHeader) ? baseIndent : itemIndent;
                        if (comment.NewlinesBefore >= 2)
                            _writer.EnsureBlankLine(targetIndent);
                        else
                            _writer.EnsureNewline(targetIndent);
                    }
                    _writer.EmitStandaloneLineComment(comment.Text);
                }
                return;
            }

            // 块注释 /* ... */
            if (comment.IsHint && comment.NewlinesBefore == 0 && _writer.HasContent && !_writer.AtLineStart)
            {
                _writer.EmitWord(comment.Text);
                return;
            }

            if (comment.NewlinesBefore == 0 && _writer.HasContent && !_writer.AtLineStart)
            {
                _writer.EmitWord(comment.Text);
            }
            else
            {
                if (_writer.HasContent)
                {
                    int targetIndent = (clause == ClauseKind.None || inSelectHeader || context == ContextKind.TopLevel) ? baseIndent : itemIndent;
                    if (comment.NewlinesBefore >= 2)
                        _writer.EnsureBlankLine(targetIndent);
                    else
                        _writer.EnsureNewline(targetIndent);
                }
                _writer.EmitValue(comment.Text);
                if (comment.NewlinesBefore >= 1 && _pos + 1 < _tokens.Count && _tokens[_pos + 1].NewlinesBefore >= 1)
                {
                    int nextIndent = (clause == ClauseKind.None || inSelectHeader) ? baseIndent : itemIndent;
                    _writer.EnsureNewline(nextIndent);
                }
            }
        }

        private void EmitInlineCommentsBeforeNext(int endExclusive, int baseIndent)
        {
            while (_pos < endExclusive && _tokens[_pos].IsComment && _tokens[_pos].NewlinesBefore == 0)
            {
                EmitComment(_tokens[_pos], ClauseKind.None, false, baseIndent, baseIndent, ContextKind.TopLevel);
                _pos++;
            }
        }

        private void SkipAndEmitInlineCommentIfAny(int endExclusive, int baseIndent)
        {
            while (_pos < endExclusive && _tokens[_pos].IsComment)
            {
                EmitComment(_tokens[_pos], ClauseKind.None, false, baseIndent, baseIndent, ContextKind.TopLevel);
                _pos++;
            }
        }

        private void EmitOperator(SqlFormatToken token, int bracketDepth)
        {
            string op = token.Text;
            if (TightOperators.Contains(op))
            {
                _writer.EmitTightOperator(op);
                return;
            }

            if (op == ":" && bracketDepth > 0)
            {
                _writer.EmitTightOperator(op);
                return;
            }

            if (op == "*")
            {
                SqlFormatToken prevSig = FindPrevSignificant(_pos);
                if (prevSig != null && (prevSig.Kind == SqlFormatTokenKind.Dot || prevSig.Kind == SqlFormatTokenKind.LeftParen))
                {
                    _writer.EmitTight("*");
                    return;
                }
            }

            if ((op == "-" || op == "+" || op == "~") && IsUnaryOperator(_pos))
            {
                _writer.EmitUnaryPrefix(op);
                return;
            }

            _writer.EmitBinaryOperator(op);
        }

        private void EmitFormattedWord(SqlFormatToken token, ContextKind context, bool inFetch, bool inWindowSpec)
        {
            if (ShouldUppercase(_pos, context, inFetch, inWindowSpec))
                _writer.EmitWord(UpperText(token));
            else
                _writer.EmitValue(token.Text);
        }

        private bool ShouldUppercase(int index, ContextKind context, bool inFetch, bool inWindowSpec)
        {
            SqlFormatToken token = _tokens[index];
            if (token.Kind != SqlFormatTokenKind.Word)
                return false;

            SqlFormatToken prevSig = FindPrevSignificant(index);
            SqlFormatToken nextSig = FindNextNonCommentToken(index + 1, _tokens.Count);

            // 点号后的成员名绝不大写（如 t.name、t.status、t.date）
            if (prevSig != null && prevSig.Kind == SqlFormatTokenKind.Dot)
                return false;

            // AS 后的别名不大写；仅在 CAST(... AS type) 中允许大写 SQL 类型关键字
            if (prevSig != null && prevSig.IsKeyword("AS"))
            {
                if (context == ContextKind.CastArgs && DataTypeKeywords.Contains(token.Text))
                    return true;
                return false;
            }

            // 紧跟左括号且不在关键字白名单内时视为函数名，保留用户原大小写
            if (nextSig != null && nextSig.Kind == SqlFormatTokenKind.LeftParen && !KeywordsBeforeParen.Contains(token.Text))
                return false;

            // 上下文关键字：NULLS FIRST / LAST
            if (prevSig != null && prevSig.IsKeyword("NULLS")
                && (token.IsKeyword("FIRST") || token.IsKeyword("LAST")))
                return true;

            // 上下文关键字：FETCH FIRST / NEXT ... ROW / ROWS ONLY
            if (inFetch && (token.IsKeyword("FIRST") || token.IsKeyword("NEXT")
                || token.IsKeyword("ROW") || token.IsKeyword("ROWS") || token.IsKeyword("ONLY")))
                return true;

            // 上下文关键字：窗口框架词
            if (inWindowSpec && WindowFrameKeywords.Contains(token.Text))
                return true;

            // 上下文关键字：CREATE/DROP/ALTER/UNIQUE INDEX
            if (token.IsKeyword("INDEX") && prevSig != null
                && (prevSig.IsKeyword("CREATE") || prevSig.IsKeyword("DROP")
                    || prevSig.IsKeyword("ALTER") || prevSig.IsKeyword("UNIQUE")))
                return true;

            // 上下文关键字：DATE/TIME/TIMESTAMP/INTERVAL '...'
            if (DateLiteralPrefixKeywords.Contains(token.Text)
                && nextSig != null && nextSig.Kind == SqlFormatTokenKind.StringLiteral)
                return true;

            return CoreKeywords.Contains(token.Text);
        }

        private CaseInfo AnalyzeCase(int caseIndex, int limitExclusive)
        {
            CaseInfo info = new CaseInfo();
            int endIdx = FindMatchingCaseEnd(caseIndex, limitExclusive);
            info.EndIndex = endIdx;

            int nestedCaseDepth = 0;
            int parenDepth = 0;
            bool inWhen = false;
            bool inBetween = false;
            bool sawFirstWhen = false;
            int singleWidth = 4; // "CASE"

            for (int i = caseIndex + 1; i < endIdx; i++)
            {
                SqlFormatToken t = _tokens[i];
                if (t.IsComment)
                {
                    info.HasComment = true;
                    continue;
                }

                singleWidth += EstimateTokenWidth(t, i, true);

                if (t.Kind == SqlFormatTokenKind.LeftParen)
                {
                    parenDepth++;
                    continue;
                }
                if (t.Kind == SqlFormatTokenKind.RightParen)
                {
                    if (parenDepth > 0) parenDepth--;
                    continue;
                }

                if (parenDepth > 0)
                {
                    if (t.IsKeyword("SELECT") || t.IsKeyword("WITH"))
                        info.HasNestedCaseOrSubquery = true;
                    continue;
                }

                if (t.IsKeyword("CASE"))
                {
                    nestedCaseDepth++;
                    info.HasNestedCaseOrSubquery = true;
                    continue;
                }
                if (t.IsKeyword("END"))
                {
                    if (nestedCaseDepth > 0) nestedCaseDepth--;
                    continue;
                }

                if (nestedCaseDepth > 0)
                    continue;

                if (t.IsKeyword("WHEN"))
                {
                    info.WhenCount++;
                    sawFirstWhen = true;
                    inWhen = true;
                    inBetween = false;
                }
                else if (t.IsKeyword("THEN") || t.IsKeyword("ELSE"))
                {
                    inWhen = false;
                    inBetween = false;
                }
                else if (t.IsKeyword("BETWEEN"))
                {
                    inBetween = true;
                }
                else if (inWhen && (t.IsKeyword("AND") || t.IsKeyword("OR")))
                {
                    if (t.IsKeyword("AND") && inBetween)
                    {
                        inBetween = false;
                    }
                    else
                    {
                        info.HasBooleanOpInWhen = true;
                    }
                }
                else if (!sawFirstWhen)
                {
                    info.IsSimple = true;
                }
            }

            singleWidth += 4; // " END"
            info.SingleLineWidth = singleWidth;

            if (_compact)
            {
                info.ShouldExpand = info.HasComment && HasLineComment(caseIndex + 1, endIdx);
            }
            else
            {
                bool isShortSingleBranch = info.WhenCount == 1
                    && !info.HasBooleanOpInWhen
                    && !info.HasNestedCaseOrSubquery
                    && !info.HasComment
                    && info.SingleLineWidth <= ShortCaseMaxWidth;
                info.ShouldExpand = !isShortSingleBranch;
            }

            return info;
        }

        private ParenInfo AnalyzeParen(int openIndex, int outerEnd)
        {
            ParenInfo info = new ParenInfo();
            int closeIndex = FindMatchingParen(openIndex, outerEnd);
            info.CloseIndex = closeIndex;

            int parenDepth = 0;
            int caseDepth = 0;
            bool hasAnyContent = false;
            int commasAtTop = 0;
            int width = 2; // "()"
            bool inBetween = false;

            for (int i = openIndex + 1; i < closeIndex; i++)
            {
                SqlFormatToken t = _tokens[i];
                if (t.IsComment)
                {
                    info.HasComment = true;
                    continue;
                }

                hasAnyContent = true;
                width += EstimateTokenWidth(t, i, i > openIndex + 1);

                if (t.Kind == SqlFormatTokenKind.LeftParen)
                {
                    parenDepth++;
                    info.HasNestedParen = true;
                    continue;
                }
                if (t.Kind == SqlFormatTokenKind.RightParen)
                {
                    if (parenDepth > 0) parenDepth--;
                    continue;
                }

                if (parenDepth > 0)
                {
                    if (t.IsKeyword("SELECT") || t.IsKeyword("WITH"))
                        info.HasSubquery = true;
                    if (t.IsKeyword("CASE"))
                        info.HasCase = true;
                    continue;
                }

                if (t.IsKeyword("CASE"))
                {
                    caseDepth++;
                    info.HasCase = true;
                    continue;
                }
                if (t.IsKeyword("END"))
                {
                    if (caseDepth > 0) caseDepth--;
                    continue;
                }

                if (caseDepth > 0)
                    continue;

                if (t.IsKeyword("SELECT") || t.IsKeyword("WITH"))
                {
                    info.HasSubquery = true;
                }
                else if (t.Kind == SqlFormatTokenKind.Comma)
                {
                    commasAtTop++;
                    inBetween = false;
                }
                else if (t.IsKeyword("BETWEEN"))
                {
                    inBetween = true;
                }
                else if (t.IsKeyword("AND") || t.IsKeyword("OR"))
                {
                    if (t.IsKeyword("AND") && inBetween)
                        inBetween = false;
                    else
                        info.BoolOpCount++;
                }
            }

            info.ItemCount = hasAnyContent ? commasAtTop + 1 : 0;
            info.SingleLineWidth = width;
            return info;
        }

        private int FindMatchingParen(int openIndex, int limitExclusive)
        {
            int depth = 1;
            for (int i = openIndex + 1; i < limitExclusive; i++)
            {
                if (_tokens[i].Kind == SqlFormatTokenKind.LeftParen) depth++;
                else if (_tokens[i].Kind == SqlFormatTokenKind.RightParen)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return limitExclusive - 1;
        }

        private int FindMatchingCaseEnd(int caseIndex, int limitExclusive)
        {
            int depth = 1;
            int parenDepth = 0;
            for (int i = caseIndex + 1; i < limitExclusive; i++)
            {
                SqlFormatToken t = _tokens[i];
                if (t.Kind == SqlFormatTokenKind.LeftParen)
                {
                    parenDepth++;
                }
                else if (t.Kind == SqlFormatTokenKind.RightParen)
                {
                    if (parenDepth > 0) parenDepth--;
                }
                else if (parenDepth == 0)
                {
                    if (t.IsKeyword("CASE")) depth++;
                    else if (t.IsKeyword("END"))
                    {
                        depth--;
                        if (depth == 0) return i;
                    }
                }
            }
            return limitExclusive - 1;
        }

        private bool ShouldBreakBooleanOp(ContextKind context, ClauseKind clause, bool inBetween)
        {
            if (inBetween) return false;
            if (context == ContextKind.FunctionArgs || context == ContextKind.CastArgs || context == ContextKind.InList)
                return false;
            if (context == ContextKind.GroupExpr || context == ContextKind.FilterWhere)
                return true;
            return clause == ClauseKind.Where
                || clause == ClauseKind.Having
                || clause == ClauseKind.Qualify
                || clause == ClauseKind.Join;
        }

        private bool ShouldBreakAfterComma(ContextKind context, ClauseKind clause, bool inGroupCommaWrap, bool inSetArgs)
        {
            if (_compact) return false;
            if (context == ContextKind.FunctionArgs || context == ContextKind.CastArgs
                || context == ContextKind.InList || context == ContextKind.WindowOver
                || context == ContextKind.GroupExpr)
                return false;

            if (inSetArgs)
                return true;

            return clause == ClauseKind.Select
                || clause == ClauseKind.From
                || clause == ClauseKind.GroupBy
                || clause == ClauseKind.OrderBy
                || clause == ClauseKind.DistributeSortClusterBy
                || clause == ClauseKind.Window
                || inGroupCommaWrap;
        }

        private bool IsCteStart(int withIndex, int endExclusive)
        {
            int next = FindNextNonComment(withIndex + 1, endExclusive);
            if (next >= endExclusive) return false;
            if (_tokens[next].IsKeyword("TIES")) return false;
            if (_tokens[next].IsKeyword("RECURSIVE"))
                next = FindNextNonComment(next + 1, endExclusive);
            if (next >= endExclusive) return false;
            if (_tokens[next].Kind != SqlFormatTokenKind.Word && _tokens[next].Kind != SqlFormatTokenKind.QuotedIdentifier)
                return false;
            int afterName = FindNextNonComment(next + 1, endExclusive);
            if (afterName >= endExclusive) return false;
            if (_tokens[afterName].Kind == SqlFormatTokenKind.LeftParen)
            {
                int close = FindMatchingParen(afterName, endExclusive);
                afterName = FindNextNonComment(close + 1, endExclusive);
            }
            return afterName < endExclusive && _tokens[afterName].IsKeyword("AS");
        }

        private bool TryMatchJoinClause(int start, int endExclusive, out int joinEnd)
        {
            joinEnd = start;
            SqlFormatToken first = _tokens[start];
            if (first.IsKeyword("JOIN") || first.IsKeyword("STRAIGHT_JOIN"))
            {
                joinEnd = start + 1;
                return true;
            }

            if (first.IsKeyword("LEFT") || first.IsKeyword("RIGHT") || first.IsKeyword("FULL")
                || first.IsKeyword("INNER") || first.IsKeyword("CROSS") || first.IsKeyword("NATURAL"))
            {
                int p = FindNextNonComment(start + 1, endExclusive);
                if (p >= endExclusive) return false;

                // CROSS APPLY / OUTER APPLY
                if ((first.IsKeyword("CROSS") || first.IsKeyword("OUTER")) && _tokens[p].IsKeyword("APPLY"))
                {
                    joinEnd = p + 1;
                    return true;
                }

                // NATURAL [LEFT|RIGHT|FULL|INNER] [OUTER|SEMI|ANTI] JOIN
                if (first.IsKeyword("NATURAL")
                    && (_tokens[p].IsKeyword("LEFT") || _tokens[p].IsKeyword("RIGHT")
                        || _tokens[p].IsKeyword("FULL") || _tokens[p].IsKeyword("INNER")))
                {
                    p = FindNextNonComment(p + 1, endExclusive);
                    if (p >= endExclusive) return false;
                }

                if (_tokens[p].IsKeyword("OUTER") || _tokens[p].IsKeyword("SEMI") || _tokens[p].IsKeyword("ANTI"))
                {
                    p = FindNextNonComment(p + 1, endExclusive);
                    if (p >= endExclusive) return false;
                }

                if (_tokens[p].IsKeyword("JOIN"))
                {
                    joinEnd = p + 1;
                    return true;
                }
            }

            if (first.IsKeyword("OUTER"))
            {
                int p = FindNextNonComment(start + 1, endExclusive);
                if (p < endExclusive && _tokens[p].IsKeyword("APPLY"))
                {
                    joinEnd = p + 1;
                    return true;
                }
            }

            return false;
        }

        private bool IsTwoWordClause(int start, int endExclusive, string first, string second)
        {
            if (start >= endExclusive || !_tokens[start].IsKeyword(first))
                return false;
            int next = FindNextNonComment(start + 1, endExclusive);
            return next < endExclusive && _tokens[next].IsKeyword(second);
        }

        private bool IsWindowFrameStart(int index, int endExclusive)
        {
            int next = FindNextNonComment(index + 1, endExclusive);
            if (next >= endExclusive) return false;
            SqlFormatToken nt = _tokens[next];
            return nt.IsKeyword("BETWEEN") || nt.IsKeyword("UNBOUNDED") || nt.IsKeyword("CURRENT") || nt.Kind == SqlFormatTokenKind.Number;
        }

        private bool StartsWithSubquery(int start, int endExclusive)
        {
            int first = FindNextNonComment(start, endExclusive);
            if (first >= endExclusive) return false;
            return _tokens[first].IsKeyword("SELECT") || _tokens[first].IsKeyword("WITH");
        }

        private bool IsSelectHeaderToken(SqlFormatToken token)
        {
            return token.IsKeyword("DISTINCT") || token.IsKeyword("ALL") || token.IsKeyword("TOP")
                || token.IsKeyword("PERCENT") || token.IsKeyword("WITH") || token.IsKeyword("TIES")
                || (token.Kind == SqlFormatTokenKind.BlockComment && token.IsHint);
        }

        private bool IsFunctionCallOpenParen(SqlFormatToken prevSig)
        {
            if (prevSig == null) return false;
            if (prevSig.Kind == SqlFormatTokenKind.QuotedIdentifier) return true;
            if (prevSig.Kind == SqlFormatTokenKind.Word && !KeywordsBeforeParen.Contains(prevSig.Text))
                return true;
            return false;
        }

        private bool IsUnaryOperator(int index)
        {
            SqlFormatToken prevSig = FindPrevSignificant(index);
            if (prevSig == null) return true;
            switch (prevSig.Kind)
            {
                case SqlFormatTokenKind.LeftParen:
                case SqlFormatTokenKind.LeftBracket:
                case SqlFormatTokenKind.Comma:
                case SqlFormatTokenKind.Semicolon:
                case SqlFormatTokenKind.Operator:
                    return true;
                case SqlFormatTokenKind.Word:
                    return UnaryPrefixKeywords.Contains(prevSig.Text);
                default:
                    return false;
            }
        }

        private bool HasLineComment(int start, int endExclusive)
        {
            for (int i = start; i < endExclusive; i++)
            {
                if (_tokens[i].Kind == SqlFormatTokenKind.LineComment)
                    return true;
            }
            return false;
        }

        private bool HasMoreNonTrivia(int start, int endExclusive)
        {
            return start < endExclusive;
        }

        private int FindNextNonComment(int start, int endExclusive)
        {
            int i = start;
            while (i < endExclusive && _tokens[i].IsComment)
                i++;
            return i;
        }

        private SqlFormatToken FindNextNonCommentToken(int start, int endExclusive)
        {
            int idx = FindNextNonComment(start, endExclusive);
            return idx < endExclusive ? _tokens[idx] : null;
        }

        private SqlFormatToken FindPrevSignificant(int index)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (!_tokens[i].IsComment)
                    return _tokens[i];
            }
            return null;
        }

        private int MeasureThenResultWidth(int start, int endExclusive, bool inWindowSpec)
        {
            int width = 0;
            int parenDepth = 0;
            int caseDepth = 0;
            for (int i = start; i < endExclusive; i++)
            {
                SqlFormatToken t = _tokens[i];
                if (t.IsComment) continue;
                if (parenDepth == 0 && caseDepth == 0 && (t.IsKeyword("WHEN") || t.IsKeyword("ELSE") || t.IsKeyword("END")))
                    break;
                if (t.Kind == SqlFormatTokenKind.LeftParen) parenDepth++;
                else if (t.Kind == SqlFormatTokenKind.RightParen && parenDepth > 0) parenDepth--;
                else if (parenDepth == 0 && t.IsKeyword("CASE")) caseDepth++;
                else if (parenDepth == 0 && t.IsKeyword("END") && caseDepth > 0) caseDepth--;
                width += EstimateTokenWidth(t, i, i > start);
            }
            return inWindowSpec ? width : width;
        }

        private int MeasureNextListItemWidth(int start, int endExclusive, bool inFetch, bool inWindowSpec)
        {
            int width = 0;
            int parenDepth = 0;
            int caseDepth = 0;
            for (int i = start; i < endExclusive; i++)
            {
                SqlFormatToken t = _tokens[i];
                if (t.IsComment) continue;
                if (parenDepth == 0 && caseDepth == 0 && t.Kind == SqlFormatTokenKind.Comma)
                    break;
                if (t.Kind == SqlFormatTokenKind.LeftParen) parenDepth++;
                else if (t.Kind == SqlFormatTokenKind.RightParen && parenDepth > 0) parenDepth--;
                else if (parenDepth == 0 && t.IsKeyword("CASE")) caseDepth++;
                else if (parenDepth == 0 && t.IsKeyword("END") && caseDepth > 0) caseDepth--;
                width += EstimateTokenWidth(t, i, i > start);
            }
            return (inFetch || inWindowSpec) ? width : width;
        }

        private int EstimateTokenWidth(SqlFormatToken token, int index, bool includeLeadingSpace)
        {
            int len = token.Text.Length;
            if (!includeLeadingSpace) return len;

            if (token.Kind == SqlFormatTokenKind.Comma
                || token.Kind == SqlFormatTokenKind.Semicolon
                || token.Kind == SqlFormatTokenKind.RightParen
                || token.Kind == SqlFormatTokenKind.RightBracket
                || token.Kind == SqlFormatTokenKind.Dot)
                return len;

            if (token.Kind == SqlFormatTokenKind.Operator && TightOperators.Contains(token.Text))
                return len;

            SqlFormatToken prev = FindPrevSignificant(index);
            if (prev == null) return len;
            if (prev.Kind == SqlFormatTokenKind.LeftParen
                || prev.Kind == SqlFormatTokenKind.LeftBracket
                || prev.Kind == SqlFormatTokenKind.Dot)
                return len;
            if (prev.Kind == SqlFormatTokenKind.Operator && TightOperators.Contains(prev.Text))
                return len;
            if (token.Kind == SqlFormatTokenKind.LeftParen && IsFunctionCallOpenParen(prev))
                return len;

            return len + 1;
        }

        private static string UpperText(SqlFormatToken token)
        {
            return token.Text.ToUpperInvariant();
        }

        /// <summary>管理缩进、空白压缩、行尾无多余空格与换行输出的内部写入器。</summary>
        private sealed class SqlFormatWriter
        {
            private readonly StringBuilder _sb = new StringBuilder();
            private readonly string _lineBreak;
            private int _pendingIndent;
            private int _pendingNewlines;
            private bool _pendingSpace;
            private bool _atLineStart = true;
            private int _currentLineIndent;
            private int _currentLineLength;
            private bool _hasContent;
            private bool _afterLineComment;

            public SqlFormatWriter(string lineBreak)
            {
                _lineBreak = lineBreak;
            }

            public bool HasContent => _hasContent;
            public bool AtLineStart => _atLineStart;
            public int CurrentLineLength => (_atLineStart || _pendingNewlines > 0 || _afterLineComment) ? _pendingIndent : _currentLineLength;
            public int CurrentLineEffectiveIndent => (_atLineStart || _pendingNewlines > 0 || _afterLineComment) ? _pendingIndent : _currentLineIndent;
            public bool HasNewlineSinceOpen => _pendingNewlines > 0 || _atLineStart;

            public void EnsureNewline(int indent)
            {
                _pendingIndent = Math.Max(0, indent);
                if (!_hasContent)
                {
                    _atLineStart = true;
                    _pendingSpace = false;
                    return;
                }
                if (_pendingNewlines < 1)
                    _pendingNewlines = 1;
                _pendingSpace = false;
            }

            public void EnsureBlankLine(int indent)
            {
                _pendingIndent = Math.Max(0, indent);
                if (!_hasContent)
                {
                    _atLineStart = true;
                    _pendingSpace = false;
                    return;
                }
                _pendingNewlines = 2;
                _pendingSpace = false;
            }

            public void EmitWord(string text)
            {
                PrepareForToken(true);
                AppendRaw(text);
                _pendingSpace = true;
            }

            public void EmitValue(string text)
            {
                PrepareForToken(true);
                AppendRaw(text);
                _pendingSpace = true;
            }

            public void EmitTight(string text)
            {
                if (_afterLineComment)
                {
                    EnsureNewline(_pendingIndent);
                }
                PrepareForToken(false);
                AppendRaw(text);
                if (text == "," || text == ")" || text == "]" || text == "*")
                    _pendingSpace = true;
                else
                    _pendingSpace = false;
            }

            public void EmitTightOperator(string op)
            {
                if (_afterLineComment)
                {
                    EnsureNewline(_pendingIndent);
                }
                PrepareForToken(false);
                AppendRaw(op);
                _pendingSpace = false;
            }

            public void EmitUnaryPrefix(string op)
            {
                PrepareForToken(true);
                AppendRaw(op);
                _pendingSpace = false;
            }

            public void EmitBinaryOperator(string op)
            {
                PrepareForToken(true);
                AppendRaw(op);
                _pendingSpace = true;
            }

            public void EmitOpenParenWithSpace()
            {
                PrepareForToken(true);
                AppendRaw("(");
                _pendingSpace = false;
            }

            public void EmitInlineComment(string text)
            {
                TrimTrailingSpaces();
                if (_hasContent && !_atLineStart)
                {
                    _sb.Append(' ');
                    _currentLineLength++;
                }
                AppendRaw(text);
                _pendingSpace = false;
                _afterLineComment = true;
                _pendingNewlines = 1;
            }

            public void EmitStandaloneLineComment(string text)
            {
                PrepareForToken(false);
                AppendRaw(text);
                _pendingSpace = false;
                _afterLineComment = true;
                _pendingNewlines = 1;
            }

            public override string ToString()
            {
                TrimTrailingSpaces();
                return _sb.ToString();
            }

            private void PrepareForToken(bool allowLeadingSpace)
            {
                if (_pendingNewlines > 0 || _afterLineComment)
                {
                    TrimTrailingSpaces();
                    int count = Math.Min(2, Math.Max(1, _pendingNewlines));
                    for (int i = 0; i < count; i++)
                    {
                        _sb.Append(_lineBreak);
                    }
                    _pendingNewlines = 0;
                    _atLineStart = true;
                    _currentLineLength = 0;
                    _currentLineIndent = 0;
                    _pendingSpace = false;
                    _afterLineComment = false;
                }

                if (_atLineStart)
                {
                    if (_pendingIndent > 0)
                    {
                        _sb.Append(' ', _pendingIndent);
                        _currentLineIndent = _pendingIndent;
                        _currentLineLength = _pendingIndent;
                    }
                    else
                    {
                        _currentLineIndent = 0;
                        _currentLineLength = 0;
                    }
                    _atLineStart = false;
                    _pendingSpace = false;
                }
                else if (allowLeadingSpace && _pendingSpace)
                {
                    _sb.Append(' ');
                    _currentLineLength++;
                    _pendingSpace = false;
                }
                else
                {
                    _pendingSpace = false;
                }
            }

            private void AppendRaw(string text)
            {
                _sb.Append(text);
                _hasContent = true;

                int lastBreak = text.LastIndexOf('\n');
                if (lastBreak >= 0)
                {
                    _currentLineLength = text.Length - lastBreak - 1;
                }
                else
                {
                    _currentLineLength += text.Length;
                }
            }

            private void TrimTrailingSpaces()
            {
                while (_sb.Length > 0 && _sb[_sb.Length - 1] == ' ')
                {
                    _sb.Length--;
                    if (_currentLineLength > 0) _currentLineLength--;
                }
            }
        }
    }
}
