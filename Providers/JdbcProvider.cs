using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;

namespace DB2Sheet.Providers
{
    /// <summary>通过用户本机的 Java 和连接方案中的 JDBC 驱动执行只读查询。</summary>
    /// <remarks>
    /// 插件不附带 JDK，也不附带厂商驱动。Java 在「JDBC 环境」中配置；驱动 jar 与驱动类写在连接方案里。
    /// 查询在独立 Java 进程中执行。本提供程序实例可被多个操作复用，进程由 <see cref="JdbcBridgeHost"/> 管理。
    /// </remarks>
    public sealed class JdbcProvider : IDataSourceProvider, IDatabaseMetadataProvider
    {
        private readonly JdbcBridgeHost _host;
        private readonly IJdbcEnvironmentStore _environment;
        private readonly ILogger _logger;
        private readonly ISqlReadOnlyValidator _readOnlyValidator;

        /// <summary>创建 JDBC 提供程序。构造函数对程序集内部可见，因为宿主类型不对外公开。</summary>
        /// <param name="host">转接进程宿主。调用方拥有其生命周期。</param>
        /// <param name="environment">JDBC 环境存储。</param>
        /// <param name="logger">注释缺口写入的文件日志。为空时不记录。字段注释由结果流在读到列信息时记录。</param>
        /// <param name="readOnlyValidator">只读 SQL 校验器；为空时使用默认实现。</param>
        internal JdbcProvider(
            JdbcBridgeHost host,
            IJdbcEnvironmentStore environment,
            ILogger logger = null,
            ISqlReadOnlyValidator readOnlyValidator = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _environment = environment ?? throw new ArgumentNullException(nameof(environment));
            _logger = logger;
            _readOnlyValidator = readOnlyValidator ?? new SqlReadOnlyValidator();
        }

        /// <inheritdoc/>
        public string ProviderId => JdbcConnectionComposer.ProviderId;

        /// <inheritdoc/>
        public string DisplayName => "JDBC";

        /// <inheritdoc/>
        public ProviderCapabilities Capabilities =>
            ProviderCapabilities.Query |
            ProviderCapabilities.Preview |
            ProviderCapabilities.Streaming |
            ProviderCapabilities.Cancellation;

        /// <inheritdoc/>
        public IReadOnlyList<ParameterDefinition> ConnectionParameters => JdbcConnectionComposer.Parameters;

        /// <inheritdoc/>
        public IReadOnlyList<string> ValidateConnection(ConnectionProfileSnapshot profile)
        {
            return JdbcConnectionComposer.Validate(profile);
        }

        /// <inheritdoc/>
        public IReadOnlyList<string> ValidateRequest(DataSourceRequest request)
        {
            List<string> errors = new List<string>();
            if (request == null)
            {
                errors.Add("查询请求不能为空。");
                return errors;
            }

            errors.AddRange(_readOnlyValidator.Validate(request.QueryText, ProviderId));
            return errors;
        }

