using System;
using System.Collections.Generic;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>候选项在列表上的角色，用来区分图标。</summary>
    internal enum SqlCompletionKind
    {
        /// <summary>T-SQL 关键字。</summary>
        Keyword,

        /// <summary>当前库名，或当前库目录里的架构名。MySQL 里两者同名。</summary>
        Schema,

        /// <summary>表。</summary>
        Table,

        /// <summary>视图。</summary>
        View,

        /// <summary>列。</summary>
        Column
    }

    /// <summary>补全候选项。插入文本是编码，名称和注释分开，供列表显示图标。</summary>
    internal sealed class SqlCompletionCandidate
    {
        /// <summary>创建一项候选项。</summary>
        /// <param name="kind">架构、表、列或关键字。</param>
        /// <param name="insertText">写入编辑器的编码。</param>
        /// <param name="label">列表上的名称。同名时可以带所属对象，不含注释。</param>
        /// <param name="comment">目录里的注释。没有时为空。</param>
        public SqlCompletionCandidate(SqlCompletionKind kind, string insertText, string label, string comment)
        {
            Kind = kind;
            InsertText = insertText ?? string.Empty;
            Label = string.IsNullOrEmpty(label) ? InsertText : label;
            Comment = comment ?? string.Empty;
        }

        /// <summary>获取候选项角色。</summary>
        public SqlCompletionKind Kind { get; }

        /// <summary>获取写入编辑器的编码。</summary>
        public string InsertText { get; }

        /// <summary>获取列表上的名称，不含注释。</summary>
        public string Label { get; }

        /// <summary>获取注释。没有时为空字符串。</summary>
        public string Comment { get; }
    }

    /// <summary>光标前正在输入的词，以及点号前已经写出的限定段。</summary>
    internal struct SqlCompletionToken
    {
        /// <summary>创建光标前的词。</summary>
        /// <param name="start">词在文档中的起点。</param>
        /// <param name="text">已经写下的前缀。点号后还没输入时为空。</param>
        /// <param name="afterDot">词前面是点号时为 true。</param>
        /// <param name="qualifiers">点号前从左到右的限定段。没有时为空数组。</param>
        public SqlCompletionToken(int start, string text, bool afterDot, string[] qualifiers)
        {
            Start = start;
            Text = text ?? string.Empty;
            AfterDot = afterDot;
            Qualifiers = qualifiers ?? new string[0];
        }

        /// <summary>获取词的起点。</summary>
        public int Start { get; }

        /// <summary>获取已经写下的前缀。</summary>
        public string Text { get; }

        /// <summary>获取词是否紧跟在点号后面。</summary>
        public bool AfterDot { get; }

        /// <summary>获取点号前从左到右的限定段。</summary>
        public string[] Qualifiers { get; }

        /// <summary>获取紧挨着当前词的那一段限定名。没有时为空。</summary>
        public string Qualifier
        {
            get { return Qualifiers.Length == 0 ? string.Empty : Qualifiers[Qualifiers.Length - 1]; }
        }
    }

    /// <summary>一次补全要用的表目录和列目录。匹配时只读，不连数据库。</summary>
    internal sealed class SqlCompletionSnapshot
    {
        /// <summary>还没有目录时使用的空快照。</summary>
        public static readonly SqlCompletionSnapshot Empty = new SqlCompletionSnapshot(null, null);

        /// <summary>创建快照。</summary>
        /// <param name="tables">表和视图。为空时当作没有对象。</param>
        /// <param name="columns">列。为空时当作没有列。</param>
        public SqlCompletionSnapshot(
            IReadOnlyList<DatabaseObjectMetadata> tables,
            IReadOnlyList<DatabaseColumnMetadata> columns)
        {
            Tables = tables ?? new DatabaseObjectMetadata[0];
            Columns = columns ?? new DatabaseColumnMetadata[0];
        }

        /// <summary>获取表和视图。</summary>
        public IReadOnlyList<DatabaseObjectMetadata> Tables { get; }

        /// <summary>获取列。</summary>
        public IReadOnlyList<DatabaseColumnMetadata> Columns { get; }
    }

    /// <summary>按光标所在子句从关键字和目录里选出候选项。</summary>
    /// <remarks>
    /// 不解析整句 SQL，也不引用编辑器控件。FROM、JOIN 写出的表（含架构.表、当前库.表）是这条语句的可用表。
    /// SELECT、WHERE 直接补这些表的列，不必先写表名和点号。架构、表、列按包含匹配，关键字按开头匹配。
    /// FROM 后先出当前库名，再按点号段进入架构或表。不按数据源种类分支。每一类最多 100 项。
    /// </remarks>
    internal static class SqlCompletionMatcher
    {
        private const int GroupLimit = 100;
        private const int CollectLimit = 400;

        /// <summary>读取光标前的标识符。点号本身不包含在词里。</summary>
        /// <param name="text">编辑器文档，换行是换行符。</param>
        /// <param name="caret">光标偏移。</param>
        /// <returns>当前词。文档为空时词也是空的。</returns>
        public static SqlCompletionToken ReadToken(string text, int caret)
        {
            if (text == null) text = string.Empty;
            if (caret < 0) caret = 0;
            if (caret > text.Length) caret = text.Length;
            int start = caret;
            while (start > 0 && IsWordChar(text[start - 1])) start--;
            bool afterDot = start > 0 && text[start - 1] == '.';
            string[] qualifiers = afterDot ? ReadQualifiers(text, start) : new string[0];
            return new SqlCompletionToken(start, text.Substring(start, caret - start), afterDot, qualifiers);
        }

        /// <summary>从当前词前的点号往左收集限定段，最左边是第一层。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="tokenStart">当前词起点。</param>
        /// <returns>从左到右的限定段。只有悬空点号时为空数组。</returns>
        private static string[] ReadQualifiers(string text, int tokenStart)
        {
            List<string> parts = new List<string>();
            int pos = tokenStart;
            while (pos > 0 && text[pos - 1] == '.')
            {
                int end = pos - 1;
                int start = end;
                while (start > 0 && IsWordChar(text[start - 1])) start--;
                if (start == end) break;
                parts.Insert(0, text.Substring(start, end - start));
                pos = start;
            }

            return parts.ToArray();
        }

        /// <summary>按当前词选出候选项。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="caret">光标偏移。</param>
        /// <param name="keywords">T-SQL 关键字。为空时不提供关键字。</param>
        /// <param name="snapshot">表和列。为空时只提供开头能对上的关键字。</param>
        /// <param name="currentDatabase">连接树上当前库名。空时不把库名当作第一层。</param>
        /// <returns>可以显示的候选项。没有命中时为空列表。</returns>
        public static IReadOnlyList<SqlCompletionCandidate> Match(
            string text,
            int caret,
            IReadOnlyList<string> keywords,
            SqlCompletionSnapshot snapshot,
            string currentDatabase)
        {
            if (text == null) text = string.Empty;
            if (keywords == null) keywords = new string[0];
            if (snapshot == null) snapshot = SqlCompletionSnapshot.Empty;
            if (currentDatabase == null) currentDatabase = string.Empty;
            CatalogIndex index = CatalogIndex.Build(snapshot);
            return Analyze(text, caret, keywords, index).Match(keywords, index, currentDatabase);
        }

        /// <summary>只分析已有目录下的光标范围和关联表，不读取数据库或生成候选列表。</summary>
        /// <param name="text">编辑器内部文档。</param>
        /// <param name="caret">对应文档的光标偏移。</param>
        /// <param name="keywords">现有关键字。</param>
        /// <param name="snapshot">只读目录快照。</param>
        /// <returns>与候选匹配共用的上下文；不持有编辑器资源。</returns>
        public static CompletionContext Analyze(string text, int caret, IReadOnlyList<string> keywords,
            SqlCompletionSnapshot snapshot)
        {
            return Analyze(text ?? string.Empty, caret, keywords ?? new string[0],
                CatalogIndex.ForDiagnostics(snapshot ?? SqlCompletionSnapshot.Empty));
        }

        /// <summary>统一解析候选匹配和诊断的语句、子句及别名，避免两套判断产生偏差。</summary>
        private static CompletionContext Analyze(string text, int caret, IReadOnlyList<string> keywords, CatalogIndex index)
        {
            SqlCompletionToken token = ReadToken(text, caret);
            HashSet<string> keywordSet = new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase);
            List<Word> words = ScanWords(text);
            SqlStatementBounds.Find(text, caret, out int statementStart, out int statementEnd);
            Clause clause = ReadClause(words, statementStart, statementEnd, token.Start, keywordSet);
            string previous = PreviousWord(words, statementStart, token.Start);
            Dictionary<string, List<DatabaseObjectMetadata>> aliases;
            List<DatabaseObjectMetadata> mentioned = TablesInStatement(
                text, words, statementStart, statementEnd, index, keywordSet, out aliases);
            return new CompletionContext(token, clause, previous, mentioned, aliases);
        }

        /// <summary>一次轻量分析的只读结果；仅当前语句表名保留目录引用，不拥有资源。</summary>
        internal sealed class CompletionContext
        {
            private readonly SqlCompletionToken _token;
            private readonly Clause _clause;
            private readonly string _previous;
            private readonly Dictionary<string, List<DatabaseObjectMetadata>> _aliases;
            private readonly List<DatabaseObjectMetadata> _tables;

            /// <summary>保存同一次分析的结果，供匹配和诊断共用。</summary>
            internal CompletionContext(SqlCompletionToken token, Clause clause, string previous,
                List<DatabaseObjectMetadata> tables, Dictionary<string, List<DatabaseObjectMetadata>> aliases)
            {
                _token = token;
                _clause = clause;
                _previous = previous;
                _tables = tables;
                _aliases = aliases;
            }

            /// <summary>获取当前语句在目录中识别到的表，不代表完整 SQL 依赖。</summary>
            public IReadOnlyList<DatabaseObjectMetadata> Tables => _tables;

            /// <summary>获取是否处于列子句。</summary>
            public bool IsColumn => _clause == Clause.Column;

            /// <summary>使用同一次上下文生成原有候选，不进行任何目录读取。</summary>
            internal IReadOnlyList<SqlCompletionCandidate> Match(IReadOnlyList<string> keywords,
                CatalogIndex index, string currentDatabase)
            {
                if (_token.AfterDot)
                    return Finish(MatchAfterDot(_token, index, _aliases, currentDatabase), _token.Text);
                if (_clause == Clause.Column)
                    return Finish(MatchColumns(_token.Text, keywords, index, _tables), _token.Text);
                return Finish(MatchSources(_token.Text, _previous, keywords, index, currentDatabase), _token.Text);
            }
        }

        /// <summary>判断当前位置是否处于 SELECT 投影列表且不在未闭合圆括号内。</summary>
        /// <param name="text">编辑器内部 LF 文档。</param>
        /// <param name="caret">插入或光标结束偏移。</param>
        /// <param name="keywords">T-SQL 关键字集合。</param>
        /// <returns>仅当当前语句最近子句为 SELECT 且未处于未闭合圆括号内时返回 true。</returns>
        public static bool IsSelectProjectionContext(string text, int caret, IReadOnlyList<string> keywords)
        {
            text = text ?? string.Empty;
            if (caret < 0) caret = 0;
            if (caret > text.Length) caret = text.Length;
            keywords = keywords ?? new string[0];

            SqlCompletionToken token = ReadToken(text, caret);
            SqlStatementBounds.Find(text, caret, out int statementStart, out int statementEnd);
            List<Word> words = ScanWords(text);
            HashSet<string> keywordSet = new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase);

            int clauseIndex = -1;
            for (int i = 0; i < words.Count; i++)
            {
                Word word = words[i];
                if (word.End > token.Start || word.Start < statementStart || word.End > statementEnd) continue;
                if (ClauseOf(word.Text, keywordSet) != Clause.Open)
                    clauseIndex = i;
            }

            if (clauseIndex < 0) return false;
            if (!words[clauseIndex].Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                return false;

            int depth = 0;
            int index = words[clauseIndex].End;
            int limit = Math.Min(token.Start, text.Length);
            while (index < limit)
            {
                char current = text[index];
                if (current == '-' && index + 1 < limit && text[index + 1] == '-')
                {
                    index += 2;
                    while (index < limit && text[index] != '\n') index++;
                    continue;
                }

                if (current == '/' && index + 1 < limit && text[index + 1] == '*')
                {
                    index += 2;
                    while (index + 1 < limit && !(text[index] == '*' && text[index + 1] == '/')) index++;
                    index = index + 1 < limit ? index + 2 : limit;
                    continue;
                }

                if (current == '\'' || current == '"')
                {
                    index = SkipQuoted(text, index, current);
                    continue;
                }

                if (current == '(')
                {
                    depth++;
                }
                else if (current == ')' && depth > 0)
                {
                    depth--;
                }

                index++;
            }

            return depth == 0;
        }

        /// <summary>这条语句 FROM、JOIN、UPDATE、INTO 后面已经写出的表。目录还没有时为空。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="caret">光标偏移，用来划定当前语句。</param>
        /// <param name="keywords">T-SQL 关键字。</param>
        /// <param name="snapshot">表目录。为空时返回空列表。</param>
        /// <returns>当前语句可用的表。点号连接的限定名已按架构收窄。</returns>
        public static IReadOnlyList<DatabaseObjectMetadata> MentionedTables(
            string text,
            int caret,
            IReadOnlyList<string> keywords,
            SqlCompletionSnapshot snapshot)
        {
            return Analyze(text, caret, keywords, snapshot).Tables;
        }

        /// <summary>FROM、JOIN、UPDATE、INTO 后面出当前库名、架构名和表。前一个词已是架构名时只出该架构的表。</summary>
        private static List<Row> MatchSources(
            string token,
            string previous,
            IReadOnlyList<string> keywords,
            CatalogIndex index,
            string currentDatabase)
        {
            bool schemaChosen = !string.IsNullOrEmpty(previous) && index.BySchema.ContainsKey(previous);
            IReadOnlyList<DatabaseObjectMetadata> tables = schemaChosen ? index.BySchema[previous] : index.Tables;

            bool nameHit = IsSourceNameHit(token, keywords, index, tables, !schemaChosen, currentDatabase);
            List<Row> rows = new List<Row>();
            AddKeywords(rows, keywords, token, nameHit);
            if (token.Length >= 2 && !nameHit)
            {
                AddCommentTables(rows, tables, token);
                return rows;
            }

            if (!schemaChosen)
            {
                AddCurrentDatabase(rows, currentDatabase, index, token);
                AddSchemas(rows, index, token);
            }

            AddTables(rows, tables, token);
            return rows;
        }

        /// <summary>SELECT、WHERE 等后面只出语句里已写出的表的列。还没有表时只出关键字。</summary>
        private static List<Row> MatchColumns(
            string token,
            IReadOnlyList<string> keywords,
            CatalogIndex index,
            List<DatabaseObjectMetadata> mentioned)
        {
            bool nameHit = IsColumnNameHit(token, keywords, index, mentioned);
            List<Row> rows = new List<Row>();
            AddKeywords(rows, keywords, token, nameHit);
            if (mentioned.Count == 0) return rows;
            if (token.Length >= 2 && !nameHit)
            {
                AddCommentColumns(rows, index.Columns, mentioned, token);
                return rows;
            }

            AddMentionedColumns(rows, index.Columns, mentioned, token);
            return rows;
        }

        private static bool IsSourceNameHit(
            string token,
            IReadOnlyList<string> keywords,
            CatalogIndex index,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            bool includeSchemas,
            string currentDatabase)
        {
            if (token.Length == 0) return true;
            for (int i = 0; i < keywords.Count; i++)
            {
                if (StartsWith(keywords[i], token)) return true;
            }

            if (includeSchemas)
            {
                if (!string.IsNullOrEmpty(currentDatabase) && NameContains(currentDatabase, token))
                    return true;
                foreach (string schema in index.BySchema.Keys)
                {
                    if (NameContains(schema, token)) return true;
                }
            }

            for (int i = 0; i < tables.Count; i++)
            {
                if (tables[i] != null && NameContains(tables[i].Name, token)) return true;
            }

            return false;
        }

        private static bool IsColumnNameHit(
            string token,
            IReadOnlyList<string> keywords,
            CatalogIndex index,
            List<DatabaseObjectMetadata> mentioned)
        {
            if (token.Length == 0) return true;
            for (int i = 0; i < keywords.Count; i++)
            {
                if (StartsWith(keywords[i], token)) return true;
            }

            for (int i = 0; i < index.Columns.Count; i++)
            {
                DatabaseColumnMetadata column = index.Columns[i];
                if (!ColumnInEnvironment(column, mentioned)) continue;
                if (NameContains(column.Name, token)) return true;
            }

            return false;
        }

        private static void AddKeywords(List<Row> rows, IReadOnlyList<string> keywords, string token, bool nameHit)
        {
            if (token.Length >= 2 && !nameHit) return;
            for (int i = 0; i < keywords.Count; i++)
            {
                if (!StartsWith(keywords[i], token)) continue;
                rows.Add(Row.Keyword(keywords[i]));
            }
        }

        /// <summary>当前库名还不是架构名时，把它当作第一层候选项。</summary>
        private static void AddCurrentDatabase(List<Row> rows, string currentDatabase, CatalogIndex index, string token)
        {
            if (string.IsNullOrEmpty(currentDatabase) || !NameContains(currentDatabase, token)) return;
            if (index.BySchema.ContainsKey(currentDatabase)) return;
            if (CountKind(rows, RowKind.Schema) >= CollectLimit) return;
            rows.Add(Row.ForSchema(currentDatabase));
        }

        private static void AddSchemas(List<Row> rows, CatalogIndex index, string token)
        {
            foreach (string schema in index.BySchema.Keys)
            {
                if (string.IsNullOrEmpty(schema) || !NameContains(schema, token)) continue;
                if (CountKind(rows, RowKind.Schema) >= CollectLimit) return;
                rows.Add(Row.ForSchema(schema));
            }
        }

        private static void AddTables(List<Row> rows, IReadOnlyList<DatabaseObjectMetadata> tables, string token)
        {
            for (int i = 0; i < tables.Count; i++)
            {
                if (tables[i] == null || !NameContains(tables[i].Name, token)) continue;
                if (!CanAddTable(rows, tables[i])) continue;
                rows.Add(Row.Table(tables[i]));
            }
        }

        private static void AddCommentTables(List<Row> rows, IReadOnlyList<DatabaseObjectMetadata> tables, string token)
        {
            for (int i = 0; i < tables.Count; i++)
            {
                if (tables[i] == null || !Contains(tables[i].Comment, token)) continue;
                if (!CanAddTable(rows, tables[i])) continue;
                rows.Add(Row.Table(tables[i]));
            }
        }

        private static void AddMentionedColumns(
            List<Row> rows,
            IReadOnlyList<DatabaseColumnMetadata> columns,
            List<DatabaseObjectMetadata> mentioned,
            string token)
        {
            for (int i = 0; i < columns.Count && CountKind(rows, RowKind.Column) < CollectLimit; i++)
            {
                DatabaseColumnMetadata column = columns[i];
                if (!ColumnInEnvironment(column, mentioned)) continue;
                if (!NameContains(column.Name, token)) continue;
                rows.Add(Row.Column(column));
            }
        }

        private static void AddCommentColumns(
            List<Row> rows,
            IReadOnlyList<DatabaseColumnMetadata> columns,
            List<DatabaseObjectMetadata> mentioned,
            string token)
        {
            for (int i = 0; i < columns.Count && CountKind(rows, RowKind.Column) < CollectLimit; i++)
            {
                DatabaseColumnMetadata column = columns[i];
                if (!ColumnInEnvironment(column, mentioned)) continue;
                if (!Contains(column.Comment, token)) continue;
                rows.Add(Row.Column(column));
            }
        }

        /// <summary>点号后按已经写出的限定段进入下一层：列、架构或表。</summary>
        private static List<Row> MatchAfterDot(
            SqlCompletionToken token,
            CatalogIndex index,
            Dictionary<string, List<DatabaseObjectMetadata>> aliases,
            string currentDatabase)
        {
            List<Row> rows = new List<Row>();
            if (token.Qualifiers.Length == 0) return rows;
            AddQualifiedColumns(rows, token, index, aliases);
            AddQualifiedSources(rows, token.Qualifiers, token.Text, index, currentDatabase);
            return rows;
        }

        /// <summary>最后一段是表名或别名时出列。再往前一段当作架构或当前库，用来收窄同名表。</summary>
        private static void AddQualifiedColumns(
            List<Row> rows,
            SqlCompletionToken token,
            CatalogIndex index,
            Dictionary<string, List<DatabaseObjectMetadata>> aliases)
        {
            string[] parts = token.Qualifiers;
            string last = parts[parts.Length - 1];
            List<DatabaseObjectMetadata> tables = new List<DatabaseObjectMetadata>();
            if (parts.Length == 1)
            {
                List<DatabaseObjectMetadata> aliased;
                if (aliases.TryGetValue(last, out aliased))
                    tables.AddRange(aliased);
                List<DatabaseObjectMetadata> named;
                if (index.ByName.TryGetValue(last, out named))
                {
                    for (int i = 0; i < named.Count; i++)
                    {
                        if (!ContainsObject(tables, named[i])) tables.Add(named[i]);
                    }
                }
            }
            else
            {
                string owner = parts[parts.Length - 2];
                List<DatabaseObjectMetadata> named;
                if (index.ByName.TryGetValue(last, out named))
                {
                    for (int i = 0; i < named.Count; i++)
                    {
                        if (!SameObject(named[i].Name, named[i].SchemaName, last, owner)) continue;
                        if (!ContainsObject(tables, named[i])) tables.Add(named[i]);
                    }
                }
            }

            for (int i = 0; i < tables.Count && rows.Count < CollectLimit; i++)
                AddColumnsOf(rows, index.Columns, tables[i], token.Text);
        }

        /// <summary>当前库后面出架构或表，架构后面出表。目录没有独立架构时，库名直接接到表。</summary>
        private static void AddQualifiedSources(
            List<Row> rows,
            string[] parts,
            string token,
            CatalogIndex index,
            string currentDatabase)
        {
            if (parts.Length == 1)
            {
                string last = parts[0];
                if (IsCurrentDatabase(last, currentDatabase))
                {
                    if (HasDistinctSchemas(index, currentDatabase))
                        AddSchemas(rows, index, token);
                    else
                        AddTables(rows, index.Tables, token);
                    return;
                }

                List<DatabaseObjectMetadata> inSchema;
                if (index.BySchema.TryGetValue(last, out inSchema))
                    AddTables(rows, inSchema, token);
                return;
            }

            if (parts.Length == 2 && IsCurrentDatabase(parts[0], currentDatabase))
            {
                List<DatabaseObjectMetadata> inSchema;
                if (index.BySchema.TryGetValue(parts[1], out inSchema))
                    AddTables(rows, inSchema, token);
            }
        }

        /// <summary>名称是否就是当前库。</summary>
        private static bool IsCurrentDatabase(string name, string currentDatabase)
        {
            return !string.IsNullOrEmpty(currentDatabase) &&
                   string.Equals(name, currentDatabase, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>目录里是否有不同于当前库名的架构。没有时库名下一层就是表。</summary>
        private static bool HasDistinctSchemas(CatalogIndex index, string currentDatabase)
        {
            foreach (string schema in index.BySchema.Keys)
            {
                if (string.IsNullOrEmpty(schema)) continue;
                if (!IsCurrentDatabase(schema, currentDatabase)) return true;
            }

            return false;
        }

        private static void AddColumnsOf(List<Row> rows, IReadOnlyList<DatabaseColumnMetadata> columns, DatabaseObjectMetadata table, string token)
        {
            int added = 0;
            for (int i = 0; i < columns.Count && added < CollectLimit; i++)
            {
                DatabaseColumnMetadata column = columns[i];
                if (!SameTable(column, table)) continue;
                if (!NameContains(column.Name, token)) continue;
                rows.Add(Row.Column(column));
                added++;
            }
        }

        private static IReadOnlyList<SqlCompletionCandidate> Finish(List<Row> rows, string token)
        {
            rows.Sort((left, right) =>
            {
                int kind = left.Kind.CompareTo(right.Kind);
                if (kind != 0) return kind;
                bool leftStart = StartsWith(left.Insert, token);
                bool rightStart = StartsWith(right.Insert, token);
                if (leftStart != rightStart) return leftStart ? -1 : 1;
                return string.Compare(left.Insert, right.Insert, StringComparison.OrdinalIgnoreCase);
            });
            List<Row> limited = new List<Row>();
            int keywords = 0;
            int schemas = 0;
            int tables = 0;
            int views = 0;
            int columns = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Kind == RowKind.Keyword && keywords < GroupLimit)
                {
                    limited.Add(rows[i]);
                    keywords++;
                }
                else if (rows[i].Kind == RowKind.Schema && schemas < GroupLimit)
                {
                    limited.Add(rows[i]);
                    schemas++;
                }
                else if (rows[i].Kind == RowKind.Table && tables < GroupLimit)
                {
                    limited.Add(rows[i]);
                    tables++;
                }
                else if (rows[i].Kind == RowKind.View && views < GroupLimit)
                {
                    limited.Add(rows[i]);
                    views++;
                }
                else if (rows[i].Kind == RowKind.Column && columns < GroupLimit)
                {
                    limited.Add(rows[i]);
                    columns++;
                }
            }

            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < limited.Count; i++)
            {
                int count;
                counts.TryGetValue(limited[i].Insert, out count);
                counts[limited[i].Insert] = count + 1;
            }

            List<SqlCompletionCandidate> candidates = new List<SqlCompletionCandidate>(limited.Count);
            for (int i = 0; i < limited.Count; i++)
            {
                Row row = limited[i];
                int count;
                counts.TryGetValue(row.Insert, out count);
                bool qualify = row.Kind != RowKind.Keyword && row.Kind != RowKind.Schema && count > 1;
                candidates.Add(new SqlCompletionCandidate(row.CompletionKind, row.Insert, row.NameLabel(qualify), row.Comment));
            }

            return candidates;
        }

        /// <summary>光标前子句所决定的候选角色。</summary>
        internal enum Clause
        {
            Open,
            Source,
            Column
        }

        private struct Word
        {
            public string Text;
            public int Start;
            public int End;
        }

        /// <summary>光标前最近的子句。SET 归到列，避免 UPDATE 把赋值列表仍当成表名。</summary>
        private static Clause ReadClause(List<Word> words, int statementStart, int statementEnd, int tokenStart, HashSet<string> keywords)
        {
            Clause clause = Clause.Open;
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].End > tokenStart || words[i].Start < statementStart || words[i].End > statementEnd) continue;
                Clause next = ClauseOf(words[i].Text, keywords);
                if (next != Clause.Open) clause = next;
            }

            return clause;
        }

        private static string PreviousWord(List<Word> words, int statementStart, int tokenStart)
        {
            string previous = string.Empty;
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].Start < statementStart || words[i].End > tokenStart) continue;
                previous = words[i].Text;
            }

            return previous;
        }

        /// <summary>收集这条语句里 FROM、JOIN、UPDATE、INTO 后面写出的表，以及空格后的别名。</summary>
        /// <remarks>
        /// 两个词中间只有点号时按架构.表认，点号后的词不当别名。
        /// 中间是逗号时是下一张表。中间只有空白或 AS 时才是别名。
        /// </remarks>
        private static List<DatabaseObjectMetadata> TablesInStatement(
            string text,
            List<Word> words,
            int statementStart,
            int statementEnd,
            CatalogIndex index,
            HashSet<string> keywords,
            out Dictionary<string, List<DatabaseObjectMetadata>> aliases)
        {
            aliases = new Dictionary<string, List<DatabaseObjectMetadata>>(StringComparer.OrdinalIgnoreCase);
            List<DatabaseObjectMetadata> mentioned = new List<DatabaseObjectMetadata>();
            Clause running = Clause.Open;
            for (int i = 0; i < words.Count; i++)
            {
                if (words[i].Start < statementStart || words[i].End > statementEnd) continue;
                Clause next = ClauseOf(words[i].Text, keywords);
                if (next != Clause.Open)
                {
                    running = next;
                    continue;
                }

                if (running != Clause.Source) continue;
                if (keywords.Contains(words[i].Text)) continue;
                if (i + 1 < words.Count && words[i + 1].End <= statementEnd && GapIsDot(text, words[i], words[i + 1]))
                    continue;
                List<DatabaseObjectMetadata> tables = ResolveSource(text, words, i, index);
                if (tables.Count == 0) continue;
                AddObjects(mentioned, tables);
                TryBindAlias(text, words, i, statementEnd, keywords, tables, aliases);
            }

            return mentioned;
        }

        /// <summary>当前词是表名。前一个词且中间只有点号时，限定为该架构下的这张表。</summary>
        private static List<DatabaseObjectMetadata> ResolveSource(
            string text,
            List<Word> words,
            int index,
            CatalogIndex catalog)
        {
            List<DatabaseObjectMetadata> named;
            if (!catalog.ByName.TryGetValue(words[index].Text, out named))
                return new List<DatabaseObjectMetadata>();
            if (index > 0 && GapIsDot(text, words[index - 1], words[index]))
            {
                List<DatabaseObjectMetadata> qualified = new List<DatabaseObjectMetadata>();
                for (int i = 0; i < named.Count; i++)
                {
                    if (SameObject(named[i].Name, named[i].SchemaName, words[index].Text, words[index - 1].Text))
                        qualified.Add(named[i]);
                }

                return qualified;
            }

            return named;
        }

        /// <summary>表名后面若只有空白或 AS，则把下一个词记成别名。点号或逗号后的词不是别名。</summary>
        private static void TryBindAlias(
            string text,
            List<Word> words,
            int index,
            int statementEnd,
            HashSet<string> keywords,
            List<DatabaseObjectMetadata> tables,
            Dictionary<string, List<DatabaseObjectMetadata>> aliases)
        {
            int aliasIndex = index + 1;
            if (aliasIndex >= words.Count || words[aliasIndex].End > statementEnd) return;
            if (GapIsDot(text, words[index], words[aliasIndex]) || GapHasComma(text, words[index], words[aliasIndex]))
                return;
            if (keywords.Contains(words[aliasIndex].Text))
            {
                if (!words[aliasIndex].Text.Equals("AS", StringComparison.OrdinalIgnoreCase)) return;
                aliasIndex++;
                if (aliasIndex >= words.Count || words[aliasIndex].End > statementEnd || keywords.Contains(words[aliasIndex].Text))
                    return;
                if (GapIsDot(text, words[index], words[aliasIndex]) || GapHasComma(text, words[index], words[aliasIndex]))
                    return;
            }

            aliases[words[aliasIndex].Text] = tables;
        }

        private static Clause ClauseOf(string word, HashSet<string> keywords)
        {
            if (!keywords.Contains(word)) return Clause.Open;
            if (word.Equals("FROM", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("JOIN", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("INTO", StringComparison.OrdinalIgnoreCase))
                return Clause.Source;
            if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("WHERE", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("ON", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("HAVING", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("GROUP", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("ORDER", StringComparison.OrdinalIgnoreCase) ||
                word.Equals("SET", StringComparison.OrdinalIgnoreCase))
                return Clause.Column;
            return Clause.Open;
        }

        private static void AddObjects(List<DatabaseObjectMetadata> mentioned, List<DatabaseObjectMetadata> tables)
        {
            for (int i = 0; i < tables.Count; i++)
            {
                if (!ContainsObject(mentioned, tables[i])) mentioned.Add(tables[i]);
            }
        }

        /// <summary>两词中间去掉空白后只剩一个点号。</summary>
        private static bool GapIsDot(string text, Word left, Word right)
        {
            string gap = Gap(text, left, right);
            return gap.Length == 1 && gap[0] == '.';
        }

        /// <summary>两词中间含有逗号，表示下一张表而不是别名。</summary>
        private static bool GapHasComma(string text, Word left, Word right)
        {
            return Gap(text, left, right).IndexOf(',') >= 0;
        }

        private static string Gap(string text, Word left, Word right)
        {
            if (right.Start <= left.End) return string.Empty;
            string raw = text.Substring(left.End, right.Start - left.End);
            return raw.Replace(" ", string.Empty).Replace("\t", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        private static List<Word> ScanWords(string text)
        {
            List<Word> words = new List<Word>();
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

                if (IsWordChar(current))
                {
                    int start = index;
                    index++;
                    while (index < text.Length && IsWordChar(text[index])) index++;
                    words.Add(new Word { Text = text.Substring(start, index - start), Start = start, End = index });
                    continue;
                }

                index++;
            }

            return words;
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

        private static bool SameTable(DatabaseColumnMetadata column, DatabaseObjectMetadata table)
        {
            return SameObject(column.TableName, column.SchemaName, table.Name, table.SchemaName);
        }

        /// <summary>列是否属于当前语句已经写出的某一张表。任一边架构为空时只比表名。</summary>
        private static bool ColumnInEnvironment(DatabaseColumnMetadata column, IReadOnlyList<DatabaseObjectMetadata> mentioned)
        {
            if (mentioned == null) return false;
            for (int i = 0; i < mentioned.Count; i++)
            {
                if (SameObject(column.TableName, column.SchemaName, mentioned[i].Name, mentioned[i].SchemaName))
                    return true;
            }

            return false;
        }

        /// <summary>表名相同。两边架构都有值时架构也要相同，否则只认表名。</summary>
        private static bool SameObject(string leftName, string leftSchema, string rightName, string rightSchema)
        {
            if (!string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase)) return false;
            if (string.IsNullOrEmpty(leftSchema) || string.IsNullOrEmpty(rightSchema)) return true;
            return string.Equals(leftSchema, rightSchema, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsObject(List<DatabaseObjectMetadata> tables, DatabaseObjectMetadata candidate)
        {
            for (int i = 0; i < tables.Count; i++)
            {
                if (string.Equals(tables[i].Name, candidate.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(tables[i].SchemaName ?? string.Empty, candidate.SchemaName ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool CanAddTable(List<Row> rows, DatabaseObjectMetadata table)
        {
            RowKind kind = table.Kind == DatabaseObjectKind.View ? RowKind.View : RowKind.Table;
            return CountKind(rows, kind) < CollectLimit;
        }

        private static int CountKind(List<Row> rows, RowKind kind)
        {
            int count = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Kind == kind) count++;
            }

            return count;
        }

        private static bool StartsWith(string name, string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            if (string.IsNullOrEmpty(name)) return false;
            return name.StartsWith(token, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>空词视为命中全部名称。非空时不区分大小写，名称里包含输入即可。</summary>
        private static bool NameContains(string name, string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            if (string.IsNullOrEmpty(name)) return false;
            return name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool Contains(string comment, string token)
        {
            if (string.IsNullOrEmpty(comment) || string.IsNullOrEmpty(token)) return false;
            return comment.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsWordChar(char value)
        {
            return value == '_' || char.IsLetterOrDigit(value);
        }

        private enum RowKind
        {
            Keyword = 0,
            Schema = 1,
            Table = 2,
            View = 3,
            Column = 4
        }

        private struct Row
        {
            public RowKind Kind;
            public string Insert;
            public string Schema;
            public string Owner;
            public string Comment;

            public SqlCompletionKind CompletionKind
            {
                get
                {
                    if (Kind == RowKind.Schema) return SqlCompletionKind.Schema;
                    if (Kind == RowKind.Table) return SqlCompletionKind.Table;
                    if (Kind == RowKind.View) return SqlCompletionKind.View;
                    if (Kind == RowKind.Column) return SqlCompletionKind.Column;
                    return SqlCompletionKind.Keyword;
                }
            }

            public static Row Keyword(string keyword)
            {
                return new Row { Kind = RowKind.Keyword, Insert = keyword, Schema = string.Empty, Owner = string.Empty, Comment = string.Empty };
            }

            public static Row ForSchema(string name)
            {
                return new Row { Kind = RowKind.Schema, Insert = name, Schema = name, Owner = string.Empty, Comment = string.Empty };
            }

            public static Row Table(DatabaseObjectMetadata table)
            {
                return new Row
                {
                    Kind = table.Kind == DatabaseObjectKind.View ? RowKind.View : RowKind.Table,
                    Insert = table.Name,
                    Schema = table.SchemaName ?? string.Empty,
                    Owner = table.SchemaName ?? string.Empty,
                    Comment = table.Comment ?? string.Empty
                };
            }

            public static Row Column(DatabaseColumnMetadata column)
            {
                return new Row
                {
                    Kind = RowKind.Column,
                    Insert = column.Name,
                    Schema = column.SchemaName ?? string.Empty,
                    Owner = column.TableName ?? string.Empty,
                    Comment = column.Comment ?? string.Empty
                };
            }

            public string NameLabel(bool qualify)
            {
                if (!qualify || string.IsNullOrEmpty(Owner)) return Insert;
                string owner = Owner;
                if (Kind == RowKind.Column && !string.IsNullOrEmpty(Schema))
                    owner = Schema + "." + Owner;
                return owner + "." + Insert;
            }
        }

        /// <summary>一次匹配使用的内存索引；不持有外部资源。</summary>
        internal sealed class CatalogIndex
        {
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqlCompletionSnapshot, CatalogIndex>
                DiagnosticIndexes = new System.Runtime.CompilerServices.ConditionalWeakTable<SqlCompletionSnapshot, CatalogIndex>();

            /// <summary>按不可变快照复用仅表索引，避免移动光标时为万表目录重复分配；快照释放后自动回收。</summary>
            public static CatalogIndex ForDiagnostics(SqlCompletionSnapshot snapshot)
            {
                return DiagnosticIndexes.GetValue(snapshot, value => Build(new SqlCompletionSnapshot(value.Tables, null)));
            }

            public IReadOnlyList<DatabaseObjectMetadata> Tables;
            public IReadOnlyList<DatabaseColumnMetadata> Columns;
            public Dictionary<string, List<DatabaseObjectMetadata>> ByName;
            public Dictionary<string, List<DatabaseObjectMetadata>> BySchema;

            public static CatalogIndex Build(SqlCompletionSnapshot snapshot)
            {
                CatalogIndex index = new CatalogIndex
                {
                    Tables = snapshot.Tables,
                    ByName = new Dictionary<string, List<DatabaseObjectMetadata>>(StringComparer.OrdinalIgnoreCase),
                    BySchema = new Dictionary<string, List<DatabaseObjectMetadata>>(StringComparer.OrdinalIgnoreCase)
                };
                for (int i = 0; i < snapshot.Tables.Count; i++)
                {
                    DatabaseObjectMetadata table = snapshot.Tables[i];
                    if (table == null || string.IsNullOrEmpty(table.Name)) continue;
                    Add(index.ByName, table.Name, table);
                    if (!string.IsNullOrEmpty(table.SchemaName))
                        Add(index.BySchema, table.SchemaName, table);
                }

                List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
                for (int i = 0; i < snapshot.Columns.Count; i++)
                {
                    DatabaseColumnMetadata column = snapshot.Columns[i];
                    if (column == null) continue;
                    if (!ColumnInEnvironment(column, snapshot.Tables))
                        continue;
                    columns.Add(column);
                }

                index.Columns = columns;
                return index;
            }

            private static void Add(Dictionary<string, List<DatabaseObjectMetadata>> map, string key, DatabaseObjectMetadata table)
            {
                List<DatabaseObjectMetadata> list;
                if (!map.TryGetValue(key, out list))
                {
                    list = new List<DatabaseObjectMetadata>();
                    map.Add(key, list);
                }

                list.Add(table);
            }
        }
    }
}
