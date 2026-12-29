using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using Npgsql;

namespace DB2Sheet.Providers
{
    /// <summary>使用 Npgsql 为 PostgreSQL 提供只读查询和连接测试能力。</summary>
    /// <remarks>查询前将当前会话的默认事务设置为只读。</remarks>
    public sealed class PostgreSqlProvider : DatabaseProviderBase
    {
        private static readonly IReadOnlyList<ParameterDefinition> Parameters = new List<ParameterDefinition>
        {
            new ParameterDefinition(DatabaseParameterKeys.Host, "服务器", ParameterValueType.Text, true, "localhost"),
            new ParameterDefinition(DatabaseParameterKeys.Port, "端口", ParameterValueType.Integer, false, "5432"),
            new ParameterDefinition(DatabaseParameterKeys.Database, "数据库", ParameterValueType.Text, true),
            new ParameterDefinition(DatabaseParameterKeys.UserName, "用户名", ParameterValueType.Text, true),
            new ParameterDefinition(DatabaseParameterKeys.Password, "密码", ParameterValueType.Password, false, null, true)
        }.AsReadOnly();

        /// <summary>创建 PostgreSQL 提供程序。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        public PostgreSqlProvider(ILogger logger = null) : base(logger)
        {
        }

        /// <inheritdoc/>
        public override string ProviderId => "postgresql";
        /// <inheritdoc/>
        public override string DisplayName => "PostgreSQL";
        /// <inheritdoc/>
        public override IReadOnlyList<ParameterDefinition> ConnectionParameters => Parameters;
        /// <inheritdoc/>
        public override ProviderCapabilities Capabilities => base.Capabilities | ProviderCapabilities.ReadOnlySession;

