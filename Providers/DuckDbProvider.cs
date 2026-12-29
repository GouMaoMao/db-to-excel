using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Common;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DuckDB.NET.Data;

namespace DB2Sheet.Providers
{
    /// <summary>使用 DuckDB.NET 查询本地 DuckDB 数据库文件，或留空路径以内存模式直查本地文件。</summary>
    /// <remarks>
    /// 指定本地数据库文件时通过 <c>access_mode=READ_ONLY</c> 只读打开，不会修改文件或新建缺失文件。
    /// 路径留空（或显式指定 <c>:memory:</c>）时以内存模式打开；DuckDB 不允许对内存库设置 <c>READ_ONLY</c>，
    /// 写入与 DDL 语句仍由 <see cref="DatabaseProviderBase.ValidateRequest"/> 拦截，且每次查询使用独立内存会话。
    /// 本机库随插件输出放在 <c>DB2Sheet.dll</c> 旁边，首次建连前按该路径加载。DuckDB 没有 32 位 Windows 库。
    /// 不关闭外部文件访问，因此 <c>SELECT ... FROM read_parquet</c>、<c>read_xlsx</c>、<c>read_csv</c> 等只读表函数可以读本地文件。
    /// </remarks>
    public sealed class DuckDbProvider : DatabaseProviderBase
    {
        private const string AccessModeKey = "access_mode";
        private const string ReadOnlyMode = "READ_ONLY";
        private const string InMemoryDataSource = ":memory:";
        private const string InMemoryDatabaseName = "memory";
        private static readonly object NativeGate = new object();
        private static bool _nativeLoaded;

        private static readonly IReadOnlyList<ParameterDefinition> Parameters = new List<ParameterDefinition>
        {
            new ParameterDefinition(DatabaseParameterKeys.FilePath, "数据库文件", ParameterValueType.FilePath, false)
        }.AsReadOnly();

        /// <summary>创建 DuckDB 提供程序。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        public DuckDbProvider(ILogger logger = null) : base(logger)
        {
        }

        /// <inheritdoc/>
        public override string ProviderId => "duckdb";
        /// <inheritdoc/>
        public override string DisplayName => "DuckDB";
        /// <inheritdoc/>
        public override IReadOnlyList<ParameterDefinition> ConnectionParameters => Parameters;
        /// <inheritdoc/>
        public override ProviderCapabilities Capabilities => base.Capabilities | ProviderCapabilities.ReadOnlySession;

