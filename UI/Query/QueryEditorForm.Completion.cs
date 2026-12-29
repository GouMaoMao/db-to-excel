using System;
using System.Collections.Generic;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>管理 SQL 补全背景与补全窗里的读取状态；后台目录通知回到窗体 UI 线程。</summary>
    public sealed partial class QueryEditorForm
    {
        /// <summary>当前连接或它正在使用的库变了。对象查询页仍用绑定来源。</summary>
        /// <param name="sender">连接树。</param>
        /// <param name="e">未使用。</param>
        private void CurrentTargetChanged(object sender, EventArgs e)
        {
            RefreshSidebarTip();
            QueryTab tab = ActiveTab;
            if (tab != null && tab.QueryTarget != null) return;
            AdoptBackground(true);
            RefreshOpenCompletion();
        }

        /// <summary>连接树重新读完目录后，丢掉对应缓存。丢掉的仍是当前背景时再读一次。</summary>
        private void ConnectionCatalogReloaded(object sender, DatabaseCatalogReloadedEventArgs args)
        {
            if (args == null) return;
            _completionCatalog.Invalidate(args.ConnectionId, args.DatabaseName);
            CompletionBackground background = ResolveBackground();
            if (!background.HasCatalog) return;
            if (!string.Equals(background.ConnectionId, args.ConnectionId, StringComparison.OrdinalIgnoreCase)) return;
            if (!string.IsNullOrWhiteSpace(args.DatabaseName) &&
                !string.Equals(background.DatabaseName, args.DatabaseName, StringComparison.OrdinalIgnoreCase))
                return;
            AdoptBackground(true);
        }

        /// <summary>目录换上新快照后，刷新还开着的补全窗。</summary>
        private void RefreshOpenCompletion()
        {
            if (IsDisposed || _sharedEditor == null || _sharedEditor.IsDisposed) return;
            QueryTab tab = ActiveTab;
            if (tab == null || tab.IsStructure) return;
            _sharedEditor.RefreshOpenCompletion();
        }

        /// <summary>这份背景的目录到达后，仍是当前背景才重填开着的补全窗。</summary>
        /// <param name="key">开始读取时的背景键。</param>
        private void CatalogReady(string key)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => CatalogReady(key)));
                return;
            }

            if (!string.Equals(key, ResolveBackground().Key, StringComparison.OrdinalIgnoreCase)) return;
            RefreshOpenCompletion();
        }

        /// <summary>目录读取状态变化后更新开着的补全窗；可能来自工作线程，关闭期间放弃更新。</summary>
        private void CompletionStateChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !Disposing && !_sharedEditor.IsDisposed) _sharedEditor.RefreshCompletionHint();
                }));
            }
            catch (InvalidOperationException)
            {
                // 句柄销毁与后台通知竞争时不再更新提示，不影响用户操作结果。
            }
        }

        /// <summary>说明补全窗此刻为什么可能缺少表或字段。只观察已有目录，不读取数据库。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="caret">光标偏移。</param>
        /// <returns>一句短提示。目录就绪时为空。</returns>
        private SqlCompletionHint DescribeCompletion(string text, int caret)
        {
            CompletionBackground background = ResolveBackground();
            if (!background.HasCatalog) return new SqlCompletionHint { Text = background.UnavailableReason };
            SqlCompletionMatcher.CompletionContext context = SqlCompletionMatcher.Analyze(text, caret, SqlSyntax.Keywords,
                _completionCatalog.Current(background.ConnectionId, background.DatabaseName));
            switch (_completionCatalog.GetLoadState(background.ConnectionId, background.DatabaseName,
                context.IsColumn ? context.Tables : null))
            {
                case SqlCompletionCatalog.LoadState.LoadingObjects:
                    return new SqlCompletionHint { Text = AppPresentation.CompletionLoadingObjects, Loading = true };
                case SqlCompletionCatalog.LoadState.LoadingColumns:
                    return new SqlCompletionHint { Text = AppPresentation.CompletionLoadingColumns, Loading = true };
                case SqlCompletionCatalog.LoadState.ObjectsFailed:
                    return new SqlCompletionHint { Text = AppPresentation.CompletionObjectsFailed, Failed = true };
                case SqlCompletionCatalog.LoadState.ColumnsFailed:
                    return new SqlCompletionHint { Text = AppPresentation.CompletionColumnsFailed, Failed = true };
                default:
                    return default(SqlCompletionHint);
            }
        }

        /// <summary>按当前页的补全背景给编辑器准备候选项。表目录未返回时只有关键字；列在语句写出表后再读。</summary>
        /// <param name="text">编辑器文档。</param>
        /// <param name="caret">光标偏移。</param>
        /// <returns>补全候选项。不弹错误窗。</returns>
        private IReadOnlyList<SqlCompletionCandidate> SuggestCompletions(string text, int caret)
        {
            CompletionBackground background = AdoptBackground(false);
            SqlCompletionSnapshot snapshot = background.HasCatalog
                ? _completionCatalog.Current(background.ConnectionId, background.DatabaseName)
                : SqlCompletionSnapshot.Empty;
            if (background.HasCatalog)
            {
                IReadOnlyList<DatabaseObjectMetadata> mentioned = SqlCompletionMatcher.MentionedTables(
                    text, caret, SqlSyntax.Keywords, snapshot);
                _completionCatalog.EnsureColumns(
                    background.Provider,
                    background.Profile,
                    background.ConnectionId,
                    background.DatabaseName,
                    mentioned,
                    () => CatalogReady(background.Key));
            }

            return SqlCompletionMatcher.Match(text, caret, SqlSyntax.Keywords, snapshot,
                background.HasCatalog ? background.DatabaseName : string.Empty);
        }

        /// <summary>采用当前页的补全背景。普通页用连接树上的当前连接和库，对象查询页用绑定来源。</summary>
        /// <param name="retryFailure">为 true 时，同一背景上次失败的表目录再读一次。</param>
        /// <returns>当前页的补全背景。没有库时不读取目录。</returns>
        /// <remarks>必须在界面线程调用。表目录在这里开始读取，不弹错误窗。没有库或没有目录能力时不读取。</remarks>
        private CompletionBackground AdoptBackground(bool retryFailure)
        {
            CompletionBackground background = ResolveBackground();
            bool changed = !string.Equals(_backgroundKey, background.Key, StringComparison.OrdinalIgnoreCase);
            _backgroundKey = background.Key;
            if (!background.HasCatalog) return background;
            _completionCatalog.Adopt(
                background.Provider,
                background.Profile,
                background.ConnectionId,
                background.DatabaseName,
                () => CatalogReady(background.Key),
                retryFailure || changed);
            return background;
        }

        /// <summary>解析当前页的补全背景。不读取表目录。</summary>
        /// <returns>有库且能切库时带目录提供程序。否则没有目录。</returns>
        private CompletionBackground ResolveBackground()
        {
            QueryTab tab = ActiveTab;
            if (tab != null && tab.QueryTarget != null)
                return ScopeBackground(tab.QueryTarget.Connection, tab.QueryTarget.DatabaseName);
            return ScopeBackground(_connectionTree.ActiveConnection, _connectionTree.ActiveDatabaseName);
        }

        /// <summary>把连接和库收成一份补全背景。切库失败时没有目录。</summary>
        /// <param name="connection">连接方案。没有时返回空背景。</param>
        /// <param name="databaseName">正在使用的库。空时返回空背景。</param>
        /// <returns>可读取目录的背景，或空背景。</returns>
        private CompletionBackground ScopeBackground(ConnectionProfileSnapshot connection, string databaseName)
        {
            CompletionBackground background = new CompletionBackground
            {
                DatabaseName = databaseName,
                UnavailableReason = connection == null ? AppPresentation.CompletionNoConnection : AppPresentation.CompletionNoDatabase
            };
            if (connection == null || string.IsNullOrWhiteSpace(databaseName)) return background;
            IDatabaseMetadataProvider provider = _providers.GetById(connection.ProviderId) as IDatabaseMetadataProvider;
            if (provider == null)
            {
                background.UnavailableReason = AppPresentation.CompletionNoProvider;
                return background;
            }
            try
            {
                background.Provider = provider;
                background.Profile = provider.CreateDatabaseSnapshot(connection, databaseName.Trim());
                background.ConnectionId = connection.Id;
                background.DatabaseName = databaseName.Trim();
                background.UnavailableReason = string.Empty;
            }
            catch (Exception)
            {
                // 切库失败时只出关键字，不把目录问题弹成错误窗。
                background.UnavailableReason = AppPresentation.CompletionScopeFailed;
            }

            return background;
        }

        /// <summary>当前页的补全背景。没有库时不读取目录。</summary>
        private struct CompletionBackground
        {
            /// <summary>无法提供目录时显示在补全窗里的原因，不改变原有降级行为。</summary>
            public string UnavailableReason;

            /// <summary>目录提供程序。没有目录能力时为空。</summary>
            public IDatabaseMetadataProvider Provider;

            /// <summary>已经切到目标库的连接快照。</summary>
            public ConnectionProfileSnapshot Profile;

            /// <summary>连接方案标识。</summary>
            public string ConnectionId;

            /// <summary>正在使用的库。</summary>
            public string DatabaseName;

            /// <summary>获取是否可以读取这份表目录。</summary>
            public bool HasCatalog =>
                Provider != null && Profile != null && !string.IsNullOrWhiteSpace(DatabaseName);

            /// <summary>获取背景键。没有目录时为空字符串。</summary>
            public string Key => HasCatalog ? ConnectionId + "\u001f" + DatabaseName : string.Empty;
        }

    }
}
