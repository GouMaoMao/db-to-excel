using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;
using DB2Sheet.Providers;

namespace DB2Sheet.Storage
{
    /// <summary>维护数据库连接树的库与架构持久化缓存，以及表和视图的进程内内存缓存。</summary>
    /// <remarks>
    /// 库列表和架构列表按连接非凭据参数指纹持久化到 <c>database-tree-cache.json</c>，跨宿主重启复用；
    /// 表和视图对象仅缓存在当前进程内存中，不落盘，避免持久化过期且庞大的表清单。
    /// 指纹计算严禁包含密码、密钥或令牌；磁盘读写失败只记录警告并退化为内存缓存或未命中，不中断树操作。
    /// 所有公开方法通过内部锁保证线程安全，可在 UI 或后台线程调用。
    /// </remarks>
    public sealed class DatabaseTreeCatalogCache
    {
        private const int CurrentVersion = 1;
        private readonly string _filePath;
        private readonly ILogger _logger;
        private readonly object _gate = new object();
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly Dictionary<string, CachedConnectionRecord> _connections =
            new Dictionary<string, CachedConnectionRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ObjectGroupCacheKey, IReadOnlyList<DatabaseObjectMetadata>> _objects =
            new Dictionary<ObjectGroupCacheKey, IReadOnlyList<DatabaseObjectMetadata>>();
        private bool _loaded;

        /// <summary>创建使用应用默认缓存文件路径的目录缓存。</summary>
        /// <param name="paths">用户数据路径集合。</param>
        /// <param name="logger">可选诊断日志。</param>
        public DatabaseTreeCatalogCache(ApplicationPaths paths, ILogger logger = null)
            : this((paths ?? throw new ArgumentNullException(nameof(paths))).DatabaseTreeCacheFile, logger)
        {
        }

        /// <summary>创建指定缓存文件路径的目录缓存；路径为空时仅使用进程内内存缓存。</summary>
        /// <param name="filePath">持久化 JSON 文件路径；为空或空白表示不读写磁盘。</param>
        /// <param name="logger">可选诊断日志。</param>
        public DatabaseTreeCatalogCache(string filePath, ILogger logger = null)
        {
            _filePath = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
            _logger = logger;
        }

