using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>包装 ADO.NET 连接、命令和读取器，提供受行数限制的分块异步读取。</summary>
    /// <remarks>此类型拥有传入的连接、命令和读取器，释放顺序为读取器、命令、连接；实例非线程安全。</remarks>
    internal sealed class DatabaseResultStream : ResultStreamBase
    {
        private readonly DbConnection _connection;
        private readonly DbCommand _command;
        private readonly DbDataReader _reader;

        /// <summary>创建并接管数据库查询资源。</summary>
        public DatabaseResultStream(
            DbConnection connection,
            DbCommand command,
            DbDataReader reader,
            IReadOnlyList<ResultColumn> columns,
            int rowLimit,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            ILogger logger = null)
            : base(rowLimit, progress, cancellationToken)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _command = command ?? throw new ArgumentNullException(nameof(command));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            Columns = columns ?? ReadResultColumns(reader, logger);
        }

        /// <inheritdoc/>
        public override void Cancel()
        {
            try
            {
                _command.Cancel();
            }
            catch (Exception)
            {
                // 取消竞态异常不影响主流程。
            }
        }

        /// <inheritdoc/>
        protected override async Task<bool> ReadNextRowAsync(object[,] target, int rowIndex, CancellationToken cancellationToken)
        {
            if (!await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return false;
            for (int column = 0; column < Columns.Count; column++)
            {
                object value = _reader.GetValue(column);
                target[rowIndex, column] = value == DBNull.Value ? null : value;
            }

            return true;
        }

        /// <inheritdoc/>
        protected override Task<bool> ProbeHasMoreRowsAsync(CancellationToken cancellationToken)
        {
            return _reader.ReadAsync(cancellationToken);
        }

        /// <inheritdoc/>
        protected override void OnTruncated()
        {
            Cancel();
        }

        /// <inheritdoc/>
        protected override void DisposeResources()
        {
            DisposeQuietly(_reader);
            DisposeQuietly(_command);
            DisposeQuietly(_connection);
        }

        private static void DisposeQuietly(IDisposable disposable)
        {
            if (disposable == null) return;
            try
            {
                disposable.Dispose();
            }
            catch (Exception)
            {
                // 主动截断后驱动可能把取消当作语句失败，清理阶段吞掉异常避免覆盖成功结果。
            }
        }

        private static IReadOnlyList<ResultColumn> ReadResultColumns(DbDataReader reader, ILogger logger)
        {
            DataTable schema = null;
            try
            {
                schema = reader.GetSchemaTable();
            }
            catch (Exception exception)
            {
                logger?.Write(
                    LogSeverity.Warning,
                    "查询结果列来源元数据读取失败，列注释将不可用。",
                    exception: exception);
            }

            List<ResultColumn> columns = new List<ResultColumn>(reader.FieldCount);
            for (int index = 0; index < reader.FieldCount; index++)
            {
                DataRow row = schema != null && schema.Rows.Count > index ? schema.Rows[index] : null;
                columns.Add(new ResultColumn(
                    reader.GetName(index),
                    reader.GetFieldType(index),
                    sourceCatalog: SchemaText(row, "BaseCatalogName"),
                    sourceSchema: SchemaText(row, "BaseSchemaName"),
                    sourceTable: SchemaText(row, "BaseTableName"),
                    sourceColumn: SchemaText(row, "BaseColumnName")));
            }

            return columns.AsReadOnly();
        }

        private static string SchemaText(DataRow row, string columnName)
        {
            if (row == null || !row.Table.Columns.Contains(columnName) || row.IsNull(columnName)) return string.Empty;
            return Convert.ToString(row[columnName]) ?? string.Empty;
        }
    }
}
