using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using MySqlConnector;

namespace DB2Sheet.Providers
{
    /// <summary>使用 MySqlConnector 为 MySQL 提供只读查询和连接测试能力。</summary>
    /// <remarks>查询前通过会话命令启用只读事务约束。</remarks>
    public sealed class MySqlProvider : DatabaseProviderBase
    {
        private static readonly IReadOnlyList<ParameterDefinition> Parameters = new List<ParameterDefinition>
        {
            new ParameterDefinition(DatabaseParameterKeys.Host, "服务器", ParameterValueType.Text, true, "localhost"),
            new ParameterDefinition(DatabaseParameterKeys.Port, "端口", ParameterValueType.Integer, false, "3306"),
            new ParameterDefinition(DatabaseParameterKeys.Database, "数据库", ParameterValueType.Text, true),
            new ParameterDefinition(DatabaseParameterKeys.UserName, "用户名", ParameterValueType.Text, true),
            new ParameterDefinition(DatabaseParameterKeys.Password, "密码", ParameterValueType.Password, false, null, true)
        }.AsReadOnly();

        /// <summary>创建 MySQL 提供程序。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        public MySqlProvider(ILogger logger = null) : base(logger)
        {
        }

        /// <inheritdoc/>
        public override string ProviderId => "mysql";
        /// <inheritdoc/>
        public override string DisplayName => "MySQL";
        /// <inheritdoc/>
        public override IReadOnlyList<ParameterDefinition> ConnectionParameters => Parameters;
        /// <inheritdoc/>
        public override ProviderCapabilities Capabilities => base.Capabilities | ProviderCapabilities.ReadOnlySession;

        /// <inheritdoc/>
        public override DbConnection CreateConnection(ConnectionProfileSnapshot profile)
        {
            MySqlConnectionStringBuilder builder = new MySqlConnectionStringBuilder
            {
                Server = profile.GetValue(DatabaseParameterKeys.Host),
                Port = (uint)GetPort(profile, 3306),
                Database = profile.GetValue(DatabaseParameterKeys.Database),
                UserID = profile.GetValue(DatabaseParameterKeys.UserName),
                Password = profile.GetValue(DatabaseParameterKeys.Password),
                ApplicationName = "DB2Sheet"
            };
            return new MySqlConnection(builder.ConnectionString);
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(profile, progress, cancellationToken, DatabaseCatalogProgressMessage, ReadMySqlDatabasesAsync);
        }

        /// <summary>在已打开的连接上读取可见数据库。</summary>
        private static async Task<IReadOnlyList<DatabaseMetadata>> ReadMySqlDatabasesAsync(
            DbConnection connection,
            CancellationToken cancellationToken)
        {
            List<DatabaseMetadata> databases = new List<DatabaseMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME";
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
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }
            if (string.IsNullOrWhiteSpace(databaseName))
            {
                throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            }

            cancellationToken.ThrowIfCancellationRequested();
            // MySQL 数据库与 schema 同层，直接返回库名，避免额外连库。
            IReadOnlyList<string> schemas = new List<string> { databaseName.Trim() }.AsReadOnly();
            return Task.FromResult(schemas);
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
                    (includeComment, inner) => ReadMySqlObjectsAsync(connection, databaseName, includeComment, null, inner),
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
                    (includeComment, inner) => ReadMySqlObjectsAsync(connection, databaseName, includeComment, kind, inner),
                    token));
        }

        private async Task<List<DatabaseObjectMetadata>> ReadMySqlObjectsAsync(
            DbConnection connection,
            string databaseName,
            bool includeComment,
            DatabaseObjectKind? kindFilter,
            CancellationToken cancellationToken)
        {
            List<DatabaseObjectMetadata> objects = new List<DatabaseObjectMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                string kindClause = kindFilter == null
                    ? string.Empty
                    : (kindFilter.Value == DatabaseObjectKind.View ? " AND TABLE_TYPE = 'VIEW'" : " AND TABLE_TYPE <> 'VIEW'");
                command.CommandText = includeComment
                    ? "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE, TABLE_COMMENT FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = @database" + kindClause + " ORDER BY TABLE_TYPE, TABLE_NAME"
                    : "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = @database" + kindClause + " ORDER BY TABLE_TYPE, TABLE_NAME";
                AddParameter(command, "@database", databaseName);
                using (DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        string comment = includeComment ? CommentDiagnostics.Normalize(ReadText(reader, 3)) : string.Empty;
                        objects.Add(new DatabaseObjectMetadata(
                            ReadText(reader, 0),
                            ReadText(reader, 1),
                            ReadText(reader, 2).Equals("VIEW", StringComparison.OrdinalIgnoreCase) ? DatabaseObjectKind.View : DatabaseObjectKind.Table,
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
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            if (HasNoTables(tables)) return new DatabaseColumnMetadata[0];
            using (DbConnection connection = CreateConnection(profile))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return await ReadColumnsWithCommentFallbackAsync(
                    (includeComment, token) => ReadMySqlColumnsAsync(connection, databaseName, tables, includeComment, token),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        protected override Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            return ReadColumnsWithCommentFallbackAsync(
                (comments, token) => ReadMySqlColumnsAsync(connection, databaseObject.SchemaName, new[] { databaseObject }, comments, token), cancellationToken);
        }

        /// <summary>读取指定表的列。<paramref name="includeComment"/> 为 false 时不选取注释列。</summary>
        private async Task<List<DatabaseColumnMetadata>> ReadMySqlColumnsAsync(
            DbConnection connection,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            bool includeComment,
            CancellationToken cancellationToken)
        {
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = includeComment
                    ? "SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, COLUMN_COMMENT, COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @database ORDER BY TABLE_NAME, ORDINAL_POSITION"
                    : "SELECT TABLE_SCHEMA, TABLE_NAME, COLUMN_NAME, COLUMN_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @database ORDER BY TABLE_NAME, ORDINAL_POSITION";
                AddParameter(command, "@database", databaseName);
                AppendTableMatch(command, "TABLE_SCHEMA", "TABLE_NAME", tables);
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
            return ExecuteSessionCommandAsync(connection, "SET SESSION TRANSACTION READ ONLY", cancellationToken);
        }

        /// <inheritdoc/>
        protected override Task ApplyPreviewRowLimitAsync(
            DbConnection connection,
            int rowLimit,
            CancellationToken cancellationToken)
        {
            return ExecuteSessionCommandAsync(
                connection,
                "SET SQL_SELECT_LIMIT = " + rowLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken);
        }
    }
}
