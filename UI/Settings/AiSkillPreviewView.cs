using System;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DB2Sheet.UI.Ai;

namespace DB2Sheet.UI.Settings
{
    /// <summary>只读 Skill Markdown 预览。脚本、宿主对象、弹窗和页面导航均不可用。</summary>
    /// <remarks>只在界面线程访问；WebView2 用户数据由宿主共用，控件自身由页面释放。</remarks>
    internal sealed class AiSkillPreviewView : Panel
    {
        private readonly WebView2 _browser;
        private readonly string _dataDirectory;
        private readonly SynchronizationContext _uiContext = SynchronizationContext.Current;
        private string _pendingHtml;
        private int _version;

        /// <summary>预览初始化失败。参数为完整异常。</summary>
        public event Action<Exception> Failed;

        /// <summary>预览是否已经可导航。</summary>
        public bool IsReady { get; private set; }

        /// <summary>创建控件，但在首次请求预览时才启动 WebView2。</summary>
        /// <param name="dataDirectory">插件 WebView2 用户数据目录。</param>
        public AiSkillPreviewView(string dataDirectory)
        {
            _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
            AiChatBrowserHost.PrepareLoader();
            Dock = DockStyle.Fill;
            _browser = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_browser);
            HandleCreated += (sender, args) => { if (_pendingHtml != null) Start(); };
        }

        /// <summary>显示安全 Markdown 文档；尚未初始化时记住最新内容。</summary>
        /// <param name="html">由 <see cref="Services.AiTranscriptHtml.SkillPreviewDocument(string)"/> 生成的文档。</param>
        public void Render(string html)
        {
            _pendingHtml = html ?? string.Empty;
            _version++;
            if (IsReady)
                _browser.CoreWebView2.NavigateToString(_pendingHtml);
            else
                Start();
        }

        private async void Start()
        {
            if (!Visible || IsDisposed || !IsHandleCreated || _pendingHtml == null || IsReady) return;
            if (_browser.Tag != null) return;
            _browser.Tag = new object();
            int version = _version;
            try
            {
                CoreWebView2Environment environment = await AiChatBrowserHost.CreateAsync(_dataDirectory);
                if (IsDisposed) return;
                await _browser.EnsureCoreWebView2Async(environment);
                if (IsDisposed || _browser.CoreWebView2 == null) return;
                CoreWebView2 core = _browser.CoreWebView2;
                core.Settings.IsScriptEnabled = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.Settings.IsWebMessageEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                core.NavigationStarting += (sender, args) =>
                {
                    if (args.IsUserInitiated)
                        args.Cancel = true;
                };
                IsReady = true;
                if (_pendingHtml != null && version <= _version)
                    core.NavigateToString(_pendingHtml);
            }
            catch (Exception exception)
            {
                if (IsDisposed) return;
                if (_uiContext == null)
                    Failed?.Invoke(exception);
                else
                    _uiContext.Post(state => Failed?.Invoke((Exception)state), exception);
            }
            finally
            {
                if (!IsDisposed && !IsReady)
                    _browser.Tag = null;
            }
        }
    }
}
