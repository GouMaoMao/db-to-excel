using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Excel;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Ai;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet.UI.Query
{
    /// <summary>组织查询准备、执行、结构发布及 Excel 输出；控件与 COM 发布留在宿主 UI 线程。</summary>
    public sealed partial class QueryEditorForm
    {
        /// <summary>统一查询准备与发布的进度及完整错误展示；只能从 UI 线程调用。</summary>
        /// <remarks>读取阶段可取消；调用方在发布前检查取消，发布期间不再中断。不重复弹出进度内异常。</remarks>
        private bool RunQueryOperation(string title, bool canCancel,
            Func<IProgress<OperationProgress>, CancellationToken, Task> operation)
        {
            bool started = false;
            try
            {
                _operationRunner.Run(this, title, canCancel, async (progress, token) =>
                {
                    started = true;
                    await Task.Yield();
                    await operation(progress, token);
                });
                return true;
            }
            catch (OperationCanceledException)
            {
                _status.Text = title + "已取消。";
                return false;
            }
            catch (Exception exception)
            {
                _status.Text = title + "失败。";
                if (!started) ShowError(exception, _status.Text);
                return false;
            }
        }

        /// <summary>报告查询准备阶段；界面线程上立即刷新进度，发布前仍需让出一次消息循环。</summary>
        private static void ReportQueryStage(IProgress<OperationProgress> progress, string message)
        {
            progress.Report(new OperationProgress { Stage = OperationStage.Reading, Message = message, IsIndeterminate = true });
        }

        /// <summary>把查询发布明确排入本窗 UI 线程，不依赖 Office 宿主提供同步上下文。</summary>
        /// <param name="publish">创建或更新控件的同步操作；资源所有权由发布逻辑管理。</param>
        /// <param name="token">在真正进入发布前检查取消；开始发布后不再中断。</param>
        /// <returns>发布完成、异常或取消的任务，供进度窗等待并保留错误详情。</returns>
        private Task PublishQueryAsync(Action publish, CancellationToken token)
        {
            TaskCompletionSource<object> completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        publish();
                        completion.TrySetResult(null);
                    }
                    catch (OperationCanceledException) { completion.TrySetCanceled(); }
                    catch (Exception exception) { completion.TrySetException(exception); }
                }));
            }
            catch (Exception exception) { completion.TrySetException(exception); }
            return completion.Task;
        }

        /// <summary>展开 AI 对话栏并发起「钻取明细(生成查询SQL)」，首次成功提取 SQL 后新建并切换到查询页签。</summary>
        /// <param name="context">钻取上下文，包含原始 SQL、标题行与选中完整数据行。</param>
        /// <param name="queryTarget">可选的绑定来源对象；来自对象查询预览时透传给新建页签。</param>
        /// <remarks>仅在 UI 线程调用。不自动执行 AI 生成的 SQL。</remarks>
        public void StartDrillDown(DrillDownContext context, DatabaseObjectEventArgs queryTarget = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (string.IsNullOrWhiteSpace(context.ProviderId))
            {
                ConnectionProfileSnapshot connection = queryTarget != null
                    ? queryTarget.Connection
                    : _connectionTree.ExecutionConnection();
                context.ProviderId = connection == null ? string.Empty : (connection.ProviderId ?? string.Empty);
            }

            AiChatControl chat = EnsureAiPanelExpanded();
            if (chat.StartDrillDown(context, sql => OpenDrillDownResultTab(context, queryTarget, sql)))
                _status.Text = "正在通过 AI 生成明细查询 SQL…";
        }

        /// <summary>把 AI 生成的明细 SQL 写入新建并激活的普通查询页签，不自动执行。</summary>
        private void OpenDrillDownResultTab(
            DrillDownContext context,
            DatabaseObjectEventArgs queryTarget,
            string generatedSql)
        {
            if (IsDisposed) return;
            if (string.IsNullOrWhiteSpace(generatedSql))
            {
                _status.Text = "AI 未返回可直接运行的 SQL，请在右侧 AI 对话中查看说明或补充信息。";
                return;
            }

            List<string> existingNames = Tabs().Select(item => item.Name).ToList();
            string tabName = AiDrillDownService.BuildTabName(context.SourceName, existingNames);
            QueryTab tab = AddTab(
                tabName,
                generatedSql,
                Guid.NewGuid().ToString("N"),
                DateTime.UtcNow,
                null,
                false,
                null,
                queryTarget: queryTarget,
                markDirty: true);
            NotifyQueryTabCreated(tab, AppPresentation.DrillDownTabCreatedNotice(tab.Name));
            _status.Text = "已由 AI 生成明细查询 SQL，请核对后执行。";
        }

        /// <summary>响应编辑器右键「行数统计（生成查询SQL）」事件，在新页签生成统计 SQL。</summary>
        private void DocumentRowCountRequested(object sender, EventArgs e)
        {
            GenerateActiveRowCountSql();
        }

        /// <summary>针对当前选区或光标所在单条语句生成 <c>SELECT COUNT(*)</c> 到新查询页签，不自动执行。</summary>
        /// <remarks>仅在 UI 线程调用。新页签继承来源页连接绑定并标记为未保存（带 *），关闭时询问保存并记入最近查询。</remarks>
        private void GenerateActiveRowCountSql()
        {
            QueryTab tab = ActiveTab;
            if (tab == null || tab.IsStructure) return;

            if (!SqlEditorControl.TryGetExecutionSlice(tab.Document, out string slice, out _, out _))
            {
                MessageDialog.Warn(this, "请输入 SQL。", AppPresentation.SqlEditorTitle);
                return;
            }

            SqlRowCountResult result = SqlRowCountGenerator.Generate(slice);
            if (!result.Success)
            {
                MessageDialog.Warn(this, result.ErrorMessage, AppPresentation.SqlEditorTitle);
                return;
            }

            List<string> existingNames = Tabs().Select(item => item.Name).ToList();
            string tabName = SqlRowCountGenerator.BuildTabName(tab.Name, existingNames);
            QueryTab created = AddTab(
                tabName,
                result.Sql,
                Guid.NewGuid().ToString("N"),
                DateTime.UtcNow,
                null,
                false,
                null,
                queryTarget: tab.QueryTarget,
                markDirty: true);
            NotifyQueryTabCreated(created, AppPresentation.RowCountTabCreatedNotice(created.Name));
            _status.Text = result.StrippedOrderBy
                ? AppPresentation.RowCountSqlCreatedOrderByStripped
                : AppPresentation.RowCountSqlCreated;
        }

        /// <summary>在 UI 线程捕获当前执行范围，执行查询并发布预览；失败保留旧快照。</summary>
        private void ExecuteActiveQueryToPreview()
        {
            if (!TryCaptureActiveQueryExecution(out QueryTab tab, out ConnectionProfileSnapshot connection,
                out string sqlText, out int start, out int length)) return;
            _sharedEditor.MarkExecuted(start, length);
            ExecuteQueryAndPublishPreview(tab, connection, sqlText);
        }

        /// <summary>捕获并校验当前查询后立即标记范围，再打开导入选项；确认后按导出上限执行，不改变已有预览。</summary>
        /// <remarks>仅在 UI 线程调用；取消选项或偏好保存失败不撤销标记，仍不查询、不创建工作簿。</remarks>
        private void ExecuteActiveQueryToExcel()
        {
            if (!TryCaptureActiveQueryExecution(out QueryTab tab, out ConnectionProfileSnapshot connection,
                out string sqlText, out int start, out int length)) return;
            _sharedEditor.MarkExecuted(start, length);
            ImportResultToExcel(tab, CreateQueryRequest(connection, sqlText, ExecutionPurpose.Export,
                _settings.Get(CoreSettings.MaxExportRows)));
        }

        /// <summary>在 UI 线程读取当前普通页的 SQL 范围和实际连接；校验失败时显示输入提示。</summary>
        /// <returns>已取得可执行片段和连接时为 true，结构页或无有效输入时为 false。</returns>
        private bool TryCaptureActiveQueryExecution(out QueryTab tab, out ConnectionProfileSnapshot connection,
            out string sqlText, out int start, out int length)
        {
            tab = ActiveTab;
            connection = null;
            sqlText = null;
            start = length = 0;
            if (tab != null && tab.IsStructure) return false;
            if (tab == null)
            {
                PromptNewQuery();
                return false;
            }

            if (!SqlEditorControl.TryGetExecutionSlice(tab.Document, out sqlText, out start, out length))
            {
                MessageDialog.Warn(this, "请输入 SQL。", AppPresentation.SqlEditorTitle);
                return false;
            }

            return TryValidateQueryInputs(out connection, sqlText);
        }

        /// <summary>读取结构并发布到专用页签，取消或失败时不覆盖已有快照。</summary>
        /// <remarks>在 UI 线程启动可取消目录操作。只在成功后创建或更新页签，不生成可执行 SQL。</remarks>
        private void ShowObjectStructure(object sender, DatabaseObjectEventArgs e)
        {
            DatabaseTableStructure structure = null;
            bool completed = RunQueryOperation(AppPresentation.TableStructureAction, true, async (progress, token) =>
            {
                IDatabaseMetadataProvider provider = _providers.GetById(e.Connection.ProviderId) as IDatabaseMetadataProvider;
                if (provider == null)
                    throw new NotSupportedException("当前连接不支持读取列目录。");
                ConnectionProfileSnapshot scoped = provider.CreateDatabaseSnapshot(e.Connection, e.DatabaseName);
                ReportQueryStage(progress, AppPresentation.ObjectStructureReading);
                structure = await provider.GetTableStructureAsync(scoped, e.DatabaseName, e.DatabaseObject, token);
                token.ThrowIfCancellationRequested();
                if (structure == null || structure.Columns.Count == 0)
                    throw new InvalidOperationException("数据库目录未返回该表或视图的列。请检查访问权限或刷新连接树后重试。");
                ReportQueryStage(progress, AppPresentation.ObjectStructurePublishing);
                await PublishQueryAsync(() =>
                {
                    BufferedQueryResult preview = TableStructurePreview.Create(structure.Columns);
                    QueryTab existing = Tabs().FirstOrDefault(tab => tab.MatchesStructure(e));
                    if (existing == null)
                        AddTab(e.DatabaseObject.Name, string.Empty, Guid.NewGuid().ToString("N"), DateTime.UtcNow, null, false, null, e, preview);
                    else
                    {
                        TabPage previousPage = _queryTabs.SelectedTab;
                        BufferedQueryResult previous = existing.Preview;
                        bool hadPreview = existing.HasPreview;
                        existing.Preview = preview;
                        existing.HasPreview = true;
                        try { SelectTab(existing); }
                        catch (Exception publicationError)
                        {
                            existing.Preview = previous;
                            existing.HasPreview = hadPreview;
                            try
                            {
                                _adjustingTabs = true;
                                try { _queryTabs.SelectedTab = previousPage; }
                                finally { _adjustingTabs = false; }
                                ShowActiveTab();
                            }
                            catch (Exception restoreError)
                            {
                                throw new AggregateException("表结构显示失败，恢复原预览时也发生错误。", publicationError, restoreError);
                            }
                            throw;
                        }
                    }
                    _status.Text = string.Format("已读取 {0:N0} 个字段；空白表示该信息未提供或未设置。", structure.Columns.Count);
                    ShowWorkspaceNotice(string.Format("已加载表结构（共 {0:N0} 个字段）", structure.Columns.Count));
                }, token);
            });
            if (completed && structure.Warnings.Count > 0)
                ShowError(new AggregateException("部分属性读取失败；已保留可用结构，相关属性留空。", structure.Warnings), "表结构已显示，部分属性读取失败。");
        }

        /// <summary>仅生成可编辑查询并绑定所点对象的连接和库，不查询数据或改变全局当前连接。</summary>
        /// <remarks>在 UI 线程创建普通 SQL 页签，每次操作都新建；用户补充分区等条件后自行执行。</remarks>
        private void ShowObjectData(object sender, DatabaseObjectEventArgs e)
        {
            RunQueryOperation(AppPresentation.TableDataAction, true, async (progress, token) =>
            {
                IDatabaseMetadataProvider provider = _providers.GetById(e.Connection.ProviderId) as IDatabaseMetadataProvider;
                if (provider == null) throw new NotSupportedException("当前连接不支持创建指定数据库的查询。");
                ConnectionProfileSnapshot scoped = provider.CreateDatabaseSnapshot(e.Connection, e.DatabaseName);
                ReportQueryStage(progress, AppPresentation.ObjectStructureReading);
                DatabaseTableStructure structure = await provider.GetTableStructureAsync(scoped, e.DatabaseName, e.DatabaseObject, token);
                token.ThrowIfCancellationRequested();
                ReportQueryStage(progress, AppPresentation.ObjectQueryPublishing);
                await PublishQueryAsync(() =>
                {
                    bool usedJdbcFallback;
                    string sql = BuildObjectQuerySql(structure, e, out usedJdbcFallback);
                    QueryTab tab = AddTab(e.DatabaseObject.Name, sql, Guid.NewGuid().ToString("N"), DateTime.UtcNow, null, false, null,
                        queryTarget: new DatabaseObjectEventArgs(scoped, e.DatabaseName, e.DatabaseObject));
                    NotifyQueryTabCreated(tab, AppPresentation.QueryTabCreatedNotice(tab.Name));
                    _status.Text = usedJdbcFallback ? AppPresentation.ObjectQueryCreatedJdbcFallback : AppPresentation.ObjectQueryCreated;
                }, token);
            });
        }

        /// <summary>从已读取的对象列目录生成 SELECT，不再启动嵌套进度或执行 SQL。</summary>
        private string BuildObjectQuerySql(
            DatabaseTableStructure structure,
            DatabaseObjectEventArgs e,
            out bool usedJdbcFallback)
        {
            usedJdbcFallback = false;
            if (structure == null || structure.Columns.Count == 0)
                throw new InvalidOperationException("数据库目录未返回该表或视图的列。请检查访问权限或刷新连接树后重试。");

            string fromName = DatabaseObjectSql.QualifiedNameForQuery(
                e.Connection.ProviderId,
                e.DatabaseName,
                e.DatabaseObject,
                out usedJdbcFallback);
            return DatabaseObjectSql.SelectColumns(e.Connection.ProviderId, fromName, structure.Columns);
        }

        /// <summary>执行只读预览，仅成功时一起发布结果与原始 SQL 快照；失败或取消保留旧快照。</summary>
        private void ExecuteQueryAndPublishPreview(QueryTab tab, ConnectionProfileSnapshot connection, string sqlText)
        {
            bool hadPreview = tab.HasPreview;
            try
            {
                int previewLimit = _settings.Get(CoreSettings.MaxPreviewRows);
                DataSourceRequest request = CreateQueryRequest(connection, sqlText, ExecutionPurpose.Preview, previewLimit);
                BufferedQueryResult result = _operationRunner.Run(
                    this, "执行", true,
                    (progress, token) => _queryBuffer.ExecuteAsync(request, Guid.NewGuid().ToString("N"), progress, token));
                tab.CancelTotalRowCount();
                tab.Preview = result;
                tab.PreviewSql = sqlText;
                tab.PreviewConnection = connection;
                tab.PreviewTotalRows = null;
                tab.PreviewTotalRowsError = null;
                tab.HasPreview = true;
                if (ActiveTab == tab)
                {
                    BindPreview(result);
                    EnsurePreviewVisible();
                }
                _status.Text = result.IsTruncated
                    ? string.Format(
                        "执行完成，共 {0:N0} 行，已达上限 {1:N0} 行并截断。可在设置中修改“预览最大行数”。",
                        result.RowCount,
                        previewLimit)
                    : string.Format("执行完成，共 {0:N0} 行。", result.RowCount);
                RefreshPreviewStatus();
                if (result.IsTruncated && _settings.Get(CoreSettings.AutoCountTruncatedPreview))
                {
                    StartTotalRowCount(tab);
                }
                ShowWorkspaceNotice(result.IsTruncated
                    ? string.Format("执行完成，共 {0:N0} 行（已达预览上限截断）", result.RowCount)
                    : string.Format("执行完成，共 {0:N0} 行", result.RowCount));
            }
            catch (OperationCanceledException)
            {
                if (!hadPreview)
                {
                    tab.HasPreview = false;
                    tab.Preview = null;
                    if (ActiveTab == tab)
                        _resultsSplit.Panel2Collapsed = true;
                }
                _status.Text = "执行已取消。";
            }
            catch (Exception)
            {
                if (!hadPreview)
                {
                    tab.HasPreview = false;
                    tab.Preview = null;
                    if (ActiveTab == tab)
                        _resultsSplit.Panel2Collapsed = true;
                }
                // SQL 执行失败已由进度窗保留消息，不再另弹错误详情。
                _status.Text = "执行失败。";
            }
            UpdateCommandAvailability();
        }

        /// <summary>按当前页签的预览元数据、筛选结果及后台统计状态刷新结果预览底栏。</summary>
        private void RefreshPreviewStatus()
        {
            if (_previewFooter == null || _previewFooter.IsDisposed) return;
            QueryTab tab = ActiveTab;
            if (tab == null || !tab.HasPreview || tab.Preview == null)
            {
                _previewSummary.Text = string.Empty;
                _previewRowCountLink.Visible = false;
                return;
            }

            bool filtered = _previewKeyword.Length > 0;
            if (tab.IsStructure)
            {
                _previewSummary.Text = filtered
                    ? string.Format("筛选 {0:N0} / {1:N0} 个字段", _previewVisibleRowCount, tab.Preview.RowCount)
                    : string.Format("共 {0:N0} 个字段", tab.Preview.RowCount);
                _previewRowCountLink.Visible = false;
                LayoutPreviewFooter();
                return;
            }

            string rowsPart = filtered
                ? string.Format("筛选 {0:N0} / {1:N0} 行", _previewVisibleRowCount, tab.Preview.RowCount)
                : (tab.Preview.IsTruncated
                    ? string.Format("已显示前 {0:N0} 行", tab.Preview.RowCount)
                    : string.Format("共 {0:N0} 行", tab.Preview.RowCount));
            string elapsedPart = tab.Preview.Elapsed.HasValue
                ? string.Format(System.Globalization.CultureInfo.CurrentCulture, " · 耗时 {0:0.00} 秒", tab.Preview.Elapsed.Value.TotalSeconds)
                : string.Empty;
            _previewSummary.Text = string.Format(
                "{0}{1} · {2:N0} 列{3}",
                rowsPart,
                tab.Preview.IsTruncated ? "（已截断）" : string.Empty,
                tab.Preview.Columns.Count,
                elapsedPart);

            bool showLink = tab.Preview.IsTruncated && !string.IsNullOrWhiteSpace(tab.PreviewSql);
            _previewRowCountLink.Visible = showLink;
            if (showLink)
            {
                string text;
                string tip;
                bool clickable = true;
                if (tab.IsCountingTotalRows)
                {
                    text = "正在统计总行数…（取消）";
                    tip = "正在后台统计完整查询总行数，不影响当前预览；点击取消。";
                }
                else if (tab.PreviewTotalRows.HasValue)
                {
                    text = string.Format("总行数：{0:N0}", tab.PreviewTotalRows.Value);
                    tip = string.Format(
                        "完整查询共 {0:N0} 行（当前预览显示前 {1:N0} 行）。",
                        tab.PreviewTotalRows.Value,
                        tab.Preview.RowCount);
                    clickable = false;
                }
                else if (!string.IsNullOrEmpty(tab.PreviewTotalRowsError))
                {
                    text = "总行数统计失败（重试）";
                    tip = "统计总行数失败：" + tab.PreviewTotalRowsError + "\r\n点击可重试。";
                }
                else
                {
                    text = "统计总行数";
                    tip = "点击在后台统计完整查询的总行数，不阻塞当前预览。";
                }

                _previewRowCountLink.Text = text;
                _previewRowCountLink.LinkArea = clickable ? new LinkArea(0, text.Length) : new LinkArea(0, 0);
                _previewRowCountLink.ForeColor = clickable ? AppPresentation.LinkColor : SystemColors.ControlText;
                _profileTip.SetToolTip(_previewRowCountLink, tip);
            }

            LayoutPreviewFooter();
        }

        private void RowCountLinkClick(object sender, EventArgs e)
        {
            QueryTab tab = ActiveTab;
            if (tab == null) return;
            if (tab.IsCountingTotalRows)
            {
                tab.CancelTotalRowCount();
                RefreshPreviewStatus();
            }
            else if (!tab.PreviewTotalRows.HasValue)
            {
                StartTotalRowCount(tab);
            }
        }

        /// <summary>针对已截断预览在后台静默执行 <c>COUNT(*)</c>，不阻塞当前预览或弹出模态窗口。</summary>
        private void StartTotalRowCount(QueryTab tab)
        {
            if (!tab.HasPreview || tab.Preview == null || !tab.Preview.IsTruncated
                || tab.PreviewConnection == null || string.IsNullOrWhiteSpace(tab.PreviewSql))
                return;

            tab.CancelTotalRowCount();
            SqlRowCountResult generated = SqlRowCountGenerator.Generate(tab.PreviewSql);
            if (!generated.Success)
            {
                tab.PreviewTotalRowsError = generated.ErrorMessage;
                RefreshPreviewStatus();
                return;
            }

            tab.PreviewTotalRows = null;
            tab.PreviewTotalRowsError = null;
            tab.IsCountingTotalRows = true;
            CancellationTokenSource cts = new CancellationTokenSource();
            tab.TotalRowCountCts = cts;
            RefreshPreviewStatus();

            _ = RunTotalRowCountAsync(tab, tab.PreviewConnection, generated.Sql, cts);
        }

        private async Task RunTotalRowCountAsync(
            QueryTab tab,
            ConnectionProfileSnapshot connection,
            string countSql,
            CancellationTokenSource cts)
        {
            long? total = null;
            Exception failure = null;
            try
            {
                total = await ExecuteTotalRowCountAsync(
                    connection,
                    countSql,
                    _settings.Get(CoreSettings.QueryTimeoutSeconds),
                    cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 用户取消或被新查询取代，不更新为错误。
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!ReferenceEquals(tab.TotalRowCountCts, cts)) return;
                    tab.IsCountingTotalRows = false;
                    tab.TotalRowCountCts = null;
                    cts.Dispose();
                    if (total.HasValue) tab.PreviewTotalRows = total.Value;
                    else if (failure != null) tab.PreviewTotalRowsError = failure.Message;
                    if (ActiveTab == tab) RefreshPreviewStatus();
                }));
            }
            catch (InvalidOperationException)
            {
                // 窗体在后台查询结束瞬间已销毁，忽略 UI 投递。
            }
        }

        private async Task<long> ExecuteTotalRowCountAsync(
            ConnectionProfileSnapshot connection,
            string countSql,
            int timeoutSeconds,
            CancellationToken cancellationToken)
        {
            DataSourceRequest request = new DataSourceRequest(
                connection,
                countSql,
                ExecutionPurpose.Export,
                rowLimit: 1,
                blockSize: 1,
                timeoutSeconds: timeoutSeconds);
            using (IDataResultStream stream = await _executionService.ExecuteAsync(
                request,
                Guid.NewGuid().ToString("N"),
                null,
                cancellationToken).ConfigureAwait(false))
            {
                ResultBlock block = await stream.ReadBlockAsync(1, cancellationToken).ConfigureAwait(false);
                if (block.RowCount == 0 || block.Values[0, 0] == null)
                    throw new InvalidOperationException("统计查询未返回行数。");
                return Convert.ToInt64(block.Values[0, 0]);
            }
        }

        /// <summary>两个预览入口共用的导入流程；选项确认后捕获可见排序缓存和配套 SQL，不再查询。</summary>
        /// <remarks>控件和 COM 均在宿主 UI 线程访问；交付前失败关闭新簿，交付后美化取消或失败保留结果。</remarks>
        private void ImportActivePreviewToExcel()
        {
            QueryTab tab = ActiveTab;
            if (tab == null || !tab.HasPreview || tab.Preview == null || tab.Preview.Columns.Count == 0) return;
            ImportResultToExcel(tab, null);
        }

        /// <summary>共用导入选项和新簿交付；直接执行使用本次结果，预览入口只取可见排序缓存。</summary>
        /// <param name="tab">捕获的来源页签，用于名称、预览缓存及 SQL 快照。</param>
        /// <param name="request">直接导入的不可变查询请求；为空时不查询数据库。</param>
        /// <remarks>选项取消不执行或创建工作簿；COM 经 UI 发布访问，交付前失败回滚新簿且不改变旧预览。</remarks>
        private void ImportResultToExcel(QueryTab tab, DataSourceRequest request)
        {
            bool allowSql = !tab.IsStructure;
            string[] labels = allowSql
                ? new[] { "同时把SQL代码保存在Excel中", AppPresentation.IncludeColumnCommentsOption, AppPresentation.IncludeColumnDataTypesOption }
                : new[] { AppPresentation.IncludeColumnCommentsOption, AppPresentation.IncludeColumnDataTypesOption };
            bool[] defaults = allowSql
                ? new[] { _settings.Get(CoreSettings.ExcelSaveSql), _settings.Get(CoreSettings.ExcelIncludeComments), _settings.Get(CoreSettings.ExcelIncludeDataTypes) }
                : new[] { _settings.Get(CoreSettings.ExcelIncludeComments), _settings.Get(CoreSettings.ExcelIncludeDataTypes) };
            if (!TextPromptDialog.TryShow(
                    this,
                    AppPresentation.PreviewImportAction,
                    "请输入目标工作表名称",
                    PreviewExportSheetName(ExcelOutputName(tab)),
                    labels,
                    defaults,
                    ValidateSheetName,
                    out string targetSheet,
                    out bool[] writeOptions,
                    tab.IsStructure ? null : CreateNameSuggestion(AiNameTargetKind.ExcelSheet,
                        PreviewExportSheetName(ExcelOutputName(tab)), request != null ? request.QueryText : tab.PreviewSql, null,
                        request == null && tab.Preview != null ? tab.Preview.Columns : null),
                    AppPresentation.ExcelWriteOptionsSectionTitle))
            {
                _status.Text = "已取消导入。";
                return;
            }
            bool writeSql = allowSql && writeOptions[0];
            int metadataOffset = allowSql ? 1 : 0;
            bool includeComments = writeOptions[metadataOffset];
            bool includeDataTypes = writeOptions[metadataOffset + 1];
            if (!SaveExcelOutputOptions(includeComments, includeDataTypes, allowSql ? (bool?)writeSql : null)) return;

            ExcelInterop.Workbook imported = null;
            bool started = false;
            try
            {
                BufferedQueryResult result = request == null ? VisiblePreviewResult(tab.Preview) : null;
                string sqlText = request == null ? tab.PreviewSql : request.QueryText;
                if (writeSql && sqlText == null)
                    throw new InvalidOperationException("当前预览缺少对应的 SQL 快照，请重新执行预览后再保存 SQL。");
                int sqlColumn = 0;
                long rows = 0;
                _operationRunner.Run(this, request == null ? AppPresentation.PreviewImportAction : AppPresentation.ExecuteImportAction, true, async (progress, token) =>
                {
                    started = true;
                    if (request != null)
                        result = await _queryBuffer.ExecuteAsync(request, Guid.NewGuid().ToString("N"), progress, token);
                    token.ThrowIfCancellationRequested();
                    if (result == null || result.Columns.Count == 0)
                        throw new InvalidOperationException("查询未返回可导入的结果列。");
                    await PublishQueryAsync(() =>
                    {
                        imported = WriteResultToNewWorkbook(targetSheet, result, includeComments, includeDataTypes,
                            writeSql ? sqlText : null, progress, token, out rows, out sqlColumn);
                    }, token);
                });
                started = false;
                string workbookName = imported.Name;
                SavedSqlBeautify beautify = writeSql ? BeautifySavedSql(imported, sqlColumn) : SavedSqlBeautify.Skipped;
                ActivateResultSheet(imported, targetSheet);
                if (beautify == SavedSqlBeautify.Failed)
                    return;
                ShowOutcome(
                    AppPresentation.PreviewImportAction,
                    DescribeExcelImportOutcome(workbookName, targetSheet, rows, result.IsTruncated, writeSql, beautify,
                        request == null ? (int?)null : request.RowLimit),
                    result.IsTruncated);
            }
            catch (OperationCanceledException)
            {
                _status.Text = "导入已取消。";
            }
            catch (Exception exception)
            {
                _status.Text = "导入失败。";
                // 进度内失败已保留完整详情；开窗前或交付后失败才另弹详情。
                if (!started) ShowError(exception, _status.Text);
            }
            finally { ReleaseOwnedComObject(imported); }
        }

        /// <summary>一次保存已确认的输出偏好。失败时显示错误详情并阻止本次输出。</summary>
        /// <param name="includeComments">三个导入入口共用的注释选项。</param>
        /// <param name="includeDataTypes">三个导入入口共用的类型选项。</param>
        /// <param name="saveSql">普通查询的 SQL 保存选项；结构页传空以保留原值。</param>
        /// <returns>偏好已持久保存时为 true。</returns>
        /// <remarks>在界面线程上确认选项后调用；取消选项窗不调用，后续输出取消或失败不撤回偏好。</remarks>
        private bool SaveExcelOutputOptions(bool includeComments, bool includeDataTypes, bool? saveSql = null)
        {
            Dictionary<string, object> values = new Dictionary<string, object>
            {
                { CoreSettings.ExcelIncludeComments.Key, includeComments },
                { CoreSettings.ExcelIncludeDataTypes.Key, includeDataTypes }
            };
            if (saveSql.HasValue)
                values.Add(CoreSettings.ExcelSaveSql.Key, saveSql.Value);
            try
            {
                _settings.SetMany(values);
                return true;
            }
            catch (Exception exception)
            {
                ShowError(exception, "选项保存失败。");
                return false;
            }
        }

        /// <summary>只美化本次写入的 SQL 任务列，不清理或重画其他列。</summary>
        /// <param name="workbook">已交付的新工作簿，借用且不释放，不隐式访问原工作簿。</param>
        /// <param name="column">刚写入的 SQL 任务列号，从 1 开始。</param>
        /// <returns>美化是否做完。失败时错误详情已经弹出。</returns>
        /// <remarks>
        /// 没有可美化的列时返回跳过，不把这次写入当成失败。取消或失败不撤销已经写入的结果和 SQL。
        /// 完成说明由调用方统一弹出；首行冻结和标签色仍按已有部分美化规则设置。
        /// </remarks>
        private SavedSqlBeautify BeautifySavedSql(ExcelInterop.Workbook workbook, int column)
        {
            if (column < 1) return SavedSqlBeautify.Skipped;
            bool started = false;
            try
            {
                ICollection<int> columns = new[] { column };
                int count = _taskReader.CountStyleColumns(workbook, columns);
                if (count == 0)
                    return SavedSqlBeautify.Skipped;
                _operationRunner.Run(
                    this,
                    "美化格式",
                    true,
                    async (progress, token) =>
                    {
                        started = true;
                        Task<int> formatting = null;
                        await PublishQueryAsync(() => formatting = _taskReader.FormatSqlSheet(workbook, progress, token, columns), token);
                        return await formatting;
                    });
                return SavedSqlBeautify.Done;
            }
            catch (OperationCanceledException)
            {
                return SavedSqlBeautify.Cancelled;
            }
            catch (Exception exception)
            {
                _status.Text = "美化失败。";
                // 进度内已有完整错误详情，避免再叠错误窗；结果工作簿仍保持交付。
                if (!started) ShowError(exception, _status.Text);
                return SavedSqlBeautify.Failed;
            }
        }

        /// <summary>组装导入完成句；只报告来源截断，不用后来设置的上限冒充执行时上限。</summary>
        /// <param name="workbookName">新建且未保存的工作簿名。</param>
        /// <param name="targetSheet">刚写入的结果表名。</param>
        /// <param name="rows">已写入的数据行数，不含标题。</param>
        /// <param name="truncated">预览来源已截断时为 true，筛选不改变该标志。</param>
        /// <param name="writeSql">这次是否把 SQL 写入了工作表 SQL。</param>
        /// <param name="beautify">本次 SQL 任务列的美化结果。失败不会走到这里。</param>
        /// <param name="exportLimit">直接执行时捕获的导出上限；预览导入为空。</param>
        /// <returns>与状态栏和确定框相同的一句。</returns>
        private static string DescribeExcelImportOutcome(
            string workbookName, string targetSheet, long rows, bool truncated, bool writeSql, SavedSqlBeautify beautify,
            int? exportLimit = null)
        {
            string extra = beautify == SavedSqlBeautify.Done
                ? "，已保存 SQL 并已美化本次 SQL 任务列"
                : beautify == SavedSqlBeautify.Cancelled
                    ? "，已保存 SQL，美化已取消"
                : writeSql
                    ? "，并已把 SQL 写入工作表 SQL"
                    : string.Empty;
            return string.Format("已导入新工作簿“{0}”的工作表“{1}”，共 {2:N0} 行{3}；工作簿保持打开且未保存。{4}",
                workbookName, targetSheet, rows, extra, !truncated ? string.Empty : exportLimit.HasValue
                    ? string.Format("查询结果已达导出上限 {0:N0} 行并截断，可在设置中修改“导入Excel最大行数”。", exportLimit.Value)
                    : "预览来源已截断。");
        }

        /// <summary>检查目标表名是否能直接用作 Excel 工作表名。</summary>
        /// <param name="name">已去掉首尾空白的名称。</param>
        /// <returns>可以写入时为空。否则是要留在输入窗上显示的说明。</returns>
        private static string ValidateSheetName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "请输入目标 Sheet 名称。";
            if (name.IndexOfAny(new[] { ':', '\\', '/', '?', '*', '[', ']' }) >= 0)
                return "目标 Sheet 名称不能包含下列字符：: \\ / ? * [ ]";
            if (name.Length > 31)
                return "目标 Sheet 名称不能超过 31 个字符。";
            if (name.StartsWith("'", StringComparison.Ordinal) || name.EndsWith("'", StringComparison.Ordinal))
                return "目标 Sheet 名称不能以单引号开头或结尾。";
            if (string.Equals(name, SqlSheetTaskReader.SqlSheetName, StringComparison.OrdinalIgnoreCase))
                return "目标 Sheet 不能命名为 SQL，这张表要留给批量刷新。";
            return null;
        }

        /// <summary>捕获执行目的、行数上限与当前分块、超时设置，不执行 SQL。</summary>
        private DataSourceRequest CreateQueryRequest(ConnectionProfileSnapshot connection, string sqlText, ExecutionPurpose purpose, int rowLimit)
        {
            return new DataSourceRequest(
                connection,
                sqlText,
                purpose,
                rowLimit,
                _settings.Get(CoreSettings.ResultBlockSize),
                _settings.Get(CoreSettings.QueryTimeoutSeconds));
        }

        /// <summary>取得页签绑定或全局当前连接，并检查 SQL 非空。失败时弹出说明并返回 false。</summary>
        /// <param name="connection">当前要执行的连接。检查失败时为 null。</param>
        /// <param name="sqlText">要检查的 SQL。为空时使用当前页签全文。</param>
        /// <returns>可以继续预览、保存或写入时为 true。</returns>
        /// <remarks>对象查询使用绑定快照，无须另设全局当前连接；普通查询无连接时沿用原有连接管理或设为当前的提示。</remarks>
        private bool TryValidateQueryInputs(out ConnectionProfileSnapshot connection, string sqlText = null)
        {
            connection = null;
            QueryTab tab = ActiveTab;
            if (tab == null)
            {
                PromptNewQuery();
                return false;
            }

            connection = QueryConnection();
            string sql = sqlText ?? tab.SqlText;
            string message = null;
            bool chooseInSidebar = false;
            if (connection == null)
            {
                chooseInSidebar = _connectionTree.HasConnectionProfiles;
                message = chooseInSidebar
                    ? AppPresentation.SetCurrentConnectionPrompt
                    : AppPresentation.NoConnectionPrompt;
            }
            else if (QuerySchemeNote.LacksStatement(sql)) message = "请输入 SQL。";
            if (message == null) return true;
            MessageDialog.Warn(this, message, AppPresentation.SqlEditorTitle);
            // 提示要求在左侧列表操作，左栏收起时一并展开。
            if (chooseInSidebar) SetSidebarVisible(true);
            return false;
        }

        /// <summary>生成的对象查询使用创建时绑定的连接快照；普通查询继续跟随连接树，不静默切换来源。</summary>
        private ConnectionProfileSnapshot QueryConnection()
        {
            QueryTab tab = ActiveTab;
            return tab != null && tab.QueryTarget != null ? tab.QueryTarget.Connection : _connectionTree.ExecutionConnection();
        }

        /// <summary>在宿主 UI 线程把预览写到新簿；成功返回即交付，失败或取消关闭未交付新簿。</summary>
        /// <param name="sheetName">已经整理过的工作表名。</param>
        /// <param name="result">当前页已经查出的预览。调用方保证有列。</param>
        /// <param name="includeComments">是否写入 comment 行。</param>
        /// <param name="includeDataTypes">是否写入 CLR 类型行。</param>
        /// <param name="sqlText">预览 SQL 快照；空引用表示不保存 SQL。</param>
        /// <param name="progress">进度窗。写入器按块报告。</param>
        /// <param name="cancellationToken">交付前检查取消；取消时不保留新簿。</param>
        /// <param name="rows">实际写入行数，不含标题。</param>
        /// <param name="sqlColumn">本次保存的 SQL 任务列，未保存时为零。</param>
        /// <returns>保持打开未保存的新簿；调用方拥有取得的引用，但不得在成功时关闭。</returns>
        /// <remarks>借用 Application 和原活动簿，不释放共享 RCW；始终恢复本次修改的显示状态。</remarks>
        private ExcelInterop.Workbook WriteResultToNewWorkbook(
            string sheetName,
            BufferedQueryResult result,
            bool includeComments,
            bool includeDataTypes,
            string sqlText,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            out long rows,
            out int sqlColumn)
        {
            rows = 0;
            sqlColumn = 0;
            if (_workbook == null) throw new InvalidOperationException("请先打开或创建一个 Excel 工作簿。");
            ExcelInterop.Application application = _workbook.Application;
            ExcelInterop.Workbook original = null;
            ExcelInterop.Workbook created = null;
            ExcelInterop.Workbooks workbooks = null;
            bool delivered = false;
            bool restoreScreen = false;
            bool previousScreen = true;
            bool restoreAlerts = false;
            bool previousAlerts = true;
            try
            {
                original = application.ActiveWorkbook;
                previousScreen = application.ScreenUpdating;
                restoreScreen = true;
                application.ScreenUpdating = false;
                previousAlerts = application.DisplayAlerts;
                restoreAlerts = true;
                application.DisplayAlerts = false;

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new OperationProgress
                {
                    Stage = OperationStage.Preparing,
                    TargetSheetName = sheetName,
                    Message = "正在创建新工作簿…",
                    IsIndeterminate = true
                });
                workbooks = application.Workbooks;
                created = workbooks.Add(ExcelInterop.XlWBATemplate.xlWBATWorksheet);
                RenameFirstSheet(created, sheetName);
                rows = _writer.WriteResult(
                    created,
                    sheetName,
                    result,
                    SheetWriteOptions.EntireUsedRange(includeComments, includeDataTypes),
                    progress,
                    cancellationToken,
                    Guid.NewGuid().ToString("N"));
                cancellationToken.ThrowIfCancellationRequested();
                if (sqlText != null)
                {
                    progress?.Report(new OperationProgress
                    {
                        Stage = OperationStage.Writing, TargetSheetName = "SQL",
                        Message = "正在保存本次结果的 SQL 快照…", IsIndeterminate = true
                    });
                    sqlColumn = _taskReader.WriteTaskColumn(created, sheetName, sqlText);
                }
                cancellationToken.ThrowIfCancellationRequested();
                ActivateResultSheet(created, sheetName);
                created.Saved = false;
                progress?.Report(new OperationProgress
                {
                    Stage = OperationStage.Completed,
                    TargetSheetName = sheetName,
                    Message = "结果已导入新工作簿，工作簿保持打开且未保存。",
                    Percent = 100,
                    IsIndeterminate = false
                });
                delivered = true;
                return created;
            }
            finally
            {
                if (!delivered)
                {
                    CloseWorkbook(created);
                    ActivateWorkbook(original);
                }
                ReleaseOwnedComObject(workbooks);
                if (restoreAlerts)
                {
                    try
                    {
                        application.DisplayAlerts = previousAlerts;
                    }
                    catch (COMException)
                    {
                        // 清理时恢复提示失败不能盖住原来的导入异常。
                    }
                    catch (InvalidComObjectException)
                    {
                    }
                }

                if (restoreScreen)
                {
                    try
                    {
                        application.ScreenUpdating = previousScreen;
                    }
                    catch (COMException)
                    {
                        // 清理时恢复重画失败不能盖住原来的导入异常。
                    }
                    catch (InvalidComObjectException)
                    {
                    }
                }

            }
        }

        /// <summary>把第一张工作表改成目标名，使写入器复用它而不是再追加一张。</summary>
        /// <param name="workbook">新建工作簿，借用且不释放。</param>
        /// <param name="sheetName">合法的工作表名。</param>
        private static void RenameFirstSheet(ExcelInterop.Workbook workbook, string sheetName)
        {
            ExcelInterop.Sheets sheets = null;
            ExcelInterop.Worksheet first = null;
            try
            {
                sheets = workbook.Worksheets;
                first = sheets[1] as ExcelInterop.Worksheet;
                if (first == null) throw new InvalidOperationException("新建的工作簿没有工作表。");
                if (!string.Equals(first.Name, sheetName, StringComparison.OrdinalIgnoreCase))
                    first.Name = sheetName;
            }
            finally
            {
                ReleaseOwnedComObject(first);
                ReleaseOwnedComObject(sheets);
            }
        }

        /// <summary>激活交付的新簿结果表；仅释放本次取得的表及集合引用，不分离共享 RCW。</summary>
        private static void ActivateResultSheet(ExcelInterop.Workbook workbook, string sheetName)
        {
            ExcelInterop.Sheets sheets = null;
            ExcelInterop.Worksheet sheet = null;
            try
            {
                workbook.Activate();
                sheets = workbook.Worksheets;
                sheet = sheets[sheetName] as ExcelInterop.Worksheet;
                if (sheet == null) throw new InvalidOperationException("新工作簿中没有结果工作表。");
                sheet.Activate();
            }
            finally
            {
                ReleaseOwnedComObject(sheet);
                ReleaseOwnedComObject(sheets);
            }
        }

        /// <summary>仅归还本组件本次取得的一份 COM 引用，不强制分离可能共享的 RCW。</summary>
        private static void ReleaseOwnedComObject(object value)
        {
            if (value == null || !Marshal.IsComObject(value)) return;
            try { Marshal.ReleaseComObject(value); }
            catch (InvalidComObjectException)
            {
                // 清理时对象已经由宿主释放，无需再次归还。
            }
        }

        /// <summary>清理尚未交付的新工作簿，不保存并归还本次取得的 COM 引用。</summary>
        /// <param name="workbook">要关掉的工作簿。调用后不得再使用。</param>
        private static void CloseWorkbook(ExcelInterop.Workbook workbook)
        {
            if (workbook == null) return;
            try
            {
                workbook.Close(false);
            }
            catch (COMException)
            {
                // 清理时宿主可能已关闭或拒绝关闭；仍归还引用，不覆盖原来的失败。
            }
            catch (InvalidComObjectException)
            {
            }
            finally
            {
                ReleaseOwnedComObject(workbook);
            }
        }

        /// <summary>未交付导入失败或取消时回到原活动工作簿。</summary>
        /// <param name="workbook">导入前活动簿，借用不释放；为空或已关闭时忽略恢复。</param>
        private static void ActivateWorkbook(ExcelInterop.Workbook workbook)
        {
            if (workbook == null) return;
            try
            {
                workbook.Activate();
            }
            catch (COMException)
            {
                // 清理时原簿已关闭，不覆盖原导入异常。
            }
            catch (InvalidComObjectException)
            {
            }
        }

        /// <summary>取得 Excel 输出共用的基础名称，避免将脚本文件名直接当作工作表或工作簿名。</summary>
        /// <param name="tab">当前查询或结构页签，不修改其名称或保存状态。</param>
        /// <returns>普通查询去掉末尾一个 SQL 脚本扩展名；结构页签保留真实显示名称。</returns>
        private static string ExcelOutputName(QueryTab tab)
        {
            string name = (tab.Name ?? string.Empty).Trim();
            return !tab.IsStructure && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4)
                : name;
        }

        /// <summary>把页签名称整理成工作表名。去掉 Excel 不允许的字符，最长 31 个字符。</summary>
        /// <param name="name">输出基础名称。</param>
        /// <returns>可直接用作工作表名。空名称或 SQL 时返回「预览」。</returns>
        private static string PreviewExportSheetName(string name)
        {
            string value = name ?? string.Empty;
            char[] invalid = { ':', '\\', '/', '?', '*', '[', ']' };
            for (int index = 0; index < invalid.Length; index++)
                value = value.Replace(invalid[index].ToString(), string.Empty);
            value = value.Trim().Trim('\'');
            if (value.Length > 31)
                value = value.Substring(0, 31).Trim().Trim('\'');
            if (value.Length == 0 || string.Equals(value, SqlSheetTaskReader.SqlSheetName, StringComparison.OrdinalIgnoreCase))
                return "预览";
            return value;
        }

        /// <summary>写入 SQL 之后的美化结果。失败时错误详情已经弹出，调用方不再提示写入成功。</summary>
        private enum SavedSqlBeautify
        {
            /// <summary>没有可美化的列，或本次没有可用的列号。</summary>
            Skipped,

            /// <summary>本次 SQL 任务列已美化。</summary>
            Done,

            /// <summary>用户取消了美化。结果和 SQL 已经写入。</summary>
            Cancelled,

            /// <summary>美化抛错。错误详情已显示。</summary>
            Failed
        }

    }
}
