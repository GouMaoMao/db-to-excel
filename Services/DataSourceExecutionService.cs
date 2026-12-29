using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Providers;

namespace DB2Sheet.Services
{
    /// <summary>按连接中的提供程序标识解析数据源，并统一记录查询和连接测试日志。</summary>
    /// <remarks>
    /// 执行前规范化引号、注释外的 Unicode 空格，并仅对预览副本准备服务端上限；原请求及源文档不变。
    /// 查询启动日志写入实际执行的 SQL 正文和查询哈希，供同一次操作的后续汇总对照。
    /// 不写入连接密码、JDBC URL 或完整连接参数。
    /// </remarks>
    public sealed class DataSourceExecutionService : IDataSourceExecutionService
    {
        private readonly IProviderRegistry _providers;
        private readonly ILogger _logger;

        /// <summary>创建数据源执行服务。</summary>
        /// <param name="providers">提供程序注册表。</param>
        /// <param name="logger">结构化日志记录器。</param>
        public DataSourceExecutionService(IProviderRegistry providers, ILogger logger)
        {
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <inheritdoc/>
        public async Task<IDataResultStream> ExecuteAsync(
            DataSourceRequest request,
            string operationId,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string queryText = SqlWhitespaceNormalizer.Normalize(request.QueryText, request.Connection.ProviderId);
            if (!string.Equals(queryText, request.QueryText, StringComparison.Ordinal))
            {
                request = new DataSourceRequest(request.Connection, queryText, request.Purpose,
                    request.RowLimit, request.BlockSize, request.TimeoutSeconds);
            }
            IDataSourceProvider provider = Resolve(request.Connection.ProviderId);
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.Purpose == ExecutionPurpose.Preview && request.RowLimit > 0)
                {
                    // 先校验原执行文本，避免限行改写掩盖被禁止的语句；Provider 仍会校验最终文本。
                    IReadOnlyList<string> errors = provider.ValidateRequest(request);
                    if (errors.Count > 0)
                        throw new InvalidOperationException(string.Join(Environment.NewLine, errors));

                    SqlPreviewLimitResult prepared = SqlPreviewLimit.Prepare(request);
                    if (!string.Equals(prepared.QueryText, request.QueryText, StringComparison.Ordinal))
                    {
                        request = new DataSourceRequest(request.Connection, prepared.QueryText, request.Purpose,
                            request.RowLimit, request.BlockSize, request.TimeoutSeconds);
                    }
                    if (!prepared.Applied)
                    {
                        const string warning = "未应用服务端预览上限，沿用客户端限制，可能较慢。";
                        progress?.Report(new OperationProgress
                        {
                            Stage = OperationStage.Executing,
                            ConnectionName = request.Connection.Name,
                            Message = warning + "原因：" + prepared.Reason,
                            Severity = LogSeverity.Warning,
                            IsIndeterminate = true
                        });
                        _logger.Write(LogSeverity.Warning, warning, operationId,
                            properties: new Dictionary<string, string>
                            {
                                ["provider"] = request.Connection.ProviderId,
                                ["reason"] = prepared.Reason
                            });
                    }
                }
                IDataResultStream stream = await provider.ExecuteAsync(request, progress, cancellationToken).ConfigureAwait(false);
                _logger.Write(LogSeverity.Information, "数据源查询已启动。", operationId, properties: Properties(request, stopwatch.Elapsed));
                return stream;
            }
            catch (Exception exception)
            {
                _logger.Write(LogSeverity.Error, "数据源查询启动失败。", operationId, exception, Properties(request, stopwatch.Elapsed));
                throw;
            }
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ResultColumn>> ResolveResultColumnCommentsAsync(
            ConnectionProfileSnapshot connection,
            IReadOnlyList<ResultColumn> columns,
            string operationId,
            CancellationToken cancellationToken,
            string queryText = null)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            if (columns == null) throw new ArgumentNullException(nameof(columns));
            cancellationToken.ThrowIfCancellationRequested();