        /// <summary>判断数据库文件路径是否应按内存模式打开（留空、纯空白或显式指定 <c>:memory:</c>）。</summary>
        /// <param name="filePath">连接方案中的数据库文件路径。</param>
        /// <returns>应使用内存模式时返回 <see langword="true"/>。</returns>
        internal static bool IsInMemoryPath(string filePath)
        {
            return string.IsNullOrWhiteSpace(filePath)
                || string.Equals(filePath.Trim(), InMemoryDataSource, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>解析连接对应的数据库名称；内存模式固定返回 <c>memory</c>，与 DuckDB <c>current_database()</c> 一致。</summary>
        /// <param name="filePath">连接方案中的数据库文件路径。</param>
        /// <returns>非空数据库名称。</returns>
        private static string ResolveDatabaseName(string filePath)
        {
            if (IsInMemoryPath(filePath)) return InMemoryDatabaseName;
            string trimmed = filePath.Trim();
            string name = Path.GetFileNameWithoutExtension(trimmed);
            return string.IsNullOrWhiteSpace(name) ? Path.GetFileName(trimmed) : name;
        }

        /// <inheritdoc/>
        public override DbConnection CreateConnection(ConnectionProfileSnapshot profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            EnsureNativeLibrary();
            string filePath = profile.GetValue(DatabaseParameterKeys.FilePath);
            bool inMemory = IsInMemoryPath(filePath);
            DuckDBConnectionStringBuilder builder = new DuckDBConnectionStringBuilder
            {
                DataSource = inMemory ? InMemoryDataSource : filePath.Trim()
            };
            if (!inMemory)
            {
                builder[AccessModeKey] = ReadOnlyMode;
            }
            return new DuckDBConnection(builder.ConnectionString);
        }

        /// <summary>将 DuckDB 前置会话语句（如 <c>CREATE SECRET</c> 或 <c>SET</c>）与最终查询拆分，避免驱动把前置成功标记当成结果集返回。</summary>
        /// <param name="queryText">已通过校验的 DuckDB SQL 文本。</param>
        /// <param name="leadingStatements">按顺序先执行的前置语句；单条查询时为 <see langword="null"/>。</param>
        /// <returns>最终查询语句原文。</returns>
        protected override string SplitLeadingSessionStatements(string queryText, out IReadOnlyList<string> leadingStatements)
        {
            leadingStatements = null;
            if (string.IsNullOrWhiteSpace(queryText)) return queryText;

            List<string> parts = SplitRawTopLevelStatements(queryText);
            if (parts.Count <= 1) return queryText;

            List<string> prefix = new List<string>(parts.Count - 1);
            for (int i = 0; i < parts.Count - 1; i++)
            {
                prefix.Add(parts[i]);
            }

            leadingStatements = prefix.AsReadOnly();
            return parts[parts.Count - 1];
        }

        /// <summary>按引号、美元引号、注释和括号深度切分顶层分号分隔的原始语句。</summary>
        private static List<string> SplitRawTopLevelStatements(string sql)
        {
            List<string> statements = new List<string>();
            int depth = 0;
            int start = 0;

            for (int i = 0; i < sql.Length; i++)
            {
                char ch = sql[i];
                char next = i + 1 < sql.Length ? sql[i + 1] : '\0';

                if (ch == '-' && next == '-')
                {
                    i += 2;
                    while (i < sql.Length && sql[i] != '\r' && sql[i] != '\n') i++;
                    continue;
                }

                if (ch == '/' && next == '*')
                {
                    i += 2;
                    while (i < sql.Length)
                    {
                        if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/')
                        {
                            i++;
                            break;
                        }
                        i++;
                    }
                    continue;
                }

                if (ch == '\'' || ch == '"')
                {
                    char quote = ch;
                    for (i++; i < sql.Length; i++)
                    {
                        if (sql[i] == quote)
                        {
                            if (i + 1 < sql.Length && sql[i + 1] == quote)
                            {
                                i++;
                                continue;
                            }
                            break;
                        }
                    }
                    continue;
                }

                if (ch == '$' && TryMatchDollarTag(sql, i, out string tag))
                {
                    int close = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                    if (close >= 0)
                    {
                        i = close + tag.Length - 1;
                        continue;
                    }
                }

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
                    string part = sql.Substring(start, i - start).Trim();
                    if (part.Length > 0) statements.Add(part);
                    start = i + 1;
                }
            }

            if (start < sql.Length)
            {
                string tail = sql.Substring(start).Trim();
                if (tail.Length > 0) statements.Add(tail);
            }

            return statements;
        }

        private static bool TryMatchDollarTag(string sql, int start, out string tag)
        {
            tag = null;
            int end = start + 1;
            while (end < sql.Length && (char.IsLetterOrDigit(sql[end]) || sql[end] == '_')) end++;
            if (end >= sql.Length || sql[end] != '$') return false;
            tag = sql.Substring(start, end - start + 1);
            return true;
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(profile, progress, cancellationToken, DatabaseCatalogProgressMessage, (connection, token) =>
            {
                token.ThrowIfCancellationRequested();
                string path = profile.GetValue(DatabaseParameterKeys.FilePath);
                IReadOnlyList<DatabaseMetadata> databases = new List<DatabaseMetadata>
                {
                    new DatabaseMetadata(ResolveDatabaseName(path))
                }.AsReadOnly();
                return Task.FromResult(databases);
            });
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<string>> GetSchemasAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(
                profile,
                progress,
                cancellationToken,
                SchemaCatalogProgressMessage,
                ReadDuckDbSchemasAsync);
        }

        /// <summary>在已打开的连接上读取可见用户架构。</summary>
        private static async Task<IReadOnlyList<string>> ReadDuckDbSchemasAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<string> schemas = new List<string>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT DISTINCT schema_name FROM information_schema.schemata WHERE catalog_name = current_database() AND schema_name NOT IN ('information_schema', 'pg_catalog') ORDER BY schema_name";
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        schemas.Add(reader.GetString(0));
                }
            }

