using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;

namespace DB2Sheet.Providers
{
    /// <summary>
    /// 为关系型数据库提供程序实现公共校验、连接测试和流式查询流程。
    /// </summary>
    /// <remarks>
    /// 派生类只需定义连接参数、创建连接，并按需配置数据库级只读会话。
    /// 查询成功后，连接和命令的所有权会转交给返回的 <see cref="IDataResultStream"/>。
    /// </remarks>
    public abstract class DatabaseProviderBase : IDataSourceProvider, IDatabaseMetadataProvider
    {
        private readonly ILogger _logger;
        private readonly ISqlReadOnlyValidator _readOnlyValidator;

        /// <summary>初始化数据库提供程序并注入日志和只读 SQL 校验器。</summary>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。</param>
        /// <param name="readOnlyValidator">校验器；为空时创建默认实现。</param>
        protected DatabaseProviderBase(ILogger logger = null, ISqlReadOnlyValidator readOnlyValidator = null)
        {
            _logger = logger;
            _readOnlyValidator = readOnlyValidator ?? new SqlReadOnlyValidator();
        }

        /// <inheritdoc/>
        public abstract string ProviderId { get; }
        /// <inheritdoc/>
        public abstract string DisplayName { get; }
        /// <inheritdoc/>
        public virtual ProviderCapabilities Capabilities =>
            ProviderCapabilities.Query |
            ProviderCapabilities.Preview |
            ProviderCapabilities.Streaming |
            ProviderCapabilities.Cancellation;
        /// <inheritdoc/>
        public abstract IReadOnlyList<ParameterDefinition> ConnectionParameters { get; }

        /// <inheritdoc/>
        public virtual IReadOnlyList<string> ValidateConnection(ConnectionProfileSnapshot profile)
        {
            List<string> errors = new List<string>();
            if (profile == null)
            {
                errors.Add("连接方案不能为空。");
                return errors;
            }

            if (!string.Equals(profile.ProviderId, ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("连接方案与数据源类型不匹配。");
            }

            foreach (ParameterDefinition definition in ConnectionParameters.Where(item => item.IsRequired))
            {
                if (string.IsNullOrWhiteSpace(profile.GetValue(definition.Key)))
                {
                    errors.Add(definition.DisplayName + "不能为空。");
                }
            }

            return errors;
        }

        /// <inheritdoc/>
        public virtual IReadOnlyList<string> ValidateRequest(DataSourceRequest request)
        {
            List<string> errors = new List<string>();
            if (request == null) errors.Add("查询请求不能为空。");
            else
            {
                errors.AddRange(_readOnlyValidator.Validate(request.QueryText, ProviderId));
            }
            return errors;
        }

        /// <summary>校验后打开并释放测试连接；预期校验返回失败，运行异常和取消原样交给调用边界。</summary>
        public async Task<ConnectionTestResult> TestConnectionAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                return ConnectionTestResult.Failure(string.Join(Environment.NewLine, errors), TimeSpan.Zero);
            }

            Stopwatch stopwatch = Stopwatch.StartNew();
            await OpenAndReadAsync<bool>(profile, progress, cancellationToken, null, null).ConfigureAwait(false);

            progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Completed,
                ConnectionName = profile.Name,
                Message = string.Format("连接测试成功，耗时 {0:N1} 秒。", stopwatch.Elapsed.TotalSeconds),
                Percent = 100,
                Elapsed = stopwatch.Elapsed,
                IsIndeterminate = false
            });

            return ConnectionTestResult.Success(stopwatch.Elapsed);
        }

        /// <inheritdoc/>
        public abstract DbConnection CreateConnection(ConnectionProfileSnapshot profile);

        /// <inheritdoc/>
        public abstract Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <inheritdoc/>
        public abstract Task<IReadOnlyList<string>> GetSchemasAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <inheritdoc/>
        public abstract Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <inheritdoc/>
        public virtual async Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<DatabaseObjectMetadata> all = await GetDatabaseObjectsAsync(
                profile, databaseName, progress, cancellationToken).ConfigureAwait(false);
            List<DatabaseObjectMetadata> filtered = new List<DatabaseObjectMetadata>();
            foreach (DatabaseObjectMetadata item in all)
            {
                if (item == null || item.Kind != kind) continue;
                if (!MatchesSchema(item.SchemaName, schemaName)) continue;
                filtered.Add(item);
            }

            return filtered.AsReadOnly();
        }

        /// <summary>判断对象实际架构是否与请求的架构筛选匹配。</summary>
        /// <param name="actualSchema">对象返回的架构名，可能为空。</param>
        /// <param name="requestedSchema">树节点请求的架构名，可能为空或为 default。</param>
        /// <returns>匹配时返回 true。</returns>
        protected static bool MatchesSchema(string actualSchema, string requestedSchema)
        {
            string actual = (actualSchema ?? string.Empty).Trim();
            string requested = (requestedSchema ?? string.Empty).Trim();
            if (requested.Length == 0 || string.Equals(requested, "default", StringComparison.OrdinalIgnoreCase))
            {
                return actual.Length == 0 || string.Equals(actual, "default", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(actual, requested, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>读取数据库列表前的进度说明。</summary>
        protected const string DatabaseCatalogProgressMessage = "正在读取数据库目录…";

        /// <summary>读取架构列表前的进度说明。</summary>
        protected const string SchemaCatalogProgressMessage = "正在读取架构目录…";

        /// <summary>读取表和视图前的进度说明。备注多时这一步会比较久。</summary>
        protected const string ObjectCatalogProgressMessage = "正在读取表和视图，包含注释。备注很多时这一步会比较久…";

        /// <summary>打开一次连接，然后可选地在这次连接上读取。读完即关。</summary>
        /// <typeparam name="T">读取结果。只打开时为 <see langword="default"/>。</typeparam>
        /// <param name="profile">连接快照。</param>
        /// <param name="progress">进度。为空时不报告。</param>
        /// <param name="cancellationToken">取消打开和读取。</param>
        /// <param name="readingMessage">开始读取前的说明。为空表示这次没有目录查询。</param>
        /// <param name="read">读取委托。为空表示只打开再关闭，供测试连接使用。</param>
        /// <returns>读取结果。</returns>
        /// <remarks>打开前报告「正在打开数据库连接」。校验失败直接抛出，不先报告打开。不写地址、密码或 SQL。连接由本方法释放；失败或取消时释放异常不得覆盖原异常。</remarks>
        /// <exception cref="InvalidOperationException">连接方案未通过校验。</exception>
        protected Task<T> OpenAndReadAsync<T>(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            string readingMessage,
            Func<DbConnection, CancellationToken, Task<T>> read)
        {
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            return Task.Run(async () =>
            {
                ReportCatalog(progress, profile.Name, OperationStage.Connecting, "正在打开数据库连接…");
                DbConnection connection = CreateConnection(profile);
                T result;
                try
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    if (read != null && !string.IsNullOrEmpty(readingMessage))
                    {
                        ReportCatalog(progress, profile.Name, OperationStage.Reading, readingMessage);
                    }

                    result = read == null ? default(T) : await read(connection, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    try { connection?.Dispose(); }
                    catch (Exception) { /* 失败或取消时仅清理自有连接，保留打开或读取的原始异常。 */ }
                    throw;
                }

                connection?.Dispose();
                return result;
            }, cancellationToken);
        }

        /// <summary>先读带注释的表和视图。这次查询失败时报告并改读名称。</summary>
        /// <param name="progress">进度。为空时只记文件日志。</param>
        /// <param name="connectionName">进度里显示的连接名称。</param>
        /// <param name="read">按是否包含注释读取。连接由调用方打开并在整个回退期间保持。</param>
        /// <param name="cancellationToken">取消令牌。取消时原样抛出，不改读无注释列表。</param>
        /// <returns>表和视图。无注释回退成功时注释为空字符串。</returns>
        /// <remarks>SQLite 没有注释列，不要走这里。回退只发生在带注释的那一次查询抛错时。</remarks>
        protected async Task<IReadOnlyList<DatabaseObjectMetadata>> ReadObjectsWithCommentFallbackAsync(
            IProgress<OperationProgress> progress,
            string connectionName,
            Func<bool, CancellationToken, Task<List<DatabaseObjectMetadata>>> read,
            CancellationToken cancellationToken)
        {
            if (read == null) throw new ArgumentNullException(nameof(read));
            try
            {
                List<DatabaseObjectMetadata> objects = await read(true, cancellationToken).ConfigureAwait(false);
                LogIfTableCommentsEmpty(objects);
                return objects.AsReadOnly();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                LogComment(CommentDiagnostics.TableStage, exception.Message, 0, true, exception);
                ReportCatalog(progress, connectionName, OperationStage.Reading, "注释查询失败，改为只读取名称。");
                List<DatabaseObjectMetadata> objects = await read(false, cancellationToken).ConfigureAwait(false);
                return objects.AsReadOnly();
            }
        }

        /// <summary>报告目录打开的一个阶段。不写地址、密码或 SQL。</summary>
        /// <param name="progress">进度。为空时不报告。</param>
        /// <param name="connectionName">连接名称。</param>
        /// <param name="stage">连接或读取。</param>
        /// <param name="message">给用户看的当前步骤。</param>
        private static void ReportCatalog(
            IProgress<OperationProgress> progress,
            string connectionName,
            OperationStage stage,
            string message)
        {
            progress?.Report(new OperationProgress
            {
                Stage = stage,
                ConnectionName = connectionName,
                Message = message,
                IsIndeterminate = true
            });
        }

        /// <inheritdoc/>
        public abstract Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            CancellationToken cancellationToken);

        /// <inheritdoc/>
        public Task<DatabaseTableStructure> GetTableStructureAsync(
            ConnectionProfileSnapshot profile, string databaseName, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            if (databaseObject == null) throw new ArgumentNullException(nameof(databaseObject));
            return Task.Run(async () =>
            {
                using (DbConnection connection = CreateConnection(CreateDatabaseSnapshot(profile, databaseName)))
                {
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<DatabaseColumnMetadata> columns = await ReadStructureColumnsAsync(connection, databaseObject, cancellationToken).ConfigureAwait(false);
                    return await DatabaseStructureReader.ReadAsync(connection, ProviderId, databaseObject, columns, cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken);
        }

        /// <summary>在结构查看已打开的连接上复用基础列读取；连接由结构调用释放。</summary>
        protected abstract Task<IReadOnlyList<DatabaseColumnMetadata>> ReadStructureColumnsAsync(
            DbConnection connection, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken);

        /// <inheritdoc/>
        public virtual ConnectionProfileSnapshot CreateDatabaseSnapshot(
            ConnectionProfileSnapshot profile,
            string databaseName)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));

            Dictionary<string, string> parameters = profile.Parameters.ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
            parameters[DatabaseParameterKeys.Database] = databaseName;
            return new ConnectionProfileSnapshot(profile.Id, profile.Name, profile.ProviderId, parameters);
        }

        /// <inheritdoc/>
        public virtual DbCommand CreateCommand(DbConnection connection, string queryText, int timeoutSeconds)
        {
            DbCommand command = connection.CreateCommand();
            command.CommandText = queryText;
            command.CommandTimeout = timeoutSeconds;
            return command;
        }

        /// <inheritdoc/>
        public virtual Task ConfigureReadOnlySessionAsync(DbConnection connection, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        /// <summary>拆分需在主查询前独立执行的会话前置语句；默认不拆分，原样作为单条查询执行。</summary>
        /// <param name="queryText">已通过校验的完整 SQL 文本。</param>
        /// <param name="leadingStatements">按执行顺序返回的前置非查询语句；无前置语句时为 <see langword="null"/>。</param>
        /// <returns>最终用于读取结果集的主查询语句。</returns>
        protected virtual string SplitLeadingSessionStatements(string queryText, out IReadOnlyList<string> leadingStatements)
        {
            leadingStatements = null;
            return queryText;
        }

        /// <summary>在预览查询前设置会话级行数上限。默认不限制；连接在查询结束后释放。</summary>
        /// <param name="connection">已打开的连接。</param>
        /// <param name="rowLimit">服务端最多返回的行数，含用于判断截断的额外一行。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表示命令完成的任务。</returns>
        protected virtual Task ApplyPreviewRowLimitAsync(
            DbConnection connection,
            int rowLimit,
            CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        /// <summary>在已打开连接上执行一条会话级非查询命令。</summary>
        /// <param name="connection">已打开的连接。</param>
        /// <param name="commandText">会话配置命令。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>表示命令完成的任务。</returns>
        protected static async Task ExecuteSessionCommandAsync(
            DbConnection connection,
            string commandText,
            CancellationToken cancellationToken)
        {
            using (DbCommand command = connection.CreateCommand())
            {
                command.CommandText = commandText;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public virtual Task<IDataResultStream> ExecuteAsync(
            DataSourceRequest request,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<string> errors = ValidateRequest(request);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            errors = ValidateConnection(request.Connection);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            return Task.Run<IDataResultStream>(async () =>
            {
                DbConnection connection = null;
                DbCommand command = null;
                DbDataReader reader = null;
                try
                {
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Connecting,
                        ConnectionName = request.Connection.Name,
                        Message = "正在连接数据源…",
                        IsIndeterminate = true
                    });
                    connection = CreateConnection(request.Connection);
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Connecting,
                        ConnectionName = request.Connection.Name,
                        Message = "数据源连接已建立，正在配置只读会话…",
                        IsIndeterminate = true
                    });
                    await ConfigureReadOnlySessionAsync(connection, cancellationToken).ConfigureAwait(false);
                    IReadOnlyList<string> leadingStatements;
                    string executionSql = SplitLeadingSessionStatements(request.QueryText, out leadingStatements);
                    if (leadingStatements != null && leadingStatements.Count > 0)
                    {
                        progress?.Report(new OperationProgress
                        {
                            Stage = OperationStage.Connecting,
                            ConnectionName = request.Connection.Name,
                            Message = "正在应用前置会话配置…",
                            IsIndeterminate = true
                        });
                        foreach (string statement in leadingStatements)
                        {
                            using (DbCommand sessionCommand = CreateCommand(connection, statement, request.TimeoutSeconds))
                            using (cancellationToken.Register(() => CancelQuietly(sessionCommand)))
                            {
                                await sessionCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    if (request.Purpose == ExecutionPurpose.Preview && request.RowLimit > 0)
                    {
                        int serverLimit = request.RowLimit < int.MaxValue ? request.RowLimit + 1 : int.MaxValue;
                        await ApplyPreviewRowLimitAsync(connection, serverLimit, cancellationToken).ConfigureAwait(false);
                    }

                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Executing,
                        ConnectionName = request.Connection.Name,
                        Message = "正在执行只读查询…",
                        IsIndeterminate = true
                    });
                    command = CreateCommand(connection, executionSql, request.TimeoutSeconds);
                    using (cancellationToken.Register(() => CancelQuietly(command)))
                    {
                        reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    IReadOnlyList<ResultColumn> columns = await ReadResultColumnsAsync(
                        request, reader, cancellationToken).ConfigureAwait(false);
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Reading,
                        ConnectionName = request.Connection.Name,
                        Message = string.Format("查询已返回，检测到 {0:N0} 个字段，开始读取结果…", reader.FieldCount),
                        IsIndeterminate = true
                    });
                    return new DatabaseResultStream(
                        connection,
                        command,
                        reader,
                        columns,
                        request.RowLimit,
                        progress,
                        cancellationToken,
                        _logger);
                }
                catch
                {
                    if (reader != null)
                    {
                        try
                        {
                            reader.Dispose();
                        }
                        catch (Exception)
                        {
                            // 失败路径上读取器可能已随命令关闭。
                        }
                    }

                    command?.Dispose();
                    connection?.Dispose();
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    throw;
                }
            }, cancellationToken);
        }

        /// <summary>尝试取消正在执行的数据库命令；取消阶段异常不覆盖主流程状态。</summary>
        private static void CancelQuietly(DbCommand command)
        {
            if (command == null) return;
            try
            {
                command.Cancel();
            }
            catch (Exception)
            {
                // 命令可能已完成或连接已关闭，取消清理路径不向外抛错。
            }
        }

        /// <summary>在结果流接管读取器之前获取列定义；默认由结果流读取标准 schema。</summary>
        /// <remarks>派生类可读取驱动特有的稳定来源标识。调用方仍拥有读取器，取消须原样传播。</remarks>
        protected virtual Task<IReadOnlyList<ResultColumn>> ReadResultColumnsAsync(
            DataSourceRequest request, DbDataReader reader, CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<ResultColumn>>(null);
        }

        /// <summary>先读带注释的列目录。这次查询失败时记日志，再读不含注释的同一列表。</summary>
        /// <param name="read">按是否包含注释读取。连接由调用方打开并在整个回退期间保持。</param>
        /// <param name="cancellationToken">取消令牌。取消时原样抛出，不改读无注释列表。</param>
        /// <returns>列目录。无注释回退成功时注释为空字符串。</returns>
        /// <remarks>SQLite 没有注释列，不要走这里。回退只发生在带注释的那一次查询抛错时。</remarks>
        protected async Task<IReadOnlyList<DatabaseColumnMetadata>> ReadColumnsWithCommentFallbackAsync(
            Func<bool, CancellationToken, Task<List<DatabaseColumnMetadata>>> read,
            CancellationToken cancellationToken)
        {
            if (read == null) throw new ArgumentNullException(nameof(read));
            try
            {
                List<DatabaseColumnMetadata> columns = await read(true, cancellationToken).ConfigureAwait(false);
                LogIfColumnCommentsEmpty(columns);
                return columns.AsReadOnly();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                LogComment(CommentDiagnostics.ColumnStage, exception.Message, 0, true, exception);
                List<DatabaseColumnMetadata> columns = await read(false, cancellationToken).ConfigureAwait(false);
                return columns.AsReadOnly();
            }
        }

        /// <summary>把表注释整批为空记入日志。列表为空或已有任一注释时不记。</summary>
        /// <param name="objects">刚刚读到的表和视图。</param>
        /// <param name="reason">为空时使用「表注释均为空」。</param>
        protected void LogIfTableCommentsEmpty(IReadOnlyList<DatabaseObjectMetadata> objects, string reason = null)
        {
            if (objects == null || objects.Count == 0) return;
            for (int index = 0; index < objects.Count; index++)
            {
                if (!string.IsNullOrEmpty(objects[index].Comment)) return;
            }

            LogComment(CommentDiagnostics.TableStage, string.IsNullOrWhiteSpace(reason) ? "表注释均为空。" : reason, objects.Count, false);
        }

        /// <summary>把列注释整批为空记入日志。列表为空或已有任一注释时不记。</summary>
        /// <param name="columns">刚刚读到的列。</param>
        /// <param name="reason">为空时使用「列注释均为空」。</param>
        protected void LogIfColumnCommentsEmpty(IReadOnlyList<DatabaseColumnMetadata> columns, string reason = null)
        {
            if (columns == null || columns.Count == 0) return;
            for (int index = 0; index < columns.Count; index++)
            {
                if (!string.IsNullOrEmpty(columns[index].Comment)) return;
            }

            LogComment(CommentDiagnostics.ColumnStage, string.IsNullOrWhiteSpace(reason) ? "列注释均为空。" : reason, columns.Count, false);
        }

        /// <summary>记录表注释没有取到。不改变对象列表。</summary>
        /// <param name="stage">表注释。</param>
        /// <param name="reason">排查用原因。</param>
        /// <param name="count">涉及的对象或列数量。</param>
        /// <param name="failed">目录调用失败时为 true。</param>
        /// <param name="exception">目录异常。仅失败时写入日志。</param>
        protected void LogComment(string stage, string reason, int count, bool failed, Exception exception = null)
        {
            CommentDiagnostics.Write(_logger, ProviderId, stage, reason, count, failed, exception);
        }

        /// <summary>没有要查询的表时返回 true，调用方应直接给出空列目录。</summary>
        protected static bool HasNoTables(IReadOnlyList<DatabaseObjectMetadata> tables)
        {
            return tables == null || tables.Count == 0;
        }

        /// <summary>在已有 WHERE 后追加要查询的表。架构名为空时只比表名。</summary>
        /// <param name="command">CommandText 必须已有 WHERE。</param>
        /// <param name="schemaColumn">架构列。SQLite 等没有架构列时传空。</param>
        /// <param name="tableColumn">表名列。</param>
        /// <param name="tables">要读取的表。为空时不加条件。</param>
        protected static void AppendTableMatch(
            DbCommand command,
            string schemaColumn,
            string tableColumn,
            IReadOnlyList<DatabaseObjectMetadata> tables)
        {
            if (command == null || tables == null || tables.Count == 0) return;
            System.Text.StringBuilder filter = new System.Text.StringBuilder(" AND (");
            for (int i = 0; i < tables.Count; i++)
            {
                if (i > 0) filter.Append(" OR ");
                DatabaseObjectMetadata table = tables[i];
                string tableParam = AddParameter(command, "@ct" + i.ToString(CultureInfo.InvariantCulture),
                    table == null ? string.Empty : table.Name);
                if (string.IsNullOrEmpty(schemaColumn) || table == null || string.IsNullOrEmpty(table.SchemaName))
                {
                    filter.Append("(").Append(tableColumn).Append(" = ").Append(tableParam).Append(")");
                }
                else
                {
                    string schemaParam = AddParameter(command, "@cs" + i.ToString(CultureInfo.InvariantCulture), table.SchemaName);
                    filter.Append("(").Append(schemaColumn).Append(" = ").Append(schemaParam)
                        .Append(" AND ").Append(tableColumn).Append(" = ").Append(tableParam).Append(")");
                }
            }

            filter.Append(")");
            string text = command.CommandText ?? string.Empty;
            int order = text.IndexOf(" ORDER BY", StringComparison.OrdinalIgnoreCase);
            command.CommandText = order >= 0
                ? text.Insert(order, filter.ToString())
                : text + filter.ToString();
        }

        /// <summary>向目录命令绑定字符串参数，并返回该驱动要求的 SQL 占位符。</summary>
        /// <param name="command">目标命令。</param>
        /// <param name="name">参数名，含提供程序要求的前缀。</param>
        /// <param name="value">参数值。</param>
        /// <returns>其他驱动沿用参数名；DuckDB 使用 $ 占位符与不带前缀的绑定名。</returns>
        protected internal static string AddParameter(DbCommand command, string name, string value)
        {
            bool duckDb = command is DuckDB.NET.Data.DuckDBCommand;
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = duckDb ? name.TrimStart('@', '$') : name;
            parameter.Value = value ?? string.Empty;
            command.Parameters.Add(parameter);
            return duckDb ? "$" + parameter.ParameterName : name;
        }

        /// <summary>读取可能为空的字符串列。</summary>
        /// <param name="reader">已定位到当前行的读取器。</param>
        /// <param name="ordinal">列序号。</param>
        /// <returns>列文本；数据库空值返回空字符串。</returns>
        protected static string ReadText(DbDataReader reader, int ordinal)
        {
            return reader.IsDBNull(ordinal) ? string.Empty : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;
        }

        /// <summary>从连接参数读取布尔值，格式无效时使用默认值。</summary>
        protected static bool GetBoolean(ConnectionProfileSnapshot profile, string key, bool defaultValue = false)
        {
            return bool.TryParse(profile.GetValue(key), out bool value) ? value : defaultValue;
        }

        /// <summary>从连接参数读取端口，格式无效时使用默认端口。</summary>
        protected static int GetPort(ConnectionProfileSnapshot profile, int defaultPort)
        {
            return int.TryParse(profile.GetValue(DatabaseParameterKeys.Port), out int value) ? value : defaultPort;
        }
    }
}