        /// <summary>按 PostgreSQL 协议中的表 OID 与字段编号读取注释，不依赖 KeyInfo 对表种类的筛选。</summary>
        /// <remarks>
        /// Npgsql 4 的 KeyInfo 不包含外部表及分区父表。这里不启用 KeyInfo，字段编号保持协议原始的 1 基编号。
        /// 结果读取器仍由调用方拥有；目录使用独立连接并在此释放，不读取业务行，不按别名猜测。
        /// 目录失败记录警告并保留结果；取消原样传播。
        /// </remarks>
        protected override async Task<IReadOnlyList<ResultColumn>> ReadResultColumnsAsync(
            DataSourceRequest request, DbDataReader reader, CancellationToken cancellationToken)
        {
            var schema = ((NpgsqlDataReader)reader).GetColumnSchema();
            var origins = schema.Where(c => c.TableOID != 0 && c.ColumnAttributeNumber > 0)
                .Select(c => new { c.TableOID, c.ColumnAttributeNumber }).Distinct().ToList();
            var metadata = new Dictionary<string, ResultColumn>(StringComparer.Ordinal);
            if (origins.Count > 0)
            {
                try
                {
                    using (DbConnection connection = CreateConnection(request.Connection))
                    {
                        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                        using (DbCommand command = connection.CreateCommand())
                        {
                            command.CommandTimeout = request.TimeoutSeconds;
                            command.CommandText = "SELECT a.attrelid, a.attnum, n.nspname, c.relname, a.attname, "
                                + "pg_catalog.col_description(a.attrelid, a.attnum) "
                                + "FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid "
                                + "JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace "
                                + "WHERE NOT a.attisdropped AND (" + string.Join(" OR ", origins.Select(c =>
                                    "(a.attrelid = " + c.TableOID.ToString(CultureInfo.InvariantCulture)
                                    + " AND a.attnum = " + c.ColumnAttributeNumber.GetValueOrDefault().ToString(CultureInfo.InvariantCulture) + ")")) + ")";
                            using (DbDataReader catalog = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                            {
                                while (await catalog.ReadAsync(cancellationToken).ConfigureAwait(false))
                                {
                                    string key = ReadText(catalog, 0) + ":" + ReadText(catalog, 1);
                                    metadata[key] = new ResultColumn(
                                        ReadText(catalog, 4), typeof(object), CommentDiagnostics.Normalize(ReadText(catalog, 5)),
                                        connection.Database, ReadText(catalog, 2), ReadText(catalog, 3), ReadText(catalog, 4), true);
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    LogComment(CommentDiagnostics.ColumnStage, exception.Message, 0, true, exception);
                }
            }

            var columns = new List<ResultColumn>(reader.FieldCount);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string key = schema[i].TableOID.ToString(CultureInfo.InvariantCulture) + ":"
                    + schema[i].ColumnAttributeNumber.GetValueOrDefault().ToString(CultureInfo.InvariantCulture);
                ResultColumn source;
                metadata.TryGetValue(key, out source);
                columns.Add(new ResultColumn(reader.GetName(i), reader.GetFieldType(i), source?.Comment,
                    source?.SourceCatalog, source?.SourceSchema, source?.SourceTable, source?.SourceColumn,
                    source != null));
            }
            return columns.AsReadOnly();
        }

        /// <inheritdoc/>
        public override DbConnection CreateConnection(ConnectionProfileSnapshot profile)
        {
            NpgsqlConnectionStringBuilder builder = new NpgsqlConnectionStringBuilder
            {
                Host = profile.GetValue(DatabaseParameterKeys.Host),
                Port = GetPort(profile, 5432),
                Database = profile.GetValue(DatabaseParameterKeys.Database),
                Username = profile.GetValue(DatabaseParameterKeys.UserName),
                Password = profile.GetValue(DatabaseParameterKeys.Password),
                ApplicationName = "DB2Sheet"
            };
            return new NpgsqlConnection(builder.ConnectionString);
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(profile, progress, cancellationToken, DatabaseCatalogProgressMessage, ReadPostgreSqlDatabasesAsync);
        }

        /// <summary>在已打开的连接上读取可见数据库。</summary>
        private static async Task<IReadOnlyList<DatabaseMetadata>> ReadPostgreSqlDatabasesAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<DatabaseMetadata> databases = new List<DatabaseMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT datname FROM pg_database WHERE datallowconn AND has_database_privilege(datname, 'CONNECT') ORDER BY datname";
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        databases.Add(new DatabaseMetadata(reader.GetString(0)));
                }
            }

            return databases.AsReadOnly();
        }

        /// <inheritdoc/>
        /// <inheritdoc/>
        public override Task<IReadOnlyList<string>> GetSchemasAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(
                CreateDatabaseSnapshot(profile, databaseName),
                progress,
                cancellationToken,
                SchemaCatalogProgressMessage,
                ReadPostgreSqlSchemasAsync);
        }

        /// <summary>在已打开的连接上读取可见用户架构。</summary>
        private static async Task<IReadOnlyList<string>> ReadPostgreSqlSchemasAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<string> schemas = new List<string>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT nspname FROM pg_catalog.pg_namespace WHERE nspname <> 'pg_catalog' AND nspname <> 'information_schema' AND nspname NOT LIKE 'pg_toast%' AND nspname NOT LIKE 'pg_temp_%' ORDER BY nspname";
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
                CreateDatabaseSnapshot(profile, databaseName),
                progress,
                cancellationToken,
                ObjectCatalogProgressMessage,
                (connection, token) => ReadObjectsWithCommentFallbackAsync(
                    progress,
                    profile.Name,
                    (includeComment, inner) => ReadPostgreSqlObjectsAsync(connection, includeComment, null, null, inner),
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
                CreateDatabaseSnapshot(profile, databaseName),
                progress,
                cancellationToken,
                ObjectCatalogProgressMessage,
                (connection, token) => ReadObjectsWithCommentFallbackAsync(
                    progress,
                    profile.Name,
                    (includeComment, inner) => ReadPostgreSqlObjectsAsync(connection, includeComment, schemaName, kind, inner),
                    token));
        }