            return schemas.AsReadOnly();
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(
                profile,
                progress,
                cancellationToken,
                ObjectCatalogProgressMessage,
                (connection, token) => ReadObjectsWithCommentFallbackAsync(
                    progress,
                    profile.Name,
                    (includeComment, inner) => ReadObjectsAsync(connection, includeComment, null, null, inner),
                    token));
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(
                profile,
                progress,
                cancellationToken,
                ObjectCatalogProgressMessage,
                (connection, token) => ReadObjectsWithCommentFallbackAsync(
                    progress,
                    profile.Name,
                    (includeComment, inner) => ReadObjectsAsync(connection, includeComment, schemaName, kind, inner),
                    token));
        }

        /// <inheritdoc/>
        public override ConnectionProfileSnapshot CreateDatabaseSnapshot(
            ConnectionProfileSnapshot profile,
            string databaseName)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            Dictionary<string, string> parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> parameter in profile.Parameters)
                parameters[parameter.Key] = parameter.Value;
            return new ConnectionProfileSnapshot(profile.Id, profile.Name, profile.ProviderId, parameters);
        }

        /// <summary>按插件原始目录加载 64 位 duckdb.dll。同一进程只加载一次。</summary>
        /// <remarks>
        /// Excel 会把插件复制到临时目录再加载，<c>Assembly.Location</c> 指向那份副本，旁边没有本机库。
        /// <c>Assembly.CodeBase</c> 仍是编译输出或安装目录。必须在任何 DuckDB.NET 类型首次使用之前调用。
        /// </remarks>
        /// <exception cref="InvalidOperationException">当前进程不是 64 位。</exception>
        /// <exception cref="FileNotFoundException">原始目录和加载目录里都没有 duckdb.dll。</exception>
        /// <exception cref="Win32Exception">Windows 拒绝加载该本机库。</exception>
        private static void EnsureNativeLibrary()
        {
            lock (NativeGate)
            {
                if (_nativeLoaded) return;
                if (IntPtr.Size != 8)
                    throw new InvalidOperationException("DuckDB 只提供 64 位本机库，当前 Excel 不是 64 位进程。");

                string[] directories = CandidateDirectories();
                string path = null;
                for (int index = 0; index < directories.Length; index++)
                {
                    if (string.IsNullOrEmpty(directories[index])) continue;
                    string candidate = Path.Combine(directories[index], "duckdb.dll");
                    if (!File.Exists(candidate)) continue;
                    path = candidate;
                    break;
                }

                if (path == null)
                    throw new FileNotFoundException("找不到 DuckDB 本机库。已查找：" + string.Join("；", directories));
                if (LoadLibrary(path) == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法加载 DuckDB 本机库：" + path);
                _nativeLoaded = true;
            }
        }

        /// <summary>先取插件原始目录，再取当前加载目录。两者相同或为空时不重复。</summary>
        /// <returns>用于查找 duckdb.dll 的目录。</returns>
        private static string[] CandidateDirectories()
        {
            string codeBaseDirectory = DirectoryFromCodeBase();
            string locationDirectory = Path.GetDirectoryName(typeof(DuckDbProvider).Assembly.Location);
            if (string.IsNullOrEmpty(codeBaseDirectory))
                return new[] { locationDirectory ?? string.Empty };
            if (string.IsNullOrEmpty(locationDirectory) ||
                string.Equals(codeBaseDirectory, locationDirectory, StringComparison.OrdinalIgnoreCase))
                return new[] { codeBaseDirectory };
            return new[] { codeBaseDirectory, locationDirectory };
        }

        /// <summary>从程序集 CodeBase 解析插件原来所在的目录。</summary>
        /// <returns>本地目录；CodeBase 缺失或不是文件路径时返回 null。</returns>
        private static string DirectoryFromCodeBase()
        {
            string codeBase = typeof(DuckDbProvider).Assembly.CodeBase;
            if (string.IsNullOrEmpty(codeBase)) return null;
            Uri uri;
            if (!Uri.TryCreate(codeBase, UriKind.Absolute, out uri) || !uri.IsFile) return null;
            return Path.GetDirectoryName(uri.LocalPath);
        }

        private async Task<List<DatabaseObjectMetadata>> ReadObjectsAsync(
            DbConnection connection,
            bool includeComment,
            string schemaName,
            DatabaseObjectKind? kindFilter,
            CancellationToken cancellationToken)
        {
            List<DatabaseObjectMetadata> objects = new List<DatabaseObjectMetadata>();
            bool filterSchema = !string.IsNullOrWhiteSpace(schemaName)
                && !string.Equals(schemaName.Trim(), "default", StringComparison.OrdinalIgnoreCase);
            using (DbCommand command = connection.CreateCommand())
            {
                if (includeComment)
                {
                    string schemaParam = filterSchema ? AddParameter(command, "@schema", schemaName.Trim()) : null;
                    string schemaClause = schemaParam == null ? string.Empty : " AND schema_name = " + schemaParam;
                    if (kindFilter == DatabaseObjectKind.Table)
                    {
                        command.CommandText = "SELECT schema_name, table_name, 'BASE TABLE', comment FROM duckdb_tables() WHERE database_name = current_database() AND NOT internal AND schema_name NOT IN ('information_schema', 'pg_catalog')" + schemaClause + " ORDER BY schema_name, table_name";
                    }
                    else if (kindFilter == DatabaseObjectKind.View)
                    {
                        command.CommandText = "SELECT schema_name, view_name, 'VIEW', comment FROM duckdb_views() WHERE database_name = current_database() AND NOT internal AND schema_name NOT IN ('information_schema', 'pg_catalog')" + schemaClause + " ORDER BY schema_name, view_name";
                    }
                    else
                    {
                        command.CommandText = "SELECT schema_name, table_name, 'BASE TABLE', comment FROM duckdb_tables() WHERE database_name = current_database() AND NOT internal AND schema_name NOT IN ('information_schema', 'pg_catalog')" + schemaClause + " UNION ALL SELECT schema_name, view_name, 'VIEW', comment FROM duckdb_views() WHERE database_name = current_database() AND NOT internal AND schema_name NOT IN ('information_schema', 'pg_catalog')" + schemaClause;
                    }
                }
                else
                {
                    string schemaClause = filterSchema
                        ? " AND table_schema = " + AddParameter(command, "@schema", schemaName.Trim())
                        : string.Empty;
                    string kindClause = kindFilter == null
                        ? string.Empty
                        : (kindFilter.Value == DatabaseObjectKind.View ? " AND table_type = 'VIEW'" : " AND table_type <> 'VIEW'");
                    command.CommandText = "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_catalog = current_database() AND table_schema NOT IN ('information_schema', 'pg_catalog')" + schemaClause + kindClause + " ORDER BY table_schema, table_type, table_name";
                }
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        string comment = includeComment ? CommentDiagnostics.Normalize(ReadText(reader, 3)) : string.Empty;
                        string kind = ReadText(reader, 2);
                        objects.Add(new DatabaseObjectMetadata(
                            ReadText(reader, 0),
                            ReadText(reader, 1),
                            kind.Equals("VIEW", StringComparison.OrdinalIgnoreCase) ? DatabaseObjectKind.View : DatabaseObjectKind.Table,
                            comment));
                    }
                }
            }

            return objects;
        }

        /// <inheritdoc/>
        public override async Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            CancellationToken cancellationToken)
        {
            if (HasNoTables(tables)) return new DatabaseColumnMetadata[0];
            using (DbConnection connection = CreateConnection(profile))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ReadColumnsWithCommentFallbackAsync(
                    (includeComment, token) => ReadDuckDbColumnsAsync(connection, tables, includeComment, token),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        protected override Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            return ReadColumnsWithCommentFallbackAsync(
                (comments, token) => ReadDuckDbColumnsAsync(connection, new[] { databaseObject }, comments, token), cancellationToken);
        }

        /// <summary>读取指定表的列。带注释时走 <c>duckdb_columns</c>，失败时改走信息架构。</summary>
        private async Task<List<DatabaseColumnMetadata>> ReadDuckDbColumnsAsync(
            DbConnection connection,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            bool includeComment,
            CancellationToken cancellationToken)
        {
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = includeComment
                    ? "SELECT schema_name, table_name, column_name, comment, data_type FROM duckdb_columns() WHERE database_name = current_database() AND NOT internal AND schema_name NOT IN ('information_schema', 'pg_catalog') ORDER BY schema_name, table_name, column_index"
                    : "SELECT table_schema, table_name, column_name, data_type FROM information_schema.columns WHERE table_catalog = current_database() AND table_schema NOT IN ('information_schema', 'pg_catalog') ORDER BY table_schema, table_name, ordinal_position";
                AppendTableMatch(
                    command,
                    includeComment ? "schema_name" : "table_schema",
                    "table_name",
                    tables);
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        string comment = includeComment ? CommentDiagnostics.Normalize(ReadText(reader, 3)) : string.Empty;
                        columns.Add(new DatabaseColumnMetadata(
                            ReadText(reader, 0),
                            ReadText(reader, 1),
                            ReadText(reader, 2),
                            comment,
                            ReadText(reader, includeComment ? 4 : 3),
                            commentMetadataAvailable: includeComment));
                    }
                }
            }

            return columns;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);
    }
}
