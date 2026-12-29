using System;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.UI.Query;
using DB2Sheet.UI.Shared.Forms;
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
        private readonly Action _uiIdleWarmup;
        private Timer _delayTimer;
        private bool _idleHooked;
        private bool _completed;
        private bool _disposed;

        /// <summary>创建并启动空闲预热协调器，必须在宿主 UI 线程调用。</summary>
        /// <param name="uiIdleWarmup">在 UI 空闲帧执行的静默预热操作。</param>
        public AddInWarmupCoordinator(Action uiIdleWarmup)
        {
            _uiIdleWarmup = uiIdleWarmup ?? throw new ArgumentNullException(nameof(uiIdleWarmup));
        }

        /// <summary>启动后台词法/图标预热，并排队等待 UI 空闲帧执行壳层预热。</summary>
        public void Start()
        {
            if (_disposed || _completed) return;

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    if (_disposed) return;
                    SqlSyntax.WarmUp();
                    DatabaseTreeImageCatalog.WarmUp();
                    OpeningBannerForm.WarmUp();
                    _ = HostEnvironmentInfo.ReadAsync();
                }
                catch (Exception)
                {
                    // 后台预热非用户主路径；失败留待正式开窗时按标准路径执行与报告。
                }
            });

            _delayTimer = new Timer { Interval = 450 };
            _delayTimer.Tick += OnDelayTick;
            _delayTimer.Start();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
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
            if (_idleHooked)
            {
                _idleHooked = false;
                Application.Idle -= OnApplicationIdle;
            }

            if (_disposed || _completed) return;
            _completed = true;

            // 用户若已先点击打开了任何插件窗体，则不再重复预热。
            if (Application.OpenForms.Count > 0) return;

            try
            {
                _uiIdleWarmup();
            }
            catch (Exception)
            {
                // 配置文件损坏等异常不在空闲期弹窗打断用户；服务未置就绪，后续 Ribbon 点击仍会完整抛错。
            }
        }
    }
}
