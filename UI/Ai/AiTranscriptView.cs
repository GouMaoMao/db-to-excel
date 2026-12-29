using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>拥有对话正文的 WebView2 和失败占位；不参与对话状态、请求或持久化。</summary>
    internal sealed class AiTranscriptView : Panel
    {
        private readonly WebView2 _browser;
        private readonly Label _fallback = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = SystemColors.GrayText,
            Visible = false
        };
        private readonly string _dataDirectory;
        private readonly Func<string, bool> _openDetails;

        public event EventHandler Ready;
        public event EventHandler PointerPressed;
        public bool Started { get; private set; }
        public bool IsReady { get; private set; }

        /// <summary>返回当前 UI 线程已就绪的 WebView2 环境，供同线程模态对比窗复用；未就绪或已释放时为空。</summary>
        /// <remarks>仅可在创建本控件的 STA 线程读取，不跨线程或静态缓存。</remarks>
        public CoreWebView2Environment Environment =>
            IsReady && !IsDisposed && _browser != null && !_browser.IsDisposed && _browser.CoreWebView2 != null
                ? _browser.CoreWebView2.Environment
                : null;

        /// <summary>创建正文控件；仅准备加载路径，显示有对话的正文时才启动浏览器。</summary>
        public AiTranscriptView(string dataDirectory, Func<string, bool> openDetails)
        {
            _dataDirectory = dataDirectory;
            _openDetails = openDetails;
            AiChatBrowserHost.PrepareLoader();
            Dock = DockStyle.Fill;
            Visible = false;
            _browser = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_browser);
            Controls.Add(_fallback);
        }

        /// <summary>在 WebView2 所属 UI 线程初始化一次。窗体关闭后不发布异步结果，控件树负责释放浏览器。</summary>
        public async void Start()
        {
            if (Started || IsDisposed || !IsHandleCreated || !Visible) return;
            Started = true;
            try
            {
                CoreWebView2Environment environment = await AiChatBrowserHost.CreateAsync(_dataDirectory);
                if (IsDisposed) return;
                await _browser.EnsureCoreWebView2Async(environment);
                if (IsDisposed || _browser.CoreWebView2 == null) return;
                CoreWebView2 core = _browser.CoreWebView2;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.Settings.IsWebMessageEnabled = true;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.WebMessageReceived += BrowserMessageReceived;
                core.NewWindowRequested += (sender, args) => args.Handled = true;
                core.NavigationStarting += (sender, args) =>
                {
                    if (_openDetails(args.Uri) || args.IsUserInitiated) args.Cancel = true;
                };
                IsReady = true;
                Ready?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                if (IsDisposed) return;
                IsReady = false;
                _fallback.Text = exception is WebView2RuntimeNotFoundException
                    ? AppPresentation.AiBrowserRuntimeMissing
                    : AppPresentation.AiBrowserInitializationFailed;
                _browser.Visible = false;
                _fallback.Visible = true;
                MessageDialog.Error(FindForm(), exception);
            }
        }

        /// <summary>在已初始化的正文中显示本插件生成的 HTML。</summary>
        public void Render(string html)
        {
            if (IsReady) _browser.CoreWebView2.NavigateToString(html);
        }

        /// <summary>只转发正文按下通知，不向页面开放宿主对象。</summary>
        private void BrowserMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string message;
            try { message = e.TryGetWebMessageAsString(); }
            catch (ArgumentException) { return; }
            if (string.Equals(message, "pointerdown", StringComparison.Ordinal))
                PointerPressed?.Invoke(this, EventArgs.Empty);
        }
    }
}
