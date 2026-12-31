using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>读取数据源流的所有结果块并组成可供 Excel 写入的内存结果。</summary>
    /// <remarks>
    /// 结果量越大占用内存越多；应通过请求行数上限控制峰值。结果流始终在方法结束时释放。
    /// 读取结束、取消或失败时写入文件汇总。查询启动失败仍由数据源执行服务记录，此处不重复记。
    /// </remarks>
    public sealed class QueryBufferService : IQueryBufferService
    {
        private readonly IDataSourceExecutionService _executionService;
        private readonly ILogger _logger;

        /// <summary>创建查询缓冲服务。</summary>
        /// <param name="executionService">统一数据源执行入口。</param>
        /// <param name="logger">记录读取阶段全部严重程度的文件日志。</param>
        public QueryBufferService(IDataSourceExecutionService executionService, ILogger logger)
        {
            _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <inheritdoc/>
        public async Task<BufferedQueryResult> ExecuteAsync(
            DataSourceRequest request,
            string operationId,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            Stopwatch totalWatch = Stopwatch.StartNew(); // 统计完整查询耗时（含执行、读取与列注释解析）
            List<object[,]> blocks = new List<object[,]>();
            IReadOnlyList<ResultColumn> columns = null;
            long rowCount = 0;
            bool isTruncated = false;
            using (IDataResultStream stream = await _executionService.ExecuteAsync(
                request,
                operationId,
                progress,
                cancellationToken).ConfigureAwait(false))
            {
                Stopwatch readWatch = Stopwatch.StartNew();
                try
                {
                    while (!stream.IsCompleted)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ResultBlock block = await stream.ReadBlockAsync(request.BlockSize, cancellationToken).ConfigureAwait(false);
                        if (block.RowCount > 0) blocks.Add(block.Values);
                    }

                    _logger.Write(
                        LogSeverity.Information,
                        "结果读取完成。",
                        operationId,
                        properties: ReadProperties(request, stream, blocks.Count, readWatch.Elapsed, includeRate: true));
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Reading,
                        ConnectionName = request.Connection.Name,
                        Message = string.Format(
                            "结果读取完成：{0:N0} 行、{1:N0} 列、{2:N0} 个数据块，耗时 {3:N1} 秒{4}",
                            stream.RowsRead,
                            stream.Columns == null ? 0 : stream.Columns.Count,
                            blocks.Count,
                            readWatch.Elapsed.TotalSeconds,
                            stream.IsTruncated ? "，结果已截断。" : "。"),
                        RowsRead = stream.RowsRead,
                        IsTruncated = stream.IsTruncated,
                        Severity = stream.IsTruncated ? LogSeverity.Warning : LogSeverity.Information,
                        Elapsed = readWatch.Elapsed,
                        IsIndeterminate = true
                    });
                    columns = stream.Columns;
                    rowCount = stream.RowsRead;
                    isTruncated = stream.IsTruncated;
                }
                catch (OperationCanceledException)
                {
                    _logger.Write(
                        LogSeverity.Information,
                        "结果读取已取消。",
                        operationId,
                        properties: ReadOutcome(stream.RowsRead, blocks.Count, readWatch.Elapsed, includeBlockCount: false));
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.Write(
                        LogSeverity.Error,
                        "结果读取失败。",
                        operationId,
                        exception,
                        ReadOutcome(stream.RowsRead, blocks.Count, readWatch.Elapsed, includeBlockCount: true));
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Failed,
                        ConnectionName = request.Connection.Name,
                        Message = string.Format(
                            "结果读取失败：已读取 {0:N0} 行，耗时 {1:N1} 秒。{2}",
                            stream.RowsRead,
                            readWatch.Elapsed.TotalSeconds,
                            exception.Message),
                        RowsRead = stream.RowsRead,
                        Severity = LogSeverity.Error,
                        Elapsed = readWatch.Elapsed,
                        IsIndeterminate = true
                    });
                    throw;
                }
            }

            columns = await _executionService.ResolveResultColumnCommentsAsync(
                request.Connection,
                columns,
                operationId,
                cancellationToken, request.QueryText).ConfigureAwait(false);
            return new BufferedQueryResult(columns, blocks.AsReadOnly(), rowCount, isTruncated, totalWatch.Elapsed);
        }

        /// <summary>组装读取完成日志的属性。耗时不大于 0 时不写行每秒。</summary>
        private static Dictionary<string, string> ReadProperties(
            DataSourceRequest request,
            IDataResultStream stream,
            int blockCount,
            TimeSpan elapsed,
            bool includeRate)
        {
            Dictionary<string, string> properties = ReadOutcome(stream.RowsRead, blockCount, elapsed, includeBlockCount: true);
            properties["columnCount"] = (stream.Columns == null ? 0 : stream.Columns.Count).ToString();
            properties["blockSize"] = request.BlockSize.ToString();
            properties["rowLimit"] = request.RowLimit.ToString();
            properties["truncated"] = stream.IsTruncated ? "true" : "false";
            if (includeRate) AddRowsPerSecond(properties, stream.RowsRead, elapsed);
            return properties;
        }

        /// <summary>组装读取取消或失败时已经知道的行数和耗时。</summary>
        private static Dictionary<string, string> ReadOutcome(long rowsRead, int blockCount, TimeSpan elapsed, bool includeBlockCount)
        {
            Dictionary<string, string> properties = new Dictionary<string, string>
            {
                ["rowsRead"] = rowsRead.ToString(),
                ["elapsedMs"] = ((long)elapsed.TotalMilliseconds).ToString()
            };
            if (includeBlockCount) properties["blockCount"] = blockCount.ToString();
            return properties;
        }

        /// <summary>在耗时大于 0 时写入每秒行数。</summary>
        private static void AddRowsPerSecond(Dictionary<string, string> properties, long rows, TimeSpan elapsed)
        {
            long elapsedMs = (long)elapsed.TotalMilliseconds;
            if (elapsedMs <= 0) return;
            properties["rowsPerSecond"] = (rows * 1000L / elapsedMs).ToString();
        }
    }
}