        private async Task<List<DatabaseObjectMetadata>> ReadPostgreSqlObjectsAsync(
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
                    string kindClause = kindFilter == null
                        ? "c.relkind IN ('r', 'p', 'v', 'm', 'f')"
                        : (kindFilter.Value == DatabaseObjectKind.View ? "c.relkind IN ('v', 'm')" : "c.relkind IN ('r', 'p', 'f')");
                    string schemaClause = filterSchema
                        ? " AND n.nspname = " + AddParameter(command, "@schema", schemaName.Trim())
                        : string.Empty;
                    command.CommandText = "SELECT n.nspname, c.relname, CASE WHEN c.relkind IN ('v', 'm') THEN 'VIEW' ELSE 'BASE TABLE' END, obj_description(c.oid, 'pg_class') FROM pg_catalog.pg_class c INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE " + kindClause + " AND n.nspname <> 'pg_catalog' AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg_toast%'" + schemaClause + " ORDER BY n.nspname, c.relkind, c.relname";
                }
                else
                {
                    string kindClause = kindFilter == null
                        ? string.Empty
                        : (kindFilter.Value == DatabaseObjectKind.View ? " AND table_type = 'VIEW'" : " AND table_type <> 'VIEW'");
                    string schemaClause = filterSchema
                        ? " AND table_schema = " + AddParameter(command, "@schema", schemaName.Trim())
                        : string.Empty;
                    command.CommandText = "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_catalog = current_database() AND table_schema <> 'pg_catalog' AND table_schema <> 'information_schema'" + kindClause + schemaClause + " ORDER BY table_schema, table_type, table_name";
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
            using (DbConnection connection = CreateConnection(CreateDatabaseSnapshot(profile, databaseName)))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ReadColumnsWithCommentFallbackAsync(
                    (includeComment, token) => ReadPostgreSqlColumnsAsync(connection, tables, includeComment, token),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        protected override Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            return ReadColumnsWithCommentFallbackAsync(
                (comments, token) => ReadPostgreSqlColumnsAsync(connection, new[] { databaseObject }, comments, token), cancellationToken);
        }

        /// <summary>读取指定表的列。带注释时使用 <c>col_description</c>。</summary>
        private async Task<List<DatabaseColumnMetadata>> ReadPostgreSqlColumnsAsync(
            DbConnection connection,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            bool includeComment,
            CancellationToken cancellationToken)
        {
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = includeComment
                    ? "SELECT n.nspname, c.relname, a.attname, col_description(a.attrelid, a.attnum), pg_catalog.format_type(a.atttypid, a.atttypmod) FROM pg_catalog.pg_attribute a INNER JOIN pg_catalog.pg_class c ON a.attrelid = c.oid INNER JOIN pg_catalog.pg_namespace n ON c.relnamespace = n.oid WHERE a.attnum > 0 AND NOT a.attisdropped AND c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname <> 'pg_catalog' AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg_toast%' ORDER BY n.nspname, c.relname, a.attnum"
                    : "SELECT table_schema, table_name, column_name, CASE WHEN data_type IN ('character varying', 'character', 'bit varying', 'bit') AND character_maximum_length IS NOT NULL THEN data_type || '(' || character_maximum_length || ')' WHEN data_type = 'numeric' AND numeric_precision IS NOT NULL AND numeric_scale IS NOT NULL THEN data_type || '(' || numeric_precision || ',' || numeric_scale || ')' ELSE data_type END FROM information_schema.columns WHERE table_catalog = current_database() AND table_schema <> 'pg_catalog' AND table_schema <> 'information_schema' ORDER BY table_schema, table_name, ordinal_position";
                AppendTableMatch(
                    command,
                    includeComment ? "n.nspname" : "table_schema",
                    includeComment ? "c.relname" : "table_name",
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

        /// <inheritdoc/>
        public override Task ConfigureReadOnlySessionAsync(DbConnection connection, CancellationToken cancellationToken)
        {
            return ExecuteSessionCommandAsync(connection, "SET default_transaction_read_only = on", cancellationToken);
        }
    }
}
