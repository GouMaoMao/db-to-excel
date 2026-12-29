using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using System.Data.SQLite;
using System.IO;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>使用 System.Data.SQLite 以只读方式查询本地 SQLite 数据库文件。</summary>
    /// <remarks>连接字符串禁止创建缺失文件，并通过 PRAGMA 再次启用只读查询模式。</remarks>
    public sealed class SqliteProvider : DatabaseProviderBase
    {
        private static readonly IReadOnlyList<ParameterDefinition> Parameters = new List<ParameterDefinition>
        {
            new ParameterDefinition(DatabaseParameterKeys.FilePath, "数据库文件", ParameterValueType.FilePath, true)
        }.AsReadOnly();

        /// <summary>创建 SQLite 提供程序。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        public SqliteProvider(ILogger logger = null) : base(logger)
        {
        }

        /// <inheritdoc/>
        public override string ProviderId => "sqlite";
        /// <inheritdoc/>
        public override string DisplayName => "SQLite";
        /// <inheritdoc/>
        public override IReadOnlyList<ParameterDefinition> ConnectionParameters => Parameters;
        /// <inheritdoc/>
        public override ProviderCapabilities Capabilities => base.Capabilities | ProviderCapabilities.ReadOnlySession;

        /// <inheritdoc/>
        public override DbConnection CreateConnection(ConnectionProfileSnapshot profile)
        {
            SQLiteConnectionStringBuilder builder = new SQLiteConnectionStringBuilder
            {
                DataSource = profile.GetValue(DatabaseParameterKeys.FilePath),
                ReadOnly = true,
                FailIfMissing = true
            };
            return new SQLiteConnection(builder.ConnectionString);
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
                return Task.FromResult(FileDatabase(profile));
            });
        }

        /// <summary>文件已经打开。库名取文件名，不再发起第二次连接。</summary>
        private static IReadOnlyList<DatabaseMetadata> FileDatabase(ConnectionProfileSnapshot profile)
        {
            string path = profile.GetValue(DatabaseParameterKeys.FilePath);
            return new List<DatabaseMetadata>
            {
                new DatabaseMetadata(Path.GetFileNameWithoutExtension(path))
            }.AsReadOnly();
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

            cancellationToken.ThrowIfCancellationRequested();
            // SQLite 单文件数据库固定使用 main 架构，无需额外打开文件。
            IReadOnlyList<string> schemas = new List<string> { "main" }.AsReadOnly();
            return Task.FromResult(schemas);
        }

        /// <inheritdoc/>
        public override Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return ReadSqliteObjectsAsync(profile, null, progress, cancellationToken);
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
            return ReadSqliteObjectsAsync(profile, kind, progress, cancellationToken);
        }

        private Task<IReadOnlyList<DatabaseObjectMetadata>> ReadSqliteObjectsAsync(
            ConnectionProfileSnapshot profile,
            DatabaseObjectKind? kindFilter,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return OpenAndReadAsync(profile, progress, cancellationToken, ObjectCatalogProgressMessage, async (connection, token) =>
            {
                List<DatabaseObjectMetadata> objects = new List<DatabaseObjectMetadata>();
                using (DbCommand command = connection.CreateCommand())
                {
                    string typeClause = kindFilter == null
                        ? "type IN ('table', 'view')"
                        : (kindFilter.Value == DatabaseObjectKind.View ? "type = 'view'" : "type = 'table'");
                    command.CommandText = "SELECT name, type FROM sqlite_master WHERE " + typeClause + " AND name NOT LIKE 'sqlite_%' ORDER BY type, name";
                    using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            objects.Add(new DatabaseObjectMetadata(
                                "main",
                                reader.GetString(0),
                                reader.GetString(1) == "view" ? DatabaseObjectKind.View : DatabaseObjectKind.Table));
                        }
                    }
                }

                IReadOnlyList<DatabaseObjectMetadata> listed = objects.AsReadOnly();
                LogIfTableCommentsEmpty(listed, "SQLite 不提供表注释。");
                return listed;
            });
        }

        /// <inheritdoc/>
        /// <remarks>SQLite 目录没有列注释。注释留空，不把这当成失败。</remarks>
        public override async Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            CancellationToken cancellationToken)
        {
            if (HasNoTables(tables)) return new DatabaseColumnMetadata[0];
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbConnection connection = CreateConnection(profile))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                columns = await ReadSqliteColumnsAsync(connection, tables, cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyList<DatabaseColumnMetadata> listed = columns.AsReadOnly();
            LogIfColumnCommentsEmpty(listed, "SQLite 不提供列注释。");
            return listed;
        }

        /// <inheritdoc/>
        protected override async Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            return (await ReadSqliteColumnsAsync(connection, new[] { databaseObject }, cancellationToken).ConfigureAwait(false)).AsReadOnly();
        }

        /// <summary>在调用方拥有的连接上读取列名及声明类型，不访问表内数据。</summary>
        private static async Task<List<DatabaseColumnMetadata>> ReadSqliteColumnsAsync(
            DbConnection connection, IReadOnlyList<DatabaseObjectMetadata> tables, CancellationToken token)
        {
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = "SELECT m.name, p.name, p.type FROM sqlite_master AS m JOIN pragma_table_info(m.name) AS p WHERE m.type IN ('table', 'view') AND m.name NOT LIKE 'sqlite_%' ORDER BY m.name, p.cid";
                AppendTableMatch(command, null, "m.name", tables);
                using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                        columns.Add(new DatabaseColumnMetadata(
                            "main",
                            reader.GetString(0),
                            reader.GetString(1),
                            null,
                            ReadText(reader, 2),
                            commentMetadataAvailable: true));
                }
            }
            return columns;
        }

        /// <inheritdoc/>
        public override ConnectionProfileSnapshot CreateDatabaseSnapshot(
            ConnectionProfileSnapshot profile,
            string databaseName)
        {
            if (profile == null) throw new System.ArgumentNullException(nameof(profile));
            Dictionary<string, string> parameters = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> parameter in profile.Parameters)
                parameters[parameter.Key] = parameter.Value;
            return new ConnectionProfileSnapshot(profile.Id, profile.Name, profile.ProviderId, parameters);
        }

        /// <inheritdoc/>
        public override Task ConfigureReadOnlySessionAsync(DbConnection connection, CancellationToken cancellationToken)
        {
            return ExecuteSessionCommandAsync(connection, "PRAGMA query_only = ON", cancellationToken);
        }
    }
}