            if (string.Equals(connection.ProviderId, JdbcConnectionComposer.ProviderId, StringComparison.OrdinalIgnoreCase)
                && columns.Any(column => column != null && !column.HasSourceColumn && !column.CommentMetadataAvailable))
            {
                string scope = columns.Where(column => column != null).Select(column => column.SourceCatalog).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                    ?? connection.GetValue(JdbcParameterKeys.Catalog);
                columns = SqlResultColumnSource.Resolve(
                    SqlWhitespaceNormalizer.Normalize(queryText, connection.ProviderId), columns, scope);
            }

            List<ResultColumn> sourced = columns
                .Where(column => column != null && column.HasSourceColumn && !column.CommentMetadataAvailable)
                .ToList();
            if (sourced.Count == 0)
            {
                LogResultComments(columns, operationId);
                return columns;
            }

            IDataSourceProvider provider = Resolve(connection.ProviderId);
            IDatabaseMetadataProvider metadataProvider = provider as IDatabaseMetadataProvider;
            if (metadataProvider == null)
            {
                _logger.Write(
                    LogSeverity.Warning,
                    "当前数据源不提供列注释目录，结果列注释将留空。",
                    operationId,
                    properties: new Dictionary<string, string>
                    {
                        ["provider"] = provider.ProviderId,
                        ["columnCount"] = sourced.Count.ToString()
                    });
                return columns;
            }

            Dictionary<ResultColumn, DatabaseColumnMetadata> matched =
                new Dictionary<ResultColumn, DatabaseColumnMetadata>();
            string defaultCatalog = connection.GetValue(DatabaseParameterKeys.Database);
            foreach (IGrouping<string, ResultColumn> catalogGroup in sourced.GroupBy(
                column => string.IsNullOrWhiteSpace(column.SourceCatalog) ? defaultCatalog : column.SourceCatalog,
                StringComparer.Ordinal))
            {
                List<DatabaseObjectMetadata> tables = catalogGroup
                    .GroupBy(column => new { column.SourceSchema, column.SourceTable })
                    .Select(group => new DatabaseObjectMetadata(
                        group.Key.SourceSchema,
                        group.Key.SourceTable,
                        DatabaseObjectKind.Table))
                    .ToList();

                IReadOnlyList<DatabaseColumnMetadata> catalogColumns;
                try
                {
                    catalogColumns = await metadataProvider.GetColumnsAsync(
                        connection,
                        catalogGroup.Key,
                        tables,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    _logger.Write(
                        LogSeverity.Warning,
                        "读取查询结果列注释失败，查询数据仍可用。",
                        operationId,
                        exception,
                        new Dictionary<string, string>
                        {
                            ["provider"] = provider.ProviderId,
                            ["catalog"] = catalogGroup.Key ?? string.Empty,
                            ["tableCount"] = tables.Count.ToString(),
                            ["columnCount"] = catalogGroup.Count().ToString()
                        });
                    continue;
                }

                foreach (ResultColumn resultColumn in catalogGroup)
                {
                    DatabaseColumnMetadata metadata = FindUniqueColumnMetadata(
                        catalogColumns,
                        resultColumn,
                        StringComparison.Ordinal);
                    if (metadata == null)
                    {
                        metadata = FindUniqueColumnMetadata(
                            catalogColumns,
                            resultColumn,
                            StringComparison.OrdinalIgnoreCase);
                    }

                    if (metadata != null) matched[resultColumn] = metadata;
                }
            }

            List<ResultColumn> resolved = new List<ResultColumn>(columns.Count);
            foreach (ResultColumn column in columns)
            {
                if (column == null || !matched.TryGetValue(column, out DatabaseColumnMetadata metadata))
                {
                    resolved.Add(column);
                    continue;
                }

                resolved.Add(new ResultColumn(
                    column.Name,
                    column.GetDataType(),
                    metadata.Comment,
                    column.SourceCatalog,
                    column.SourceSchema,
                    column.SourceTable,
                    column.SourceColumn,
                    metadata.CommentMetadataAvailable));
            }

            LogResultComments(resolved, operationId);
            return resolved.AsReadOnly();
        }