        /// <summary>尝试从缓存读取连接的数据库列表；连接配置指纹变化时视为未命中并清理旧缓存。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databases">命中时返回只读数据库列表。</param>
        /// <returns>命中且指纹一致时返回 true。</returns>
        public bool TryGetDatabases(ConnectionProfileSnapshot connection, out IReadOnlyList<DatabaseMetadata> databases)
        {
            databases = null;
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id)) return false;
            string fingerprint = ComputeFingerprint(connection);
            lock (_gate)
            {
                EnsureLoadedLocked();
                CachedConnectionRecord record = GetMatchingRecordLocked(connection.Id, fingerprint);
                if (record == null || record.Databases == null) return false;
                databases = record.Databases
                    .Where(item => item != null && !string.IsNullOrWhiteSpace(item.Name))
                    .Select(item => new DatabaseMetadata(item.Name, item.IsConnectionDefault))
                    .ToList()
                    .AsReadOnly();
                return true;
            }
        }

        /// <summary>保存连接的数据库列表并持久化到磁盘；已存在的架构缓存仅在库仍保留时维持。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databases">新读取的数据库列表。</param>
        public void SetDatabases(ConnectionProfileSnapshot connection, IReadOnlyList<DatabaseMetadata> databases)
        {
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id)) return;
            string fingerprint = ComputeFingerprint(connection);
            List<CachedDatabaseRecord> normalized = new List<CachedDatabaseRecord>();
            HashSet<string> keptNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (databases != null)
            {
                foreach (DatabaseMetadata item in databases)
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Name)) continue;
                    string name = item.Name.Trim();
                    if (!keptNames.Add(name)) continue;
                    normalized.Add(new CachedDatabaseRecord
                    {
                        Name = name,
                        IsConnectionDefault = item.IsConnectionDefault
                    });
                }
            }

            lock (_gate)
            {
                EnsureLoadedLocked();
                CachedConnectionRecord record = EnsureRecordLocked(connection.Id, fingerprint);
                record.Databases = normalized;
                if (record.Schemas != null)
                {
                    List<string> removedDatabases = record.Schemas.Keys
                        .Where(db => !keptNames.Contains(db))
                        .ToList();
                    foreach (string db in removedDatabases)
                    {
                        record.Schemas.Remove(db);
                        RemoveObjectsForDatabaseLocked(connection.Id, db);
                    }
                }

                SaveLocked();
            }
        }

        /// <summary>尝试从缓存读取指定数据库的架构列表。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemas">命中时返回只读架构名列表。</param>
        /// <returns>命中且指纹一致时返回 true。</returns>
        public bool TryGetSchemas(ConnectionProfileSnapshot connection, string databaseName, out IReadOnlyList<string> schemas)
        {
            schemas = null;
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id) || string.IsNullOrWhiteSpace(databaseName))
                return false;
            string fingerprint = ComputeFingerprint(connection);
            lock (_gate)
            {
                EnsureLoadedLocked();
                CachedConnectionRecord record = GetMatchingRecordLocked(connection.Id, fingerprint);
                if (record == null || record.Schemas == null) return false;
                List<string> cached;
                if (!record.Schemas.TryGetValue(databaseName.Trim(), out cached) || cached == null)
                    return false;
                schemas = cached.ToList().AsReadOnly();
                return true;
            }
        }

        /// <summary>保存指定数据库的架构列表并持久化到磁盘；已移除架构对应的对象内存缓存同步失效。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemas">新读取的架构名列表。</param>
        public void SetSchemas(ConnectionProfileSnapshot connection, string databaseName, IReadOnlyList<string> schemas)
        {
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id) || string.IsNullOrWhiteSpace(databaseName))
                return;
            string fingerprint = ComputeFingerprint(connection);
            string dbKey = databaseName.Trim();
            List<string> normalized = new List<string>();
            HashSet<string> keptSchemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (schemas != null)
            {
                foreach (string item in schemas)
                {
                    if (string.IsNullOrWhiteSpace(item)) continue;
                    string schema = item.Trim();
                    if (keptSchemas.Add(schema)) normalized.Add(schema);
                }
            }

            lock (_gate)
            {
                EnsureLoadedLocked();
                CachedConnectionRecord record = EnsureRecordLocked(connection.Id, fingerprint);
                if (record.Schemas == null)
                    record.Schemas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                record.Schemas[dbKey] = normalized;
                RemoveObjectsNotInSchemasLocked(connection.Id, dbKey, keptSchemas);
                SaveLocked();
            }
        }

        /// <summary>尝试从进程内内存缓存读取指定数据库、架构和种类的对象列表。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemaName">架构名称。</param>
        /// <param name="kind">对象种类（表或视图）。</param>
        /// <param name="objects">命中时返回只读对象列表。</param>
        /// <returns>命中且指纹一致时返回 true。</returns>
        public bool TryGetObjects(
            ConnectionProfileSnapshot connection,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            out IReadOnlyList<DatabaseObjectMetadata> objects)
        {
            objects = null;
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id) || string.IsNullOrWhiteSpace(databaseName))
                return false;
            string fingerprint = ComputeFingerprint(connection);
            lock (_gate)
            {
                EnsureLoadedLocked();
                CachedConnectionRecord record;
                if (_connections.TryGetValue(connection.Id, out record)
                    && !string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    RemoveConnectionLocked(connection.Id, true);
                    return false;
                }

                ObjectGroupCacheKey key = new ObjectGroupCacheKey(connection.Id, fingerprint, databaseName, schemaName, kind);
                return _objects.TryGetValue(key, out objects);
            }
        }

        /// <summary>保存指定数据库、架构和种类的对象列表到进程内内存缓存（不落盘）。</summary>
        /// <param name="connection">连接方案快照。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemaName">架构名称。</param>
        /// <param name="kind">对象种类（表或视图）。</param>
        /// <param name="objects">新读取的对象列表。</param>
        public void SetObjects(
            ConnectionProfileSnapshot connection,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            IReadOnlyList<DatabaseObjectMetadata> objects)
        {
            if (connection == null || string.IsNullOrWhiteSpace(connection.Id) || string.IsNullOrWhiteSpace(databaseName))
                return;
            string fingerprint = ComputeFingerprint(connection);
            List<DatabaseObjectMetadata> copy = (objects ?? new DatabaseObjectMetadata[0])
                .Where(item => item != null)
                .ToList();
            lock (_gate)
            {
                ObjectGroupCacheKey key = new ObjectGroupCacheKey(connection.Id, fingerprint, databaseName, schemaName, kind);
                _objects[key] = copy.AsReadOnly();
            }
        }

        /// <summary>使指定连接的全部持久缓存与内存对象缓存失效。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        public void InvalidateConnection(string connectionId)
        {
            if (string.IsNullOrWhiteSpace(connectionId)) return;
            lock (_gate)
            {
                EnsureLoadedLocked();
                RemoveConnectionLocked(connectionId, true);
            }
        }

        /// <summary>使指定数据库的架构持久缓存与下属对象内存缓存失效。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        public void InvalidateDatabase(string connectionId, string databaseName)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return;
            string dbKey = databaseName.Trim();
            lock (_gate)
            {
                EnsureLoadedLocked();
                bool changed = RemoveObjectsForDatabaseLocked(connectionId, dbKey);
                CachedConnectionRecord record;
                if (_connections.TryGetValue(connectionId, out record)
                    && record.Schemas != null
                    && record.Schemas.Remove(dbKey))
                {
                    changed = true;
                }

                if (changed) SaveLocked();
            }
        }

        /// <summary>使指定架构下的表与视图对象内存缓存失效。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemaName">架构名称。</param>
        public void InvalidateSchema(string connectionId, string databaseName, string schemaName)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return;
            string normalizedSchema = NormalizeSchema(schemaName);
            lock (_gate)
            {
                List<ObjectGroupCacheKey> toRemove = _objects.Keys
                    .Where(key =>
                        string.Equals(key.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(key.DatabaseName, databaseName.Trim(), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(key.SchemaName, normalizedSchema, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (ObjectGroupCacheKey key in toRemove) _objects.Remove(key);
            }
        }

        /// <summary>使指定数据库、架构和种类的对象内存缓存失效。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="schemaName">架构名称。</param>
        /// <param name="kind">对象种类（表或视图）。</param>
        public void InvalidateObjectGroup(string connectionId, string databaseName, string schemaName, DatabaseObjectKind kind)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return;
            string normalizedSchema = NormalizeSchema(schemaName);
            lock (_gate)
            {
                List<ObjectGroupCacheKey> toRemove = _objects.Keys
                    .Where(key =>
                        string.Equals(key.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(key.DatabaseName, databaseName.Trim(), StringComparison.OrdinalIgnoreCase)
                        && string.Equals(key.SchemaName, normalizedSchema, StringComparison.OrdinalIgnoreCase)
                        && key.Kind == kind)
                    .ToList();
                foreach (ObjectGroupCacheKey key in toRemove) _objects.Remove(key);
            }
        }

        /// <summary>基于数据源类型和非凭据连接参数计算 SHA-256 指纹；严禁纳入密码或令牌。</summary>
        private static string ComputeFingerprint(ConnectionProfileSnapshot connection)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append(connection.ProviderId ?? string.Empty).Append('\n');
            if (connection.Parameters != null)
            {
                foreach (KeyValuePair<string, string> entry in connection.Parameters
                    .Where(pair => !IsSensitiveKey(pair.Key) && !string.Equals(pair.Key, JdbcParameterKeys.Catalog, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    builder.Append(entry.Key ?? string.Empty)
                        .Append('=')
                        .Append(entry.Value ?? string.Empty)
                        .Append('\n');
                }
            }

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
                return Convert.ToBase64String(hash);
            }
        }

        private static bool IsSensitiveKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return false;
            return string.Equals(key, DatabaseParameterKeys.Password, StringComparison.OrdinalIgnoreCase)
                || key.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("accesskey", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("apikey", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string NormalizeSchema(string schemaName)
        {
            string trimmed = (schemaName ?? string.Empty).Trim();
            return trimmed.Length == 0 ? "default" : trimmed;
        }

        private CachedConnectionRecord GetMatchingRecordLocked(string connectionId, string fingerprint)
        {
            CachedConnectionRecord record;
            if (!_connections.TryGetValue(connectionId, out record)) return null;
            if (!string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                RemoveConnectionLocked(connectionId, true);
                return null;
            }

            return record;
        }

        private CachedConnectionRecord EnsureRecordLocked(string connectionId, string fingerprint)
        {
            CachedConnectionRecord record;
            if (_connections.TryGetValue(connectionId, out record)
                && string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                return record;
            }

            RemoveObjectsForConnectionLocked(connectionId);
            record = new CachedConnectionRecord
            {
                Fingerprint = fingerprint,
                Schemas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            };
            _connections[connectionId] = record;
            return record;
        }

        private void RemoveConnectionLocked(string connectionId, bool persist)
        {
            bool changed = _connections.Remove(connectionId);
            RemoveObjectsForConnectionLocked(connectionId);
            if (changed && persist) SaveLocked();
        }

        private void RemoveObjectsForConnectionLocked(string connectionId)
        {
            List<ObjectGroupCacheKey> toRemove = _objects.Keys
                .Where(key => string.Equals(key.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (ObjectGroupCacheKey key in toRemove) _objects.Remove(key);
        }

        private bool RemoveObjectsForDatabaseLocked(string connectionId, string databaseName)
        {
            List<ObjectGroupCacheKey> toRemove = _objects.Keys
                .Where(key =>
                    string.Equals(key.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(key.DatabaseName, databaseName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (ObjectGroupCacheKey key in toRemove) _objects.Remove(key);
            return false;
        }

        private void RemoveObjectsNotInSchemasLocked(string connectionId, string databaseName, HashSet<string> keptSchemas)
        {
            List<ObjectGroupCacheKey> toRemove = _objects.Keys
                .Where(key =>
                    string.Equals(key.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(key.DatabaseName, databaseName, StringComparison.OrdinalIgnoreCase)
                    && !keptSchemas.Contains(key.SchemaName)
                    && !(keptSchemas.Count == 0 && string.Equals(key.SchemaName, "default", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (ObjectGroupCacheKey key in toRemove) _objects.Remove(key);
        }

        private void EnsureLoadedLocked()
        {
            if (_loaded) return;
            _loaded = true;
            if (_filePath == null) return;
            string json;
            try
            {
                json = File.ReadAllText(_filePath);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger?.Write(LogSeverity.Warning, "读取连接树目录缓存失败，已按空缓存继续。", exception: exception);
                return;
            }

            try
            {
                CacheDocument document = _serializer.Deserialize<CacheDocument>(json);
                if (document == null || document.Version != CurrentVersion || document.Connections == null)
                    return;
                foreach (KeyValuePair<string, CachedConnectionRecord> pair in document.Connections)
                {
                    if (string.IsNullOrWhiteSpace(pair.Key) || pair.Value == null) continue;
                    Dictionary<string, List<string>> schemas = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    if (pair.Value.Schemas != null)
                    {
                        foreach (KeyValuePair<string, List<string>> schemaPair in pair.Value.Schemas)
                        {
                            if (string.IsNullOrWhiteSpace(schemaPair.Key) || schemaPair.Value == null) continue;
                            schemas[schemaPair.Key.Trim()] = schemaPair.Value
                                .Where(item => !string.IsNullOrWhiteSpace(item))
                                .Select(item => item.Trim())
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                        }
                    }

                    _connections[pair.Key] = new CachedConnectionRecord
                    {
                        Fingerprint = pair.Value.Fingerprint ?? string.Empty,
                        Databases = pair.Value.Databases,
                        Schemas = schemas
                    };
                }
            }
            catch (Exception exception)
            {
                _logger?.Write(LogSeverity.Warning, "解析连接树目录缓存失败，已按空缓存继续。", exception: exception);
                _connections.Clear();
            }
        }

        private void SaveLocked()
        {
            if (_filePath == null) return;
            try
            {
                CacheDocument document = new CacheDocument
                {
                    Version = CurrentVersion,
                    Connections = new Dictionary<string, CachedConnectionRecord>(_connections, StringComparer.OrdinalIgnoreCase)
                };
                AtomicFile.Write(_filePath, _serializer.Serialize(document), keepBackup: false);
            }
            catch (Exception exception)
            {
                _logger?.Write(LogSeverity.Warning, "保存连接树目录缓存失败，不影响当前树操作。", exception: exception);
            }
        }

        private sealed class CacheDocument
        {
            public int Version { get; set; }
            public Dictionary<string, CachedConnectionRecord> Connections { get; set; }
        }

        private sealed class CachedConnectionRecord
        {
            public string Fingerprint { get; set; }
            public List<CachedDatabaseRecord> Databases { get; set; }
            public Dictionary<string, List<string>> Schemas { get; set; }
        }

        private sealed class CachedDatabaseRecord
        {
            public string Name { get; set; }
            public bool IsConnectionDefault { get; set; }
        }

        private struct ObjectGroupCacheKey : IEquatable<ObjectGroupCacheKey>
        {
            public ObjectGroupCacheKey(
                string connectionId,
                string fingerprint,
                string databaseName,
                string schemaName,
                DatabaseObjectKind kind)
            {
                ConnectionId = (connectionId ?? string.Empty).Trim();
                Fingerprint = fingerprint ?? string.Empty;
                DatabaseName = (databaseName ?? string.Empty).Trim();
                SchemaName = NormalizeSchema(schemaName);
                Kind = kind;
            }

            public string ConnectionId { get; }
            public string Fingerprint { get; }
            public string DatabaseName { get; }
            public string SchemaName { get; }
            public DatabaseObjectKind Kind { get; }

            public bool Equals(ObjectGroupCacheKey other)
            {
                return string.Equals(ConnectionId, other.ConnectionId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Fingerprint, other.Fingerprint, StringComparison.Ordinal)
                    && string.Equals(DatabaseName, other.DatabaseName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(SchemaName, other.SchemaName, StringComparison.OrdinalIgnoreCase)
                    && Kind == other.Kind;
            }

            public override bool Equals(object obj)
            {
                return obj is ObjectGroupCacheKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(ConnectionId);
                    hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Fingerprint);
                    hash = (hash * 397) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(DatabaseName);
                    hash = (hash * 397) ^ StringComparer.OrdinalIgnoreCase.GetHashCode(SchemaName);
                    hash = (hash * 397) ^ (int)Kind;
                    return hash;
                }
            }
        }
    }
}