        /// <summary>校验后委托宿主管理测试进程及取消释放；运行异常原样上抛，仅预期校验返回失败。</summary>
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
            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(profile);
            await _host.RequestAsync(
                CurrentLaunch(),
                CreateRequest("test", target, null, 0),
                cancellationToken,
                progress,
                profile.Name).ConfigureAwait(false);
            progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Completed,
                ConnectionName = profile.Name,
                Message = string.Format("JDBC 连接测试成功，耗时 {0:N1} 秒。", stopwatch.Elapsed.TotalSeconds),
                Percent = 100,
                Elapsed = stopwatch.Elapsed,
                IsIndeterminate = false
            });
            return ConnectionTestResult.Success(stopwatch.Elapsed);
        }

        /// <inheritdoc/>
        public async Task<IDataResultStream> ExecuteAsync(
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

            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(request.Connection);
            return await _host.QueryAsync(
                CurrentLaunch(),
                target,
                request.QueryText,
                request.TimeoutSeconds,
                request.RowLimit,
                request.Connection.Name,
                progress,
                cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(profile);
            JdbcBridgeReply reply = await _host.RequestAsync(
                CurrentLaunch(),
                CreateRequest("catalogs", target, null, 0),
                cancellationToken,
                progress,
                profile.Name).ConfigureAwait(false);
            string active = (reply.ActiveScope ?? string.Empty).Trim();
            return (reply.Names ?? new List<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new DatabaseMetadata(name, string.Equals(name.Trim(), active, StringComparison.OrdinalIgnoreCase)))
                .ToList()
                .AsReadOnly();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<string>> GetSchemasAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(profile);
            JdbcBridgeRequest request = CreateRequest("schemas", target, null, 0);
            request.Catalog = databaseName;
            JdbcBridgeReply reply = await _host.RequestAsync(
                CurrentLaunch(),
                request,
                cancellationToken,
                progress,
                profile.Name).ConfigureAwait(false);
            return (reply.Names ?? new List<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToList()
                .AsReadOnly();
        }

        /// <inheritdoc/>
        public Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return ReadJdbcObjectsAsync(profile, databaseName, null, null, progress, cancellationToken);
        }

        /// <inheritdoc/>
        public Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            return ReadJdbcObjectsAsync(profile, databaseName, schemaName, kind, progress, cancellationToken);
        }

        private async Task<IReadOnlyList<DatabaseObjectMetadata>> ReadJdbcObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            string schemaName,
            DatabaseObjectKind? kindFilter,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(profile);
            JdbcBridgeRequest request = CreateRequest("tables", target, null, 0);
            request.Catalog = databaseName;
            request.Schema = schemaName ?? string.Empty;
            request.Kind = kindFilter == null
                ? string.Empty
                : (kindFilter.Value == DatabaseObjectKind.View ? "view" : "table");
            JdbcBridgeReply reply = await _host.RequestAsync(
                CurrentLaunch(),
                request,
                cancellationToken,
                progress,
                profile.Name).ConfigureAwait(false);
            List<DatabaseObjectMetadata> objects = new List<DatabaseObjectMetadata>();
            foreach (JdbcObjectInfo item in reply.Objects ?? new List<JdbcObjectInfo>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Name)) continue;
                DatabaseObjectKind kind = string.Equals(item.Kind, "view", StringComparison.OrdinalIgnoreCase)
                    ? DatabaseObjectKind.View
                    : DatabaseObjectKind.Table;
                objects.Add(new DatabaseObjectMetadata(item.Schema, item.Name, kind, CommentDiagnostics.Normalize(item.Comment),
                    item.SqlName, item.SqlNameError));
            }

            CommentDiagnostics.Write(
                _logger,
                ProviderId,
                CommentDiagnostics.TableStage,
                reply.CommentNote,
                objects.Count,
                reply.CommentFailed);
            return objects.AsReadOnly();
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            if (tables == null || tables.Count == 0) return new DatabaseColumnMetadata[0];
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0)
            {
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            }

            JdbcConnectionTarget target = JdbcConnectionComposer.Compose(profile);
            JdbcBridgeRequest request = CreateRequest("columns", target, null, 0);
            request.Catalog = databaseName;
            request.Tables = new List<JdbcObjectInfo>();
            for (int i = 0; i < tables.Count; i++)
            {
                DatabaseObjectMetadata table = tables[i];
                if (table == null || string.IsNullOrWhiteSpace(table.Name)) continue;
                request.Tables.Add(new JdbcObjectInfo { Schema = table.SchemaName, Name = table.Name });
            }

            if (request.Tables.Count == 0) return new DatabaseColumnMetadata[0];
            JdbcBridgeReply reply = await _host.RequestAsync(CurrentLaunch(), request, cancellationToken).ConfigureAwait(false);
            if (reply.ColumnFailed || (reply.CommentFailed && (reply.Fields == null || reply.Fields.Count == 0)))
                throw new InvalidOperationException("读取列目录失败：" + reply.CommentNote);
            List<DatabaseColumnMetadata> columns = new List<DatabaseColumnMetadata>();
            foreach (JdbcFieldInfo item in reply.Fields ?? new List<JdbcFieldInfo>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Table) || string.IsNullOrWhiteSpace(item.Name)) continue;
                columns.Add(new DatabaseColumnMetadata(
                    item.Schema,
                    item.Table,
                    item.Name,
                    CommentDiagnostics.Normalize(item.Comment),
                    item.DataType,
                    commentMetadataAvailable: !reply.CommentFailed));
            }

            CommentDiagnostics.Write(
                _logger,
                ProviderId,
                CommentDiagnostics.ColumnStage,
                reply.CommentNote,
                columns.Count,
                reply.CommentFailed);
            return columns.AsReadOnly();
        }

        /// <inheritdoc/>
        public async Task<DatabaseTableStructure> GetTableStructureAsync(
            ConnectionProfileSnapshot profile, string databaseName, DatabaseObjectMetadata databaseObject, CancellationToken cancellationToken)
        {
            if (databaseObject == null) throw new ArgumentNullException(nameof(databaseObject));
            IReadOnlyList<string> errors = ValidateConnection(profile);
            if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
            JdbcBridgeRequest request = CreateRequest("structure", JdbcConnectionComposer.Compose(profile), null, 0);
            request.Catalog = databaseName;
            request.Tables = new List<JdbcObjectInfo>
            {
                new JdbcObjectInfo { Schema = databaseObject.SchemaName, Name = databaseObject.Name,
                    Kind = databaseObject.Kind == DatabaseObjectKind.View ? "view" : "table" }
            };
            JdbcBridgeReply reply = await _host.RequestAsync(CurrentLaunch(), request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (reply.ColumnFailed)
                throw new InvalidOperationException("读取列目录失败：" + reply.CommentNote);
            List<DatabaseColumnMetadata> columns = (reply.Fields ?? new List<JdbcFieldInfo>()).Select(c =>
                new DatabaseColumnMetadata(
                    c.Schema,
                    c.Table,
                    c.Name,
                    CommentDiagnostics.Normalize(c.Comment),
                    c.DataType,
                    c.IsNullable,
                    c.IsPrimaryKey,
                    c.IsForeignKey,
                    c.DefaultValueKnown,
                    c.DefaultExpression,
                    !reply.CommentFailed)).ToList();
            List<Exception> warnings = (reply.Warnings ?? new List<string>())
                .Select(message => (Exception)new InvalidOperationException(message)).ToList();
            if (reply.CommentFailed)
                warnings.Add(new InvalidOperationException("读取列注释失败：" + reply.CommentNote));
            return new DatabaseTableStructure(columns.AsReadOnly(), warnings.AsReadOnly());
        }

        /// <inheritdoc/>
        public ConnectionProfileSnapshot CreateDatabaseSnapshot(ConnectionProfileSnapshot profile, string databaseName)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(databaseName)) throw new ArgumentException("数据库名称不能为空。", nameof(databaseName));
            Dictionary<string, string> parameters = profile.Parameters.ToDictionary(
                item => item.Key,
                item => item.Value,
                StringComparer.OrdinalIgnoreCase);
            parameters[JdbcParameterKeys.Catalog] = databaseName;
            return new ConnectionProfileSnapshot(profile.Id, profile.Name, profile.ProviderId, parameters);
        }

        private JdbcBridgeLaunch CurrentLaunch()
        {
            return new JdbcBridgeLaunch(_environment.LoadJavaPath());
        }

        private static JdbcBridgeRequest CreateRequest(string operation, JdbcConnectionTarget target, string sql, int timeoutSeconds)
        {
            return new JdbcBridgeRequest
            {
                Op = operation,
                Url = target.Url,
                User = target.UserName,
                Password = target.Password,
                Driver = target.DriverClass,
                Jars = target.DriverJars.ToList(),
                Sql = sql ?? string.Empty,
                Catalog = target.Catalog,
                TimeoutSeconds = timeoutSeconds
            };
        }
    }
}
