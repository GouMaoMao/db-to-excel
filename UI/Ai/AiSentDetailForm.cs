using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>只读显示一次请求或响应的脱敏原文，并提供同内容复制。</summary>
    /// <remarks>
    /// 不记窗口位置。请求页仅有横条和默认折叠的原始请求；响应页独立显示状态、头和正文。
    /// 浏览器初始化失败时同一窗口改回纯文本，不打开外部浏览器。
    /// 必须在界面线程调用 <see cref="Show"/> 打开。
    /// </remarks>
    internal sealed class AiSentDetailForm : AppForm
    {
        private readonly WebView2 _view;
        private readonly TextBox _fallback;
        private readonly string _html;
        private readonly string _plain;
        private readonly string _browserData;
        private readonly Font _detailFont = AppPresentation.CreateAiDetailFont();
        private readonly ToolTip _tips = new ToolTip();
        private bool _browserStarted;

        /// <summary>摆宽屏 WebView2 及复制、关闭按钮。页面在首次显示后加载。</summary>
        /// <param name="sections">这一轮的原文。</param>
        /// <param name="inputTokens">后一条助手回复的输入 token。没有时为空。</param>
        /// <param name="call">这次调用的地址和模型。旧对话为空。</param>
        /// <param name="browserData">与对话栏共用的 WebView2 用户数据目录。</param>
        /// <param name="response">为 true 时显示独立响应详情，否则显示请求详情。</param>
        private AiSentDetailForm(
            IList<AiSentSection> sections,
            int? inputTokens,
            AiSentCall call,
            string browserData,
            bool response)
        {
            InitializeWindow(
                response ? "响应详情" : "请求详情",
                960,
                900,
                new Size(600, 320),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            _html = response
                ? AiSentReportHtml.ResponseDocument(call)
                : AiSentReportHtml.Document(sections, inputTokens, call);
            _plain = response
                ? AiSentReportHtml.ResponsePlain(call)
                : AiSentReportHtml.Plain(sections, inputTokens, call);
            _browserData = browserData ?? string.Empty;

            _fallback = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                HideSelection = true,
                ScrollBars = ScrollBars.Both,
                BorderStyle = BorderStyle.None,
                WordWrap = true,
                Text = _plain,
                Font = _detailFont,
                Visible = false
            };
            try
            {
                AiChatBrowserHost.PrepareLoader();
                _view = new WebView2 { Dock = DockStyle.Fill };
            }
            catch (Exception)
            {
                // 加载器缺失时改用纯文本，不让窗口因此打不开。
                _view = null;
                _fallback.Visible = true;
            }

            Panel host = new Panel { Dock = DockStyle.Fill };
            if (_view != null)
                host.Controls.Add(_view);
            host.Controls.Add(_fallback);

            Button close = new ActionButton("关闭", false) { DialogResult = DialogResult.OK };
            _tips.SetToolTip(close, AppPresentation.AiSentCloseTip);
            Button copy = new ActionButton(AppPresentation.AiDetailCopy, false);
            _tips.SetToolTip(copy, AppPresentation.AiDetailCopyTip);
            copy.Click += (sender, args) =>
            {
                try
                {
                    Clipboard.SetText(_plain);
                }
                catch (Exception exception)
                {
                    MessageDialog.Error(this, exception);
                }
            };
            FlowLayoutPanel actions = CreateActionBar(close, copy);
            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize));
            root.Controls.Add(host, 0, 0);
            root.Controls.Add(actions, 0, 1);
            Controls.Add(root);
            AcceptButton = close;
            CancelButton = close;
            Shown += (sender, args) =>
            {
                close.Focus();
                BeginBrowser();
            };
        }

        /// <summary>打开只读窗。调用方必须在界面线程。</summary>
        /// <param name="owner">所属窗体。</param>
        /// <param name="sections">这一轮的原文。</param>
        /// <param name="inputTokens">后一条助手回复的输入 token。等待中或没返回时为空。</param>
        /// <param name="call">这次调用的地址和模型。旧对话为空。</param>
        /// <param name="browserData">与对话栏共用的 WebView2 用户数据目录。</param>
        public static void Show(IWin32Window owner, IList<AiSentSection> sections, int? inputTokens, AiSentCall call, string browserData)
        {
            using (AiSentDetailForm form = new AiSentDetailForm(sections, inputTokens, call, browserData, false))
                form.ShowDialog(owner);
        }

        /// <summary>打开独立的响应详情窗。调用方必须在界面线程。</summary>
        /// <param name="owner">所属窗体。</param>
        /// <param name="call">包含响应头与完整脱敏响应体的调用快照。</param>
        /// <param name="browserData">与对话栏共用的 WebView2 用户数据目录。</param>
        public static void ShowResponse(IWin32Window owner, AiSentCall call, string browserData)
        {
            using (AiSentDetailForm form = new AiSentDetailForm(null, null, call, browserData, true))
                form.ShowDialog(owner);
        }

        /// <summary>释放悬浮提示。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _tips.Dispose();
                _detailFont.Dispose();
            }
        }

        private async void BeginBrowser()
        {
            if (_browserStarted || _view == null || IsDisposed) return;
            _browserStarted = true;
            try
            {
                CoreWebView2Environment environment = await AiChatBrowserHost.CreateAsync(_browserData);
                if (IsDisposed) return;
                await _view.EnsureCoreWebView2Async(environment);
                if (IsDisposed || _view.CoreWebView2 == null) return;
                CoreWebView2Settings settings = _view.CoreWebView2.Settings;
                settings.AreDefaultScriptDialogsEnabled = false;
                settings.IsWebMessageEnabled = false;
                settings.AreHostObjectsAllowed = false;
                settings.AreDevToolsEnabled = false;
                settings.IsStatusBarEnabled = false;
                _view.CoreWebView2.NewWindowRequested += (sender, args) => { args.Handled = true; };
                _view.CoreWebView2.NavigationStarting += (sender, args) =>
                {
                    if (args.IsUserInitiated)
                        args.Cancel = true;
                };
                _view.CoreWebView2.NavigateToString(_html);
            }
            catch (Exception)
            {
                // 运行库缺失时改回纯文本。对话正文已经依赖 WebView2，这里不再弹一次错误详情。
                if (IsDisposed || _view == null) return;
                _view.Visible = false;
                _fallback.Visible = true;
            }
        }
    }
}
