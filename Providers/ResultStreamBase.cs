using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>结果流公共基类，统一行数上限控制、分块裁剪、截断探测与进度上报。</summary>
    /// <remarks>子类负责底层行读取、取消语句及释放自有资源；实例非线程安全。</remarks>
    internal abstract class ResultStreamBase : IDataResultStream
    {
        private readonly int _rowLimit;
        private readonly IProgress<OperationProgress> _progress;
        private readonly CancellationTokenRegistration _cancellationRegistration;
        private bool _disposed;
        private bool _limitChecked;

        /// <summary>初始化共享的结果上限与取消注册。</summary>
        protected ResultStreamBase(int rowLimit, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
        {
            _rowLimit = rowLimit;
            _progress = progress;
            _cancellationRegistration = cancellationToken.Register(Cancel);
        }

        /// <inheritdoc/>
        public IReadOnlyList<ResultColumn> Columns { get; protected set; } = new List<ResultColumn>().AsReadOnly();

        /// <inheritdoc/>
        public long RowsRead { get; protected set; }

        /// <inheritdoc/>
        public bool IsCompleted { get; protected set; }

        /// <inheritdoc/>
        public bool IsTruncated { get; protected set; }

        /// <summary>进度上报使用的可选连接名称。</summary>
        protected virtual string ProgressConnectionName => string.Empty;

        /// <summary>底层数据源在当前读取后是否已确认无更多数据。</summary>
        protected virtual bool IsSourceExhausted => false;

        /// <inheritdoc/>
        public async Task<ResultBlock> ReadBlockAsync(int maximumRows, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (maximumRows <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRows));
            if (IsCompleted) return new ResultBlock(new object[0, Columns.Count], 0, true);

            int remaining = _rowLimit > 0
                ? (int)Math.Min(maximumRows, Math.Max(0L, _rowLimit - RowsRead))
                : maximumRows;
            if (remaining == 0)
            {
                await CheckLimitAsync(cancellationToken).ConfigureAwait(false);
                return new ResultBlock(new object[0, Columns.Count], 0, true);
            }

            object[,] values = new object[remaining, Columns.Count];
            int rowCount = 0;
            while (rowCount < remaining && await ReadNextRowAsync(values, rowCount, cancellationToken).ConfigureAwait(false))
            {
                rowCount++;
                RowsRead++;
            }

            if (rowCount < remaining || IsSourceExhausted)
            {
                IsCompleted = true;
            }
            else if (_rowLimit > 0 && RowsRead >= _rowLimit)
            {
                await CheckLimitAsync(cancellationToken).ConfigureAwait(false);
            }

            object[,] result = rowCount == remaining ? values : CopyRows(values, rowCount, Columns.Count);
            _progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Reading,
                ConnectionName = ProgressConnectionName,
                Message = IsTruncated
                    ? string.Format(
                        "已读取 {0:N0} 行，达到上限 {1:N0} 行，结果已截断。可在设置中修改上限行数。",
                        RowsRead,
                        _rowLimit)
                    : string.Format("正在读取 {0:N0} 行", RowsRead),
                RowsRead = RowsRead,
                IsIndeterminate = true,
                IsTruncated = IsTruncated,
                Severity = IsTruncated ? LogSeverity.Warning : LogSeverity.Information
            });
            return new ResultBlock(result, rowCount, IsCompleted);
        }

        /// <inheritdoc/>
        public abstract void Cancel();

        /// <summary>释放取消注册并调用子类资源释放逻辑。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _cancellationRegistration.Dispose();
            }
            catch (Exception)
            {
                // 清理阶段忽略取消注册释放异常，避免覆盖读取结果。
            }

            DisposeResources();
        }

        /// <summary>读取下一行写入目标数组的指定行；无更多数据时返回 false。</summary>
        protected abstract Task<bool> ReadNextRowAsync(object[,] target, int rowIndex, CancellationToken cancellationToken);

        /// <summary>在达到行数上限后探测是否还存在下一行以判断是否截断。</summary>
        protected abstract Task<bool> ProbeHasMoreRowsAsync(CancellationToken cancellationToken);

        /// <summary>确认结果被截断时由子类执行取消和清理挂起数据。</summary>
        protected abstract void OnTruncated();

        /// <summary>释放子类拥有的底层查询资源。</summary>
        protected abstract void DisposeResources();

        private async Task CheckLimitAsync(CancellationToken cancellationToken)
        {
            if (_limitChecked) return;
            _limitChecked = true;
            if (await ProbeHasMoreRowsAsync(cancellationToken).ConfigureAwait(false))
            {
                IsTruncated = true;
                OnTruncated();
            }

            IsCompleted = true;
        }

        private static object[,] CopyRows(object[,] source, int rows, int columns)
        {
            object[,] target = new object[rows, columns];
            for (int row = 0; row < rows; row++)
            {
                for (int column = 0; column < columns; column++)
                {
                    target[row, column] = source[row, column];
                }
            }

            return target;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(GetType().Name);
        }
    }
}
