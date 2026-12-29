using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>管理 SQL 文件、最近历史与文件树操作；文件读写错误交由界面边界展示。</summary>
    public sealed partial class QueryEditorForm
    {
        /// <summary>左键点中树上的 SQL 文件时打开或切到对应页签。</summary>
        private void SchemeFileChosen(object sender, EventArgs e)
        {
            OpenSqlFile(_schemeTree.OpenFilePath);
        }

        /// <summary>把磁盘上的 SQL 文件打开到页签。同一路径已经打开时只切换过去，不自动执行。</summary>
        /// <param name="path">文件完整路径。</param>
        private void OpenSqlFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            QueryTab existing = FindTab(path);
            if (existing != null)
            {
                try { SelectTab(existing); }
                catch (Exception exception) { ShowError(exception, "切换查询方案失败。"); return; }
                return;
            }
            RunQueryOperation(AppPresentation.OpenRecentQueryTitle, false, async (progress, token) =>
            {
                ReportQueryStage(progress, AppPresentation.OpenRecentQueryReading);
                await Task.Yield();
                QueryProfile profile = await Task.Run(() => _queries.GetById(path));
                if (profile == null) throw new FileNotFoundException("这个查询方案文件已经不在。", path);
                ReportQueryStage(progress, AppPresentation.OpenRecentQueryPublishing);
                await PublishQueryAsync(() => PublishSqlFile(profile), token);
            });
        }

        /// <summary>在 UI 线程发布已读取方案并定位文件树。</summary>
        private void PublishSqlFile(QueryProfile profile)
        {
            QuerySchemeNote.TryRead(profile.QueryText, out _, out _, out string createdBy, out DateTime createdUtc, out _, out _);
            QueryTab existing = FindTab(profile.Id);
            if (existing != null)
            {
                if (ActiveTab != existing)
                {
                    SelectTab(existing);
                    _status.Text = "已打开文件。";
                }

                return;
            }

            AddTab(profile.Name, profile.QueryText, profile.Id, createdUtc, null, true, createdBy);
            _status.Text = "已打开文件。";
        }

        /// <summary>保存当前页签；没有页签、取消或校验失败时不写文件，页签保持打开。</summary>
        private void SaveQuery()
        {
            SaveTab(ActiveTab);
        }

        /// <summary>把指定页签的 SQL 写入选定文件夹，成功后移除对应快照。改到别的路径时另存，不删除原文件。</summary>
        /// <param name="tab">要保存的页签。为空时提示新建查询。</param>
        /// <returns>已经写入文件时为 true。取消、校验失败或没有页签时为 false。</returns>
        private bool SaveTab(QueryTab tab)
        {
            if (tab != null && tab.IsStructure) return false;
            if (tab == null)
            {
                PromptNewQuery();
                return false;
            }

            if (ActiveTab != tab)
                SelectTab(tab);
            if (!TryValidateQueryInputs(out ConnectionProfileSnapshot connection)) return false;
            if (_queries.GetRoots().Count == 0)
            {
                MessageDialog.Info(this, "请先新建文件夹或导入 SQL 查询目录。", "保存文件");
                // 新建和导入入口只在左栏，收起时一并展开。
                SetSidebarVisible(true);
                return false;
            }

            string initialFolder = string.Empty;
            if (tab.IsPersisted)
            {
                string currentFolder = Path.GetDirectoryName(tab.Id);
                if (_schemeTree.IsInsideRoots(currentFolder))
                    initialFolder = currentFolder;
            }

            string initialName = SqlFileName(string.IsNullOrWhiteSpace(tab.Name) ? "新文件" : tab.Name);
            if (!SqlFileSaveDialog.TryShow(this, _queries, initialFolder, initialName, out string folder, out string fileName,
                CreateNameSuggestion(AiNameTargetKind.SqlFile, tab.Name, tab.SqlText)))
            {
                _status.Text = "已取消保存文件。";
                return false;
            }

            string destination = Path.Combine(folder, fileName);
            bool sameFile = tab.IsPersisted && string.Equals(NormalizePath(tab.Id), NormalizePath(destination), StringComparison.OrdinalIgnoreCase);
            if (sameFile && tab.HasDraft && !ConfirmDraftOverwrite(tab)) return false;
            bool overwritten = File.Exists(destination) && !sameFile;
            if (overwritten)
            {
                string question = string.Format("文件“{0}”已存在，是否覆盖？", fileName);
                if (Tabs().Any(other => other != tab && other.IsDirty
                    && string.Equals(other.Id, destination, StringComparison.OrdinalIgnoreCase)))
                    question += Environment.NewLine + "该文件在另一个页签中有未保存修改。覆盖后该页签会关闭，这些修改只保留在“最近查询”。";
                bool overwrite = MessageDialog.Confirm(
                    this,
                    question,
                    "保存文件",
                    MessageKind.Question,
                    true);
                if (!overwrite)
                {
                    _status.Text = "已取消覆盖保存。";
                    return false;
                }

                if (!CloseTabs(destination, false, tab)) return false;
            }

            string person = CurrentPerson();
            ReadCreator(tab, destination, out string createdBy, out DateTime createdUtc);
            string connectionName = string.IsNullOrWhiteSpace(connection.Name) ? "未选择" : connection.Name;
            string appliedSql = QuerySchemeNote.Apply(
                tab.SqlText,
                fileName,
                connectionName,
                createdBy,
                createdUtc,
                person,
                DateTime.UtcNow);
            if (ActiveTab == tab) _sharedEditor.SqlText = appliedSql;
            else tab.SqlText = appliedSql;
            string sql = tab.SqlText;
            try
            {
                _queries.Save(new QueryProfile { Id = destination, Name = fileName, QueryText = sql });
            }
            catch (Exception exception)
            {
                ShowError(exception, "保存文件失败。");
                return false;
            }

            tab.Id = destination;
            tab.Name = fileName;
            tab.CreatedUtc = createdUtc;
            tab.CreatedBy = createdBy;
            tab.SavedSql = sql;
            if (tab.HasDraft)
            {
                try
                {
                    _recentQueries.Remove(tab.PageId);
                    tab.HasDraft = false;
                }
                catch (Exception exception)
                {
                    MessageDialog.Error(this, new InvalidOperationException(AppPresentation.QueryHistoryWriteFailed, exception));
                }
                tab.DraftBaseline = tab.HasDraft ? QueryHistoryStore.Fingerprint(sql) : null;
            }
            tab.IsPersisted = true;
            RefreshTabTitle(tab);
            ReloadSchemeTree();
            _schemeTree.SetOpenFile(destination);
            _status.Text = overwritten ? "文件已覆盖保存。" : "文件已保存。";
            ShowWorkspaceNotice(overwritten ? "已覆盖保存：" + fileName : "已保存：" + fileName);
            return true;
        }

        /// <summary>决定这次保存写进说明里的创建人和创建时间。已有说明或已有文件时不回填当前用户。</summary>
        /// <param name="tab">正在保存的页签。</param>
        /// <param name="destination">目标文件路径。</param>
        /// <param name="createdBy">沿用的创建人。没有记录时为空。</param>
        /// <param name="createdUtc">沿用的创建时间（UTC）。第一次保存时取现在。</param>
        private void ReadCreator(QueryTab tab, string destination, out string createdBy, out DateTime createdUtc)
        {
            if (QuerySchemeNote.TryRead(tab.SqlText, out _, out _, out createdBy, out createdUtc, out _, out _))
            {
                if (createdUtc == default(DateTime)) createdUtc = DateTime.UtcNow;
                return;
            }

            QueryProfile existing = null;
            try
            {
                if (File.Exists(destination)) existing = _queries.GetById(destination);
            }
            catch (Exception)
            {
                existing = null;
            }

            if (existing != null && QuerySchemeNote.TryRead(existing.QueryText, out _, out _, out createdBy, out createdUtc, out _, out _))
            {
                if (createdUtc == default(DateTime)) createdUtc = DateTime.UtcNow;
                return;
            }

            if (tab.IsPersisted)
            {
                createdBy = tab.CreatedBy ?? string.Empty;
                createdUtc = tab.CreatedUtc == default(DateTime) ? DateTime.UtcNow : tab.CreatedUtc;
                return;
            }

            createdBy = CurrentPerson();
            createdUtc = DateTime.UtcNow;
        }

        /// <summary>组装命名弹窗的 AI命名入口；没有 AI 模型助手或没有 SQL 语句时返回 null，弹窗不显示命名条。</summary>
        /// <param name="kind">命名目标：SQL 文件或 Excel 工作表。</param>
        /// <param name="currentName">当前名称。</param>
        /// <param name="sql">已知 SQL；为 null 时需提供 <paramref name="loadSql"/>。</param>
        /// <param name="loadSql">点击 AI命名后再在后台读取 SQL，例如未打开的磁盘文件。</param>
        /// <param name="columns">预览结果列，仅取字段名与注释，不含数据行。</param>
        private AiNameSuggestionRequest CreateNameSuggestion(AiNameTargetKind kind, string currentName, string sql,
            Func<CancellationToken, Task<string>> loadSql = null, IReadOnlyList<ResultColumn> columns = null)
        {
            if (sql == null ? loadSql == null : QuerySchemeNote.LacksStatement(sql)) return null;
            return new AiNameSuggestionRequest
            {
                Assistant = _assistant,
                Settings = _settings,
                Context = new AiNameSuggestionContext
                {
                    Kind = kind, CurrentName = currentName, SqlText = sql, LoadSqlAsync = loadSql, PreviewColumns = columns
                }
            };
        }

        /// <summary>重命名当前页签。已保存的方案只改名称，不把编辑器里尚未保存的 SQL 写回磁盘。</summary>
        private void RenameQuery()
        {
            RenameTab(ActiveTab);
        }

        /// <summary>修改页签标题。已保存时只移动文件，不把尚未保存的 SQL 写回。</summary>
        /// <param name="tab">要重命名的页签。为空时提示新建查询。</param>
        private void RenameTab(QueryTab tab)
        {
            if (tab == null)
            {
                PromptNewQuery();
                return;
            }

            if (ActiveTab != tab)
                SelectTab(tab);
            if (!TextPromptDialog.TryShow(this,
                tab.IsStructure ? AppPresentation.TableStructureRenameTitle : "重命名文件",
                tab.IsStructure ? AppPresentation.TableStructureRenamePrompt : "请输入文件名",
                tab.Name, out string queryName,
                tab.IsStructure ? null : CreateNameSuggestion(AiNameTargetKind.SqlFile, tab.Name, tab.SqlText)))
            {
                _status.Text = "已取消重命名。";
                return;
            }

            queryName = tab.IsStructure ? queryName.Trim() : SqlFileName(queryName);
            if (!tab.IsStructure && (queryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || queryName == ".sql"))
            {
                MessageDialog.Warn(this, "文件名不能包含 \\ / : * ? \" < > |。", "重命名文件");
                return;
            }

            if (string.Equals(queryName, tab.Name, StringComparison.CurrentCultureIgnoreCase))
                return;

            if (!tab.IsPersisted)
            {
                tab.Name = queryName;
                RefreshTabTitle(tab);
                _status.Text = tab.IsStructure ? AppPresentation.TableStructureRenamed : "文件已重命名。";
                ShowWorkspaceNotice("已重命名：" + queryName);
                return;
            }

            string destination = Path.Combine(Path.GetDirectoryName(tab.Id) ?? string.Empty, queryName);
            if (File.Exists(destination) && !string.Equals(NormalizePath(destination), NormalizePath(tab.Id), StringComparison.OrdinalIgnoreCase))
            {
                bool overwrite = MessageDialog.Confirm(
                    this,
                    string.Format("文件“{0}”已存在，是否覆盖？", queryName),
                    "重命名文件",
                    MessageKind.Question,
                    true);
                if (!overwrite)
                {
                    _status.Text = "已取消重命名。";
                    return;
                }

                if (!CloseTabs(destination, false, tab)) return;
                try
                {
                    _queries.Delete(destination);
                }
                catch (Exception exception)
                {
                    ShowError(exception, "重命名文件失败。");
                    return;
                }
            }

            try
            {
                _queries.Move(tab.Id, destination);
            }
            catch (Exception exception)
            {
                ShowError(exception, "重命名文件失败。");
                return;
            }

            tab.Id = destination;
            tab.Name = queryName;
            RefreshTabTitle(tab);
            ReloadSchemeTree();
            _schemeTree.SetOpenFile(destination);
            _status.Text = "文件已重命名。";
            ShowWorkspaceNotice("已重命名：" + queryName);
        }

        /// <summary>删除指定 SQL 文件，并关掉打开着的对应页签。</summary>
        /// <param name="path">文件完整路径。</param>
        /// <param name="name">确认框里显示的文件名。</param>
        private void DeleteSqlFile(string path, string name)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!MessageDialog.Confirm(this, "确定删除文件“" + name + "”吗？", "删除文件", MessageKind.Warning, true))
                return;
            QueryTab open = FindTab(path);
            if (open != null && !CommitClosingDrafts(new[] { open })) return;
            try
            {
                _queries.Delete(path);
            }
            catch (Exception exception)
            {
                ShowError(exception, "删除文件失败。");
                return;
            }

            if (open != null) RemoveTab(open);
            ReloadSchemeTree();
            QueryTab active = ActiveTab;
            _schemeTree.SetOpenFile(active != null && active.IsPersisted ? active.Id : null);
            _status.Text = "文件已删除。";
            ShowWorkspaceNotice("已删除文件：" + name);
        }

        /// <summary>在释放编辑器前读取最终文本。整窗询问全部通过后才按最后编辑顺序一次提交。</summary>
        private bool CommitClosingDrafts(IReadOnlyList<QueryTab> tabs)
        {
            try
            {
                var changes = new List<QueryHistoryStore.Entry>();
                foreach (QueryTab tab in tabs.OrderByDescending(item => item.EditOrder))
                {
                    if (tab.IsStructure || tab.Page == null) continue;
                    string sql = tab.SqlText;
                    if (sql == tab.SavedSql || QuerySchemeNote.LacksStatement(sql))
                    {
                        if (tab.HasDraft) changes.Add(new QueryHistoryStore.Entry { Id = tab.PageId });
                        continue;
                    }
                    changes.Add(new QueryHistoryStore.Entry
                    {
                        Id = tab.PageId,
                        Name = tab.Name, Sql = sql, Path = tab.IsPersisted ? tab.Id : null,
                        Baseline = tab.IsPersisted ? tab.DraftBaseline ?? QueryHistoryStore.Fingerprint(tab.SavedSql) : null
                    });
                }
                _recentQueries.Commit(changes);
                if (tabs.Count == 1) tabs[0].HasDraft = changes.Count != 0 && changes[0].Sql != null;
                return true;
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, new InvalidOperationException("未能更新最近查询快照。", exception));
                return MessageDialog.Confirm(this, "放弃本次快照更新并继续关闭？未保存的修改可能丢失。",
                    "最近查询", MessageKind.Warning, true);
            }
        }

        /// <summary>只恢复编辑文本。原文件可用时保留保存位置和比较基线，不恢复连接或执行 SQL。</summary>
        private void RestoreRecentQuery(string id)
        {
            try
            {
                if (_queryTabs.TabCount != 0) return;
                var draft = _recentQueries.GetAll().FirstOrDefault(item => item.Id == id);
                if (draft == null) { RefreshQueryHistory(); return; }
                QueryProfile source = null;
                if (!string.IsNullOrEmpty(draft.Path))
                {
                    try
                    {
                        if (_schemeTree.IsInsideRoots(Path.GetDirectoryName(draft.Path)))
                            source = _queries.GetById(draft.Path);
                    }
                    catch (Exception exception)
                    {
                        ShowError(exception, "原文件读取失败，将恢复为独立草稿。");
                    }
                    if (source != null && QueryHistoryStore.Fingerprint(source.QueryText) != draft.Baseline)
                        MessageDialog.Warn(this, "原文件已变化，当前恢复的是关闭时的快照，不会自动覆盖原文件。", "最近查询");
                }
                QuerySchemeNote.TryRead(draft.Sql, out _, out _, out string creator, out DateTime created, out _, out _);
                QueryTab tab = AddTab(draft.Name, draft.Sql, source?.Id ?? Guid.NewGuid().ToString("N"),
                    created, null, source != null, creator);
                tab.PageId = draft.Id;
                tab.HasDraft = true;
                tab.DraftBaseline = draft.Baseline;
                tab.SavedSql = SqlEditorControl.ToExternalNewlines(source?.QueryText ?? string.Empty);
                RefreshTabTitle(tab);
                _status.Text = source == null && !string.IsNullOrEmpty(draft.Path)
                    ? "原文件不可用，请将恢复的查询另存为新文件。" : "已恢复最近查询，未执行 SQL。";
                ShowWorkspaceNotice("已恢复最近查询：" + draft.Name);
            }
            catch (Exception exception)
            {
                ShowError(exception, "恢复最近查询失败。");
            }
        }

        /// <summary>保存到原位置前重新读取文件，保护恢复前或编辑期间发生的外部修改。</summary>
        private bool ConfirmDraftOverwrite(QueryTab tab)
        {
            try
            {
                QueryProfile current = _queries.GetById(tab.Id);
                if (current != null && QueryHistoryStore.Fingerprint(current.QueryText) == tab.DraftBaseline) return true;
                return MessageDialog.Confirm(this, current == null ? "原文件已不存在，是否重新创建？" : "原文件已变化，确定用当前查询覆盖？",
                    "保存文件", MessageKind.Warning, true);
            }
            catch (Exception exception)
            {
                ShowError(exception, "无法核对原文件，请另存查询。");
                return false;
            }
        }

        /// <summary>首页移除只写历史状态，失败时保留界面并显示异常详情。</summary>
        private void RemoveRecentQuery(string id)
        {
            try
            {
                _recentQueries.Remove(id);
                RefreshQueryHistory();
                ShowWorkspaceNotice("已移除最近查询记录");
            }
            catch (Exception exception)
            {
                ShowError(exception, "移除最近记录失败。");
            }
        }

        /// <summary>忽略自动生成的说明，限制列表标签长度，不裁剪实际恢复内容。</summary>
        private static string DraftSummary(string sql)
        {
            string body = QuerySchemeNote.WithoutLeadingNote(sql).TrimStart();
            if (body.Length > 160)
                body = body.Substring(0, char.IsHighSurrogate(body[159]) ? 159 : 160) + "…";
            return body.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }

        /// <summary>首页展示快照摘要，不扫描文件目录或读取原文件。</summary>
        private void RefreshQueryHistory()
        {
            try
            {
                _queryHistory.SetItems(_recentQueries.GetAll().Select((item, index) => new RecentHistoryList.Entry
                {
                    Id = item.Id, Title = item.Name, Detail = item.Path ?? item.Name,
                    Subtitle = DraftSummary(item.Sql),
                    Utc = item.ClosedUtc.ToUniversalTime(), BatchOrder = index
                }));
            }
            catch (Exception exception)
            {
                ShowError(exception, "读取最近记录失败。");
            }
        }

        /// <summary>读取当前 Windows 用户名，以及 Excel 或 WPS 选项里的用户名。</summary>
        /// <returns>拼好的修改人。表格用户名读不出来时只保留 Windows 用户名，不中断保存。</returns>
        private string CurrentPerson()
        {
            string spreadsheet = string.Empty;
            try
            {
                if (_workbook != null && _workbook.Application != null)
                    spreadsheet = _workbook.Application.UserName;
            }
            catch (Exception)
            {
                // 表格进程读不出用户名时仍继续保存，修改人只保留 Windows 用户名。
            }

            return QuerySchemeNote.FormatPerson(Environment.UserName, spreadsheet);
        }

        /// <summary>保证文件名以 <c>.sql</c> 结尾。</summary>
        /// <param name="name">用户输入或页签标题。</param>
        /// <returns>带扩展名的文件名。</returns>
        private static string SqlFileName(string name)
        {
            string value = (name ?? string.Empty).Trim();
            if (!value.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                value += ".sql";
            return value;
        }

        /// <summary>把路径收成比较用的完整路径。无效路径原样返回。</summary>
        /// <param name="path">文件或文件夹路径。</param>
        /// <returns>去掉末尾分隔符的完整路径。</returns>
        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return path;
            }
        }

        /// <summary>重画 SQL 文件树。没有根文件夹时显示居中的新建和导入按钮。</summary>
        private void ReloadSchemeTree()
        {
            _schemeTree.Reload();
            bool empty = _queries.GetRoots().Count == 0;
            _schemeEmpty.Visible = empty;
            _schemeTree.Visible = !empty;
            if (!empty) return;
            _schemeEmpty.BringToFront();
            PlaceSchemeEmptyButtons();
        }

        /// <summary>首屏打开或常驻复用时异步枚举 SQL 根目录与记忆展开节点，零阻塞开窗。</summary>
        private void ReloadSchemeTreeAsync()
        {
            _schemeTree.ReloadAsync(empty =>
            {
                _schemeEmpty.Visible = empty;
                _schemeTree.Visible = !empty;
                if (!empty) return;
                _schemeEmpty.BringToFront();
                PlaceSchemeEmptyButtons();
            });
        }

        /// <summary>在树上右键。点在节点上时选中该项。空白处只显示新建、导入和刷新。</summary>
        private void SchemeTreeMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            if (!ReferenceEquals(sender, _schemeTree))
            {
                _schemeBlankMenu.Show((Control)sender, e.Location);
                return;
            }

            TreeNode node = _schemeTree.MenuNode;
            if (node == null)
            {
                _schemeBlankMenu.Show(_schemeTree, e.Location);
                return;
            }

            bool folder = node.Tag as string == "root" || node.Tag as string == "dir";
            if (!folder)
            {
                _schemeFileMenu.Show(_schemeTree, e.Location);
                return;
            }

            _schemeRemoveItem.Visible = node.Tag as string == "root";
            _schemeFolderMenu.Show(_schemeTree, e.Location);
        }

        /// <summary>选择父文件夹后新建一个空文件夹，并把它加为根。</summary>
        private void CreateRootFolder()
        {
            string createdName;
            using (FolderBrowserDialog browser = new FolderBrowserDialog())
            {
                browser.Description = "选择新文件夹的位置";
                browser.ShowNewFolderButton = true;
                if (browser.ShowDialog(this) != DialogResult.OK) return;
                if (!TextPromptDialog.TryShow(this, "新建文件夹", "请输入文件夹名称", "SQL", out string name))
                    return;
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrWhiteSpace(name))
                {
                    MessageDialog.Warn(this, "文件夹名称不能包含 \\ / : * ? \" < > |。", "新建文件夹");
                    return;
                }

                createdName = name.Trim();
                string path = Path.Combine(browser.SelectedPath, createdName);
                if (Directory.Exists(path))
                {
                    MessageDialog.Warn(this, "这个位置已经有同名文件夹。", "新建文件夹");
                    return;
                }

                try
                {
                    Directory.CreateDirectory(path);
                    if (!_queries.TryAddRoot(path, out string error))
                    {
                        MessageDialog.Info(this, error, "新建文件夹");
                        return;
                    }
                }
                catch (Exception exception)
                {
                    ShowError(exception, "新建文件夹失败。");
                    return;
                }
            }

            ReloadSchemeTree();
            _status.Text = "已新建文件夹。";
            ShowWorkspaceNotice("已新建 SQL 目录：" + createdName);
        }

        /// <summary>先查找常见软件的 SQL 目录。没有可导入的，或用户选择手动时，再打开文件夹选择框。</summary>
        private void ImportRootFolder()
        {
            IReadOnlyList<KnownSqlFolder> found;
            try
            {
                SqlScriptFolderProbe probe = new SqlScriptFolderProbe();
                found = _operationRunner.Run(
                    this,
                    "查找 SQL 目录",
                    true,
                    (progress, token) => Task.Run(
                        () => probe.Find(_queries.GetRoots(), progress, token),
                        token));
            }
            catch (OperationCanceledException)
            {
                _status.Text = "已取消导入。";
                return;
            }
            catch (Exception)
            {
                _status.Text = "查找 SQL 目录失败。";
                return;
            }

            if (found.Count > 0)
            {
                DialogResult choice = MessageDialog.Show(this, new MessageOptions
                {
                    Kind = MessageKind.Question,
                    Title = "导入SQL查询目录（文件夹）",
                    Body = "选择要加入的 SQL 文件夹，原文件不会移动。",
                    CheckItems = found.Cast<object>().ToList(),
                    RequireCheckMessage = "请至少勾选一个文件夹。",
                    Buttons = new[]
                    {
                        new MessageButton("确定", DialogResult.OK),
                        new MessageButton("手动选择", DialogResult.Retry),
                        new MessageButton("取消", DialogResult.Cancel)
                    }
                }, out IReadOnlyList<object> selectedItems);
                if (choice == DialogResult.Cancel)
                {
                    _status.Text = "已取消导入。";
                    return;
                }

                if (choice == DialogResult.OK)
                {
                    AddImportedRoots(selectedItems.Cast<KnownSqlFolder>().ToList());
                    return;
                }
            }

            BrowseImportFolder();
        }

        /// <summary>把勾中的目录加为根。重复的按现有规则跳过并说明。</summary>
        /// <param name="folders">用户勾中的目录。</param>
        private void AddImportedRoots(IReadOnlyList<KnownSqlFolder> folders)
        {
            int added = 0;
            foreach (KnownSqlFolder folder in folders)
            {
                try
                {
                    if (_queries.TryAddRoot(folder.Path, out string error))
                    {
                        added++;
                        continue;
                    }

                    MessageDialog.Info(this, error, "导入SQL查询目录（文件夹）");
                }
                catch (Exception exception)
                {
                    ShowError(exception, "导入失败。");
                    break;
                }
            }

            if (added == 0) return;
            ReloadSchemeTree();
            _status.Text = added == 1 ? "已导入文件夹。" : "已导入 " + added + " 个文件夹。";
            ShowWorkspaceNotice(added == 1 ? "已导入 SQL 目录" : "已导入 " + added + " 个 SQL 目录");
        }

        /// <summary>打开文件夹选择框，把选中的已有文件夹加为根。</summary>
        private void BrowseImportFolder()
        {
            using (FolderBrowserDialog browser = new FolderBrowserDialog())
            {
                browser.Description = "选择要导入的 SQL 查询目录";
                browser.ShowNewFolderButton = false;
                if (browser.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    if (!_queries.TryAddRoot(browser.SelectedPath, out string error))
                    {
                        MessageDialog.Info(this, error, "导入SQL查询目录（文件夹）");
                        return;
                    }
                }
                catch (Exception exception)
                {
                    ShowError(exception, "导入失败。");
                    return;
                }
            }

            ReloadSchemeTree();
            _status.Text = "已导入文件夹。";
            ShowWorkspaceNotice("已导入 SQL 目录");
        }

        /// <summary>在选中的文件夹下新建子文件夹并展开它。</summary>
        private void CreateChildFolder()
        {
            TreeNode node = _schemeTree.SelectedNode;
            if (node == null) return;
            if (!TextPromptDialog.TryShow(this, "新建子文件夹", "请输入文件夹名称", "新建文件夹", out string name))
                return;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrWhiteSpace(name))
            {
                MessageDialog.Warn(this, "文件夹名称不能包含 \\ / : * ? \" < > |。", "新建子文件夹");
                return;
            }

            string path = Path.Combine(node.Name, name.Trim());
            if (Directory.Exists(path))
            {
                MessageDialog.Warn(this, "这个位置已经有同名文件夹。", "新建子文件夹");
                return;
            }

            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception exception)
            {
                ShowError(exception, "新建子文件夹失败。");
                return;
            }

            _schemeTree.RefreshDirectory(node);
            if (!node.IsExpanded) node.Expand();
            _status.Text = "已新建子文件夹。";
            ShowWorkspaceNotice("已新建子文件夹：" + name.Trim());
        }

        /// <summary>用资源管理器选中树节点，不存在时明确提示。</summary>
        private void RevealSchemeNode()
        {
            TreeNode node = _schemeTree.SelectedNode;
            bool directory = node != null && (node.Tag as string == "root" || node.Tag as string == "dir");
            string path = node?.Name;
            if (string.IsNullOrWhiteSpace(path)) return;
            bool exists = directory ? Directory.Exists(path) : File.Exists(path);
            if (!exists)
            {
                MessageDialog.Warn(this, directory ? "这个文件夹已经不在。" : "这个文件已经不在。", "打开所在位置");
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select,\"" + path + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                ShowError(exception, "打开所在位置失败。");
            }
        }

        /// <summary>把右键的根文件夹从列表拿掉，不删除磁盘文件，也不关页签。</summary>
        private void RemoveRootFolder()
        {
            TreeNode node = _schemeTree.SelectedNode;
            if (node == null || node.Tag as string != "root") return;
            if (!MessageDialog.Confirm(
                this,
                "确定从列表移除文件夹“" + node.Text + "”吗？磁盘上的文件不会删除。",
                "移除",
                MessageKind.Warning,
                true))
                return;
            try
            {
                _queries.RemoveRoot(node.Name);
            }
            catch (Exception exception)
            {
                ShowError(exception, "移除文件夹失败。");
                return;
            }

            ReloadSchemeTree();
            _status.Text = "已移除文件夹。";
            ShowWorkspaceNotice("已移除目录：" + node.Text);
        }

        /// <summary>打开右键命中的 SQL 文件。</summary>
        private void OpenMenuFile()
        {
            string path = _schemeTree.SelectedNode?.Name;
            if (path != null) OpenSqlFile(path);
        }

        /// <summary>重命名右键命中的 SQL 文件；已经打开时改那一页，否则只改文件名。</summary>
        private void RenameMenuFile()
        {
            string path = _schemeTree.SelectedNode?.Name;
            if (path == null) return;
            QueryTab tab = FindTab(path);
            if (tab != null)
            {
                RenameTab(tab);
                return;
            }

            if (!TextPromptDialog.TryShow(this, "重命名文件", "请输入文件名", Path.GetFileName(path), out string queryName,
                CreateNameSuggestion(AiNameTargetKind.SqlFile, Path.GetFileName(path), null,
                    token => Task.Run(() => { QueryProfile profile = _queries.GetById(path); return profile == null ? string.Empty : profile.QueryText; }, token))))
            {
                _status.Text = "已取消重命名。";
                return;
            }

            queryName = SqlFileName(queryName);
            if (queryName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || queryName == ".sql")
            {
                MessageDialog.Warn(this, "文件名不能包含 \\ / : * ? \" < > |。", "重命名文件");
                return;
            }

            string destination = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, queryName);
            if (string.Equals(NormalizePath(destination), NormalizePath(path), StringComparison.OrdinalIgnoreCase))
                return;
            if (File.Exists(destination))
            {
                bool overwrite = MessageDialog.Confirm(
                    this,
                    string.Format("文件“{0}”已存在，是否覆盖？", queryName),
                    "重命名文件",
                    MessageKind.Question,
                    true);
                if (!overwrite) return;
                if (!CloseTabs(destination, false, null)) return;
            }

            string originalPath = path;
            try
            {
                if (File.Exists(destination))
                    _queries.Delete(destination);
                _queries.Move(originalPath, destination);
            }
            catch (Exception exception)
            {
                ShowError(exception, "重命名文件失败。");
                return;
            }

            ReloadSchemeTree();
            _status.Text = "文件已重命名。";
            ShowWorkspaceNotice("已重命名：" + queryName);
        }

        /// <summary>删除右键命中的 SQL 文件。</summary>
        private void DeleteMenuFile()
        {
            string path = _schemeTree.SelectedNode?.Name;
            if (path != null) DeleteSqlFile(path, Path.GetFileName(path));
        }

        /// <summary>让树选中当前已保存文件。未保存或没有页签时取消选中，且不打开文件。</summary>
        /// <param name="tab">当前页签。为空表示编辑区是空的。</param>
        private void SyncProfileSelection(QueryTab tab)
        {
            try { _schemeTree.SetOpenFile(tab != null && tab.IsPersisted ? tab.Id : null); }
            catch (Exception exception) { ShowError(exception, "查询页签已显示，但文件树定位失败。"); }
        }

    }
}
