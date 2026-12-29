using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>按连接和数据库记住表目录，并按语句里写出的表记住列。</summary>
    /// <remarks>
    /// 只留在内存里。表目录在采用某个背景时后台读取；列只在语句写出表之后再读这些表。
    /// 刷新或表目录重新读完时把对应项标成过期。新列表到达前仍使用旧列表。
    /// 读取失败只记为失败状态，不弹窗。同一背景继续采用且不要求重试时，不再读这一次失败。
    /// 调用方在界面线程上调用 <see cref="Adopt"/> 和 <see cref="EnsureColumns"/>。
    /// 完成回调优先回到当时的同步上下文；没有同步上下文时在后台线程调用，由调用方自己回到界面线程。
    /// 状态事件不调度线程且不刷新候选；<see cref="GetLoadState"/> 只观察内存，不触发读取或改变重试。
    /// </remarks>
    internal sealed class SqlCompletionCatalog : IDisposable
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        /// <summary>缓存状态改变后在锁外通知；可能在工作线程触发，订阅方负责线程调度和解除订阅。</summary>
        /// <remarks>仅供界面重新取读取状态，不表示候选已刷新，也不应据此重试数据库读取。</remarks>
        public event EventHandler StateChanged;

        /// <summary>只观察指定背景的读取状态，不创建缓存、不访问数据库，也不改变失败重试状态。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="columnTables">当前位置需要字段的表。为空时只看表目录。</param>
        /// <returns>最需要告诉用户的一种状态：表目录优先于字段，读取中优先于失败。</returns>
        public LoadState GetLoadState(string connectionId, string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> columnTables)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return LoadState.Idle;
            lock (_gate)
            {
                Entry entry;
                if (!_entries.TryGetValue(Key(connectionId, databaseName), out entry)) return LoadState.Idle;
                if (entry.Loading) return LoadState.LoadingObjects;
                if (entry.GaveUp) return LoadState.ObjectsFailed;
                bool failed = false;
                for (int i = 0; columnTables != null && i < columnTables.Count; i++)
                {
                    string tableKey = TableKey(columnTables[i]);
                    if (entry.ColumnLoading.Contains(tableKey)) return LoadState.LoadingColumns;
                    failed |= entry.ColumnGaveUp.Contains(tableKey);
                }

                return failed ? LoadState.ColumnsFailed : LoadState.Idle;
            }
        }

        /// <summary>取得当前可用的快照。还没读过时为空快照。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <returns>旧列表或已经换上的新列表。没有时为空快照。</returns>
        public SqlCompletionSnapshot Current(string connectionId, string databaseName)
        {
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName))
                return SqlCompletionSnapshot.Empty;
            lock (_gate)
            {
                Entry entry;
                if (_entries.TryGetValue(Key(connectionId, databaseName), out entry) && entry.Snapshot != null)
                    return entry.Snapshot;
            }

            return SqlCompletionSnapshot.Empty;
        }

        /// <summary>清空缓存目录并取消未完成的后台读取，供常驻窗口关闭重置使用。</summary>
        public void Reset()
        {
            lock (_gate)
            {
                if (_disposed) return;
                foreach (Entry entry in _entries.Values)
                {
                    if (entry.Cancel != null)
                    {
                        try { entry.Cancel.Cancel(); }
                        catch (ObjectDisposedException) { }
                        entry.Cancel.Dispose();
                        entry.Cancel = null;
                    }
                }

                _entries.Clear();
            }
        }

        /// <summary>丢掉指定目录，使下次补全重新读取。数据库名为空时丢掉该连接下的全部库。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。为空表示整个连接。</param>
        /// <remarks>不立刻查询。已经在读的那一次会被取消，已有快照继续可用；清理后在锁外通知状态变化。</remarks>
        public void Invalidate(string connectionId, string databaseName)
        {
            if (string.IsNullOrWhiteSpace(connectionId)) return;
            List<KeyValuePair<string, int>> changed = new List<KeyValuePair<string, int>>();
            lock (_gate)
            {
                if (_disposed) return;
                if (string.IsNullOrWhiteSpace(databaseName))
                {
                    string prefix = connectionId + "\u001f";
                    foreach (KeyValuePair<string, Entry> pair in _entries)
                    {
                        if (pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            MarkStale(pair.Value);
                            changed.Add(new KeyValuePair<string, int>(pair.Key, pair.Value.Generation));
                        }
                    }

                }
                else
                {
                    Entry entry;
                    string key = Key(connectionId, databaseName);
                    if (_entries.TryGetValue(key, out entry))
                    {
                        MarkStale(entry);
                        changed.Add(new KeyValuePair<string, int>(key, entry.Generation));
                    }
                }
            }

            foreach (KeyValuePair<string, int> pair in changed) NotifyStateChanged(pair.Key, pair.Value);
        }

        /// <summary>采用这份连接和库作为补全背景，并在需要时后台读取表目录。</summary>
        /// <param name="provider">当前连接的元数据提供程序。</param>
        /// <param name="profile">已经切到目标库的连接快照。</param>
        /// <param name="connectionId">连接方案标识，用作缓存键。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="refreshed">新快照换上后调用。有同步上下文时回到该上下文，否则在后台线程调用。</param>
        /// <param name="retryFailure">为 true 时，上次失败的目录再读一次。为 false 时失败过的目录保持不动。</param>
        /// <remarks>已有未过期的快照，或这一次已经在读时直接返回。新列表到达前 <see cref="Current"/> 仍返回旧列表。
        /// 开始读取时在锁外通知状态变化，失败和取消不调用成功回调。</remarks>
        public void Adopt(
            IDatabaseMetadataProvider provider,
            ConnectionProfileSnapshot profile,
            string connectionId,
            string databaseName,
            Action refreshed,
            bool retryFailure)
        {
            if (provider == null || profile == null) return;
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return;
            string key = Key(connectionId, databaseName);
            int generation;
            CancellationToken token;
            lock (_gate)
            {
                if (_disposed) return;
                Entry entry = GetOrAdd(key);
                if (entry.Loading) return;
                if (entry.Snapshot != null && !entry.Stale && !(entry.GaveUp && retryFailure)) return;
                if (entry.GaveUp && !retryFailure) return;
                entry.GaveUp = false;
                ReplaceCancellation(entry);
                entry.Loading = true;
                entry.Generation++;
                generation = entry.Generation;
                token = entry.Cancel.Token;
            }

            SynchronizationContext context = SynchronizationContext.Current;
            NotifyStateChanged(key, generation);
            Task.Run(() => LoadAsync(provider, profile, databaseName, key, generation, token, context, refreshed));
        }

        /// <summary>语句里写出的表若还没有列，在后台读取这些表的列。</summary>
        /// <param name="provider">当前连接的元数据提供程序。</param>
        /// <param name="profile">已经切到目标库的连接快照。</param>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。</param>
        /// <param name="tables">当前语句已经写出的表。为空时不查询。</param>
        /// <param name="refreshed">列到达后调用。有同步上下文时回到该上下文，否则在后台线程调用。</param>
        /// <remarks>开始读取时在锁外通知状态变化；失败表保持原有不自动重试行为，失败和取消不调用成功回调。</remarks>
        public void EnsureColumns(
            IDatabaseMetadataProvider provider,
            ConnectionProfileSnapshot profile,
            string connectionId,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            Action refreshed)
        {
            if (provider == null || profile == null || tables == null || tables.Count == 0) return;
            if (string.IsNullOrWhiteSpace(connectionId) || string.IsNullOrWhiteSpace(databaseName)) return;
            string key = Key(connectionId, databaseName);
            List<DatabaseObjectMetadata> missing = new List<DatabaseObjectMetadata>();
            int generation;
            CancellationToken token;
            lock (_gate)
            {
                if (_disposed) return;
                Entry entry;
                if (!_entries.TryGetValue(key, out entry) || entry.Snapshot == null || entry.Stale) return;
                for (int i = 0; i < tables.Count; i++)
                {
                    DatabaseObjectMetadata table = tables[i];
                    if (table == null || string.IsNullOrEmpty(table.Name)) continue;
                    string tableKey = TableKey(table);
                    if (entry.ColumnLoaded.Contains(tableKey) ||
                        entry.ColumnLoading.Contains(tableKey) ||
                        entry.ColumnGaveUp.Contains(tableKey))
                        continue;
                    entry.ColumnLoading.Add(tableKey);
                    missing.Add(table);
                }

                if (missing.Count == 0) return;
                if (entry.Cancel == null) ReplaceCancellation(entry);
                generation = entry.Generation;
                token = entry.Cancel.Token;
            }

            SynchronizationContext context = SynchronizationContext.Current;
            NotifyStateChanged(key, generation);
            Task.Run(() => LoadColumnsAsync(provider, profile, databaseName, key, missing, generation, token, context, refreshed));
        }

        /// <summary>取消尚未完成的目录读取。</summary>
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (Entry entry in _entries.Values)
                {
                    entry.Generation++;
                    if (entry.Cancel != null)
                    {
                        entry.Cancel.Cancel();
                        entry.Cancel.Dispose();
                        entry.Cancel = null;
                    }
                }

                _entries.Clear();
            }
        }

        /// <summary>后台读取表目录；仅当前代次可以发布状态，取消和失败只通知状态，不刷新候选。</summary>
        /// <remarks>取消令牌由缓存项拥有；所有通知均在缓存锁外执行。</remarks>
        private async Task LoadAsync(
            IDatabaseMetadataProvider provider,
            ConnectionProfileSnapshot profile,
            string databaseName,
            string key,
            int generation,
            CancellationToken token,
            SynchronizationContext context,
            Action refreshed)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                IReadOnlyList<DatabaseObjectMetadata> tables = await provider
                    .GetDatabaseObjectsAsync(profile, databaseName, null, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    Entry entry;
                    if (_disposed || !_entries.TryGetValue(key, out entry) || entry.Generation != generation)
                        return;
                    entry.Snapshot = new SqlCompletionSnapshot(tables, new DatabaseColumnMetadata[0]);
                    entry.ColumnLoaded.Clear();
                    entry.ColumnLoading.Clear();
                    entry.ColumnGaveUp.Clear();
                    entry.Stale = false;
                    entry.GaveUp = false;
                    entry.Loading = false;
                }
            }
            catch (OperationCanceledException)
            {
                ClearLoading(key, generation, false);
                return;
            }
            catch (Exception)
            {
                // 目录失败不弹窗。留下旧快照，直到这个背景再次被采用并要求重试。
                ClearLoading(key, generation, true);
                return;
            }

            NotifyStateChanged(key, generation);
            Deliver(context, refreshed, key, generation);
        }

        /// <summary>后台读取关联表列；当前代次成功才合并列，失败记为失败状态并维持原有不自动重试语义。</summary>
        /// <remarks>取消令牌由缓存项拥有；完成与状态通知在锁外执行。</remarks>
        private async Task LoadColumnsAsync(
            IDatabaseMetadataProvider provider,
            ConnectionProfileSnapshot profile,
            string databaseName,
            string key,
            List<DatabaseObjectMetadata> tables,
            int generation,
            CancellationToken token,
            SynchronizationContext context,
            Action refreshed)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                IReadOnlyList<DatabaseColumnMetadata> columns = await provider
                    .GetColumnsAsync(profile, databaseName, tables, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    Entry entry;
                    if (_disposed || !_entries.TryGetValue(key, out entry) || entry.Generation != generation)
                        return;
                    List<DatabaseColumnMetadata> merged = new List<DatabaseColumnMetadata>();
                    if (entry.Snapshot != null && entry.Snapshot.Columns != null)
                    {
                        for (int i = 0; i < entry.Snapshot.Columns.Count; i++)
                            merged.Add(entry.Snapshot.Columns[i]);
                    }

                    if (columns != null)
                    {
                        for (int i = 0; i < columns.Count; i++)
                            merged.Add(columns[i]);
                    }

                    IReadOnlyList<DatabaseObjectMetadata> existing = entry.Snapshot == null
                        ? (IReadOnlyList<DatabaseObjectMetadata>)new DatabaseObjectMetadata[0]
                        : entry.Snapshot.Tables;
                    entry.Snapshot = new SqlCompletionSnapshot(existing, merged);
                    for (int i = 0; i < tables.Count; i++)
                    {
                        string tableKey = TableKey(tables[i]);
                        entry.ColumnLoading.Remove(tableKey);
                        entry.ColumnLoaded.Add(tableKey);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ClearColumnLoading(key, generation, tables, false);
                return;
            }
            catch (Exception)
            {
                // 单表列目录失败不弹窗。这些表在刷新前不再重试。
                ClearColumnLoading(key, generation, tables, true);
                return;
            }

            NotifyStateChanged(key, generation);
            Deliver(context, refreshed, key, generation);
        }

        /// <summary>把完成回调交回调用方。有同步上下文时回到该上下文。</summary>
        /// <param name="context">开始读取时的同步上下文。没有时直接调用。</param>
        /// <param name="refreshed">完成回调。为空时不调用。</param>
        /// <param name="key">用于校验任务所属的缓存项。</param>
        /// <param name="generation">用于排除失效任务及排队期间已释放的回调。</param>
        private void Deliver(SynchronizationContext context, Action refreshed, string key, int generation)
        {
            if (refreshed == null) return;
            Action deliver = () =>
            {
                if (IsCurrent(key, generation)) refreshed();
            };
            if (context != null)
                context.Post(state => deliver(), null);
            else
                deliver();
        }

        /// <summary>在锁内验证任务代次；调用方必须在锁外执行外部通知。</summary>
        private bool IsCurrent(string key, int generation)
        {
            lock (_gate)
            {
                Entry entry;
                return !_disposed && _entries.TryGetValue(key, out entry) && entry.Generation == generation;
            }
        }

        /// <summary>仅为仍有效的缓存任务在锁外发送状态通知，不调度候选刷新或数据库重试。</summary>
        private void NotifyStateChanged(string key, int generation)
        {
            if (!IsCurrent(key, generation)) return;
            EventHandler handler = StateChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>清理当前代次的列读取状态；失败记下不再重试，取消恢复未请求，清理后锁外通知。</summary>
        private void ClearColumnLoading(string key, int generation, List<DatabaseObjectMetadata> tables, bool failed)
        {
            lock (_gate)
            {
                Entry entry;
                if (_disposed || !_entries.TryGetValue(key, out entry) || entry.Generation != generation) return;
                for (int i = 0; i < tables.Count; i++)
                {
                    string tableKey = TableKey(tables[i]);
                    entry.ColumnLoading.Remove(tableKey);
                    if (failed) entry.ColumnGaveUp.Add(tableKey);
                }
            }

            NotifyStateChanged(key, generation);
        }

        /// <summary>清理当前代次的目录读取状态，保留旧快照；取消不改变重试策略，锁外通知。</summary>
        private void ClearLoading(string key, int generation, bool failed)
        {
            lock (_gate)
            {
                Entry entry;
                if (_disposed || !_entries.TryGetValue(key, out entry) || entry.Generation != generation) return;
                entry.Loading = false;
                if (failed)
                {
                    entry.GaveUp = true;
                    entry.Stale = false;
                }
            }

            NotifyStateChanged(key, generation);
        }

        private Entry GetOrAdd(string key)
        {
            Entry entry;
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            return entry;
        }

        /// <summary>使旧任务代次失效并取消读取，保留旧快照，清除旧请求与失败状态，供下次显式采用。</summary>
        private static void MarkStale(Entry entry)
        {
            entry.Stale = true;
            entry.GaveUp = false;
            entry.Loading = false;
            entry.Generation++;
            entry.ColumnLoaded.Clear();
            entry.ColumnLoading.Clear();
            entry.ColumnGaveUp.Clear();
            if (entry.Cancel != null) entry.Cancel.Cancel();
        }

        private static string TableKey(DatabaseObjectMetadata table)
        {
            if (table == null) return string.Empty;
            return (table.SchemaName ?? string.Empty) + "\n" + (table.Name ?? string.Empty);
        }

        private static void ReplaceCancellation(Entry entry)
        {
            if (entry.Cancel != null)
            {
                entry.Cancel.Cancel();
                entry.Cancel.Dispose();
            }

            entry.Cancel = new CancellationTokenSource();
        }

        private static string Key(string connectionId, string databaseName)
        {
            return connectionId + "\u001f" + databaseName;
        }

        /// <summary>补全背景当前最需要告诉用户的读取状态。</summary>
        internal enum LoadState
        {
            /// <summary>没有正在进行或失败的读取，无需提示。</summary>
            Idle,
            /// <summary>正在读取表目录。</summary>
            LoadingObjects,
            /// <summary>最近一次表目录读取失败；可能仍有旧列表可用。</summary>
            ObjectsFailed,
            /// <summary>正在读取当前语句所用表的字段。</summary>
            LoadingColumns,
            /// <summary>当前语句所用表的字段读取失败。</summary>
            ColumnsFailed
        }

        /// <summary>保存一个连接库的缓存、任务代次及失败状态；所有访问由目录锁保护。</summary>
        private sealed class Entry
        {
            public SqlCompletionSnapshot Snapshot;
            public bool Stale;
            public bool GaveUp;
            public bool Loading;
            public int Generation;
            public CancellationTokenSource Cancel;
            public readonly HashSet<string> ColumnLoaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> ColumnLoading = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> ColumnGaveUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
