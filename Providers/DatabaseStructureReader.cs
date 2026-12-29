using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>在已打开的内置数据源目录连接上补充列属性，不改变用于补全的基础列读取。</summary>
    /// <remarks>连接由调用方拥有。每组附加目录独立提交，失败保留未知值并返回异常；取消向上传播。</remarks>
    internal static class DatabaseStructureReader
    {
        /// <summary>按对象精确限定目录，读取可空、默认值与主外键成员关系。</summary>
        public static async Task<DatabaseTableStructure> ReadAsync(
            DbConnection connection, string providerId, DatabaseObjectMetadata table,
            IReadOnlyList<DatabaseColumnMetadata> columns, CancellationToken token)
        {
            List<Exception> warnings = new List<Exception>();
            Dictionary<string, Properties> values = columns.ToDictionary(c => c.Name, c => new Properties(), StringComparer.Ordinal);
            await TryReadAsync("可空和默认值", warnings, token, async () =>
            {
                string sql = PropertySql(providerId);
                Dictionary<string, Properties> loaded = new Dictionary<string, Properties>(StringComparer.Ordinal);
                using (DbCommand command = Command(connection, sql, table))
                using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        loaded[reader.GetString(0)] = new Properties
                        {
                            Nullable = reader.IsDBNull(1) ? (bool?)null : Convert.ToBoolean(reader.GetValue(1), CultureInfo.InvariantCulture),
                            DefaultKnown = table.Kind == DatabaseObjectKind.Table && !reader.IsDBNull(3)
                                && Convert.ToBoolean(reader.GetValue(3), CultureInfo.InvariantCulture),
                            Default = reader.IsDBNull(2) ? null : Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture)
                        };
                    }
                }
                foreach (KeyValuePair<string, Properties> entry in loaded)
                {
                    if (!values.TryGetValue(entry.Key, out Properties value)) continue;
                    value.Nullable = entry.Value.Nullable;
                    value.DefaultKnown = entry.Value.DefaultKnown;
                    value.Default = entry.Value.Default;
                }
            }).ConfigureAwait(false);

            if (table.Kind == DatabaseObjectKind.Table)
            {
                await ReadKeysAsync(connection, KeySql(providerId, false), table, values, false, warnings, token).ConfigureAwait(false);
                await ReadKeysAsync(connection, KeySql(providerId, true), table, values, true, warnings, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return new DatabaseTableStructure(columns.Select(c =>
            {
                Properties p = values[c.Name];
                return new DatabaseColumnMetadata(
                    c.SchemaName,
                    c.TableName,
                    c.Name,
                    c.Comment,
                    c.DataType,
                    p.Nullable,
                    p.Primary,
                    p.Foreign,
                    p.DefaultKnown,
                    p.Default,
                    c.CommentMetadataAvailable);
            }).ToList().AsReadOnly(), warnings.AsReadOnly());
        }

        /// <summary>完整读完一种键目录后再将未命中的列标为否，避免半途失败造成错误结论。</summary>
        private static Task ReadKeysAsync(DbConnection connection, string sql, DatabaseObjectMetadata table,
            Dictionary<string, Properties> values, bool foreign, List<Exception> warnings, CancellationToken token)
        {
            return TryReadAsync(foreign ? "外键" : "主键", warnings, token, async () =>
            {
                HashSet<string> keys = new HashSet<string>(StringComparer.Ordinal);
                using (DbCommand command = Command(connection, sql, table))
                using (DbDataReader reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                        keys.Add(reader.GetString(0));
                }
                foreach (KeyValuePair<string, Properties> entry in values)
                {
                    if (foreign) entry.Value.Foreign = keys.Contains(entry.Key);
                    else entry.Value.Primary = keys.Contains(entry.Key);
                }
            });
        }

        /// <summary>附加目录异常成为可呈现诊断，取消不降级成部分成功。</summary>
        private static async Task TryReadAsync(string attribute, List<Exception> warnings, CancellationToken token, Func<Task> read)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await read().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception exception)
            {
                token.ThrowIfCancellationRequested();
                warnings.Add(new InvalidOperationException("读取" + attribute + "属性失败，相关属性显示未知。", exception));
            }
        }

        /// <summary>创建只含目录名称参数的命令；读取器及命令由本类方法释放。</summary>
        private static DbCommand Command(DbConnection connection, string sql, DatabaseObjectMetadata table)
        {
            DbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            DatabaseProviderBase.AddParameter(command, "@schema", table.SchemaName);
            DatabaseProviderBase.AddParameter(command, "@table", table.Name);
            return command;
        }

        /// <summary>取得各库的可空与默认值目录；SQLite 需区分普通行表、严格表和无行号表。</summary>
        private static string PropertySql(string id)
        {
            switch (id)
            {
                case "postgresql":
                    return "SELECT column_name,is_nullable='YES',column_default,TRUE FROM information_schema.columns WHERE table_schema=@schema AND table_name=@table ORDER BY ordinal_position";
                case "mysql":
                    return "SELECT COLUMN_NAME, IS_NULLABLE='YES', COLUMN_DEFAULT, COLUMN_DEFAULT IS NOT NULL FROM information_schema.columns WHERE TABLE_SCHEMA=@schema AND TABLE_NAME=@table ORDER BY ORDINAL_POSITION";
                case "sqlserver":
                    return "SELECT c.name,c.is_nullable,OBJECT_DEFINITION(c.default_object_id),CASE WHEN c.default_object_id=0 OR OBJECT_DEFINITION(c.default_object_id) IS NOT NULL THEN 1 ELSE 0 END FROM sys.columns c JOIN sys.objects t ON c.object_id=t.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@schema AND t.name=@table ORDER BY c.column_id";
                case "duckdb":
                    return "SELECT column_name,is_nullable,column_default,TRUE FROM duckdb_columns() WHERE database_name=current_database() AND schema_name=$schema AND table_name=$table ORDER BY column_index";
                case "sqlite":
                    return "SELECT p.name,CASE WHEN p.[notnull]=1 THEN 0 WHEN p.pk>0 AND (t.wr=1 OR t.strict=1) THEN 0 WHEN p.pk>0 AND upper(p.type)='INTEGER' AND (SELECT count(*) FROM pragma_table_info(@table) WHERE pk>0)=1 AND NOT EXISTS (SELECT 1 FROM pragma_index_list(@table) WHERE origin='pk') THEN 0 ELSE 1 END,p.dflt_value,1 FROM pragma_table_info(@table) p JOIN pragma_table_list t ON t.name=@table AND t.schema='main' ORDER BY p.cid";
                default: throw new NotSupportedException("当前数据源不支持附加列属性。");
            }
        }

        /// <summary>取得列级主外键成员目录，不查外键被引用关系。</summary>
        private static string KeySql(string id, bool foreign)
        {
            switch (id)
            {
                case "postgresql":
                    return "SELECT a.attname FROM pg_catalog.pg_constraint k JOIN pg_catalog.pg_class t ON t.oid=k.conrelid JOIN pg_catalog.pg_namespace n ON n.oid=t.relnamespace JOIN pg_catalog.pg_attribute a ON a.attrelid=t.oid AND a.attnum=ANY(k.conkey) WHERE n.nspname=@schema AND t.relname=@table AND k.contype='" + (foreign ? "f" : "p") + "'";
                case "mysql":
                    return "SELECT COLUMN_NAME FROM information_schema.key_column_usage WHERE TABLE_SCHEMA=@schema AND TABLE_NAME=@table AND " + (foreign ? "REFERENCED_TABLE_NAME IS NOT NULL" : "CONSTRAINT_NAME='PRIMARY'");
                case "sqlserver":
                    return foreign
                        ? "SELECT c.name FROM sys.foreign_key_columns k JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.tables t ON t.object_id=c.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@schema AND t.name=@table"
                        : "SELECT c.name FROM sys.indexes i JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id JOIN sys.tables t ON t.object_id=c.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@schema AND t.name=@table AND i.is_primary_key=1 AND k.key_ordinal>0";
                case "duckdb":
                    return "SELECT unnest(constraint_column_names) FROM duckdb_constraints() WHERE database_name=current_database() AND schema_name=$schema AND table_name=$table AND constraint_type='" + (foreign ? "FOREIGN KEY" : "PRIMARY KEY") + "'";
                case "sqlite":
                    return foreign ? "SELECT [from] FROM pragma_foreign_key_list(@table)" : "SELECT name FROM pragma_table_info(@table) WHERE pk>0";
                default: throw new NotSupportedException("当前数据源不支持约束目录。");
            }
        }

        /// <summary>保存尚未发布的一列属性；未成功读取的组保持未知。</summary>
        private sealed class Properties
        {
            public bool? Nullable;
            public bool? Primary;
            public bool? Foreign;
            public bool DefaultKnown;
            public string Default;
        }
    }
}
