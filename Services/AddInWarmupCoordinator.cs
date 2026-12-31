using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.UI.Query;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>
    /// 在 Excel 启动就绪后分两阶段静默预热只读内存表、图标缓存与常驻查询窗体壳层。
    /// </summary>
    /// <remarks>
    /// 阶段 1 在后台线程池预热 T-SQL 词法关键字索引与进程级图标母版缓存，不访问 WinForms 或 Excel COM。
    /// 阶段 2 在宿主 UI 线程空闲切片触发服务组装与隐藏壳层句柄预建；若配置文件损坏等异常发生，
    /// 静默退出而不破坏错误重试边界，留待用户显式点击 Ribbon 时按标准错误边界弹窗展示。
    /// </remarks>
    internal sealed class AddInWarmupCoordinator : IDisposable
    {
        // 回调只在宿主 UI 空闲帧执行；线程池不能直接创建窗体、控件句柄或访问 Excel COM。
        private readonly Action _uiIdleWarmup;

        // 先用短延时定时器等待 Excel 启动早期工作结束，再注册 WinForms 的 Idle 事件。
        private Timer _delayTimer;

        // _idleHooked 表示已订阅空闲事件；_completed 表示已处理空闲预热，不论执行、跳过或失败都不再重试。
        private bool _idleHooked;
        private bool _completed;

        // Dispose 后阻止尚未开始的空闲预热；后台任务只在延时结束后检查一次此状态，不强制中止已开始的工作。
        private bool _disposed;

        /// <summary>创建空闲预热协调器；调用方随后在宿主 UI 线程启动并释放它。</summary>
        /// <param name="uiIdleWarmup">在 UI 空闲帧执行的静默预热操作。</param>
        public AddInWarmupCoordinator(Action uiIdleWarmup)
        {  // 防御性编程，不允许传入 null 的回调
            _uiIdleWarmup = uiIdleWarmup ?? throw new ArgumentNullException(nameof(uiIdleWarmup));
        }

        /// <summary>启动后台词法/图标预热，并排队等待 UI 空闲帧执行壳层预热。</summary>
        public void Start()
        {
            // Start 和 Dispose 都可能在宿主生命周期中交叉调用；Start 不允许在已完成或已释放后重复启动。
            if (_disposed || _completed) return;

            Task.Run(async () =>
            {
                try
                {
                    // 给 Excel 启动流程一个短暂让位窗口，避免加载项启动时同时抢占线程与控件资源。
                    await Task.Delay(150).ConfigureAwait(false);
                    if (_disposed) return;

                    // 下面三项都没有 WinForms/COM 句柄要求：后台提前建立关键字索引、解码图标母版和环境快照。
                    SqlSyntax.WarmUp();
                    DatabaseTreeImageCatalog.WarmUp();
                    _ = HostEnvironmentInfo.ReadAsync();
                }
                catch (Exception)
                {
                    // 后台预热非用户主路径；失败留待正式开窗时按标准路径执行与报告。
                    // 不在这里记录或弹窗，避免启动阶段打断用户；正式服务初始化会保留原始异常边界。
                }
            });

            // 450ms 后不在后台线程立即建窗，而是先把控件初始化转移到 Application.Idle。
            _delayTimer = new Timer { Interval = 450 };
            _delayTimer.Tick += OnDelayTick;
            _delayTimer.Start();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;

            // 标记释放并撤销后续 UI 回调；不会强制中断已经开始的后台预热。
            _disposed = true;
            if (_delayTimer != null)
            {
                _delayTimer.Tick -= OnDelayTick;
                _delayTimer.Stop();
                _delayTimer.Dispose();
                _delayTimer = null;
            }

            if (_idleHooked)
            {
                _idleHooked = false;
                Application.Idle -= OnApplicationIdle;
            }
        }

        private void OnDelayTick(object sender, EventArgs e)
        {
            // 定时器只负责触发一次；命中后立即停掉并释放它，随后只依赖 Application.Idle。
            if (_delayTimer != null)
            {
                _delayTimer.Tick -= OnDelayTick;
                _delayTimer.Stop();
                _delayTimer.Dispose();
                _delayTimer = null;
            }

            if (_disposed || _completed || _idleHooked) return;
            _idleHooked = true;
            Application.Idle += OnApplicationIdle;
        }

        private void OnApplicationIdle(object sender, EventArgs e)
        {
            // 退出订阅是“每次最多执行一次”的关键：Application.Idle 会在宿主空闲时重复触发。
            if (_idleHooked)
            {
                _idleHooked = false;
                Application.Idle -= OnApplicationIdle;
            }

            if (_disposed || _completed) return;

            // _completed 一旦设置，即使 Idle 事件再次到达也不会重复执行 UI 预热。
            _completed = true;

            // 检查 WinForms 打开窗体集合：已有窗体时跳过本次 UI 预热，避免与用户操作竞争。
            if (Application.OpenForms.Count > 0) return;

            try
            {
                // 委托最终由 ThisAddIn.WarmUpOnIdle() 执行：装配服务后可选创建隐藏查询窗并预建句柄。
                _uiIdleWarmup();
            }
            catch (Exception)
            {
                // 配置文件损坏等异常不在空闲期弹窗打断用户；服务未置就绪，后续 Ribbon 点击仍会完整抛错。
            }
        }
    }
}
