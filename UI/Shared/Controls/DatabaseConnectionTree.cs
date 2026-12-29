using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Providers;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using DB2Sheet.UI.Settings;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>数据库连接树。查询窗体和批量刷新窗体共用当前连接、图标和右键菜单。</summary>
    /// <remarks>
    /// 当前连接写入 <c>session.activeConnectionId</c>，打开窗体时不重新连接也能显示。
    /// 设为当前连接和刷新连接根各打开一次数据源验证并更新库缓存；展开连接根与数据库优先命中持久缓存。
    /// 展开数据库只加载架构列表；展开架构不连库，直接展示「表」「视图」两个惰性分组；展开分组才按架构和种类查询对象。
    /// 表和视图分组在加载前只显示名称，加载完成后在名称后用灰色写出个数。对象列表仅在进程内缓存复用。
    /// 当前连接根用浅蓝底、左侧高亮竖条和「当前」标签；鼠标选中用浅灰底和正文色，不用系统深蓝。竖条和标签在选中时仍在。
    /// 展开状态按调用方传入的会话项记住，查询窗和批量刷新各记各的。
    /// 当前连接和它正在使用的库是同一份状态。另一窗体改了当前连接后，本控件只按方案里写下的库名刷新高亮，不重新打开数据源。
    /// 双击表或视图与查看数据菜单共用 <see cref="ObjectDataRequested"/>，由宿主生成查询，不自动执行。
    /// 控件订阅仓储和设置事件，释放时取消订阅，并释放树图标和字体。
    /// 查询窗表/视图菜单带图标，其余节点和未订阅对象操作的批量刷新窗保持原菜单。
    /// 查询窗可按已加载目录筛选。筛选只改可见节点，不打开数据源，也不把这次展开写入会话。
    /// 表和视图只在树中显示名称，注释保留在悬浮提示中。
    /// </remarks>
    public sealed class DatabaseConnectionTree : UserControl
    {

        /// <summary>达到这个数量才为填入节点单独显示进度窗，并按这个个数分批让出界面。</summary>
        private const int ObjectNodeBatchSize = 200;

        private readonly IConnectionProfileRepository _connections;
        private readonly IProviderRegistry _providers;
        private readonly IDataSourceExecutionService _executionService;
        private readonly IOperationRunner _operationRunner;
        private readonly ISettingsStore _settings;
        private readonly IJdbcEnvironmentStore _jdbcEnvironment;
        private readonly Action _openJdbcEnvironment;
        private readonly SettingDefinition<string> _expansionSetting;
        private readonly DatabaseTreeCatalogCache _catalogCache;
        private readonly TreeView _tree;
        private readonly ImageList _images;
        private readonly ContextMenuStrip _nodeMenu;
        private readonly ContextMenuStrip _blankMenu;
        private readonly ContextMenuStrip _copyMenu;
        private readonly ContextMenuStrip _catalogNodeMenu;
        private readonly ContextMenuStrip _objectMenu;
        private readonly List<Image> _menuImages = new List<Image>();
        private Font _activeNameFont;
        private ConnectionProfileSnapshot _activeConnection;
        private string _activeDatabase;

        /// <summary>当前连接最近一次读出的库列表。点连接根时据此回到默认库，不必再连库，也不受筛选隐藏节点影响。</summary>
        private IReadOnlyList<DatabaseMetadata> _listedDatabases;

        /// <summary><see cref="_listedDatabases"/> 所属的连接方案标识。与当前连接不同时视为还没读过列表。</summary>
        private string _listedConnectionId;
        private int _suppressTargetNotify;
        private bool _savingActiveId;
        private bool _savingExpansion;
        private bool _disposed;
        private bool _suppressExpansionSave;
        private bool _restoreStarted;
        private bool _restoringFromCache;
        private bool _filtering;
        private bool _filterView;
        private bool _filterApplying;
        private int _filterSuspendDepth;
        private string _filterKeyword = string.Empty;
        private readonly HashSet<TreeNode> _expandedBefore = new HashSet<TreeNode>();
        private readonly List<HiddenTreeNode> _hiddenNodes = new List<HiddenTreeNode>();
        private readonly List<GroupChildSnapshot> _groupSnapshots = new List<GroupChildSnapshot>();
        private readonly Dictionary<TreeNode, List<DatabaseObjectMetadata>> _pendingMatches =
            new Dictionary<TreeNode, List<DatabaseObjectMetadata>>();

        /// <summary>创建连接树并恢复已记住的当前连接；查询窗按自身展开设置选择工作区样式，不影响其他宿主。</summary>
        /// <param name="connections">连接方案仓储。</param>
        /// <param name="providers">数据源提供程序注册表。</param>
        /// <param name="executionService">连接测试服务。</param>
        /// <param name="operationRunner">打开连接或读取目录时使用的进度窗体运行器。</param>
        /// <param name="settings">当前连接标识的会话设置。</param>
        /// <param name="jdbcEnvironment">本机 Java 路径，传给连接编辑窗做 JDBC 检查。</param>
        /// <param name="openJdbcEnvironment">编辑窗退出后导航 JDBC 环境的操作，由宿主保持正确模态所有者。</param>
        /// <param name="expansionSetting">本窗记住展开节点的会话项。查询窗和批量刷新各传各的。</param>
        /// <param name="catalogCache">库与架构持久化缓存及对象内存缓存；为空时创建仅进程内缓存。</param>
        public DatabaseConnectionTree(
            IConnectionProfileRepository connections,
            IProviderRegistry providers,
            IDataSourceExecutionService executionService,
            IOperationRunner operationRunner,
            ISettingsStore settings,
            IJdbcEnvironmentStore jdbcEnvironment,
            Action openJdbcEnvironment,
            SettingDefinition<string> expansionSetting,
            DatabaseTreeCatalogCache catalogCache = null)
        {
            _connections = connections ?? throw new ArgumentNullException(nameof(connections));
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _jdbcEnvironment = jdbcEnvironment ?? throw new ArgumentNullException(nameof(jdbcEnvironment));
            _openJdbcEnvironment = openJdbcEnvironment;
            _expansionSetting = expansionSetting ?? throw new ArgumentNullException(nameof(expansionSetting));
            _catalogCache = catalogCache ?? new DatabaseTreeCatalogCache((string)null, null);

            Dock = DockStyle.Fill;
            _images = DatabaseTreeImageCatalog.CreateImageList();
            _tree = new DatabaseTreeView
            {
                Dock = DockStyle.Fill,
                DrawMode = TreeViewDrawMode.OwnerDrawText,
                HideSelection = false,
                ImageList = _images,
                ShowNodeToolTips = true,
                BorderStyle = BorderStyle.None,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            Controls.Add(_tree);

            _nodeMenu = BuildNodeMenu();
            _blankMenu = BuildBlankMenu();
            _copyMenu = BuildCopyMenu();
            _catalogNodeMenu = BuildCatalogNodeMenu();
            _objectMenu = BuildObjectMenu();
            _tree.DrawNode += TreeDrawNode;
            _tree.NodeMouseClick += TreeNodeMouseClick;
            _tree.MouseDown += TreeSurfaceMouseDown;
            _tree.MouseUp += TreeMouseUp;
            _tree.NodeMouseDoubleClick += TreeNodeMouseDoubleClick;
            _tree.BeforeExpand += TreeBeforeExpand;
            _tree.AfterExpand += TreeAfterExpand;
            _tree.AfterCollapse += TreeAfterCollapse;
            _tree.AfterSelect += TreeAfterSelect;
            _connections.Changed += ConnectionsChanged;
            _settings.Changed += SettingsChanged;
            Disposed += ControlDisposed;

            RestoreActiveConnection();
            Reload(null);
        }

        /// <summary>状态说明变化时触发。查询窗体用来更新底部状态栏。</summary>
        public event EventHandler NoticeChanged;

        /// <summary>用户主动完成的成功操作触发，供宿主展示非阻塞顶部轻提示；初始化与缓存恢复不触发。</summary>
        public event EventHandler<string> ActionNoticeRequested;

        /// <summary>在连接树上按下鼠标时触发。查询窗用来清掉执行标记。节点和空白都算。</summary>
        public event System.Windows.Forms.MouseEventHandler SurfaceClicked;

        /// <summary>把树上的按下转给宿主。</summary>
        private void TreeSurfaceMouseDown(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            System.Windows.Forms.MouseEventHandler handler = SurfaceClicked;
            if (handler != null) handler(this, e);
        }

        /// <summary>选中的连接根节点变化时触发，供宿主启用菜单。</summary>
        public event EventHandler SelectionChanged;

        /// <summary>当前连接或它正在使用的库变化时触发。执行和查询补全都读这份状态。</summary>
        public event EventHandler ActiveConnectionChanged;

        /// <summary>双击表/视图或选择查看数据时触发，宿主仅生成查询，不执行数据读取。</summary>
        public event EventHandler<DatabaseObjectEventArgs> ObjectDataRequested;

        /// <summary>仅在宿主订阅时为表和视图提供查看列目录的右键入口。</summary>
        /// <remarks>事件在 UI 线程触发；宿主负责打开目录连接、显示结果和处理取消。</remarks>
        public event EventHandler<DatabaseObjectEventArgs> ObjectStructureRequested;

        /// <summary>连接刷新成功，或某个库的表目录重新读完时触发。数据库名为空表示丢掉该连接下的全部分目录缓存。</summary>
        /// <remarks>树不读取列。查询窗丢掉对应补全目录；若丢掉的仍是当前背景，再读一次。</remarks>
        public event EventHandler<DatabaseCatalogReloadedEventArgs> CatalogReloaded;

        /// <summary>获取最近一条状态说明。</summary>
        public string Notice { get; private set; }

        /// <summary>获取当前连接方案。没有当前连接时为空。</summary>
        public ConnectionProfileSnapshot ActiveConnection => _activeConnection;

        /// <summary>获取当前连接正在使用的库。还没有库时为空。</summary>
        public string ActiveDatabaseName => _activeDatabase;

        /// <summary>获取是否至少保存了一个连接方案。</summary>
        /// <remarks>执行前用来区分提示：没有方案时指向连接管理新建，有方案但未设当前连接时指向左侧列表右键。</remarks>
        public bool HasConnectionProfiles => _connections.GetAll().Count > 0;

        /// <summary>获取是否选中了连接根节点。</summary>
        public bool HasSelectedConnection => SelectedConnectionNode != null;

        /// <summary>获取执行查询应使用的连接。当前连接正在使用某个库时，切换到该库。</summary>
        /// <returns>可执行的连接快照。没有当前连接时为空。</returns>
        public ConnectionProfileSnapshot ExecutionConnection()
        {
            if (_activeConnection == null) return null;
            if (string.IsNullOrWhiteSpace(_activeDatabase)) return _activeConnection;
            IDatabaseMetadataProvider provider = _providers.GetById(_activeConnection.ProviderId) as IDatabaseMetadataProvider;
            if (provider == null) return _activeConnection;
            try
            {
                return provider.CreateDatabaseSnapshot(_activeConnection, _activeDatabase);
            }
            catch (Exception)
            {
                // 切库快照失败时仍用当前连接执行，不把目录问题当成没有连接。
                return _activeConnection;
            }
        }

        /// <summary>把当前连接正在使用的库改成这个名称。与现在相同则不通知。</summary>
        /// <param name="databaseName">库名。空表示这条连接还没有库。</param>
        /// <remarks>必须在界面线程调用。不打开数据源。名称变化时触发 <see cref="ActiveConnectionChanged"/>。</remarks>
        private void UseDatabase(string databaseName)
        {
            databaseName = string.IsNullOrWhiteSpace(databaseName) ? null : databaseName.Trim();
            if (string.Equals(_activeDatabase, databaseName, StringComparison.OrdinalIgnoreCase))
            {
                _activeDatabase = databaseName;
                return;
            }

            _activeDatabase = databaseName;
            ApplyTreeVisualState();
            if (_suppressTargetNotify == 0)
                ActiveConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>方案里已经写下的库名。没有时为空，不连库。</summary>
        /// <param name="connection">连接方案。没有时返回空。</param>
        /// <returns>数据库参数或 JDBC 目录。两边都没有时为空。</returns>
        private static string ProfileDatabaseName(ConnectionProfileSnapshot connection)
        {
            if (connection == null) return null;
            string database = connection.GetValue(DatabaseParameterKeys.Database);
            if (!string.IsNullOrWhiteSpace(database)) return database.Trim();
            database = connection.GetValue(JdbcParameterKeys.Catalog);
            return string.IsNullOrWhiteSpace(database) ? null : database.Trim();
        }

        /// <summary>在刚读出的库列表里确定当前连接正在使用的库。</summary>
        /// <param name="connection">当前连接方案。</param>
        /// <param name="databases">这次读出的库。为空时当作没有库。</param>
        /// <returns>
        /// 能对上方案库名的那一个；否则是数据源标出的连接默认库（JDBC URL 里指定的库）；
        /// 再否则列表只有一个库时用它；最后用方案库名，方案没写库名时为空。
        /// </returns>
        private static string ChooseListedDatabase(
            ConnectionProfileSnapshot connection,
            IReadOnlyList<DatabaseMetadata> databases)
        {
            string written = ProfileDatabaseName(connection);
            string only = null;
            string matched = null;
            string connectionDefault = null;
            int count = 0;
            if (databases != null)
            {
                foreach (DatabaseMetadata database in databases)
                {
                    if (database == null || string.IsNullOrWhiteSpace(database.Name)) continue;
                    string name = database.Name.Trim();
                    count++;
                    only = name;
                    if (database.IsConnectionDefault) connectionDefault = name;
                    if (!string.IsNullOrEmpty(written) &&
                        string.Equals(name, written, StringComparison.OrdinalIgnoreCase))
                        matched = name;
                }
            }

            if (matched != null) return matched;
            if (connectionDefault != null) return connectionDefault;
            if (count == 1) return only;
            return written;
        }

        /// <summary>记下当前连接这次读出的库列表，并按 <see cref="ChooseListedDatabase"/> 确定正在使用的库。</summary>
        /// <param name="connection">读出列表的连接。已不是当前连接时忽略，避免异步读取晚到覆盖别的连接。</param>
        /// <param name="databases">这次读出的库。</param>
        /// <remarks>必须在界面线程调用。设为当前连接、刷新、展开加载数据库和恢复连接树读出列表后都走这里，不另外连库。</remarks>
        private void AdoptListedDatabases(ConnectionProfileSnapshot connection, IReadOnlyList<DatabaseMetadata> databases)
        {
            if (connection == null || !string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase))
                return;
            _listedConnectionId = connection.Id;
            _listedDatabases = databases;
            UseDatabase(ChooseListedDatabase(connection, databases));
        }

        /// <summary>按已保存连接配置重建折叠的根节点并恢复当前连接标记，不连接数据库；供常驻窗口隐藏重置使用。</summary>
        internal void ResetToFoldedRoots()
        {
            if (_disposed) return;
            _filterKeyword = string.Empty;
            _filtering = false;
            _filterView = false;
            _expandedBefore.Clear();
            _hiddenNodes.Clear();
            _groupSnapshots.Clear();
            _pendingMatches.Clear();
            _listedDatabases = null;
            _listedConnectionId = null;

            string prevId = _activeConnection?.Id;
            string prevDb = _activeDatabase;
            RestoreActiveConnection();
            ReloadCore(null);
            if (!string.Equals(prevId, _activeConnection?.Id, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prevDb, _activeDatabase, StringComparison.OrdinalIgnoreCase))
            {
                ActiveConnectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>打开新建连接对话框并保存。</summary>
        public void CreateConnection()
        {
            using (ConnectionProfileEditForm editor = new ConnectionProfileEditForm(
                _providers, _executionService, _operationRunner, _connections, _jdbcEnvironment))
            {
                DialogResult result = editor.ShowDialog(FindForm());
                if (editor.JdbcSettingsRequested)
                {
                    _openJdbcEnvironment?.Invoke();
                    return;
                }
                if (result != DialogResult.OK || editor.Profile == null) return;
                _connections.Save(editor.Profile);
                _catalogCache.InvalidateConnection(editor.Profile.Id);
                Reload(editor.Profile.Id);
                SetNotice("连接方案已创建。");
                RaiseActionNotice("已创建连接：" + editor.Profile.Name);
            }
        }

        /// <summary>编辑当前选中的连接根节点。</summary>
        public void EditSelectedConnection()
        {
            ConnectionProfileSnapshot selected = SelectedConnectionNode;
            if (selected == null) return;
            bool wasActive = string.Equals(_activeConnection?.Id, selected.Id, StringComparison.OrdinalIgnoreCase);
            using (ConnectionProfileEditForm editor = new ConnectionProfileEditForm(
                _providers, _executionService, _operationRunner, _connections, _jdbcEnvironment, selected))
            {
                DialogResult result = editor.ShowDialog(FindForm());
                if (editor.JdbcSettingsRequested)
                {
                    _openJdbcEnvironment?.Invoke();
                    return;
                }
                if (result != DialogResult.OK || editor.Profile == null) return;
                _connections.Save(editor.Profile);
                _catalogCache.InvalidateConnection(editor.Profile.Id);
                Reload(editor.Profile.Id);
                ConnectionProfileSnapshot updated = _connections.GetById(editor.Profile.Id);
                if (wasActive && updated != null) OpenDatabaseCatalog(updated, "设为当前连接");
                else
                {
                    SetNotice("连接方案已更新。");
                    RaiseActionNotice("已更新连接：" + editor.Profile.Name);
                }
            }
        }

        /// <summary>删除当前选中的连接方案。</summary>
        public void DeleteSelectedConnection()
        {
            ConnectionProfileSnapshot selected = SelectedConnectionNode;
            if (selected == null) return;
            if (!MessageDialog.Confirm(
                FindForm(),
                "确定删除连接方案“" + selected.Name + "”吗？",
                "删除连接方案",
                MessageKind.Warning,
                true))
                return;
            _connections.Delete(selected.Id);
            _catalogCache.InvalidateConnection(selected.Id);
            NotifyCatalogReloaded(selected.Id, null);
            if (string.Equals(_activeConnection?.Id, selected.Id, StringComparison.OrdinalIgnoreCase))
            {
                _activeConnection = null;
                _activeDatabase = null;
                RememberActiveConnection(null);
                ActiveConnectionChanged?.Invoke(this, EventArgs.Empty);
            }
            Reload(null);
            SetNotice("连接方案已删除。");
            RaiseActionNotice("已删除连接：" + selected.Name);
        }

        /// <summary>把选中的连接设为当前连接。打开一次并读出库列表后才生效。</summary>
        public void SetSelectedAsCurrent()
        {
            ConnectionProfileSnapshot selected = SelectedConnectionNode;
            if (selected == null) return;
            OpenDatabaseCatalog(selected, "设为当前连接");
        }

        /// <summary>刷新选中连接的库列表。没有选中连接时只重载连接方案，不打开数据源。</summary>
        public void RefreshSelected()
        {
            ConnectionProfileSnapshot selected = SelectedConnectionNode;
            if (selected == null)
            {
                Reload(null);
                return;
            }

            OpenDatabaseCatalog(selected, "刷新连接");
        }

        /// <summary>按已经加载的目录筛选可见节点。空白关键字恢复筛选前的树。</summary>
        /// <param name="keyword">连接名、库名、架构名、对象名或对象注释中的一段。首尾空白会去掉。</param>
        /// <remarks>
        /// 必须在界面线程调用。不打开数据源。尚未展开的库保持原样，名称未命中则整枝不显示。
        /// 某一组命中达到 <see cref="ObjectNodeBatchSize"/> 时，用「加载表和视图」进度窗分批建节点。
        /// 筛选期间的展开不写入会话。取消或填入失败时恢复筛选前的树。
        /// </remarks>
        public void ApplyFilter(string keyword)
        {
            if (_disposed) return;
            keyword = (keyword ?? string.Empty).Trim();
            if (keyword.Length == 0)
            {
                if (!_filtering) return;
                _filterKeyword = string.Empty;
                if (_filterSuspendDepth > 0)
                {
                    _filtering = false;
                    return;
                }

                if (_filterView) RestoreFilterStructure();
                _filtering = false;
                _expandedBefore.Clear();
                return;
            }

            _filterKeyword = keyword;
            if (_filterSuspendDepth > 0)
            {
                _filtering = true;
                return;
            }

            if (!_filtering)
            {
                _filtering = true;
                CaptureExpansion();
            }

            if (_filterApplying) return;
            StartApplyFilterView();
        }

        private ConnectionProfileSnapshot SelectedConnectionNode
        {
            get
            {
                TreeNode node = _tree.SelectedNode;
                return node != null && node.Parent == null
                    ? node.Tag as ConnectionProfileSnapshot
                    : null;
            }
        }

        private void SetNotice(string message)
        {
            Notice = message ?? string.Empty;
            NoticeChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>向宿主发送非阻塞操作完成提示，仅在用户主动操作成功时调用。</summary>
        private void RaiseActionNotice(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            ActionNoticeRequested?.Invoke(this, message);
        }

        private void RestoreActiveConnection()
        {
            string id = _settings.Get(CoreSettings.ActiveConnectionId);
            if (string.IsNullOrWhiteSpace(id))
            {
                _activeConnection = null;
                _activeDatabase = null;
                return;
            }

            ConnectionProfileSnapshot connection = _connections.GetById(id);
            if (connection == null)
            {
                _activeConnection = null;
                _activeDatabase = null;
                RememberActiveConnection(null);
                return;
            }

            _activeConnection = connection;
            _activeDatabase = ProfileDatabaseName(connection);
        }

        private void RememberActiveConnection(ConnectionProfileSnapshot connection)
        {
            _savingActiveId = true;
            try
            {
                _settings.Set(CoreSettings.ActiveConnectionId, connection?.Id ?? string.Empty);
            }
            finally
            {
                _savingActiveId = false;
            }
        }

        private void SettingsChanged(object sender, EventArgs e)
        {
            if (_savingActiveId || _savingExpansion || _disposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ApplyExternalActiveConnection));
                return;
            }
            ApplyExternalActiveConnection();
        }

        /// <summary>另一窗体改了当前连接时，只更新高亮，不重新测试。</summary>
        private void ApplyExternalActiveConnection()
        {
            if (_disposed) return;
            string id = _settings.Get(CoreSettings.ActiveConnectionId);
            if (string.Equals(id, _activeConnection?.Id, StringComparison.OrdinalIgnoreCase)) return;
            if (string.IsNullOrWhiteSpace(id))
            {
                _activeConnection = null;
                _activeDatabase = null;
            }
            else
            {
                _activeConnection = _connections.GetById(id);
                _activeDatabase = ProfileDatabaseName(_activeConnection);
            }
            ApplyTreeVisualState();
            ActiveConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void Reload(string selectedConnectionId)
        {
            SuspendFilter();
            try
            {
                ReloadCore(selectedConnectionId);
            }
            finally
            {
                ResumeFilter();
            }
        }

        /// <summary>用连接方案重建根节点。调用方负责在筛选中先恢复完整树。</summary>
        private void ReloadCore(string selectedConnectionId)
        {
            string selectedId = selectedConnectionId ?? SelectedConnectionNode?.Id ?? _activeConnection?.Id;
            List<ConnectionProfileSnapshot> connections = _connections.GetAll()
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            _tree.BeginUpdate();
            try
            {
                _tree.Nodes.Clear();
                foreach (ConnectionProfileSnapshot connection in connections)
                {
                    bool active = string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase);
                    TreeNode node = new TreeNode(connection.Name)
                    {
                        Tag = connection,
                        ToolTipText = string.IsNullOrWhiteSpace(connection.ProviderId)
                            ? connection.Name
                            : connection.Name + "（" + connection.ProviderId + "）",
                        ImageKey = DatabaseTreeImageCatalog.Provider(connection.ProviderId, active),
                        SelectedImageKey = DatabaseTreeImageCatalog.Provider(connection.ProviderId, active)
                    };
                    EnsureDatabasePlaceholder(node);
                    _tree.Nodes.Add(node);
                    if (string.Equals(connection.Id, selectedId, StringComparison.OrdinalIgnoreCase))
                    {
                        _tree.SelectedNode = node;
                    }
                }
            }
            finally
            {
                _tree.EndUpdate();
            }
            ApplyTreeVisualState();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>打开一次并读取库列表。成功后才设为当前连接并展开。</summary>
        /// <param name="connection">要打开的连接方案。</param>
        /// <param name="title">进度窗标题。步骤文案由数据源报告。</param>
        /// <remarks>
        /// 必须在界面线程调用。取消或失败不改变当前连接，也不另弹错误详情。
        /// 进度窗在成功或取消后关闭；出错时留下说明。
        /// </remarks>
        private async void OpenDatabaseCatalog(ConnectionProfileSnapshot connection, string title)
        {
            if (connection == null || _disposed) return;
            IReadOnlyList<DatabaseMetadata> databases;
            try
            {
                databases = await _operationRunner.RunAsync(
                    FindForm(),
                    title,
                    true,
                    (progress, token) => ReadDatabasesAsync(connection, progress, token));
            }
            catch (OperationCanceledException)
            {
                SetNotice("已取消。");
                return;
            }
            catch (Exception)
            {
                SetNotice("未能打开连接。");
                return;
            }

            if (_disposed) return;
            SuspendFilter();
            _suppressTargetNotify++;
            try
            {
                _catalogCache.InvalidateConnection(connection.Id);
                _catalogCache.SetDatabases(connection, databases);
                _activeConnection = connection;
                RememberActiveConnection(connection);
                Reload(connection.Id);
                TreeNode node = FindConnectionNode(connection.Id);
                if (node != null)
                {
                    FillDatabases(node, connection, databases);
                    node.Expand();
                }

                AdoptListedDatabases(connection, databases);
                SetNotice("当前连接已激活：" + connection.Name);
                RaiseActionNotice(string.Equals(title, "刷新连接", StringComparison.Ordinal)
                    ? "已刷新连接：" + connection.Name
                    : "已切换当前连接：" + connection.Name);
                ApplyTreeVisualState();
            }
            finally
            {
                _suppressTargetNotify--;
                ResumeFilter();
            }

            if (_disposed) return;
            NotifyCatalogReloaded(connection.Id, null);
            ActiveConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>在进度窗里读取库列表。没有目录能力时抛出，由进度窗留下错误。</summary>
        private Task<IReadOnlyList<DatabaseMetadata>> ReadDatabasesAsync(
            ConnectionProfileSnapshot connection,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IDatabaseMetadataProvider provider = _providers.GetById(connection.ProviderId) as IDatabaseMetadataProvider;
            if (provider == null)
            {
                throw new InvalidOperationException("当前连接不支持数据库浏览。");
            }

            return provider.GetDatabasesAsync(connection, progress, cancellationToken);
        }

        private ContextMenuStrip BuildNodeMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true };
            menu.Items.Add(MenuItem("设置为当前连接", (sender, args) => SetSelectedAsCurrent()));
            menu.Items.Add(MenuItem("编辑连接", (sender, args) => EditSelectedConnection()));
            menu.Items.Add(MenuItem("新建连接", (sender, args) => CreateConnection()));
            menu.Items.Add(MenuItem("删除连接", (sender, args) => DeleteSelectedConnection()));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制名称", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(), _menuImages));
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制完整路径", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(true), _menuImages));
            menu.Items.Add(MenuItem("刷新", (sender, args) => RefreshSelected()));
            return menu;
        }

        private ContextMenuStrip BuildBlankMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Items.Add(MenuItem("新建连接", (sender, args) => CreateConnection()));
            menu.Items.Add(MenuItem("刷新连接列表", (sender, args) => Reload(null)));
            return menu;
        }

        private ContextMenuStrip BuildCopyMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true };
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制名称", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(), _menuImages));
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制完整路径", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(true), _menuImages));
            return menu;
        }

        private ContextMenuStrip BuildCatalogNodeMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true };
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制名称", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(), _menuImages));
            menu.Items.Add(DatabaseTreeImageCatalog.CreateMenuItem("复制完整路径", "icon_copy.png",
                (sender, args) => CopySelectedNodeName(true), _menuImages));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(MenuItem("刷新", (sender, args) => RefreshSelectedCatalogNode()));
            return menu;
        }

        /// <summary>刷新当前选中的数据库、架构或对象分组缓存并按需重读。</summary>
        private async void RefreshSelectedCatalogNode()
        {
            TreeNode node = _tree.SelectedNode;
            if (node == null || _disposed) return;
            DatabaseNodeTag databaseTag = node.Tag as DatabaseNodeTag;
            if (databaseTag != null)
            {
                _catalogCache.InvalidateDatabase(databaseTag.ConnectionId, databaseTag.DatabaseName);
                await LoadDatabaseSchemasAsync(node, databaseTag);
                NotifyCatalogReloaded(databaseTag.ConnectionId, databaseTag.DatabaseName);
                return;
            }

            SchemaNodeTag schemaTag = node.Tag as SchemaNodeTag;
            if (schemaTag != null)
            {
                _catalogCache.InvalidateSchema(schemaTag.ConnectionId, schemaTag.DatabaseName, schemaTag.SchemaName);
                node.Collapse(false);
                foreach (TreeNode child in Snapshot(node.Nodes))
                {
                    ObjectGroupTag group = child.Tag as ObjectGroupTag;
                    if (group == null) continue;
                    group.Reset();
                    RestoreGroupPlaceholder(child);
                }
                NotifyCatalogReloaded(schemaTag.ConnectionId, schemaTag.DatabaseName);
                SetNotice("已刷新架构缓存，请重新展开表或视图。");
                RaiseActionNotice("已刷新架构缓存");
                _tree.Invalidate();
                return;
            }

            ObjectGroupTag groupTag = node.Tag as ObjectGroupTag;
            if (groupTag != null)
            {
                _catalogCache.InvalidateObjectGroup(
                    groupTag.ConnectionId,
                    groupTag.DatabaseName,
                    groupTag.SchemaName,
                    groupTag.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table);
                groupTag.Reset();
                RestoreGroupPlaceholder(node);
                await LoadObjectGroupAsync(node, groupTag);
            }
        }

        /// <summary>建立仅查询窗订阅时显示的对象右键菜单。</summary>
        private ContextMenuStrip BuildObjectMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip { ShowImageMargin = true, ShowItemToolTips = true };
            menu.Items.Add(ObjectMenuItem(AppPresentation.TableDataAction, "icon_table.png", AppPresentation.TableDataMenuTip,
                (sender, args) => RequestObjectAction(false)));
            menu.Items.Add(ObjectMenuItem(AppPresentation.TableStructureAction, "icon_list.png", AppPresentation.TableStructureMenuTip,
                (sender, args) => RequestObjectAction(true)));
            menu.Items.Add(ObjectMenuItem(AppPresentation.ObjectCopyNameAction, "icon_copy.png", AppPresentation.ObjectCopyNameTip,
                (sender, args) => CopySelectedNodeName()));
            menu.Items.Add(ObjectMenuItem(AppPresentation.ObjectCopyPathAction, "icon_copy.png", AppPresentation.ObjectCopyPathTip,
                (sender, args) => CopySelectedNodeName(true)));
            return menu;
        }

        /// <summary>复用菜单图标辅助方法；图片由控件持有，随控件释放。</summary>
        private ToolStripMenuItem ObjectMenuItem(string text, string icon, string tip, EventHandler click)
        {
            ToolStripMenuItem item = DatabaseTreeImageCatalog.CreateMenuItem(text, icon, click, _menuImages);
            item.ToolTipText = tip;
            return item;
        }

        /// <summary>对象入口共用来源解析；只触发宿主动作，不连接数据源。</summary>
        private void RequestObjectAction(bool structure)
        {
            try
            {
                DatabaseObjectEventArgs target = SelectedObject();
                EventHandler<DatabaseObjectEventArgs> handler = structure ? ObjectStructureRequested : ObjectDataRequested;
                handler?.Invoke(this, target);
            }
            catch (Exception exception)
            {
                SetNotice(AppPresentation.ObjectActionFailed);
                MessageDialog.Error(FindForm(), exception);
            }
        }

        /// <summary>从被点击对象的祖先取得实际库与连接，不使用上次选中的当前库。</summary>
        private DatabaseObjectEventArgs SelectedObject()
        {
            TreeNode node = _tree.SelectedNode;
            DatabaseObjectMetadata item = node?.Tag as DatabaseObjectMetadata;
            if (item == null) throw new InvalidOperationException("请先选择表或视图。");
            DatabaseNodeTag database = null;
            for (TreeNode ancestor = node.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor.Tag is DatabaseNodeTag tag)
                    database = tag;
            }
            TreeNode root = node;
            while (root.Parent != null) root = root.Parent;
            ConnectionProfileSnapshot connection = root.Tag as ConnectionProfileSnapshot;
            if (database == null || connection == null || !string.Equals(database.ConnectionId, connection.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法确定所选对象所属的连接和数据库。");
            return new DatabaseObjectEventArgs(connection, database.DatabaseName, item);
        }

        /// <summary>创建不带图标的连接树菜单项。</summary>
        /// <param name="text">菜单文字。</param>
        /// <param name="click">点击时在界面线程执行的动作。</param>
        /// <returns>尚未加入菜单的项。</returns>
        private static ToolStripMenuItem MenuItem(string text, EventHandler click)
        {
            return new ToolStripMenuItem(text, null, click);
        }

        /// <summary>复制原始名称或可用于 SQL 的限定名称；剪贴板失败明确呈现，不更改查询。</summary>
        private void CopySelectedNodeName(bool fullPath = false)
        {
            try
            {
                TreeNode node = _tree.SelectedNode;
                if (node == null) throw new InvalidOperationException("请先选择要复制的节点。");
                string name = fullPath ? ResolveNodeCopyPath(node) : ResolveNodeCopyName(node);
                if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("所选节点没有可复制的名称。");
                Clipboard.SetText(name);
                RaiseActionNotice(fullPath ? "已复制完整路径" : "已复制名称");
            }
            catch (Exception exception)
            {
                SetNotice(AppPresentation.ObjectCopyFailed);
                MessageDialog.Error(FindForm(), exception);
            }
        }

        /// <summary>悬浮提示保留对象名称和目录注释，不改变树节点名称或数据库元数据。</summary>
        private static string FormatObjectTooltip(DatabaseObjectMetadata item)
        {
            if (item == null) return string.Empty;
            if (string.IsNullOrWhiteSpace(item.Comment)) return item.Name ?? string.Empty;
            return (item.Name ?? string.Empty) + Environment.NewLine + item.Comment.Trim();
        }

        private static string ResolveNodeCopyName(TreeNode node)
        {
            if (node == null) return string.Empty;
            if (node.Tag is ConnectionProfileSnapshot connection) return connection.Name ?? string.Empty;
            if (node.Tag is DatabaseNodeTag databaseTag) return databaseTag.DatabaseName ?? string.Empty;
            if (node.Tag is SchemaNodeTag schemaTag) return schemaTag.DisplayName;
            if (node.Tag is ObjectGroupTag groupTag) return groupTag.IsView ? "视图" : "表";
            if (node.Tag is DatabaseObjectMetadata objectMetadata) return objectMetadata.Name ?? string.Empty;
            return node.Text ?? string.Empty;
        }

        private string ResolveNodeCopyPath(TreeNode node)
        {
            if (node == null) return string.Empty;
            DatabaseObjectMetadata item = node.Tag as DatabaseObjectMetadata;
            if (item != null)
            {
                DatabaseObjectEventArgs target = SelectedObject();
                return DatabaseObjectSql.QualifiedName(target.Connection.ProviderId, target.DatabaseName, target.DatabaseObject);
            }

            List<string> parts = new List<string>();
            for (TreeNode current = node; current != null; current = current.Parent)
            {
                string segment = ResolveNodeCopyName(current);
                if (string.IsNullOrWhiteSpace(segment)) continue;
                parts.Insert(0, segment);
            }
            return string.Join(".", parts);
        }

        private void ConnectionsChanged(object sender, ConnectionProfilesChangedEventArgs e)
        {
            if (_disposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Reload(e?.ProfileId)));
                return;
            }
            Reload(e?.ProfileId);
        }

        /// <summary>绘制连接节点；选中用统一浅蓝，未选中同树底色。</summary>
        private void TreeDrawNode(object sender, DrawTreeNodeEventArgs e)
        {
            if (e.Node == null)
            {
                e.DrawDefault = true;
                return;
            }

            if (DrawActiveConnectionNode(e)) return;

            bool selected = (e.State & TreeNodeStates.Selected) != 0;
            Color backColor = selected ? AppPresentation.SelectionBackColor : _tree.BackColor;
            Color nameColor = selected ? AppPresentation.SelectionForeColor : _tree.ForeColor;
            Font nameFont = _tree.Font;
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            Rectangle row = TreeRowBounds(e);
            using (SolidBrush brush = new SolidBrush(backColor))
            {
                e.Graphics.FillRectangle(brush, row);
            }

            ObjectGroupTag group = e.Node.Tag as ObjectGroupTag;
            if (group != null)
            {
                if (group.IsLoaded)
                    DrawNameWithCount(e.Graphics, row, e.Node.Text, DisplayGroupCount(group), nameFont, nameColor, backColor, flags);
                else
                    TextRenderer.DrawText(e.Graphics, e.Node.Text, nameFont, row, nameColor, backColor, flags | TextFormatFlags.EndEllipsis);
                return;
            }

            DatabaseObjectMetadata item = e.Node.Tag as DatabaseObjectMetadata;
            string name = item != null ? (item.Name ?? string.Empty) : e.Node.Text;
            DrawFilterText(e.Graphics, name, nameFont, row, nameColor, backColor, flags | TextFormatFlags.EndEllipsis, selected);
        }

        /// <summary>当前连接根：名称加粗，左侧 3 像素主色竖条，「当前」用主色底白字；整行底色只表示是否选中。</summary>
        /// <remarks>选中时竖条和标签仍在，避免一点选就看不出当前连接。</remarks>
        private bool DrawActiveConnectionNode(DrawTreeNodeEventArgs e)
        {
            ConnectionProfileSnapshot connection = e.Node.Tag as ConnectionProfileSnapshot;
            if (connection == null) return false;
            if (!string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase)) return false;

            bool selected = (e.State & TreeNodeStates.Selected) != 0;
            Color backColor = selected ? AppPresentation.SelectionBackColor : _tree.BackColor;
            Color nameColor = selected ? AppPresentation.SelectionForeColor : _tree.ForeColor;
            Font nameFont = TreeActiveNameFont(_tree.Font);
            Font markFont = _tree.Font;
            string name = connection.Name ?? string.Empty;
            const string mark = "当前";
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            Rectangle row = TreeRowBounds(e);
            using (SolidBrush brush = new SolidBrush(backColor))
            {
                e.Graphics.FillRectangle(brush, row);
            }

            using (SolidBrush barBrush = new SolidBrush(AppPresentation.PrimaryBackColor))
            {
                e.Graphics.FillRectangle(barBrush, new Rectangle(row.X, row.Y, 3, row.Height));
            }

            int textX = row.X + 6;
            int textWidth = Math.Max(0, row.Right - textX);
            int markTextWidth = TextRenderer.MeasureText(e.Graphics, mark, markFont, new Size(int.MaxValue, row.Height), flags).Width;
            int chipWidth = markTextWidth + 10;
            int chipHeight = Math.Max(14, Math.Min(row.Height - 6, markFont.Height + 2));
            int nameLimit = Math.Max(0, textWidth - chipWidth - 6);
            int measuredName = TextRenderer.MeasureText(e.Graphics, name, nameFont, new Size(int.MaxValue, row.Height), flags).Width;
            int nameWidth = Math.Min(measuredName, nameLimit);
            Rectangle nameBounds = new Rectangle(textX, row.Y, nameWidth, row.Height);
            DrawFilterText(e.Graphics, name, nameFont, nameBounds, nameColor, backColor, flags | TextFormatFlags.EndEllipsis, selected);

            if (chipWidth > textWidth) return true;
            int chipX = textX + nameWidth + 4;
            if (chipX + chipWidth > row.Right) return true;
            Rectangle chip = new Rectangle(chipX, row.Y + (row.Height - chipHeight) / 2, chipWidth, chipHeight);
            using (SolidBrush chipBrush = new SolidBrush(AppPresentation.PrimaryBackColor))
            {
                e.Graphics.FillRectangle(chipBrush, chip);
            }

            TextRenderer.DrawText(
                e.Graphics,
                mark,
                markFont,
                chip,
                AppPresentation.PrimaryForeColor,
                AppPresentation.PrimaryBackColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return true;
        }

        /// <summary>画出分组名称，并在后面用灰色标出个数，例如「表 (128)」。</summary>
        private static void DrawNameWithCount(
            Graphics graphics,
            Rectangle row,
            string name,
            int count,
            Font nameFont,
            Color nameColor,
            Color backColor,
            TextFormatFlags flags)
        {
            string suffix = " (" + count.ToString() + ")";
            int nameWidth = TextRenderer.MeasureText(graphics, name ?? string.Empty, nameFont, new Size(int.MaxValue, row.Height), flags).Width;
            int suffixWidth = TextRenderer.MeasureText(graphics, suffix, nameFont, new Size(int.MaxValue, row.Height), flags).Width;
            int shownName = Math.Min(nameWidth, Math.Max(0, row.Width - suffixWidth));
            Rectangle nameBounds = new Rectangle(row.X, row.Y, shownName, row.Height);
            Rectangle suffixBounds = new Rectangle(row.X + shownName, row.Y, Math.Max(0, row.Width - shownName), row.Height);
            TextRenderer.DrawText(graphics, name ?? string.Empty, nameFont, nameBounds, nameColor, backColor, flags | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(graphics, suffix, nameFont, suffixBounds, SystemColors.GrayText, backColor, flags);
        }

        /// <summary>手绘行背景时铺满文字区到树右缘，选中浅灰才能整行可见。</summary>
        private Rectangle TreeRowBounds(DrawTreeNodeEventArgs e)
        {
            return new Rectangle(e.Bounds.X, e.Bounds.Y, Math.Max(0, _tree.ClientSize.Width - e.Bounds.X), e.Bounds.Height);
        }

        private Font TreeActiveNameFont(Font treeFont)
        {
            if (_activeNameFont != null
                && _activeNameFont.FontFamily.Name == treeFont.FontFamily.Name
                && Math.Abs(_activeNameFont.Size - treeFont.Size) < 0.1f)
            {
                return _activeNameFont;
            }

            if (_activeNameFont != null) _activeNameFont.Dispose();
            _activeNameFont = AppPresentation.DeriveFont(treeFont, FontStyle.Bold);
            return _activeNameFont;
        }

        private void TreeNodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
        {
            _tree.SelectedNode = e.Node;
            if (e.Button != MouseButtons.Right || e.Node == null) return;
            if (e.Node.Parent == null && e.Node.Tag is ConnectionProfileSnapshot)
            {
                _nodeMenu.Show(_tree, e.Location);
                return;
            }
            if (e.Node.Tag is DatabaseObjectMetadata && (ObjectDataRequested != null || ObjectStructureRequested != null))
                _objectMenu.Show(_tree, e.Location);
            else if (e.Node.Tag is DatabaseNodeTag || e.Node.Tag is SchemaNodeTag || e.Node.Tag is ObjectGroupTag)
                _catalogNodeMenu.Show(_tree, e.Location);
            else
                _copyMenu.Show(_tree, e.Location);
        }

        private void TreeMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            if (_tree.GetNodeAt(e.Location) != null) return;
            _blankMenu.Show(_tree, e.Location);
        }

        private void TreeNodeMouseDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.Node == null) return;
            DatabaseObjectMetadata item = e.Node.Tag as DatabaseObjectMetadata;
            if (item != null)
            {
                if (ObjectDataRequested != null)
                {
                    _tree.SelectedNode = e.Node;
                    RequestObjectAction(false);
                }
                return;
            }
            if (e.Node.Parent != null) return;
            if (!(e.Node.Tag is ConnectionProfileSnapshot)) return;
            _tree.SelectedNode = e.Node;
            SetSelectedAsCurrent();
        }

        private void TreeAfterSelect(object sender, TreeViewEventArgs e)
        {
            try
            {
                DatabaseNodeTag databaseTag = e.Node?.Tag as DatabaseNodeTag;
                if (databaseTag != null)
                {
                    if (!string.Equals(_activeConnection?.Id, databaseTag.ConnectionId, StringComparison.OrdinalIgnoreCase))
                        return;
                    string previousDatabase = _activeDatabase;
                    UseDatabase(databaseTag.DatabaseName);
                    SetNotice("当前数据库：" + _activeDatabase);
                    if (e.Action != TreeViewAction.Unknown
                        && !string.IsNullOrWhiteSpace(_activeDatabase)
                        && !string.Equals(previousDatabase, _activeDatabase, StringComparison.OrdinalIgnoreCase))
                    {
                        RaiseActionNotice("已切换当前数据库：" + _activeDatabase);
                    }
                    return;
                }

                ConnectionProfileSnapshot connection = e.Node?.Tag as ConnectionProfileSnapshot;
                if (connection != null && string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase))
                {
                    bool listed = string.Equals(_listedConnectionId, connection.Id, StringComparison.OrdinalIgnoreCase);
                    UseDatabase(ChooseListedDatabase(connection, listed ? _listedDatabases : null));
                    SetNotice(string.IsNullOrEmpty(_activeDatabase)
                        ? "当前连接已激活：" + connection.Name
                        : "当前数据库：" + _activeDatabase);
                }
            }
            finally
            {
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>窗体已经显示之后恢复上次展开的当前连接。没有记录时不连库。</summary>
        /// <remarks>
        /// 必须在界面线程调用。只恢复当前连接下这扇窗记下的分支，走一次「恢复连接树」进度窗。
        /// 取消或失败时收起这次展开的节点，不改当前连接，不另弹错误详情。
        /// </remarks>
        public void RestoreRememberedExpansion()
        {
            if (_disposed || _restoreStarted) return;
            _restoreStarted = true;
            RestoreRememberedExpansionAsync();
        }

        /// <summary>仅从本地与内存缓存同步恢复上次展开的当前连接分支，不连接数据库、不弹进度窗、不覆盖展开记忆。</summary>
        /// <remarks>
        /// 必须在 UI 线程调用。未命中的节点及对象数量达到 <see cref="ObjectNodeBatchSize"/> 的分组保持折叠占位，待用户点击时按需加载。
        /// </remarks>
        public void RestoreRememberedExpansionFromCache()
        {
            if (_disposed || _activeConnection == null) return;
            List<ExpansionEntry> entries = ReadExpansionEntries();
            if (entries.Count == 0) return;
            string connectionId = _activeConnection.Id;
            bool known = false;
            foreach (ExpansionEntry entry in entries)
            {
                if (string.Equals(entry.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                {
                    known = true;
                    break;
                }
            }

            if (!known) return;
            TreeNode connectionNode = FindConnectionNode(connectionId);
            ConnectionProfileSnapshot connection = connectionNode == null ? null : connectionNode.Tag as ConnectionProfileSnapshot;
            if (connection == null) return;

            SuspendFilter();
            _suppressExpansionSave = true;
            _restoringFromCache = true;
            _tree.BeginUpdate();
            try
            {
                if (HasPlaceholder(connectionNode, PlaceholderKinds.Databases))
                {
                    IReadOnlyList<DatabaseMetadata> cachedDatabases;
                    if (!_catalogCache.TryGetDatabases(connection, out cachedDatabases)) return;
                    FillDatabases(connectionNode, connection, cachedDatabases);
                    AdoptListedDatabases(connection, cachedDatabases);
                }

                connectionNode.Expand();
                foreach (TreeNode databaseNode in Snapshot(connectionNode.Nodes))
                {
                    DatabaseNodeTag database = databaseNode.Tag as DatabaseNodeTag;
                    if (database == null || !WantsDatabase(entries, connection.Id, database.DatabaseName)) continue;
                    if (HasPlaceholder(databaseNode, PlaceholderKinds.Schemas))
                    {
                        IReadOnlyList<string> cachedSchemas;
                        if (!_catalogCache.TryGetSchemas(connection, database.DatabaseName, out cachedSchemas)) continue;
                        FillSchemas(databaseNode, database, cachedSchemas);
                    }

                    databaseNode.Expand();
                    foreach (TreeNode schemaNode in Snapshot(databaseNode.Nodes))
                    {
                        SchemaNodeTag schemaTag = schemaNode.Tag as SchemaNodeTag;
                        if (schemaTag == null || !WantsSchema(entries, connection.Id, database.DatabaseName, schemaTag.DisplayName))
                            continue;
                        schemaNode.Expand();
                        foreach (TreeNode groupNode in Snapshot(schemaNode.Nodes))
                        {
                            ObjectGroupTag group = groupNode.Tag as ObjectGroupTag;
                            if (group == null || !WantsGroup(entries, connection.Id, database.DatabaseName, schemaTag.DisplayName, group.IsView))
                                continue;
                            if (!group.IsLoaded)
                            {
                                DatabaseObjectKind kind = group.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table;
                                IReadOnlyList<DatabaseObjectMetadata> cachedObjects;
                                if (!_catalogCache.TryGetObjects(connection, group.DatabaseName, group.SchemaName, kind, out cachedObjects))
                                    continue;
                                if (cachedObjects.Count >= ObjectNodeBatchSize)
                                    continue;
                                group.SetObjects(cachedObjects);
                                if (cachedObjects.Count == 0)
                                    SetNodeMessage(groupNode, group.IsView ? "无可见视图。" : "无可见表。", PlaceholderKinds.Message);
                                else
                                    FillObjectNodes(groupNode, group);
                            }

                            if (HasPlaceholder(groupNode, PlaceholderKinds.Group))
                            {
                                int count = group.Objects == null ? 0 : group.Objects.Count;
                                if (count >= ObjectNodeBatchSize) continue;
                                if (count == 0)
                                    SetNodeMessage(groupNode, group.IsView ? "无可见视图。" : "无可见表。", PlaceholderKinds.Message);
                                else
                                    FillObjectNodes(groupNode, group);
                            }

                            groupNode.Expand();
                        }
                    }
                }
            }
            finally
            {
                _tree.EndUpdate();
                _restoringFromCache = false;
                _suppressExpansionSave = false;
                ResumeFilter();
            }
        }

        /// <summary>用户展开或折叠后把当前树写进这扇窗的会话项。</summary>
        private void TreeAfterExpand(object sender, TreeViewEventArgs e)
        {
            RememberExpansion();
        }

        /// <summary>用户折叠后把当前树写进这扇窗的会话项。</summary>
        private void TreeAfterCollapse(object sender, TreeViewEventArgs e)
        {
            RememberExpansion();
        }

        /// <summary>尚未加载的连接、库或表分组先取消展开，优先命中缓存，否则按需加载后再展开。架构节点直接展开。</summary>
        private async void TreeBeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            if (_restoringFromCache) return;
            ConnectionProfileSnapshot connection = e.Node?.Tag as ConnectionProfileSnapshot;
            if (connection != null)
            {
                if (!string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    SetNotice("请先将该连接设置为当前连接。");
                    return;
                }

                if (HasPlaceholder(e.Node, PlaceholderKinds.Databases))
                {
                    e.Cancel = true;
                    IReadOnlyList<DatabaseMetadata> cachedDatabases;
                    if (_catalogCache.TryGetDatabases(connection, out cachedDatabases))
                    {
                        SuspendFilter();
                        try
                        {
                            FillDatabases(e.Node, connection, cachedDatabases);
                            AdoptListedDatabases(connection, cachedDatabases);
                            e.Node.Expand();
                            SetNotice("数据库列表已从缓存加载：" + connection.Name);
                        }
                        finally
                        {
                            ResumeFilter();
                        }
                        return;
                    }

                    await LoadCurrentDatabasesAsync(e.Node, connection);
                }
                return;
            }

            DatabaseNodeTag databaseTag = e.Node?.Tag as DatabaseNodeTag;
            if (databaseTag != null && HasPlaceholder(e.Node, PlaceholderKinds.Schemas))
            {
                e.Cancel = true;
                ConnectionProfileSnapshot rootConnection = FindRootConnection(e.Node);
                IReadOnlyList<string> cachedSchemas;
                if (rootConnection != null && _catalogCache.TryGetSchemas(rootConnection, databaseTag.DatabaseName, out cachedSchemas))
                {
                    SuspendFilter();
                    try
                    {
                        FillSchemas(e.Node, databaseTag, cachedSchemas);
                        e.Node.Expand();
                        SetNotice("架构列表已从缓存加载：" + databaseTag.DatabaseName);
                    }
                    finally
                    {
                        ResumeFilter();
                    }
                    return;
                }

                await LoadDatabaseSchemasAsync(e.Node, databaseTag);
                return;
            }

            ObjectGroupTag group = e.Node?.Tag as ObjectGroupTag;
            if (group != null && HasPlaceholder(e.Node, PlaceholderKinds.Group))
            {
                e.Cancel = true;
                if (!group.IsLoaded)
                {
                    ConnectionProfileSnapshot rootConnection = FindRootConnection(e.Node);
                    DatabaseObjectKind kind = group.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table;
                    IReadOnlyList<DatabaseObjectMetadata> cachedObjects;
                    if (rootConnection != null && _catalogCache.TryGetObjects(rootConnection, group.DatabaseName, group.SchemaName, kind, out cachedObjects))
                    {
                        group.SetObjects(cachedObjects);
                        await ExpandObjectGroupAsync(e.Node, group);
                        _tree.Invalidate();
                        return;
                    }

                    await LoadObjectGroupAsync(e.Node, group);
                    return;
                }

                await ExpandObjectGroupAsync(e.Node, group);
            }
        }

        /// <summary>展开当前连接下尚未加载的库列表。失败时占位仍可再展开。</summary>
        private async Task LoadCurrentDatabasesAsync(TreeNode connectionNode, ConnectionProfileSnapshot connection)
        {
            IReadOnlyList<DatabaseMetadata> databases;
            try
            {
                databases = await _operationRunner.RunAsync(
                    FindForm(),
                    "加载数据库",
                    true,
                    (progress, token) => ReadDatabasesAsync(connection, progress, token));
            }
            catch (OperationCanceledException)
            {
                SetNotice("已取消。");
                return;
            }
            catch (Exception)
            {
                SetNotice("未能读取数据库列表。");
                return;
            }

            if (_disposed || connectionNode.TreeView == null) return;
            _catalogCache.SetDatabases(connection, databases);
            SuspendFilter();
            try
            {
                FillDatabases(connectionNode, connection, databases);
                AdoptListedDatabases(connection, databases);
                connectionNode.Expand();
                SetNotice("数据库列表已更新：" + connection.Name);
                NotifyCatalogReloaded(connection.Id, null);
            }
            finally
            {
                ResumeFilter();
            }
        }

        /// <summary>展开尚未加载的库。一次打开只读取该库的架构列表。</summary>
        private async Task LoadDatabaseSchemasAsync(TreeNode databaseNode, DatabaseNodeTag databaseTag)
        {
            IReadOnlyList<string> schemas;
            try
            {
                schemas = await _operationRunner.RunAsync(
                    FindForm(),
                    "加载架构",
                    true,
                    (progress, token) => ReadSchemasAsync(databaseTag, progress, token));
            }
            catch (OperationCanceledException)
            {
                SetNotice("已取消。");
                return;
            }
            catch (Exception)
            {
                SetNotice("未能读取架构列表。");
                return;
            }

            if (_disposed || databaseNode.TreeView == null) return;
            ConnectionProfileSnapshot connection = FindRootConnection(databaseNode) ?? _connections.GetById(databaseTag.ConnectionId);
            if (connection != null)
                _catalogCache.SetSchemas(connection, databaseTag.DatabaseName, schemas);
            SuspendFilter();
            try
            {
                FillSchemas(databaseNode, databaseTag, schemas);
                databaseNode.Expand();
                SetNotice("架构列表已更新：" + databaseTag.DatabaseName);
            }
            finally
            {
                ResumeFilter();
            }
        }

        /// <summary>展开尚未加载的表或视图分组。一次查询只读取该架构和该种类的对象。</summary>
        private async Task LoadObjectGroupAsync(TreeNode groupNode, ObjectGroupTag group)
        {
            if (groupNode == null || group == null || _disposed) return;
            DatabaseObjectKind kind = group.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table;
            IReadOnlyList<DatabaseObjectMetadata> objects;
            try
            {
                objects = await _operationRunner.RunAsync(
                    FindForm(),
                    "加载表和视图",
                    true,
                    async (progress, token) =>
                    {
                        IReadOnlyList<DatabaseObjectMetadata> loaded = await ReadObjectGroupAsync(group, progress, token);
                        if (_disposed || groupNode.TreeView == null) return loaded;
                        ConnectionProfileSnapshot connection = FindRootConnection(groupNode) ?? _connections.GetById(group.ConnectionId);
                        if (connection != null)
                            _catalogCache.SetObjects(connection, group.DatabaseName, group.SchemaName, kind, loaded);
                        group.SetObjects(loaded);
                        if (loaded.Count >= ObjectNodeBatchSize)
                        {
                            try
                            {
                                await FillObjectNodesAsync(groupNode, group, progress, token);
                            }
                            catch
                            {
                                group.Reset();
                                throw;
                            }
                        }
                        return loaded;
                    });
            }
            catch (OperationCanceledException)
            {
                SetNotice("已取消。");
                return;
            }
            catch (Exception)
            {
                SetNotice("未能读取表和视图。");
                return;
            }

            if (_disposed || groupNode.TreeView == null) return;
            SuspendFilter();
            try
            {
                if (objects.Count == 0)
                {
                    SetNodeMessage(groupNode, group.IsView ? "无可见视图。" : "无可见表。", PlaceholderKinds.Message);
                }
                else if (objects.Count < ObjectNodeBatchSize)
                {
                    FillObjectNodes(groupNode, group);
                }

                groupNode.Expand();
                _tree.Invalidate();
                NotifyCatalogReloaded(group.ConnectionId, group.DatabaseName);
            }
            catch (Exception)
            {
                group.Reset();
                RestoreGroupPlaceholder(groupNode);
                SetNotice("未能填入连接树。");
            }
            finally
            {
                ResumeFilter();
            }
        }

        /// <summary>在进度窗里读取一个库的架构列表。连接不存在时抛出，由进度窗留下错误。</summary>
        private Task<IReadOnlyList<string>> ReadSchemasAsync(
            DatabaseNodeTag databaseTag,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            ConnectionProfileSnapshot connection = _connections.GetById(databaseTag.ConnectionId);
            if (connection == null) throw new InvalidOperationException("连接方案不存在。");
            IDatabaseMetadataProvider provider = _providers.GetById(connection.ProviderId) as IDatabaseMetadataProvider;
            if (provider == null) throw new InvalidOperationException("当前连接不支持架构浏览。");
            return provider.GetSchemasAsync(connection, databaseTag.DatabaseName, progress, cancellationToken);
        }

        /// <summary>在进度窗里读取指定架构下的表或视图。连接不存在时抛出，由进度窗留下错误。</summary>
        private async Task<IReadOnlyList<DatabaseObjectMetadata>> ReadObjectGroupAsync(
            ObjectGroupTag group,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            ConnectionProfileSnapshot connection = _connections.GetById(group.ConnectionId);
            if (connection == null) throw new InvalidOperationException("连接方案不存在。");
            IDatabaseMetadataProvider provider = _providers.GetById(connection.ProviderId) as IDatabaseMetadataProvider;
            if (provider == null) throw new InvalidOperationException("当前连接不支持对象浏览。");
            DatabaseObjectKind kind = group.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table;
            IReadOnlyList<DatabaseObjectMetadata> objects = await provider.GetDatabaseObjectsAsync(
                connection, group.DatabaseName, group.SchemaName, kind, progress, cancellationToken).ConfigureAwait(false);
            return (objects ?? new DatabaseObjectMetadata[0])
                .Where(item => item != null)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList()
                .AsReadOnly();
        }

        /// <summary>用这次读到的库替换连接节点的子节点。空列表留下说明，不再保留加载占位。</summary>
        private void FillDatabases(
            TreeNode connectionNode,
            ConnectionProfileSnapshot connection,
            IReadOnlyList<DatabaseMetadata> databases)
        {
            connectionNode.Nodes.Clear();
            IEnumerable<DatabaseMetadata> ordered = databases ?? new DatabaseMetadata[0];
            foreach (DatabaseMetadata database in ordered.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                TreeNode databaseNode = new TreeNode(database.Name)
                {
                    Tag = new DatabaseNodeTag(connection.Id, database.Name),
                    ImageKey = DatabaseTreeImageCatalog.Database(false),
                    SelectedImageKey = DatabaseTreeImageCatalog.Database(false)
                };
                databaseNode.Nodes.Add(new TreeNode("展开以加载架构") { Tag = new PlaceholderTag(PlaceholderKinds.Schemas) });
                connectionNode.Nodes.Add(databaseNode);
            }

            if (connectionNode.Nodes.Count == 0)
            {
                SetNodeMessage(connectionNode, "未发现可见数据库。", PlaceholderKinds.Message);
            }

            ApplyTreeVisualState();
        }

        /// <summary>挂上架构节点，并在每个架构下直接放置惰性「表」「视图」分组。空架构列表回退到 default。</summary>
        private void FillSchemas(
            TreeNode databaseNode,
            DatabaseNodeTag databaseTag,
            IReadOnlyList<string> schemas)
        {
            databaseNode.Nodes.Clear();
            List<string> normalized = (schemas ?? new string[0])
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (normalized.Count == 0)
                normalized.Add("default");

            _tree.BeginUpdate();
            try
            {
                foreach (string schemaName in normalized)
                {
                    string rawSchema = string.Equals(schemaName, "default", StringComparison.OrdinalIgnoreCase) ? string.Empty : schemaName;
                    SchemaNodeTag schemaTag = new SchemaNodeTag(databaseTag.ConnectionId, databaseTag.DatabaseName, rawSchema);
                    TreeNode schemaNode = new TreeNode(schemaTag.DisplayName)
                    {
                        Tag = schemaTag,
                        ImageKey = DatabaseTreeImageCatalog.Database(false),
                        SelectedImageKey = DatabaseTreeImageCatalog.Database(false)
                    };
                    schemaNode.Nodes.Add(CreateObjectGroup(databaseTag.ConnectionId, databaseTag.DatabaseName, rawSchema, false));
                    schemaNode.Nodes.Add(CreateObjectGroup(databaseTag.ConnectionId, databaseTag.DatabaseName, rawSchema, true));
                    databaseNode.Nodes.Add(schemaNode);
                }
            }
            finally
            {
                _tree.EndUpdate();
            }

            ApplyTreeVisualState();
        }

        /// <summary>创建一个尚未加载对象的惰性分组。子节点只有占位，用来显示展开标记。</summary>
        private static TreeNode CreateObjectGroup(string connectionId, string databaseName, string schemaName, bool isView)
        {
            string text = isView ? "视图" : "表";
            string key = isView ? DatabaseTreeImageCatalog.View(false) : DatabaseTreeImageCatalog.Table(false);
            TreeNode group = new TreeNode(text)
            {
                Tag = new ObjectGroupTag(connectionId, databaseName, schemaName, isView),
                ImageKey = key,
                SelectedImageKey = key
            };
            group.Nodes.Add(new TreeNode("展开以加载对象") { Tag = new PlaceholderTag(PlaceholderKinds.Group) });
            return group;
        }

        /// <summary>沿父节点找到连接根对应的方案快照。</summary>
        private static ConnectionProfileSnapshot FindRootConnection(TreeNode node)
        {
            TreeNode current = node;
            while (current != null)
            {
                if (current.Tag is ConnectionProfileSnapshot connection) return connection;
                current = current.Parent;
            }

            return null;
        }

        /// <summary>展开表或视图分组。不满一批时直接填入；达到一批时进度窗留到填完再关。</summary>
        /// <param name="groupNode">带 <see cref="ObjectGroupTag"/> 的分组节点。</param>
        /// <param name="group">尚未建节点的对象清单。</param>
        /// <remarks>必须在界面线程调用。取消或失败时清掉半成品并恢复占位，不另弹错误详情。</remarks>
        private async Task ExpandObjectGroupAsync(TreeNode groupNode, ObjectGroupTag group)
        {
            SuspendFilter();
            try
            {
                await ExpandObjectGroupCoreAsync(groupNode, group);
            }
            finally
            {
                ResumeFilter();
            }
        }

        /// <summary>展开表或视图分组。筛选挂起时这里看到的是完整清单。</summary>
        private async Task ExpandObjectGroupCoreAsync(TreeNode groupNode, ObjectGroupTag group)
        {
            int count = group?.Objects?.Count ?? 0;
            if (count == 0)
            {
                SetNodeMessage(groupNode, group != null && group.IsView ? "无可见视图。" : "无可见表。", PlaceholderKinds.Message);
                if (!_disposed && groupNode.TreeView != null) groupNode.Expand();
                return;
            }

            if (count < ObjectNodeBatchSize)
            {
                try
                {
                    FillObjectNodes(groupNode, group);
                }
                catch (Exception)
                {
                    SetNotice("未能填入连接树。");
                    return;
                }

                if (!_disposed && groupNode.TreeView != null) groupNode.Expand();
                return;
            }

            try
            {
                await _operationRunner.RunAsync(
                    FindForm(),
                    "加载表和视图",
                    true,
                    (progress, token) => FillObjectNodesAsync(groupNode, group, progress, token));
            }
            catch (OperationCanceledException)
            {
                SetNotice("已取消。");
                return;
            }
            catch (Exception)
            {
                SetNotice("未能填入连接树。");
                return;
            }

            if (_disposed || groupNode.TreeView == null) return;
            groupNode.Expand();
        }

        /// <summary>把分组里的对象一次建成节点。调用方负责节点数量少于 <see cref="ObjectNodeBatchSize"/>。</summary>
        /// <param name="groupNode">要替换子节点的分组。</param>
        /// <param name="group">对象清单。</param>
        private void FillObjectNodes(TreeNode groupNode, ObjectGroupTag group)
        {
            bool active = IsUnderActiveDatabase(groupNode);
            _tree.BeginUpdate();
            try
            {
                groupNode.Nodes.Clear();
                IReadOnlyList<DatabaseObjectMetadata> items = group?.Objects ?? new DatabaseObjectMetadata[0];
                for (int index = 0; index < items.Count; index++)
                {
                    if (items[index] == null) continue;
                    groupNode.Nodes.Add(CreateObjectNode(items[index], active));
                }
            }
            catch
            {
                RestoreGroupPlaceholder(groupNode);
                throw;
            }
            finally
            {
                _tree.EndUpdate();
            }
        }

        /// <summary>分批把对象填进分组。进度窗在这个任务结束前保持打开。</summary>
        /// <param name="groupNode">要替换子节点的分组。</param>
        /// <param name="group">对象清单。</param>
        /// <param name="progress">进度窗。每批之后让出界面，让日志先画出来。</param>
        /// <param name="cancellationToken">进度窗的取消令牌。取消时恢复占位。</param>
        /// <remarks>必须在界面线程调用。整批处于 <see cref="TreeView.BeginUpdate"/> 之中，不刷新整棵树的图标。</remarks>
        private async Task FillObjectNodesAsync(
            TreeNode groupNode,
            ObjectGroupTag group,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<DatabaseObjectMetadata> items = group?.Objects ?? new DatabaseObjectMetadata[0];
            int total = items.Count;
            bool active = IsUnderActiveDatabase(groupNode);
            string scope = FindDatabaseName(groupNode);
            ReportTreeFill(progress, scope, "正在填入连接树，共 " + total.ToString("N0") + " 个");
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            _tree.BeginUpdate();
            try
            {
                groupNode.Nodes.Clear();
                int done = 0;
                for (int index = 0; index < total; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (items[index] == null) continue;
                    groupNode.Nodes.Add(CreateObjectNode(items[index], active));
                    done++;
                    if (done % ObjectNodeBatchSize == 0 && done < total)
                    {
                        ReportTreeFill(progress, scope, "正在填入连接树，已完成 " + done.ToString("N0") + "/" + total.ToString("N0"));
                        await Task.Yield();
                    }
                }
            }
            catch
            {
                RestoreGroupPlaceholder(groupNode);
                throw;
            }
            finally
            {
                _tree.EndUpdate();
            }
        }

        /// <summary>报告填入连接树的一步。条保持走马灯。</summary>
        private static void ReportTreeFill(IProgress<OperationProgress> progress, string scope, string message)
        {
            progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Reading,
                ConnectionName = scope,
                Message = message,
                IsIndeterminate = true
            });
        }

        /// <summary>建一个表或视图节点。图标按当前库是否选中就地写上。</summary>
        private static TreeNode CreateObjectNode(DatabaseObjectMetadata item, bool databaseActive)
        {
            bool isView = item.Kind == DatabaseObjectKind.View;
            string key = isView
                ? DatabaseTreeImageCatalog.View(databaseActive)
                : DatabaseTreeImageCatalog.Table(databaseActive);
            return new TreeNode(item.Name)
            {
                Tag = item,
                ToolTipText = FormatObjectTooltip(item),
                ImageKey = key,
                SelectedImageKey = key
            };
        }

        /// <summary>清掉半成品，让分组可以再次展开。</summary>
        private static void RestoreGroupPlaceholder(TreeNode groupNode)
        {
            if (groupNode == null) return;
            groupNode.Nodes.Clear();
            groupNode.Nodes.Add(new TreeNode("展开以加载对象") { Tag = new PlaceholderTag(PlaceholderKinds.Group) });
        }

        /// <summary>分组是否位于当前选中的数据库下面。</summary>
        private bool IsUnderActiveDatabase(TreeNode node)
        {
            while (node != null)
            {
                DatabaseNodeTag tag = node.Tag as DatabaseNodeTag;
                if (tag != null)
                {
                    return string.Equals(_activeConnection?.Id, tag.ConnectionId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(_activeDatabase, tag.DatabaseName, StringComparison.OrdinalIgnoreCase);
                }

                node = node.Parent;
            }

            return false;
        }

        /// <summary>沿父节点找到数据库名称，供进度日志标明范围。</summary>
        private static string FindDatabaseName(TreeNode node)
        {
            while (node != null)
            {
                DatabaseNodeTag tag = node.Tag as DatabaseNodeTag;
                if (tag != null) return tag.DatabaseName;
                node = node.Parent;
            }

            return null;
        }

        /// <summary>按连接方案标识查找根节点。树已经重建后使用。</summary>
        private TreeNode FindConnectionNode(string connectionId)
        {
            foreach (TreeNode item in _tree.Nodes)
            {
                ConnectionProfileSnapshot tag = item.Tag as ConnectionProfileSnapshot;
                if (tag != null && string.Equals(tag.Id, connectionId, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return null;
        }

        private void EnsureDatabasePlaceholder(TreeNode connectionNode)
        {
            if (connectionNode == null || connectionNode.Nodes.Count > 0) return;
            connectionNode.Nodes.Add(new TreeNode("展开以加载数据库") { Tag = new PlaceholderTag(PlaceholderKinds.Databases) });
        }

        private static bool HasPlaceholder(TreeNode node, string kind)
        {
            return node != null && node.Nodes.Count == 1 && (node.Nodes[0].Tag as PlaceholderTag)?.Kind == kind;
        }

        private static void SetNodeMessage(TreeNode node, string message, string kind)
        {
            if (node == null) return;
            node.Nodes.Clear();
            node.Nodes.Add(new TreeNode(message) { Tag = new PlaceholderTag(kind) });
        }

        /// <summary>通知查询窗丢掉补全缓存。不读取列，也不弹窗。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">数据库名称。为空表示该连接下的全部库。</param>
        private void NotifyCatalogReloaded(string connectionId, string databaseName)
        {
            CatalogReloaded?.Invoke(this, new DatabaseCatalogReloadedEventArgs(connectionId, databaseName));
        }

        private void ApplyTreeVisualState()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ApplyTreeVisualState));
                return;
            }

            foreach (TreeNode root in _tree.Nodes)
            {
                ConnectionProfileSnapshot connection = root.Tag as ConnectionProfileSnapshot;
                if (connection == null) continue;
                bool connectionActive = string.Equals(_activeConnection?.Id, connection.Id, StringComparison.OrdinalIgnoreCase);
                string providerKey = DatabaseTreeImageCatalog.Provider(connection.ProviderId, connectionActive);
                root.Text = connection.Name;
                root.ImageKey = providerKey;
                root.SelectedImageKey = providerKey;
                ApplyChildrenState(root, connectionActive);
            }
        }

        private void ApplyChildrenState(TreeNode node, bool connectionActive)
        {
            foreach (TreeNode child in node.Nodes)
            {
                DatabaseNodeTag databaseTag = child.Tag as DatabaseNodeTag;
                if (databaseTag != null)
                {
                    bool databaseActive = connectionActive && string.Equals(_activeDatabase, databaseTag.DatabaseName, StringComparison.OrdinalIgnoreCase);
                    string key = DatabaseTreeImageCatalog.Database(databaseActive);
                    child.ImageKey = key;
                    child.SelectedImageKey = key;
                    ApplyNestedObjectState(child, databaseActive);
                    continue;
                }

                if (child.Tag is DatabaseObjectMetadata objectTag)
                {
                    string objectKey = objectTag.Kind == DatabaseObjectKind.View
                        ? DatabaseTreeImageCatalog.View(false)
                        : DatabaseTreeImageCatalog.Table(false);
                    child.ImageKey = objectKey;
                    child.SelectedImageKey = objectKey;
                }

                ApplyChildrenState(child, connectionActive);
            }
        }

        private void ApplyNestedObjectState(TreeNode databaseNode, bool databaseActive)
        {
            foreach (TreeNode schemaNode in databaseNode.Nodes)
            {
                schemaNode.ImageKey = DatabaseTreeImageCatalog.Database(databaseActive);
                schemaNode.SelectedImageKey = schemaNode.ImageKey;
                foreach (TreeNode groupNode in schemaNode.Nodes)
                {
                    ObjectGroupTag groupTag = groupNode.Tag as ObjectGroupTag;
                    bool viewGroup = groupTag != null && groupTag.IsView;
                    groupNode.ImageKey = viewGroup
                        ? DatabaseTreeImageCatalog.View(databaseActive)
                        : DatabaseTreeImageCatalog.Table(databaseActive);
                    groupNode.SelectedImageKey = groupNode.ImageKey;
                    foreach (TreeNode objectNode in groupNode.Nodes)
                    {
                        bool isView = viewGroup || (objectNode.Tag as DatabaseObjectMetadata)?.Kind == DatabaseObjectKind.View;
                        objectNode.ImageKey = isView
                            ? DatabaseTreeImageCatalog.View(databaseActive)
                            : DatabaseTreeImageCatalog.Table(databaseActive);
                        objectNode.SelectedImageKey = objectNode.ImageKey;
                    }
                }
            }
        }

        /// <summary>按会话里的展开记录恢复当前连接。读库和读表都在同一次进度里。</summary>
        private async void RestoreRememberedExpansionAsync()
        {
            List<ExpansionEntry> entries = ReadExpansionEntries();
            if (entries.Count == 0 || _activeConnection == null || _disposed) return;
            string connectionId = _activeConnection.Id;
            bool known = false;
            foreach (ExpansionEntry entry in entries)
            {
                if (string.Equals(entry.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase))
                {
                    known = true;
                    break;
                }
            }

            if (!known) return;
            TreeNode connectionNode = FindConnectionNode(connectionId);
            ConnectionProfileSnapshot connection = connectionNode == null ? null : connectionNode.Tag as ConnectionProfileSnapshot;
            if (connection == null) return;

            SuspendFilter();
            _suppressExpansionSave = true;
            try
            {
                await _operationRunner.RunAsync(
                    FindForm(),
                    "恢复连接树",
                    true,
                    (progress, token) => RestoreConnectionNodeAsync(connectionNode, connection, entries, progress, token));
                _suppressExpansionSave = false;
                RememberExpansion();
            }
            catch (OperationCanceledException)
            {
                CollapseRestored(connectionNode);
                SetNotice("已取消。");
            }
            catch (Exception)
            {
                CollapseRestored(connectionNode);
                SetNotice("未能恢复连接树。");
            }
            finally
            {
                _suppressExpansionSave = false;
                ResumeFilter();
            }
        }

        /// <summary>在一次进度里展开当前连接下记下的库、架构和分组。优先命中缓存，满 200 个对象的分组也填在这次进度里。</summary>
        private async Task RestoreConnectionNodeAsync(
            TreeNode connectionNode,
            ConnectionProfileSnapshot connection,
            List<ExpansionEntry> entries,
            IProgress<OperationProgress> progress,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (HasPlaceholder(connectionNode, PlaceholderKinds.Databases))
            {
                IReadOnlyList<DatabaseMetadata> databases;
                if (!_catalogCache.TryGetDatabases(connection, out databases))
                {
                    databases = await ReadDatabasesAsync(connection, progress, token);
                    if (_disposed || connectionNode.TreeView == null) return;
                    _catalogCache.SetDatabases(connection, databases);
                    NotifyCatalogReloaded(connection.Id, null);
                }
                if (_disposed || connectionNode.TreeView == null) return;
                FillDatabases(connectionNode, connection, databases);
                AdoptListedDatabases(connection, databases);
            }

            connectionNode.Expand();
            foreach (TreeNode databaseNode in Snapshot(connectionNode.Nodes))
            {
                token.ThrowIfCancellationRequested();
                DatabaseNodeTag database = databaseNode.Tag as DatabaseNodeTag;
                if (database == null || !WantsDatabase(entries, connection.Id, database.DatabaseName)) continue;
                if (HasPlaceholder(databaseNode, PlaceholderKinds.Schemas))
                {
                    IReadOnlyList<string> schemas;
                    if (!_catalogCache.TryGetSchemas(connection, database.DatabaseName, out schemas))
                    {
                        schemas = await ReadSchemasAsync(database, progress, token);
                        if (_disposed || databaseNode.TreeView == null) return;
                        _catalogCache.SetSchemas(connection, database.DatabaseName, schemas);
                    }
                    if (_disposed || databaseNode.TreeView == null) return;
                    FillSchemas(databaseNode, database, schemas);
                }

                databaseNode.Expand();
                foreach (TreeNode schemaNode in Snapshot(databaseNode.Nodes))
                {
                    token.ThrowIfCancellationRequested();
                    SchemaNodeTag schemaTag = schemaNode.Tag as SchemaNodeTag;
                    if (schemaTag == null || !WantsSchema(entries, connection.Id, database.DatabaseName, schemaTag.DisplayName))
                        continue;
                    schemaNode.Expand();
                    foreach (TreeNode groupNode in Snapshot(schemaNode.Nodes))
                    {
                        ObjectGroupTag group = groupNode.Tag as ObjectGroupTag;
                        if (group == null || !WantsGroup(entries, connection.Id, database.DatabaseName, schemaTag.DisplayName, group.IsView))
                            continue;
                        if (!group.IsLoaded)
                        {
                            DatabaseObjectKind kind = group.IsView ? DatabaseObjectKind.View : DatabaseObjectKind.Table;
                            IReadOnlyList<DatabaseObjectMetadata> objects;
                            if (!_catalogCache.TryGetObjects(connection, group.DatabaseName, group.SchemaName, kind, out objects))
                            {
                                objects = await ReadObjectGroupAsync(group, progress, token);
                                if (_disposed || groupNode.TreeView == null) return;
                                _catalogCache.SetObjects(connection, group.DatabaseName, group.SchemaName, kind, objects);
                                NotifyCatalogReloaded(group.ConnectionId, group.DatabaseName);
                            }
                            group.SetObjects(objects);
                        }
                        await ExpandSavedGroupAsync(groupNode, group, progress, token);
                    }
                }
            }
        }

        /// <summary>填入上次展开的分组。已经在内存里的节点直接展开，不再连一次。</summary>
        private async Task ExpandSavedGroupAsync(
            TreeNode groupNode,
            ObjectGroupTag group,
            IProgress<OperationProgress> progress,
            CancellationToken token)
        {
            if (HasPlaceholder(groupNode, PlaceholderKinds.Group))
            {
                int count = group.Objects == null ? 0 : group.Objects.Count;
                if (count == 0)
                    SetNodeMessage(groupNode, group.IsView ? "无可见视图。" : "无可见表。", PlaceholderKinds.Message);
                else if (count >= ObjectNodeBatchSize)
                    await FillObjectNodesAsync(groupNode, group, progress, token);
                else
                    FillObjectNodes(groupNode, group);
            }

            if (!_disposed && groupNode.TreeView != null)
                groupNode.Expand();
        }

        /// <summary>收起这次恢复出来的连接根。占位仍可再展开，不改已保存的展开记录。</summary>
        private void CollapseRestored(TreeNode connectionNode)
        {
            if (_disposed || connectionNode == null || connectionNode.TreeView == null) return;
            _suppressExpansionSave = true;
            try
            {
                connectionNode.Collapse(false);
            }
            finally
            {
                _suppressExpansionSave = false;
            }
        }

        /// <summary>把当前已展开的连接、库、架构和分组写进会话。恢复过程中不写。</summary>
        private void RememberExpansion()
        {
            if (_suppressExpansionSave || _filterView || _savingExpansion || _disposed) return;
            StringBuilder builder = new StringBuilder();
            foreach (TreeNode connectionNode in _tree.Nodes)
            {
                ConnectionProfileSnapshot connection = connectionNode.Tag as ConnectionProfileSnapshot;
                if (connection == null || !connectionNode.IsExpanded) continue;
                AppendExpansion(builder, connection.Id, null, null, null);
                foreach (TreeNode databaseNode in connectionNode.Nodes)
                {
                    DatabaseNodeTag database = databaseNode.Tag as DatabaseNodeTag;
                    if (database == null || !databaseNode.IsExpanded) continue;
                    AppendExpansion(builder, connection.Id, database.DatabaseName, null, null);
                    foreach (TreeNode schemaNode in databaseNode.Nodes)
                    {
                        SchemaNodeTag schemaTag = schemaNode.Tag as SchemaNodeTag;
                        if (schemaTag == null || !schemaNode.IsExpanded) continue;
                        AppendExpansion(builder, connection.Id, database.DatabaseName, schemaTag.DisplayName, null);
                        foreach (TreeNode groupNode in schemaNode.Nodes)
                        {
                            ObjectGroupTag group = groupNode.Tag as ObjectGroupTag;
                            if (group == null || !groupNode.IsExpanded) continue;
                            AppendExpansion(builder, connection.Id, database.DatabaseName, schemaTag.DisplayName, group.IsView ? "V" : "T");
                        }
                    }
                }
            }

            _savingExpansion = true;
            try
            {
                _settings.Set(_expansionSetting, builder.ToString());
            }
            finally
            {
                _savingExpansion = false;
            }
        }

        /// <summary>读出这扇窗上次展开的节点。字段用单元分隔符隔开，避免名称里的空格被拆开。</summary>
        private List<ExpansionEntry> ReadExpansionEntries()
        {
            List<ExpansionEntry> entries = new List<ExpansionEntry>();
            string raw = _settings.Get(_expansionSetting) ?? string.Empty;
            string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string[] parts = line.Split('\u001f');
                if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) continue;
                ExpansionEntry entry = new ExpansionEntry();
                entry.ConnectionId = parts[0].Trim();
                if (parts.Length > 1) entry.Database = parts[1];
                if (parts.Length > 2) entry.Schema = parts[2];
                if (parts.Length > 3) entry.Group = parts[3];
                entries.Add(entry);
            }

            return entries;
        }

        private static void AppendExpansion(StringBuilder builder, string connectionId, string database, string schema, string group)
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(connectionId ?? string.Empty);
            if (database == null) return;
            builder.Append('\u001f').Append(database);
            if (schema == null) return;
            builder.Append('\u001f').Append(schema);
            if (group == null) return;
            builder.Append('\u001f').Append(group);
        }

        private static bool WantsDatabase(List<ExpansionEntry> entries, string connectionId, string database)
        {
            foreach (ExpansionEntry entry in entries)
            {
                if (!string.Equals(entry.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(entry.Database, database, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static bool WantsSchema(List<ExpansionEntry> entries, string connectionId, string database, string schema)
        {
            foreach (ExpansionEntry entry in entries)
            {
                if (!string.Equals(entry.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(entry.Database, database, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(entry.Schema, schema, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static bool WantsGroup(List<ExpansionEntry> entries, string connectionId, string database, string schema, bool isView)
        {
            string kind = isView ? "V" : "T";
            foreach (ExpansionEntry entry in entries)
            {
                if (!string.Equals(entry.ConnectionId, connectionId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(entry.Database, database, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(entry.Schema, schema, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(entry.Group, kind, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        /// <summary>复制一层子节点，避免填入时改集合导致遍历中断。</summary>
        private static List<TreeNode> Snapshot(TreeNodeCollection nodes)
        {
            List<TreeNode> list = new List<TreeNode>();
            if (nodes == null) return list;
            foreach (TreeNode node in nodes)
                list.Add(node);
            return list;
        }

        /// <summary>一条已展开节点。库、架构或分组为空表示只展开到上一级。</summary>
        private struct ExpansionEntry
        {
            public string ConnectionId;
            public string Database;
            public string Schema;
            public string Group;
        }

        /// <summary>筛选期间从树上摘下的节点，清除筛选时按原位置放回。</summary>
        private struct HiddenTreeNode
        {
            public TreeNode Parent;
            public int Index;
            public TreeNode Node;
        }

        /// <summary>筛选替换分组子节点之前的子节点。对象清单仍留在分组标记上。</summary>
        private sealed class GroupChildSnapshot
        {
            public TreeNode Group;
            public List<TreeNode> Children;
        }

        /// <summary>挂起筛选视图，让随后的刷新看到完整树。没有筛选时不做任何事。</summary>
        private void SuspendFilter()
        {
            if (!_filtering || _disposed) return;
            _filterSuspendDepth++;
            if (_filterSuspendDepth == 1 && _filterView)
                RestoreFilterStructure();
        }

        /// <summary>结构改完后按当前关键字再筛。外层仍挂起时先不筛。</summary>
        private void ResumeFilter()
        {
            if (!_filtering || _disposed) return;
            if (_filterSuspendDepth == 0) return;
            _filterSuspendDepth--;
            if (_filterSuspendDepth > 0) return;
            CaptureExpansion();
            if (_filterApplying) return;
            StartApplyFilterView();
        }

        /// <summary>按当前关键字重建可见节点。关键字在等待进度窗时变了就再筛一次。</summary>
        private async void StartApplyFilterView()
        {
            if (_filterApplying || _disposed || !_filtering) return;
            _filterApplying = true;
            try
            {
                string applied = null;
                while (_filtering && _filterKeyword.Length > 0 && !string.Equals(applied, _filterKeyword, StringComparison.Ordinal))
                {
                    if (_filterView) RestoreFilterStructure();
                    applied = _filterKeyword;
                    await ApplyFilterViewAsync();
                }
            }
            finally
            {
                _filterApplying = false;
            }
        }

        /// <summary>留下命中的连接、库、架构和对象，并展开到已加载的命中项。</summary>
        /// <remarks>必须在界面线程调用。命中很多时进度窗会让出界面；取消则恢复筛选前的树。</remarks>
        private async Task ApplyFilterViewAsync()
        {
            if (!_filtering || _filterKeyword.Length == 0 || _disposed) return;
            List<TreeNode> largeGroups = new List<TreeNode>();
            _pendingMatches.Clear();
            _suppressExpansionSave = true;
            _filterView = true;
            _tree.BeginUpdate();
            try
            {
                foreach (TreeNode connection in Snapshot(_tree.Nodes))
                {
                    if (!KeepConnection(connection, largeGroups))
                        HideNode(connection);
                }
            }
            finally
            {
                _tree.EndUpdate();
                _suppressExpansionSave = false;
            }

            if (_disposed || !_filtering) return;
            if (largeGroups.Count > 0)
            {
                try
                {
                    await _operationRunner.RunAsync(
                        FindForm(),
                        "加载表和视图",
                        true,
                        (progress, token) => FillFilteredGroupsAsync(largeGroups, progress, token));
                }
                catch (OperationCanceledException)
                {
                    CancelFilterView();
                    SetNotice("已取消。");
                    return;
                }
                catch (Exception)
                {
                    CancelFilterView();
                    SetNotice("未能填入连接树。");
                    return;
                }
            }

            if (_disposed || !_filtering || !_filterView) return;
            _suppressExpansionSave = true;
            _tree.BeginUpdate();
            try
            {
                ExpandMatches(_tree.Nodes);
            }
            finally
            {
                _tree.EndUpdate();
                _suppressExpansionSave = false;
            }

            ApplyTreeVisualState();
            _tree.Invalidate();
        }

        /// <summary>取消这次筛选并把树放回筛选前。筛选框里的文字留给用户再按一次。</summary>
        private void CancelFilterView()
        {
            if (_filterView) RestoreFilterStructure();
            _filtering = false;
            _filterKeyword = string.Empty;
            _expandedBefore.Clear();
            _pendingMatches.Clear();
        }

        /// <summary>分批把命中的对象填进分组。进度窗结束前保持打开。</summary>
        private async Task FillFilteredGroupsAsync(
            List<TreeNode> groups,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            for (int groupIndex = 0; groupIndex < groups.Count; groupIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TreeNode groupNode = groups[groupIndex];
                List<DatabaseObjectMetadata> matches;
                if (!_pendingMatches.TryGetValue(groupNode, out matches) || matches == null) continue;
                bool active = IsUnderActiveDatabase(groupNode);
                int total = matches.Count;
                string scope = FindDatabaseName(groupNode);
                ReportTreeFill(progress, scope, "正在填入连接树，共 " + total.ToString("N0") + " 个");
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();

                _tree.BeginUpdate();
                try
                {
                    groupNode.Nodes.Clear();
                    int done = 0;
                    for (int index = 0; index < total; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (matches[index] == null) continue;
                        groupNode.Nodes.Add(CreateObjectNode(matches[index], active));
                        done++;
                        if (done % ObjectNodeBatchSize == 0 && done < total)
                        {
                            ReportTreeFill(progress, scope, "正在填入连接树，已完成 " + done.ToString("N0") + "/" + total.ToString("N0"));
                            await Task.Yield();
                        }
                    }
                }
                finally
                {
                    _tree.EndUpdate();
                }
            }
        }

        /// <summary>连接名命中，或已加载的下级命中时留下。未加载的库不打开。</summary>
        private bool KeepConnection(TreeNode connection, List<TreeNode> largeGroups)
        {
            ConnectionProfileSnapshot profile = connection.Tag as ConnectionProfileSnapshot;
            if (profile == null) return true;
            bool self = MatchHighlight.Contains(profile.Name, _filterKeyword);
            if (HasPlaceholder(connection, PlaceholderKinds.Databases) || HasPlaceholder(connection, PlaceholderKinds.Message))
                return self;

            bool childKept = false;
            foreach (TreeNode child in Snapshot(connection.Nodes))
            {
                if (KeepDatabase(child, largeGroups)) childKept = true;
                else HideNode(child);
            }

            return self || childKept;
        }

        /// <summary>库名命中，或已加载的架构、表、视图命中时留下。还没读架构时不展开。</summary>
        private bool KeepDatabase(TreeNode databaseNode, List<TreeNode> largeGroups)
        {
            DatabaseNodeTag tag = databaseNode.Tag as DatabaseNodeTag;
            if (tag == null) return false;
            bool self = MatchHighlight.Contains(tag.DatabaseName, _filterKeyword);
            if (HasPlaceholder(databaseNode, PlaceholderKinds.Schemas) || HasPlaceholder(databaseNode, PlaceholderKinds.Message))
                return self;

            bool childKept = false;
            foreach (TreeNode schema in Snapshot(databaseNode.Nodes))
            {
                if (KeepSchema(schema, largeGroups)) childKept = true;
                else HideNode(schema);
            }

            return self || childKept;
        }

        /// <summary>架构名命中，或其中已加载的表、视图命中时留下。</summary>
        private bool KeepSchema(TreeNode schema, List<TreeNode> largeGroups)
        {
            SchemaNodeTag schemaTag = schema.Tag as SchemaNodeTag;
            if (schemaTag == null) return false;
            bool self = MatchHighlight.Contains(schemaTag.DisplayName, _filterKeyword);
            bool childKept = false;
            foreach (TreeNode group in Snapshot(schema.Nodes))
            {
                if (KeepGroup(group, largeGroups)) childKept = true;
                else HideNode(group);
            }

            return self || childKept;
        }

        /// <summary>只为已加载且命中的对象建节点。未加载分组不触发连库。</summary>
        private bool KeepGroup(TreeNode groupNode, List<TreeNode> largeGroups)
        {
            ObjectGroupTag group = groupNode.Tag as ObjectGroupTag;
            if (group == null || !group.IsLoaded) return false;
            List<DatabaseObjectMetadata> matches = MatchingObjects(group);
            if (matches.Count == 0) return false;
            RememberGroupChildren(groupNode);
            groupNode.Nodes.Clear();
            if (matches.Count >= ObjectNodeBatchSize)
            {
                _pendingMatches[groupNode] = matches;
                largeGroups.Add(groupNode);
                return true;
            }

            bool active = IsUnderActiveDatabase(groupNode);
            for (int index = 0; index < matches.Count; index++)
            {
                if (matches[index] == null) continue;
                groupNode.Nodes.Add(CreateObjectNode(matches[index], active));
            }

            return true;
        }

        /// <summary>记下分组当前的子节点，清除筛选时放回，避免整库节点留在树上。</summary>
        private void RememberGroupChildren(TreeNode groupNode)
        {
            for (int index = 0; index < _groupSnapshots.Count; index++)
            {
                if (ReferenceEquals(_groupSnapshots[index].Group, groupNode)) return;
            }

            GroupChildSnapshot snapshot = new GroupChildSnapshot();
            snapshot.Group = groupNode;
            snapshot.Children = new List<TreeNode>();
            foreach (TreeNode child in groupNode.Nodes)
                snapshot.Children.Add(child);
            _groupSnapshots.Add(snapshot);
        }

        /// <summary>从已加载清单里取出名称或注释命中的对象。</summary>
        private List<DatabaseObjectMetadata> MatchingObjects(ObjectGroupTag group)
        {
            List<DatabaseObjectMetadata> matches = new List<DatabaseObjectMetadata>();
            IReadOnlyList<DatabaseObjectMetadata> items = group == null ? null : group.Objects;
            if (items == null) return matches;
            for (int index = 0; index < items.Count; index++)
            {
                if (ObjectMatches(items[index])) matches.Add(items[index]);
            }

            return matches;
        }

        /// <summary>对象名或注释是否包含当前关键字。</summary>
        private bool ObjectMatches(DatabaseObjectMetadata item)
        {
            if (item == null || _filterKeyword.Length == 0) return false;
            if (MatchHighlight.Contains(item.Name, _filterKeyword)) return true;
            string comment = item.Comment == null ? string.Empty : item.Comment.Trim();
            return MatchHighlight.Contains(comment, _filterKeyword);
        }

        /// <summary>筛选时分组括号里是命中个数，否则是这一组的全部对象。</summary>
        private int DisplayGroupCount(ObjectGroupTag group)
        {
            if (group == null || !group.IsLoaded || group.Objects == null) return 0;
            if (!_filterView) return group.Objects.Count;
            int count = 0;
            for (int index = 0; index < group.Objects.Count; index++)
            {
                if (ObjectMatches(group.Objects[index])) count++;
            }

            return count;
        }

        /// <summary>把节点从树上摘下，并记下父节点和原来的位置。</summary>
        private void HideNode(TreeNode node)
        {
            if (node == null) return;
            HiddenTreeNode hidden = new HiddenTreeNode();
            hidden.Parent = node.Parent;
            hidden.Index = node.Index;
            hidden.Node = node;
            _hiddenNodes.Add(hidden);
            node.Remove();
        }

        /// <summary>放回被摘下的节点和分组原来的子节点，并恢复筛选前的展开。</summary>
        private void RestoreFilterStructure()
        {
            _suppressExpansionSave = true;
            _filterView = false;
            _tree.BeginUpdate();
            try
            {
                for (int index = 0; index < _groupSnapshots.Count; index++)
                {
                    TreeNode group = _groupSnapshots[index].Group;
                    List<TreeNode> children = _groupSnapshots[index].Children;
                    if (group == null || children == null) continue;
                    group.Nodes.Clear();
                    for (int childIndex = 0; childIndex < children.Count; childIndex++)
                        group.Nodes.Add(children[childIndex]);
                }

                _groupSnapshots.Clear();
                for (int index = _hiddenNodes.Count - 1; index >= 0; index--)
                {
                    HiddenTreeNode hidden = _hiddenNodes[index];
                    if (hidden.Node == null) continue;
                    TreeNodeCollection nodes = hidden.Parent == null ? _tree.Nodes : hidden.Parent.Nodes;
                    int insertAt = hidden.Index;
                    if (insertAt < 0 || insertAt > nodes.Count) insertAt = nodes.Count;
                    nodes.Insert(insertAt, hidden.Node);
                }

                _hiddenNodes.Clear();
                _pendingMatches.Clear();
                ApplySavedExpansion(_tree.Nodes);
            }
            finally
            {
                _tree.EndUpdate();
                _suppressExpansionSave = false;
            }

            _tree.Invalidate();
        }

        /// <summary>把展开状态收回筛选开始前。不会去展开还会触发加载的占位节点。</summary>
        private void ApplySavedExpansion(TreeNodeCollection nodes)
        {
            foreach (TreeNode node in Snapshot(nodes))
            {
                bool want = _expandedBefore.Contains(node);
                if (want)
                {
                    if (!node.IsExpanded && !HasAnyPlaceholder(node))
                        node.Expand();
                }
                else if (node.IsExpanded)
                {
                    node.Collapse(false);
                }

                ApplySavedExpansion(node.Nodes);
            }
        }

        /// <summary>记下当前完整树上已经展开的节点，作为清除筛选时要回到的状态。</summary>
        private void CaptureExpansion()
        {
            _expandedBefore.Clear();
            CaptureExpansion(_tree.Nodes);
        }

        /// <summary>递归记下已展开节点。</summary>
        private void CaptureExpansion(TreeNodeCollection nodes)
        {
            foreach (TreeNode node in nodes)
            {
                if (node.IsExpanded) _expandedBefore.Add(node);
                if (node.Nodes.Count > 0) CaptureExpansion(node.Nodes);
            }
        }

        /// <summary>展开能看见已加载命中项的上级。只命中名称、子目录还没加载的节点不展开。</summary>
        private bool ExpandMatches(TreeNodeCollection nodes)
        {
            bool any = false;
            foreach (TreeNode node in Snapshot(nodes))
            {
                bool child = ExpandMatches(node.Nodes);
                bool self = NodeNameMatches(node);
                ObjectGroupTag group = node.Tag as ObjectGroupTag;
                bool groupHit = group != null && !HasPlaceholder(node, PlaceholderKinds.Group) && node.Nodes.Count > 0;
                if ((child || groupHit) && !node.IsExpanded && !HasAnyPlaceholder(node))
                    node.Expand();
                if (child || groupHit || self || node.Tag is DatabaseObjectMetadata)
                    any = true;
            }

            return any;
        }

        /// <summary>节点自身的名称或对象注释是否命中。分组名和占位文字不算。</summary>
        private bool NodeNameMatches(TreeNode node)
        {
            if (node == null || _filterKeyword.Length == 0) return false;
            ConnectionProfileSnapshot connection = node.Tag as ConnectionProfileSnapshot;
            if (connection != null) return MatchHighlight.Contains(connection.Name, _filterKeyword);
            DatabaseNodeTag database = node.Tag as DatabaseNodeTag;
            if (database != null) return MatchHighlight.Contains(database.DatabaseName, _filterKeyword);
            SchemaNodeTag schema = node.Tag as SchemaNodeTag;
            if (schema != null) return MatchHighlight.Contains(schema.DisplayName, _filterKeyword);
            DatabaseObjectMetadata item = node.Tag as DatabaseObjectMetadata;
            if (item != null) return ObjectMatches(item);
            return false;
        }

        /// <summary>未选中且正在筛选时，给命中片段铺淡黄底，并在文字截断时保留省略号。</summary>
        private void DrawFilterText(
            Graphics graphics,
            string text,
            Font font,
            Rectangle bounds,
            Color fore,
            Color back,
            TextFormatFlags flags,
            bool selected)
        {
            if (_filterView && !selected)
            {
                MatchHighlight.DrawText(graphics, text, font, bounds, fore, back, _filterKeyword, flags);
                if ((flags & TextFormatFlags.EndEllipsis) != 0
                    && MatchHighlight.Contains(text, _filterKeyword)
                    && bounds.Width > 0
                    && TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, bounds.Height), flags & ~TextFormatFlags.EndEllipsis).Width > bounds.Width)
                {
                    const string ellipsis = "…";
                    int width = Math.Min(bounds.Width, TextRenderer.MeasureText(graphics, ellipsis, font, new Size(int.MaxValue, bounds.Height), flags & ~TextFormatFlags.EndEllipsis).Width);
                    Rectangle end = new Rectangle(bounds.Right - width, bounds.Y, width, bounds.Height);
                    using (SolidBrush brush = new SolidBrush(back)) graphics.FillRectangle(brush, end);
                    TextRenderer.DrawText(graphics, ellipsis, font, end, fore, back, flags & ~TextFormatFlags.EndEllipsis);
                }
                return;
            }

            TextRenderer.DrawText(graphics, text ?? string.Empty, font, bounds, fore, back, flags);
        }

        /// <summary>节点还有占位子节点时，展开会去打开数据源。</summary>
        private static bool HasAnyPlaceholder(TreeNode node)
        {
            return HasPlaceholder(node, PlaceholderKinds.Databases)
                || HasPlaceholder(node, PlaceholderKinds.Schemas)
                || HasPlaceholder(node, PlaceholderKinds.Group)
                || HasPlaceholder(node, PlaceholderKinds.Message);
        }

        private void ControlDisposed(object sender, EventArgs e)
        {
            if (_disposed) return;
            _disposed = true;
            _connections.Changed -= ConnectionsChanged;
            _settings.Changed -= SettingsChanged;
            _tree.DrawNode -= TreeDrawNode;
            _tree.NodeMouseClick -= TreeNodeMouseClick;
            _tree.MouseDown -= TreeSurfaceMouseDown;
            _tree.MouseUp -= TreeMouseUp;
            _tree.NodeMouseDoubleClick -= TreeNodeMouseDoubleClick;
            _tree.BeforeExpand -= TreeBeforeExpand;
            _tree.AfterExpand -= TreeAfterExpand;
            _tree.AfterCollapse -= TreeAfterCollapse;
            _tree.AfterSelect -= TreeAfterSelect;
            _nodeMenu.Dispose();
            _blankMenu.Dispose();
            _copyMenu.Dispose();
            _catalogNodeMenu.Dispose();
            _objectMenu.Dispose();
            foreach (Image image in _menuImages) image.Dispose();
            _images.Dispose();
            if (_activeNameFont != null) _activeNameFont.Dispose();
        }

        /// <summary>在系统生成节点提示后限制宽度，使长注释可以折行。</summary>
        private sealed class DatabaseTreeView : TreeView
        {
            private const int NotifyMessage = 0x004e;
            private const int GetToolTipText = -530;
            private const int ToolTipSetMaxWidth = 0x0418;

            [DllImport("user32.dll")]
            private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

            /// <summary>WinForms 会在提示回调中重置宽度，因此在基类处理完成后设置。</summary>
            protected override void WndProc(ref Message message)
            {
                bool toolTipText = message.Msg == NotifyMessage
                    && message.LParam != IntPtr.Zero
                    && Marshal.ReadInt32(message.LParam, 2 * IntPtr.Size) == GetToolTipText;
                IntPtr toolTip = toolTipText ? Marshal.ReadIntPtr(message.LParam) : IntPtr.Zero;
                base.WndProc(ref message);
                if (toolTip == IntPtr.Zero) return;
                int width = Math.Min(Font.Height * 32, Math.Max(1, Screen.FromControl(this).WorkingArea.Width - 32));
                SendMessage(toolTip, ToolTipSetMaxWidth, IntPtr.Zero, (IntPtr)width);
            }
        }

        private sealed class DatabaseNodeTag
        {
            public DatabaseNodeTag(string connectionId, string databaseName)
            {
                ConnectionId = connectionId;
                DatabaseName = databaseName;
            }

            public string ConnectionId { get; }
            public string DatabaseName { get; }
        }

        private sealed class SchemaNodeTag
        {
            public SchemaNodeTag(string connectionId, string databaseName, string schemaName)
            {
                ConnectionId = connectionId ?? string.Empty;
                DatabaseName = databaseName ?? string.Empty;
                SchemaName = schemaName ?? string.Empty;
                DisplayName = string.IsNullOrWhiteSpace(SchemaName) ? "default" : SchemaName;
            }

            public string ConnectionId { get; }
            public string DatabaseName { get; }
            public string SchemaName { get; }
            public string DisplayName { get; }
        }

        /// <summary>表或视图分组的来源信息与懒加载状态。</summary>
        private sealed class ObjectGroupTag
        {
            /// <summary>创建尚未加载对象的惰性分组。</summary>
            public ObjectGroupTag(string connectionId, string databaseName, string schemaName, bool isView)
            {
                ConnectionId = connectionId ?? string.Empty;
                DatabaseName = databaseName ?? string.Empty;
                SchemaName = schemaName ?? string.Empty;
                IsView = isView;
            }

            /// <summary>获取所属连接方案标识。</summary>
            public string ConnectionId { get; }

            /// <summary>获取所属数据库名称。</summary>
            public string DatabaseName { get; }

            /// <summary>获取所属架构名称；空字符串表示默认架构。</summary>
            public string SchemaName { get; }

            /// <summary>为 true 时这一组是视图。展开记录认这个标记，不认带数量的显示文字。</summary>
            public bool IsView { get; }

            /// <summary>获取这一组是否已加载完对象清单。</summary>
            public bool IsLoaded { get; private set; }

            /// <summary>获取这一组的对象。未加载时为 null。</summary>
            public IReadOnlyList<DatabaseObjectMetadata> Objects { get; private set; }

            /// <summary>写入已加载的对象清单并标记完成。</summary>
            public void SetObjects(IReadOnlyList<DatabaseObjectMetadata> objects)
            {
                Objects = objects ?? new DatabaseObjectMetadata[0];
                IsLoaded = true;
            }

            /// <summary>清空已加载对象并恢复未加载状态。</summary>
            public void Reset()
            {
                Objects = null;
                IsLoaded = false;
            }
        }

        private sealed class PlaceholderTag
        {
            public PlaceholderTag(string kind)
            {
                Kind = kind;
            }

            public string Kind { get; }
        }

        private static class PlaceholderKinds
        {
            public const string Databases = "databases";
            public const string Schemas = "schemas";
            public const string Group = "group";
            public const string Message = "message";
        }
    }

    /// <summary>连接树重新读完目录时，告诉 SQL 补全哪一份缓存作废。</summary>
    public sealed class DatabaseCatalogReloadedEventArgs : EventArgs
    {
        /// <summary>创建事件参数。</summary>
        /// <param name="connectionId">连接方案标识。</param>
        /// <param name="databaseName">重新读完的数据库。为空表示该连接下的全部库都作废。</param>
        public DatabaseCatalogReloadedEventArgs(string connectionId, string databaseName)
        {
            ConnectionId = connectionId ?? string.Empty;
            DatabaseName = databaseName ?? string.Empty;
        }

        /// <summary>获取连接方案标识。</summary>
        public string ConnectionId { get; }

        /// <summary>获取数据库名称。为空表示丢掉该连接的全部分目录缓存。</summary>
        public string DatabaseName { get; }
    }

    /// <summary>携带被点击表或视图的真实来源，供结构读取、查询生成与名称复制共用。</summary>
    public sealed class DatabaseObjectEventArgs : EventArgs
    {
        /// <summary>创建对象操作请求；对象与连接来自同一棵树的节点。</summary>
        /// <param name="connection">实际所属连接快照，不是全局当前连接。</param>
        /// <param name="databaseName">实际所属数据库。</param>
        /// <param name="databaseObject">真实表/视图及其架构。</param>
        public DatabaseObjectEventArgs(ConnectionProfileSnapshot connection, string databaseName, DatabaseObjectMetadata databaseObject)
        {
            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            DatabaseName = databaseName ?? throw new ArgumentNullException(nameof(databaseName));
            DatabaseObject = databaseObject ?? throw new ArgumentNullException(nameof(databaseObject));
        }

        /// <summary>获取对象所属连接的快照。</summary>
        public ConnectionProfileSnapshot Connection { get; }

        /// <summary>获取对象所属数据库名。</summary>
        public string DatabaseName { get; }

        /// <summary>获取表或视图及其真实架构名。</summary>
        public DatabaseObjectMetadata DatabaseObject { get; }
    }
}