        /// <summary>记录注释链路的计数，不记录 SQL、凭据、字段名或注释正文。</summary>
        private void LogResultComments(IReadOnlyList<ResultColumn> columns, string operationId)
        {
            _logger.Write(LogSeverity.Information, "结果列注释解析完成。", operationId,
                properties: new Dictionary<string, string>
                {
                    ["columnCount"] = columns.Count.ToString(),
                    ["sourceCount"] = columns.Count(c => c != null && c.HasSourceColumn).ToString(),
                    ["availableCount"] = columns.Count(c => c != null && c.CommentMetadataAvailable).ToString(),
                    ["commentCount"] = columns.Count(c => c != null && c.CommentMetadataAvailable && !string.IsNullOrWhiteSpace(c.Comment)).ToString()
                });
        }

        /// <summary>按结果列来源查找唯一目录列，避免驱动名称大小写差异使注释丢失。</summary>
        /// <param name="catalogColumns">所查询来源表的目录列。</param>
        /// <param name="resultColumn">结果列及其来源身份。</param>
        /// <param name="comparison">标识符比较方式。</param>
        /// <returns>唯一匹配项；没有匹配或存在歧义时返回空。</returns>
        private static DatabaseColumnMetadata FindUniqueColumnMetadata(
            IReadOnlyList<DatabaseColumnMetadata> catalogColumns,
            ResultColumn resultColumn,
            StringComparison comparison)
        {
            DatabaseColumnMetadata match = null;
            foreach (DatabaseColumnMetadata metadata in catalogColumns)
            {
                if (!string.Equals(metadata.TableName, resultColumn.SourceTable, comparison)
                    || !string.Equals(metadata.Name, resultColumn.SourceColumn, comparison)
                    || (!string.IsNullOrWhiteSpace(resultColumn.SourceSchema)
                        && !string.Equals(metadata.SchemaName, resultColumn.SourceSchema, comparison)))
                {
                    continue;
                }

                if (match != null) return null;
                match = metadata;
            }

            return match;
        }

        /// <inheritdoc/>
        public async Task<ConnectionTestResult> TestConnectionAsync(
            ConnectionProfileSnapshot profile,
            string operationId,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            IDataSourceProvider provider = Resolve(profile.ProviderId);
            ConnectionTestResult result = await provider.TestConnectionAsync(profile, progress, cancellationToken).ConfigureAwait(false);
            _logger.Write(
                result.Succeeded ? LogSeverity.Information : LogSeverity.Warning,
                result.Succeeded ? "连接测试成功。" : "连接测试失败。",
                operationId,
                properties: new Dictionary<string, string>
                {
                    ["provider"] = provider.ProviderId,
                    ["profile"] = profile.Name,
                    ["elapsedMs"] = ((long)result.Elapsed.TotalMilliseconds).ToString()
                });
            return result;
        }

        private IDataSourceProvider Resolve(string providerId)
        {
            return _providers.GetById(providerId) ??
                throw new InvalidOperationException("未注册的数据源 Provider：" + providerId);
        }

        private static IReadOnlyDictionary<string, string> Properties(DataSourceRequest request, TimeSpan elapsed)
        {
            return new Dictionary<string, string>
            {
                ["provider"] = request.Connection.ProviderId,
                ["profile"] = request.Connection.Name,
                ["purpose"] = request.Purpose.ToString(),
                ["sql"] = request.QueryText ?? string.Empty,
                ["queryHash"] = ComputeStableHash(request.QueryText),
                ["rowLimit"] = request.RowLimit.ToString(),
                ["blockSize"] = request.BlockSize.ToString(),
                ["timeoutSeconds"] = request.TimeoutSeconds.ToString(),
                ["elapsedMs"] = ((long)elapsed.TotalMilliseconds).ToString()
            };
        }

        private static string ComputeStableHash(string value)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char character in value ?? string.Empty)
                {
                    hash ^= character;
                    hash *= 16777619;
                }
                return hash.ToString("X8");
            }
        }
    }
}
