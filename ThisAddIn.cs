using System;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Excel;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;
using DB2Sheet.Providers;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using DB2Sheet.UI;
using ExcelInterop = Microsoft.Office.Interop.Excel;
using OfficeCore = Microsoft.Office.Core;
using DB2Sheet.UI.BatchRefresh;
using DB2Sheet.UI.Query;
using DB2Sheet.UI.Settings;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet
{
    /// <summary>Excel VSTO 加载项入口，负责生命周期、依赖组装、Ribbon 创建和顶层窗体管理。</summary>
    /// <remarks>
    /// 服务在首次启动或 Ribbon 操作前延迟初始化。SQL 编辑和批量刷新窗体保持单实例；设置中心和关于使用模态临时窗体。
    /// 卸载时关闭仍打开的窗体，并结束 JDBC 转接进程。
    /// </remarks>
    public partial class ThisAddIn
    {
        private ApplicationPaths _paths;
        private ILogger _logger;
        private IProviderRegistry _providers;
        private ISettingsRegistry _settingsRegistry;
        private ISettingsStore _settings;
        private IConnectionProfileRepository _connections;
        private IQueryProfileRepository _queries;
        private DatabaseTreeCatalogCache _treeCatalogCache;
        private IDataSourceExecutionService _executionService;
        private IOperationRunner _operationRunner;
        private IQueryBufferService _queryBuffer;
        private IExcelResultWriter _resultWriter;
        private ISqlSheetTaskReader _taskReader;
        private IBatchRefreshService _batchRefresh;
        private JdbcBridgeHost _jdbcBridge;
        private IJdbcEnvironmentStore _jdbcEnvironment;
        private AiAssistant _assistant;
        private QueryEditorForm _queryEditorForm;
        private SheetRefreshForm _sheetRefreshForm;
        private DB2SheetRibbon _ribbon;
        private AddInWarmupCoordinator _warmup;
        private WorksheetContextMenuHost _contextMenuHost;
        private bool _queryEditorOpenedOnce;
        private bool _sheetRefreshOpenedOnce;
        private bool _settingsOpenedOnce;
        private bool _aboutOpenedOnce;

        /// <summary>Excel 加载插件时异步启动版本检查与空闲静默预热，不在加载钩子内同步阻塞。</summary>
        private void ThisAddIn_Startup(object sender, System.EventArgs e)
        {
            ReleaseUpdateMonitor.Start(null);
            _contextMenuHost = new WorksheetContextMenuHost();
            _contextMenuHost.Attach(
                Application,
                CanDrillDownActiveSheet,
                DrillDownFromActiveSheet,
                () => _ribbon?.InvalidateDrillDownMenus(),
                ReportUiError);
            _warmup = new AddInWarmupCoordinator(WarmUpOnIdle);
            _warmup.Start();
        }

        /// <summary>Excel 卸载插件时停止预热、释放 Ribbon、销毁所有功能窗体，并在符合条件时弹出新版本提醒。</summary>
        private void ThisAddIn_Shutdown(object sender, System.EventArgs e)
        {
            _warmup?.Dispose();
            _warmup = null;
            _contextMenuHost?.Dispose();
            _contextMenuHost = null;
            _ribbon?.Dispose();
            _ribbon = null;
            if (_queryEditorForm != null)
            {
                _queryEditorForm.CloseForShutdown();
                _queryEditorForm = null;
            }
            CloseForm(_sheetRefreshForm);
            _sheetRefreshForm = null;
            _jdbcBridge?.Dispose();
            _jdbcBridge = null;
            ReleaseUpdatePromptService.PromptOnShutdown(_settings, _logger);
        }

        /// <summary>宿主空闲帧静默初始化服务并预建隐藏常驻查询窗壳层（无连接方案时不建窗体）。</summary>
        private void WarmUpOnIdle()
        {
            EnsureServices();
            ReleaseUpdateMonitor.Start(_logger);
            if (_queryEditorForm != null && !_queryEditorForm.IsDisposed) return;
            if (_connections.GetAll().Count == 0) return;

            QueryEditorForm shell = CreateQueryEditorForm(null);
            shell.EnableResidentShell();
            shell.WarmHandles();
            _queryEditorForm = shell;
        }

        /// <summary>创建 Office 请求的自定义 Ribbon 扩展对象。</summary>
        /// <returns>绑定到本加载项 UI 入口的 Ribbon 实例。</returns>
        protected override OfficeCore.IRibbonExtensibility CreateRibbonExtensibilityObject()
        {
            if (_ribbon != null) return _ribbon;
            _ribbon = new DB2SheetRibbon(
                OpenQueryEditor,
                OpenSheetRefresh,
                OpenSettings,
                OpenAbout,
                ReportUiError,
                CanDrillDownActiveSheet,
                DrillDownFromActiveSheet,
                !WorksheetContextMenuHost.IsWpsHost());
            return _ribbon;
        }

        /// <summary>按依赖顺序创建路径、日志、提供程序、仓储和业务服务。</summary>
        /// <remarks>
        /// 路径与日志先提供给失败记录；其余服务全部构造完成后再提交，避免初始化失败留下已就绪的半完成状态。
        /// </remarks>
        private void EnsureServices()
        {
            if (_providers != null) return;

            ApplicationPaths paths = new ApplicationPaths();
            ILogger logger = new FileLogger(paths);
            _paths = paths;
            _logger = logger;
            JdbcBridgeHost jdbcBridge = null;

            try
            {
                IJdbcEnvironmentStore jdbcEnvironment;
                ProviderRegistry providers = CreateProviderRegistry(
                    paths, logger, out jdbcEnvironment, out jdbcBridge);

                ISettingsRegistry settingsRegistry = SettingsRegistry.CreateDefault();
                ISettingsStore settings = new JsonSettingsStore(paths, settingsRegistry);
                IConnectionProfileRepository connections = new ConnectionProfileRepository(paths);
                IQueryProfileRepository queries = new QueryProfileRepository(settings);
                DatabaseTreeCatalogCache treeCatalogCache = new DatabaseTreeCatalogCache(paths, logger);

                IDataSourceExecutionService executionService =
                    new DataSourceExecutionService(providers, logger);
                IOperationRunner operationRunner = new OperationRunner(logger);
                IQueryBufferService queryBuffer = new QueryBufferService(executionService, logger);
                IExcelResultWriter resultWriter = new ExcelResultWriter(logger);
                ISqlSheetTaskReader taskReader = new SqlSheetTaskReader();
                IBatchRefreshService batchRefresh =
                    new BatchRefreshService(queryBuffer, resultWriter, logger);
                AiAssistant assistant = new AiAssistant(paths, logger);

                _providers = providers;
                _settingsRegistry = settingsRegistry;
                _settings = settings;
                _connections = connections;
                _queries = queries;
                _treeCatalogCache = treeCatalogCache;
                _executionService = executionService;
                _operationRunner = operationRunner;
                _queryBuffer = queryBuffer;
                _resultWriter = resultWriter;
                _taskReader = taskReader;
                _batchRefresh = batchRefresh;
                _jdbcBridge = jdbcBridge;
                _jdbcEnvironment = jdbcEnvironment;
                _assistant = assistant;
            }
            catch (Exception)
            {
                DisposeJdbcBridge(jdbcBridge);
                throw;
            }
        }

        /// <summary>创建内置数据源注册表及 JDBC 运行环境。</summary>
        /// <param name="paths">提供 JDBC 资源目录。</param>
        /// <param name="logger">记录数据源初始化及运行异常。</param>
        /// <param name="jdbcEnvironment">成功创建后返回 JDBC 环境存储。</param>
        /// <param name="jdbcBridge">成功创建后返回由加载项负责释放的 JDBC 转接进程宿主。</param>
        /// <returns>包含内置与 JDBC 数据源的注册表。</returns>
        private static ProviderRegistry CreateProviderRegistry(
            ApplicationPaths paths,
            ILogger logger,
            out IJdbcEnvironmentStore jdbcEnvironment,
            out JdbcBridgeHost jdbcBridge)
        {
            ProviderRegistry providers = new ProviderRegistry();
            providers.Register(new SqlServerProvider(logger));
            providers.Register(new MySqlProvider(logger));
            providers.Register(new PostgreSqlProvider(logger));
            providers.Register(new SqliteProvider(logger));
            providers.Register(new DuckDbProvider(logger));

            jdbcEnvironment = new JdbcEnvironmentStore(paths);
            jdbcBridge = new JdbcBridgeHost(logger, paths.RootDirectory);
            providers.Register(new JdbcProvider(jdbcBridge, jdbcEnvironment, logger));
            return providers;
        }

        /// <summary>轻量检测当前活动工作表是否在 SQL 工作表中存在对应非空任务，供右键菜单动态禁用/启用。</summary>
        /// <returns>存在可用任务时返回 true；异常时记诊断日志并返回 false，避免打断右键弹出。</returns>
        private bool CanDrillDownActiveSheet()
        {
            try
            {
                ExcelInterop.Workbook workbook = Application.ActiveWorkbook;
                if (workbook == null) return false;
                ExcelInterop.Worksheet sheet = workbook.ActiveSheet as ExcelInterop.Worksheet;
                if (sheet == null) return false;
                return ExcelDrillDownReader.HasMatchingSqlTask(workbook, sheet);
            }
            catch (Exception exception)
            {
                _logger?.Write(LogSeverity.Warning, "检测工作表钻取可用状态失败。", exception: exception);
                return false;
            }
        }

        /// <summary>从 Excel/WPS 活动工作表右键菜单发起「钻取明细(生成查询SQL)」。</summary>
        private void DrillDownFromActiveSheet()
        {
            ExecuteUiAction(() =>
            {
                ExcelInterop.Workbook workbook = RequireActiveWorkbook();
                ExcelInterop.Worksheet sheet = workbook.ActiveSheet as ExcelInterop.Worksheet;
                ExcelInterop.Range selection = Application.Selection as ExcelInterop.Range;
                DrillDownContext context;
                string errorMessage;
                if (!ExcelDrillDownReader.TryBuildContext(workbook, sheet, selection, out context, out errorMessage))
                {
                    MessageDialog.Warn(null, errorMessage ?? "无法读取当前工作表钻取数据。", AppPresentation.DrillDownAction);
                    return;
                }

                if (!EnsureConnectionProfile(AppPresentation.DrillDownAction)) return;
                OpenQueryEditor();
                if (_queryEditorForm == null || _queryEditorForm.IsDisposed) return;
                _queryEditorForm.StartDrillDown(context);
            });
        }

        /// <summary>打开或激活 SQL 编辑单实例窗体。</summary>
        /// <remarks>还没有连接方案时不创建窗体，提示先到连接管理新建。第一次打开在布局完成前保持透明。已经打开时只激活。</remarks>
        private void OpenQueryEditor()
        {
            ExecuteUiAction(() =>
            {
                ExcelInterop.Workbook workbook = RequireActiveWorkbook();
                if (_queryEditorForm != null && !_queryEditorForm.IsDisposed)
                {
                    if (_queryEditorForm.Visible)
                    {
                        ActivateForm(_queryEditorForm);
                        return;
                    }

                    if (!EnsureConnectionProfile(AppPresentation.SqlEditorTitle)) return;
                    OpeningBannerForm banner = null;
                    try
                    {
                        if (!_queryEditorOpenedOnce)
                            banner = ShowOpeningBanner();
                        _queryEditorForm.OpenResidentSession(workbook);
                        _queryEditorOpenedOnce = true;
                    }
                    finally
                    {
                        CloseOpeningBanner(banner);
                    }
                    return;
                }

                if (!EnsureConnectionProfile(AppPresentation.SqlEditorTitle)) return;

                OpenPreparedForm(
                    () =>
                    {
                        QueryEditorForm form = CreateQueryEditorForm(workbook);
                        form.EnableResidentShell();
                        return form;
                    },
                    OnQueryEditorOpened,
                    !_queryEditorOpenedOnce);
                _queryEditorOpenedOnce = true;
            });
        }

        /// <summary>打开或激活批量刷新单实例窗体。</summary>
        /// <remarks>先确认有 SQL 工作表，再确认至少有一个连接方案。任一不满足都不创建窗体。第一次打开在布局完成前保持透明。已经打开时只激活。</remarks>
        private void OpenSheetRefresh()
        {
            ExecuteUiAction(() =>
            {
                ExcelInterop.Workbook workbook = RequireActiveWorkbook();
                if (_sheetRefreshForm != null && !_sheetRefreshForm.IsDisposed)
                {
                    ActivateForm(_sheetRefreshForm);
                    return;
                }

                if (!EnsureSqlSheet(workbook)) return;
                if (!EnsureConnectionProfile("Sheet 批量刷新")) return;

                OpenPreparedForm(
                    () => CreateSheetRefreshForm(workbook),
                    OnSheetRefreshOpened,
                    !_sheetRefreshOpenedOnce);
                _sheetRefreshOpenedOnce = true;
            });
        }

        /// <summary>创建 SQL 编辑窗体并登记单实例关闭处理。</summary>
        /// <param name="workbook">查询窗体绑定的当前 Excel 工作簿。</param>
        /// <returns>尚未显示、由调用方负责打开的查询窗体。</returns>
        private QueryEditorForm CreateQueryEditorForm(ExcelInterop.Workbook workbook)
        {
            QueryEditorForm form = new QueryEditorForm(
                _queries,
                _connections,
                _providers,
                _executionService,
                _queryBuffer,
                _resultWriter,
                _taskReader,
                _operationRunner,
                _settings,
                workbook,
                _jdbcEnvironment,
                _assistant,
                OpenSettingsCategory,
                OpenSetting,
                new QueryHistoryStore(_paths),
                _treeCatalogCache);
            form.FormClosed += QueryEditorFormClosed;
            return form;
        }

        /// <summary>记录已显示的查询窗体，供重复 Ribbon 操作激活。</summary>
        /// <param name="form">已经显示但尚未完成首帧揭示的查询窗体。</param>
        private void OnQueryEditorOpened(AppForm form)
        {
            _queryEditorForm = (QueryEditorForm)form;
        }

        /// <summary>查询窗体关闭时仅清除仍指向该实例的字段。</summary>
        private void QueryEditorFormClosed(object sender, FormClosedEventArgs args)
        {
            if (ReferenceEquals(_queryEditorForm, sender))
                _queryEditorForm = null;
        }

        /// <summary>创建批量刷新窗体并登记单实例关闭处理。</summary>
        /// <param name="workbook">刷新窗体读取 SQL 任务时绑定的当前 Excel 工作簿。</param>
        /// <returns>尚未显示、由调用方负责打开的刷新窗体。</returns>
        private SheetRefreshForm CreateSheetRefreshForm(ExcelInterop.Workbook workbook)
        {
            SheetRefreshForm form = new SheetRefreshForm(
                _connections,
                _providers,
                _executionService,
                _operationRunner,
                _settings,
                _taskReader,
                _batchRefresh,
                workbook,
                _jdbcEnvironment,
                OpenSettingsCategory,
                OpenSetting,
                _treeCatalogCache);
            form.FormClosed += SheetRefreshFormClosed;
            return form;
        }

        /// <summary>记录已显示的刷新窗体，供重复 Ribbon 操作激活。</summary>
        /// <param name="form">已经显示但尚未完成首帧揭示的刷新窗体。</param>
        private void OnSheetRefreshOpened(AppForm form)
        {
            _sheetRefreshForm = (SheetRefreshForm)form;
        }

        /// <summary>刷新窗体关闭时仅清除仍指向该实例的字段。</summary>
        private void SheetRefreshFormClosed(object sender, FormClosedEventArgs args)
        {
            if (ReferenceEquals(_sheetRefreshForm, sender))
                _sheetRefreshForm = null;
        }

        /// <summary>创建并显示功能窗体。布局完成前保持透明，再一次画出来。</summary>
        /// <param name="create">创建窗体并挂上关闭回调。</param>
        /// <param name="opened">窗体已经显示但仍透明时收下实例。失败关闭会先于这一步，或在关闭回调里清掉。</param>
        /// <param name="showBanner">为 true 时在准备与首帧布局期间显示打开横幅。</param>
        /// <remarks>
        /// 必须在 Excel 界面线程调用。打开横幅和主窗体分别在显示时定位，主窗体完成首帧绘制后、延后提示弹出前关闭横幅。
        /// 创建或显示失败时关掉已经创建的窗体和横幅，再把异常交给调用方。仍透明时的后续失败同样关掉窗体。
        /// </remarks>
        private static void OpenPreparedForm(Func<AppForm> create, Action<AppForm> opened, bool showBanner)
        {
            if (create == null) throw new ArgumentNullException(nameof(create));
            AppForm form = null;
            OpeningBannerForm banner = null;
            try
            {
                if (showBanner)
                    banner = ShowOpeningBanner();
                form = create();
                if (form == null) throw new InvalidOperationException("没有创建窗体。");
                form.Show();
                if (opened != null) opened(form);
            }
            catch (Exception)
            {
                CloseOpeningForm(form);
                CloseOpeningBanner(banner);
                throw;
            }

            try
            {
                form.RevealFirstShow(() => CloseOpeningBanner(banner));
                form.Activate();
            }
            catch (Exception)
            {
                if (!form.IsDisposed && form.Opacity < 1)
                    CloseOpeningForm(form);
                throw;
            }
            finally
            {
                CloseOpeningBanner(banner);
            }
        }

        /// <summary>创建、显示并同步刷新无边框打开横幅，仅在 UI 线程调用。</summary>
        /// <returns>已显示的打开横幅实例，由调用方在首帧绘制后或异常时关闭。</returns>
        private static OpeningBannerForm ShowOpeningBanner()
        {
            OpeningBannerForm banner = new OpeningBannerForm();
            try
            {
                banner.Show();
                banner.Refresh();
                return banner;
            }
            catch (Exception)
            {
                CloseOpeningBanner(banner);
                throw;
            }
        }

        /// <summary>打开失败时关掉已经创建的功能窗体，避免它停在透明状态。</summary>
        /// <param name="form">可能为空或已释放的窗体。</param>
        /// <remarks>关闭过程的异常只用于清理，不再向外抛。</remarks>
        private static void CloseOpeningForm(Form form)
        {
            if (form == null || form.IsDisposed) return;
            try
            {
                form.Close();
            }
            catch (Exception)
            {
                // 打开已经失败。关闭时的异常不能盖住原来的错误。
            }
        }

        /// <summary>结束打开横幅。清理失败时忽略异常，避免遮盖主流程结果。</summary>
        /// <param name="banner">可能为空或已释放的横幅窗。</param>
        private static void CloseOpeningBanner(Form banner)
        {
            if (banner == null || banner.IsDisposed) return;
            try
            {
                banner.Close();
            }
            catch (Exception)
            {
                // 仅用于清理横幅层，不能影响主窗体打开结果。
            }
        }

        /// <summary>没有连接方案时提示先去连接管理新建。</summary>
        /// <param name="featureName">提示窗口标题中的功能名，与对应功能窗体标题一致。</param>
        /// <returns>至少有一个连接方案时为 true。没有时已弹出说明，调用方不要打开窗体。</returns>
        private bool EnsureConnectionProfile(string featureName)
        {
            if (_connections.GetAll().Count > 0) return true;
            MessageDialog.Warn(
                null,
                AppPresentation.NoConnectionPrompt,
                featureName);
            return false;
        }

        /// <summary>确认当前工作簿包含批量刷新所需的 SQL 工作表。</summary>
        /// <param name="workbook">要检查的当前 Excel 工作簿。</param>
        /// <returns>存在 SQL 工作表时为 true；否则已提示用户并返回 false。</returns>
        private bool EnsureSqlSheet(ExcelInterop.Workbook workbook)
        {
            if (_taskReader.Exists(workbook)) return true;

            MessageDialog.Warn(
                null,
                "当前工作簿没有名为 SQL 的工作表。",
                "Sheet 批量刷新");
            return false;
        }

        /// <summary>通过统一设置入口定位关于页，沿用宿主的所有者、忙碌和草稿规则。</summary>
        private void OpenAbout()
        {
            ShowSettings("About", showBanner: !_aboutOpenedOnce, onOpened: () => _aboutOpenedOnce = true);
        }

        /// <summary>以模态方式打开设置窗体。</summary>
        private void OpenSettings()
        {
            ShowSettings(null, showBanner: !_settingsOpenedOnce, onOpened: () => _settingsOpenedOnce = true);
        }

        /// <summary>由业务窗在界面线程定向打开设置分类，模态所有者由调用方传入。</summary>
        /// <param name="owner">触发导航的查询或刷新窗。</param>
        /// <param name="category">稳定分类标识或受支持的旧分类。</param>
        private void OpenSettingsCategory(IWin32Window owner, string category)
        {
            ShowSettings(category, null, owner, showBanner: false);
        }

        /// <summary>以模态方式打开设置窗体，并按设置键停在该项。</summary>
        /// <param name="owner">设置窗的所有者。从查询或批量刷新点开时传入该窗，使设置窗压在它上面。</param>
        /// <param name="key">要聚焦的设置键。为空时不聚焦。</param>
        /// <remarks>在 Excel UI 线程调用。窗体关闭前会挡住所有者。</remarks>
        private void OpenSetting(IWin32Window owner, string key)
        {
            ShowSettings(null, key, owner, showBanner: false);
        }

        /// <summary>以模态方式打开设置窗体。</summary>
        /// <param name="initialCategory">稳定分类或旧分类；宿主将旧分类合并为 SQL 查询或其他，未知目标回到数据库连接。</param>
        /// <param name="initialKey">打开后聚焦的设置键。为空时不聚焦。</param>
        /// <param name="owner">设置窗的所有者。为空时不指定所有者，与功能区入口一致。</param>
        /// <param name="showBanner">为 true 时在首次打开准备及首帧呈现期间显示打开横幅。</param>
        /// <param name="onOpened">窗体准备完成并即将显示时调用的会话首次标记回调。</param>
        /// <remarks>在 Excel 界面线程创建并拥有临时模态设置窗。仅传递已提交服务，不执行页面检测或保存。</remarks>
        private void ShowSettings(
            string initialCategory,
            string initialKey = null,
            IWin32Window owner = null,
            bool showBanner = false,
            Action onOpened = null)
        {
            ExecuteUiAction(() =>
            {
                OpeningBannerForm banner = null;
                try
                {
                    if (showBanner)
                        banner = ShowOpeningBanner();
                    using (SettingsForm form = SettingsForm.Prepare(
                        owner,
                        () => CreateSettingsForm(initialCategory, initialKey)))
                    {
                        CloseOpeningBanner(banner);
                        banner = null;
                        if (form == null) return;
                        onOpened?.Invoke();
                        if (owner == null)
                            form.ShowDialog();
                        else
                            form.ShowDialog(owner);
                    }
                }
                finally
                {
                    CloseOpeningBanner(banner);
                }
            });
        }

        /// <summary>构造统一设置中心，并带入调用方指定的分类或设置项。</summary>
        /// <param name="initialCategory">初始分类；为空时使用设置中心默认分类。</param>
        /// <param name="initialKey">初始聚焦的设置键；为空时不指定。</param>
        /// <returns>完成依赖注入、尚未显示的设置窗体。</returns>
        private SettingsForm CreateSettingsForm(string initialCategory, string initialKey)
        {
            return new SettingsForm(
                _settingsRegistry,
                _settings,
                _connections,
                _providers,
                _executionService,
                _operationRunner,
                _jdbcEnvironment,
                _assistant,
                _paths,
                _queries,
                initialCategory,
                initialKey);
        }

        /// <summary>统一执行 Ribbon UI 操作并记录、显示未处理异常。</summary>
        /// <param name="action">要在 Excel UI 线程执行的操作。</param>
        private void ExecuteUiAction(Action action)
        {
            try
            {
                EnsureServices();
                ReleaseUpdateMonitor.Start(_logger);
                action();
            }
            catch (Exception exception)
            {
                ReportUiError(exception);
            }
        }

        /// <summary>在宿主 UI 线程报告启动、命令及通知错误，不为报告错误重新初始化服务。</summary>
        /// <param name="exception">保留类型、堆栈及内部原因链的原始异常。</param>
        private void ReportUiError(Exception exception)
        {
            // 此字段只由 EnsureServices 注入 FileLogger，其诊断写入保证不抛出。
            _logger?.Write(LogSeverity.Error, "加载项 UI 操作失败。", exception: exception);
            MessageDialog.Error(null, exception);
        }

        /// <summary>获取当前活动工作簿。</summary>
        /// <returns>Excel 当前活动工作簿 COM 对象。</returns>
        /// <exception cref="InvalidOperationException">当前没有打开或创建工作簿。</exception>
        private ExcelInterop.Workbook RequireActiveWorkbook()
        {
            return Application.ActiveWorkbook ??
                throw new InvalidOperationException("请先打开或创建一个 Excel 工作簿。");
        }

        /// <summary>恢复、显示并激活已存在的非模态窗体。</summary>
        /// <param name="form">要激活的窗体。</param>
        private static void ActivateForm(AppForm form)
        {
            if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
            form.Show();
            form.Activate();
        }

        /// <summary>安全关闭尚未释放的窗体。</summary>
        /// <param name="form">可能为空或已释放的窗体。</param>
        private static void CloseForm(Form form)
        {
            if (form != null && !form.IsDisposed) form.Close();
        }

        /// <summary>释放初始化失败时尚未提交给加载项的 JDBC 宿主。</summary>
        /// <param name="jdbcBridge">可能已经创建的 JDBC 转接进程宿主。</param>
        private static void DisposeJdbcBridge(JdbcBridgeHost jdbcBridge)
        {
            if (jdbcBridge == null) return;
            try
            {
                jdbcBridge.Dispose();
            }
            catch (Exception)
            {
                // 初始化已经失败；清理异常不能遮盖原始服务初始化异常。
            }
        }

        #region VSTO 生成的代码

        /// <summary>
        /// 设计器支持所需的方法 - 不要修改
        /// 使用代码编辑器修改此方法的内容。
        /// </summary>
        private void InternalStartup()
        {
            this.Startup += new System.EventHandler(ThisAddIn_Startup);
            this.Shutdown += new System.EventHandler(ThisAddIn_Shutdown);
        }
        
        #endregion
    }
}
