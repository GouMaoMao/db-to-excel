using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>从 JDBC 转接进程按块读取查询结果，并在达到行数上限后取消语句。</summary>
    /// <remarks>本对象拥有对应查询请求；释放时通知 Java 关闭查询，行数上限在读取端执行，不改写 SQL。</remarks>
    internal sealed class JdbcResultStream : ResultStreamBase
    {
        private readonly JdbcBridgeHost _host;
        private readonly string _queryId;
        private readonly string _connectionName;
        private readonly Queue<object[]> _pending = new Queue<object[]>();
        private readonly List<string> _columnTypes = new List<string>();
        private readonly JdbcBridgeHost.JdbcReplyQueue _queue;
        private bool _remoteEnded;
        private bool _attached;
        private bool _cancelRequested;

        /// <summary>创建结果流；列信息需在 <see cref="InitializeAsync"/> 完成后读取。</summary>
        public JdbcResultStream(
            JdbcBridgeHost host,
            string queryId,
            JdbcBridgeHost.JdbcReplyQueue queue,
            int rowLimit,
            string connectionName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
            : base(rowLimit, progress, cancellationToken)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _queryId = queryId ?? string.Empty;
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            _connectionName = connectionName ?? string.Empty;
        }

        /// <inheritdoc/>
        protected override string ProgressConnectionName => _connectionName;

        /// <inheritdoc/>
        protected override bool IsSourceExhausted => _remoteEnded && _pending.Count == 0;

        /// <summary>标记查询已计入活动数，释放时宿主才会减少计数。</summary>
        public void Attach()
        {
            _attached = true;
        }

        /// <summary>读取列信息；必须在将结果流交付调用方前完成。</summary>
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                JdbcBridgeReply reply = await _queue.DequeueAsync(cancellationToken).ConfigureAwait(false);
                if (string.Equals(reply.Type, "columns", StringComparison.Ordinal))
                {
                    List<ResultColumn> columns = new List<ResultColumn>();
                    foreach (JdbcColumnInfo column in reply.Columns ?? new List<JdbcColumnInfo>())
                    {
                        string name = string.IsNullOrWhiteSpace(column.Name) ? "column" + (columns.Count + 1) : column.Name;
                        string type = string.IsNullOrWhiteSpace(column.Type) ? "string" : column.Type;
                        _columnTypes.Add(type);
                        columns.Add(new ResultColumn(
                            name,
                            JdbcProtocol.ToClrType(type),
                            sourceCatalog: string.IsNullOrWhiteSpace(column.Table) && string.IsNullOrWhiteSpace(column.Catalog)
                                ? reply.ActiveScope : column.Catalog,
                            sourceSchema: column.Schema,
                            sourceTable: column.Table,
                            sourceColumn: column.SourceColumn));
                    }

                    Columns = columns.AsReadOnly();
                    return;
                }

                if (string.Equals(reply.Type, "end", StringComparison.Ordinal))
                {
                    Columns = new List<ResultColumn>().AsReadOnly();
                    _remoteEnded = true;
                    IsCompleted = true;
                    return;
                }

                if (string.Equals(reply.Type, "error", StringComparison.Ordinal))
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(reply.Message) ? "JDBC 查询失败。" : reply.Message);
            }
        }

        /// <inheritdoc/>
        public override void Cancel()
        {
            _cancelRequested = true;
            _host.CancelQuery(_queryId);
        }

        /// <inheritdoc/>
        protected override async Task<bool> ReadNextRowAsync(object[,] target, int rowIndex, CancellationToken cancellationToken)
        {
            if (!await TryTakeRowAsync(cancellationToken).ConfigureAwait(false))
                return false;
            object[] row = _pending.Dequeue();
            for (int column = 0; column < Columns.Count; column++)
                target[rowIndex, column] = column < row.Length ? row[column] : null;
            return true;
        }

        /// <inheritdoc/>
        protected override Task<bool> ProbeHasMoreRowsAsync(CancellationToken cancellationToken)
        {
            return TryTakeRowAsync(cancellationToken);
        }

        /// <inheritdoc/>
        protected override void OnTruncated()
        {
            Cancel();
            _pending.Clear();
            _remoteEnded = true;
        }

        /// <inheritdoc/>
        protected override void DisposeResources()
        {
            if (!_remoteEnded) Cancel();
            if (_attached)
            {
                _attached = false;
                _host.FinishQuery(_queryId);
            }
        }

        private async Task<bool> TryTakeRowAsync(CancellationToken cancellationToken)
        {
            if (_pending.Count > 0) return true;
            if (_remoteEnded) return false;
            while (_pending.Count == 0 && !_remoteEnded)
            {
                JdbcBridgeReply reply = await _queue.DequeueAsync(cancellationToken).ConfigureAwait(false);
                if (string.Equals(reply.Type, "rows", StringComparison.Ordinal))
                {
                    foreach (object[] row in reply.Rows ?? new List<object[]>())
                    {
                        object[] converted = new object[Columns.Count];
                        for (int index = 0; index < Columns.Count; index++)
                        {
                            object raw = row != null && index < row.Length ? row[index] : null;
                            converted[index] = JdbcProtocol.ConvertCell(raw, index < _columnTypes.Count ? _columnTypes[index] : "string");
                        }

                        _pending.Enqueue(converted);
                    }
                }
                else if (string.Equals(reply.Type, "end", StringComparison.Ordinal))
                {
                    _remoteEnded = true;
                }
                else if (string.Equals(reply.Type, "error", StringComparison.Ordinal))
                {
                    if (_cancelRequested) _remoteEnded = true;
                    else throw new InvalidOperationException(string.IsNullOrWhiteSpace(reply.Message) ? "JDBC 查询失败。" : reply.Message);
                }
            }

            return _pending.Count > 0;
        }
    }
}
