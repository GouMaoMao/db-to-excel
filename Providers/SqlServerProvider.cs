using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.SqlClient;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>使用 System.Data.SqlClient 为 SQL Server 提供只读意图连接和查询能力。</summary>
    /// <remarks>支持 Windows 集成认证或用户名密码认证，并可配置传输加密和证书信任。</remarks>
    public sealed class SqlServerProvider : DatabaseProviderBase
    {
        private static readonly IReadOnlyList<ParameterDefinition> Parameters = new List<ParameterDefinition>
        {
            new ParameterDefinition(DatabaseParameterKeys.Host, "服务器", ParameterValueType.Text, true, "localhost"),
            new ParameterDefinition(DatabaseParameterKeys.Port, "端口", ParameterValueType.Integer, false, "1433"),
            new ParameterDefinition(DatabaseParameterKeys.Database, "数据库", ParameterValueType.Text, true),
            new ParameterDefinition(DatabaseParameterKeys.IntegratedSecurity, "Windows 集成认证", ParameterValueType.Boolean, false, "false"),
            new ParameterDefinition(DatabaseParameterKeys.UserName, "用户名", ParameterValueType.Text),
            new ParameterDefinition(DatabaseParameterKeys.Password, "密码", ParameterValueType.Password, false, null, true),
            new ParameterDefinition(DatabaseParameterKeys.Encrypt, "加密连接", ParameterValueType.Boolean, false, "true"),
            new ParameterDefinition(DatabaseParameterKeys.TrustServerCertificate, "信任服务器证书", ParameterValueType.Boolean, false, "false")
        }.AsReadOnly();

        /// <summary>创建 SQL Server 提供程序。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        public SqlServerProvider(ILogger logger = null) : base(logger)
        {
        }

        /// <inheritdoc/>
        public override string ProviderId => "sqlserver";
        /// <inheritdoc/>
        public override string DisplayName => "SQL Server";
        /// <inheritdoc/>
        public override IReadOnlyList<ParameterDefinition> ConnectionParameters => Parameters;

        /// <inheritdoc/>
        public override DbConnection CreateConnection(ConnectionProfileSnapshot profile)
        {
            int port = GetPort(profile, 1433);
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder
            {
                DataSource = port == 1433 ? profile.GetValue(DatabaseParameterKeys.Host) : profile.GetValue(DatabaseParameterKeys.Host) + "," + port,
                InitialCatalog = profile.GetValue(DatabaseParameterKeys.Database),
                IntegratedSecurity = GetBoolean(profile, DatabaseParameterKeys.IntegratedSecurity),
                Encrypt = GetBoolean(profile, DatabaseParameterKeys.Encrypt, true),
                TrustServerCertificate = GetBoolean(profile, DatabaseParameterKeys.TrustServerCertificate),
                ApplicationName = "DB2Sheet",
                ApplicationIntent = ApplicationIntent.ReadOnly
            };

            if (!builder.IntegratedSecurity)
            {
                builder.UserID = profile.GetValue(DatabaseParameterKeys.UserName);
                builder.Password = profile.GetValue(DatabaseParameterKeys.Password);
            }

            return new SqlConnection(builder.ConnectionString);
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(profile, progress, cancellationToken, DatabaseCatalogProgressMessage, ReadSqlServerDatabasesAsync);
        }

        /// <summary>在已打开的连接上读取可见数据库。</summary>
        private static async Task<IReadOnlyList<DatabaseMetadata>> ReadSqlServerDatabasesAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<DatabaseMetadata> databases = new List<DatabaseMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT [name] FROM sys.databases WHERE [state] = 0 AND HAS_DBACCESS([name]) = 1 ORDER BY [name]";
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        databases.Add(new DatabaseMetadata(reader.GetString(0)));
                }
            }

            return databases.AsReadOnly();
        }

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
                ReadSqlServerSchemasAsync);
        }

        /// <summary>在已打开的连接上读取包含可见表或视图的架构。</summary>
        private static async Task<IReadOnlyList<string>> ReadSqlServerSchemasAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<string> schemas = new List<string>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT DISTINCT s.[name] FROM sys.objects o INNER JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE o.[type] IN ('U', 'V') AND o.is_ms_shipped = 0 ORDER BY s.[name]";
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
                    (includeComment, inner) => ReadSqlServerObjectsAsync(connection, includeComment, null, null, inner),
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
                    (includeComment, inner) => ReadSqlServerObjectsAsync(connection, includeComment, schemaName, kind, inner),
                    token));
        }

        private async Task<List<DatabaseObjectMetadata>> ReadSqlServerObjectsAsync(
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
                string typeClause = kindFilter == null
                    ? "o.[type] IN ('U', 'V')"
                    : (kindFilter.Value == DatabaseObjectKind.View ? "o.[type] = 'V'" : "o.[type] = 'U'");
                string schemaClause = filterSchema
                    ? " AND s.[name] = " + AddParameter(command, "@schema", schemaName.Trim())
                    : string.Empty;
                command.CommandText = includeComment
                    ? "SELECT s.[name], o.[name], o.[type], CAST(ep.[value] AS nvarchar(4000)) FROM sys.objects o INNER JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.extended_properties ep ON ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.[name] = N'MS_Description' WHERE " + typeClause + " AND o.is_ms_shipped = 0" + schemaClause + " ORDER BY s.[name], o.[type], o.[name]"
                    : "SELECT s.[name], o.[name], o.[type] FROM sys.objects o INNER JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE " + typeClause + " AND o.is_ms_shipped = 0" + schemaClause + " ORDER BY s.[name], o.[type], o.[name]";
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        string comment = includeComment ? CommentDiagnostics.Normalize(ReadText(reader, 3)) : string.Empty;
                        objects.Add(new DatabaseObjectMetadata(
                            ReadText(reader, 0),
                            ReadText(reader, 1),
                            ReadText(reader, 2) == "V" ? DatabaseObjectKind.View : DatabaseObjectKind.Table,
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
                    (includeComment, token) => ReadSqlServerColumnsAsync(connection, tables, includeComment, token),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        protected override Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            return ReadColumnsWithCommentFallbackAsync(
                (comments, token) => ReadSqlServerColumnsAsync(connection, new[] { databaseObject }, comments, token), cancellationToken);
        }

        /// <summary>读取指定表的列。带注释时左连接列级说明。</summary>
        private async Task<List<DatabaseColumnMetadata>> ReadSqlServerColumnsAsync(
            DbConnection connection,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            bool includeComment,
            CancellationToken cancellationToken)
        {
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                string typeExpression = "CASE WHEN t.[name] IN (N'char', N'varchar', N'nchar', N'nvarchar', N'binary', N'varbinary') THEN t.[name] + N'(' + CASE WHEN c.max_length = -1 THEN N'max' ELSE CONVERT(nvarchar(10), CASE WHEN t.[name] IN (N'nchar', N'nvarchar') THEN c.max_length / 2 ELSE c.max_length END) END + N')' WHEN t.[name] IN (N'decimal', N'numeric') THEN t.[name] + N'(' + CONVERT(nvarchar(10), c.[precision]) + N',' + CONVERT(nvarchar(10), c.scale) + N')' WHEN t.[name] IN (N'time', N'datetime2', N'datetimeoffset') THEN t.[name] + N'(' + CONVERT(nvarchar(10), c.scale) + N')' ELSE t.[name] END";
                command.CommandText = includeComment
                    ? "SELECT s.[name], o.[name], c.[name], CAST(ep.[value] AS nvarchar(4000)), " + typeExpression + " FROM sys.columns c INNER JOIN sys.objects o ON c.object_id = o.object_id INNER JOIN sys.schemas s ON o.schema_id = s.schema_id INNER JOIN sys.types t ON c.user_type_id = t.user_type_id LEFT JOIN sys.extended_properties ep ON ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.[name] = N'MS_Description' WHERE o.[type] IN ('U', 'V') AND o.is_ms_shipped = 0 ORDER BY s.[name], o.[name], c.column_id"
                    : "SELECT s.[name], o.[name], c.[name], " + typeExpression + " FROM sys.columns c INNER JOIN sys.objects o ON c.object_id = o.object_id INNER JOIN sys.schemas s ON o.schema_id = s.schema_id INNER JOIN sys.types t ON c.user_type_id = t.user_type_id WHERE o.[type] IN ('U', 'V') AND o.is_ms_shipped = 0 ORDER BY s.[name], o.[name], c.column_id";
                AppendTableMatch(command, "s.[name]", "o.[name]", tables);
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
        protected override Task ApplyPreviewRowLimitAsync(
            DbConnection connection,
            int rowLimit,
            CancellationToken cancellationToken)
        {
            return ExecuteSessionCommandAsync(
                connection,
                "SET ROWCOUNT " + rowLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken);
        }
    }
}
