using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DB2Sheet.UI.Ai
{
    /// <summary>用户在 SQL 差异对比窗中做出的采纳决策。</summary>
    internal enum AiSqlDiffDecision
    {
        /// <summary>取消对比，不改动编辑器。</summary>
        Cancel = 0,

        /// <summary>以 AI 建议 SQL 整份替换当前激活 SQL 页签（支持一步撤销）。</summary>
        ReplaceCurrent = 1
    }

    /// <summary>模态双栏 SQL 差异对比窗（左：当前编辑区；右：AI 建议 SQL）。</summary>
    /// <remarks>
    /// 必须在宿主 UI 线程通过 <see cref="Show"/> 调用。窗口打开时锁定当前编辑区与建议 SQL 快照，避免对比期间切页误替换。
    /// 优先复用同 UI 线程已就绪的 <see cref="CoreWebView2Environment"/>，避免模态窗重复创建环境引发冲突；
    /// 禁用脚本弹窗、宿主对象与外部导航；若 WebView2 加载器或初始化失败，保留纯文本兜底防止白屏并记录日志、弹出完整异常详情。
    /// 不记住窗口位置，不直接修改编辑器或执行 SQL；由调用方依据返回值完成替换。
    /// </remarks>
    internal sealed class AiSqlDiffForm : AppForm
    {
        private readonly string _currentSql;
        private readonly string _suggestedSql;
        private readonly string _browserData;
        private readonly CoreWebView2Environment _sharedEnvironment;
        private readonly Action<Exception> _logError;
        private readonly string _leftHeader;
        private readonly string _rightHeader;
        private readonly bool _hasTab;
        private readonly bool _isStructure;
        private readonly bool _hasEditableTab;

        private readonly Panel _topBar;
        private readonly TableLayoutPanel _summaryBar;
        private readonly Label _noticeLabel;
        private readonly Label _addedLabel;
        private readonly Label _commaLabel;
        private readonly Label _removedLabel;
        private readonly CheckBox _ignoreToggle;
        private readonly WebView2 _view;
        private readonly TextBox _fallback;
        private readonly DialogActionBar _actionBar;
        private readonly TableLayoutPanel _shell;
        private readonly Font _fallbackFont = AppPresentation.CreateAiDetailFont();
        private readonly ToolTip _tips = new ToolTip();

        private string _latestHtml = string.Empty;
        private Exception _loaderException;
        private bool _browserStarted;
        private bool _browserReady;

        private AiSqlDiffForm(
            AiEditorSnapshot currentEditor,
            string suggestedSql,
            string browserData,
            CoreWebView2Environment sharedEnvironment,
            Action<Exception> logError)
        {
            InitializeWindow(
                AppPresentation.AiSqlDiffTitle,
                1080,
                720,
                new Size(720, 420),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;

            _hasTab = currentEditor != null && currentEditor.HasTab;
            _isStructure = _hasTab && currentEditor.IsStructure;
            _hasEditableTab = _hasTab && !_isStructure;
            _currentSql = _hasEditableTab ? (currentEditor.Sql ?? string.Empty) : string.Empty;
            _suggestedSql = suggestedSql ?? string.Empty;
            _browserData = browserData ?? string.Empty;
            _sharedEnvironment = sharedEnvironment;
            _logError = logError;

            string tabName = currentEditor != null && !string.IsNullOrWhiteSpace(currentEditor.TabName)
                ? currentEditor.TabName.Trim()
                : "未命名";
            if (!_hasTab)
                _leftHeader = AppPresentation.AiSqlDiffCurrentEmptyHeader;
            else if (_isStructure)
                _leftHeader = string.Format(AppPresentation.AiSqlDiffCurrentStructureHeader, tabName);
            else
                _leftHeader = string.Format(AppPresentation.AiSqlDiffCurrentHeader, tabName);
            _rightHeader = AppPresentation.AiSqlDiffSuggestedHeader;

            SqlDiffResult initial = SqlDiffEngine.Compare(_currentSql, _suggestedSql, true);
            bool canReplace = _hasEditableTab && !initial.IsRawIdentical;

            _noticeLabel = CreateSummarySegment(SystemColors.ControlText);
            _addedLabel = CreateSummarySegment(AppPresentation.AiSqlDiffAddedForeColor);
            _commaLabel = CreateSummarySegment(SystemColors.ControlText);
            _commaLabel.Text = "，";
            _removedLabel = CreateSummarySegment(AppPresentation.AiSqlDiffRemovedForeColor);

            _summaryBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 5,
                RowCount = 1,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = AppPresentation.WorkspaceBackColor
            };
            _summaryBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _summaryBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _summaryBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _summaryBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _summaryBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            _summaryBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            _summaryBar.Controls.Add(_noticeLabel, 0, 0);
            _summaryBar.Controls.Add(_addedLabel, 1, 0);
            _summaryBar.Controls.Add(_commaLabel, 2, 0);
            _summaryBar.Controls.Add(_removedLabel, 3, 0);

            _ignoreToggle = new CheckBox
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                Checked = true,
                Text = AppPresentation.AiSqlDiffIgnoreWhitespaceAndCase,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 0, 0),
                Margin = Padding.Empty,
                UseMnemonic = false
            };
            _tips.SetToolTip(_ignoreToggle, AppPresentation.AiSqlDiffIgnoreWhitespaceAndCaseTip);
            _ignoreToggle.CheckedChanged += (sender, args) => RefreshDiff();

            _topBar = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = AppPresentation.WorkspaceBackColor,
                Padding = new Padding(12, 6, 12, 6),
                Margin = Padding.Empty
            };
            _topBar.Controls.Add(_summaryBar);
            _topBar.Controls.Add(_ignoreToggle);

            Panel topDivider = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = AppPresentation.SoftBorderColor
            };

            _fallback = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                HideSelection = true,
                ScrollBars = ScrollBars.Both,
                BorderStyle = BorderStyle.None,
                WordWrap = false,
                Font = _fallbackFont,
                BackColor = SystemColors.Window,
                Visible = false
            };

            try
            {
                AiChatBrowserHost.PrepareLoader();
                _view = new WebView2 { Dock = DockStyle.Fill };
            }
            catch (Exception exception)
            {
                // 保留纯文本兜底防白屏，具体异常在窗体显示后按规范记录并弹出。
                _view = null;
                _loaderException = exception;
                _fallback.Visible = true;
            }

            Panel viewerHost = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = SystemColors.Window,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            if (_view != null)
                viewerHost.Controls.Add(_view);
            viewerHost.Controls.Add(_fallback);

            TableLayoutPanel content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, MeasureTopBarHeight()));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            content.Controls.Add(_topBar, 0, 0);
            content.Controls.Add(topDivider, 0, 1);
            content.Controls.Add(viewerHost, 0, 2);

            DialogActionButton replaceButton = new DialogActionButton(
                AppPresentation.AiSqlDiffReplaceButton,
                DialogResult.Yes,
                canReplace)
            {
                Enabled = canReplace
            };
            DialogActionButton cancelButton = new DialogActionButton(
                AppPresentation.AiSqlDiffCancelButton,
                DialogResult.Cancel,
                false);

            _actionBar = new DialogActionBar(replaceButton, cancelButton);
            _shell = DialogActionBar.CreateShell(content, _actionBar);
            UpdateMetrics(content);
            Controls.Add(_shell);

            // 禁用 AcceptButton 防止用户查看差异时误按 Enter 覆盖编辑区 SQL。
            AcceptButton = null;
            CancelButton = cancelButton;

            _topBar.Layout += (sender, args) => UpdateTopBarHeight(content);
            RefreshDiff();

            Shown += (sender, args) =>
            {
                cancelButton.Focus();
                if (_loaderException != null)
                {
                    Exception exception = _loaderException;
                    _loaderException = null;
                    ReportBrowserError(exception);
                    return;
                }
                BeginBrowser();
            };
        }

        /// <summary>以模态方式弹出 SQL 差异对比窗并返回用户的采纳决策。</summary>
        /// <param name="owner">所属宿主窗体。</param>
        /// <param name="currentEditor">打开对比窗瞬间采样的编辑区快照。</param>
        /// <param name="suggestedSql">从 AI 回复代码块提取的 SQL 原文。</param>
        /// <param name="browserData">与对话栏共用的 WebView2 用户数据目录。</param>
        /// <param name="sharedEnvironment">同 UI 线程已就绪的 WebView2 环境；可为空。</param>
        /// <param name="logError">可选的异常日志记录回调。</param>
        /// <returns>用户的采纳决策（替换或取消）。</returns>
        public static AiSqlDiffDecision Show(
            IWin32Window owner,
            AiEditorSnapshot currentEditor,
            string suggestedSql,
            string browserData,
            CoreWebView2Environment sharedEnvironment = null,
            Action<Exception> logError = null)
        {
            using (AiSqlDiffForm form = new AiSqlDiffForm(
                currentEditor,
                suggestedSql,
                browserData,
                sharedEnvironment,
                logError))
            {
                DialogResult result = form.ShowDialog(owner);
                return result == DialogResult.Yes
                    ? AiSqlDiffDecision.ReplaceCurrent
                    : AiSqlDiffDecision.Cancel;
            }
        }

        /// <summary>DPI 变化时重测顶栏和底栏高度。</summary>
        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            if (_shell != null && !IsDisposed)
            {
                TableLayoutPanel content = _shell.GetControlFromPosition(0, 0) as TableLayoutPanel;
                UpdateMetrics(content);
            }
        }

        /// <summary>释放悬浮提示和降级纯文本字体。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _tips.Dispose();
                _fallbackFont.Dispose();
            }
        }

        private static Label CreateSummarySegment(Color foreColor)
        {
            return new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = foreColor,
                Margin = Padding.Empty,
                UseMnemonic = false,
                Visible = false
            };
        }

        private void RefreshDiff()
        {
            bool ignore = _ignoreToggle.Checked;
            SqlDiffResult result = SqlDiffEngine.Compare(_currentSql, _suggestedSql, ignore);
            string notice = BuildNoticeText(result);

            UpdateSummaryBar(result, notice);
            // 状态提示已固定在原生顶栏展示，不再向 HTML/纯文本正文重复输出顶部 .notice 条。
            _latestHtml = SqlDiffHtml.Document(result, _leftHeader, _rightHeader, null);
            _fallback.Text = SqlDiffHtml.Plain(result, _leftHeader, _rightHeader, null);

            if (_browserReady && _view != null && !_view.IsDisposed && _view.CoreWebView2 != null)
                _view.CoreWebView2.NavigateToString(_latestHtml);
        }

        private string BuildNoticeText(SqlDiffResult result)
        {
            if (!_hasTab) return AppPresentation.AiSqlDiffNoTabNotice;
            if (_isStructure) return AppPresentation.AiSqlDiffStructureTabNotice;
            if (result.IsRawIdentical) return AppPresentation.AiSqlDiffIdenticalNotice;
            if (!result.HasVisibleDifferences && result.IgnoreWhitespaceAndCase)
                return AppPresentation.AiSqlDiffFormatOnlyNotice;
            return string.Empty;
        }

        private void UpdateSummaryBar(SqlDiffResult result, string notice)
        {
            _summaryBar.SuspendLayout();
            try
            {
                if (!string.IsNullOrEmpty(notice))
                {
                    _noticeLabel.Text = notice;
                    _noticeLabel.Visible = true;
                    _addedLabel.Visible = false;
                    _commaLabel.Visible = false;
                    _removedLabel.Visible = false;
                    _tips.SetToolTip(_noticeLabel, notice);
                    return;
                }

                // 按 Git 习惯统一将修改 1 行计为新增 1 行与删除 1 行；下方双栏表格仍保持配对行与词级高亮。
                int totalAdded = result.AddedLineCount + result.ModifiedLineCount;
                int totalRemoved = result.RemovedLineCount + result.ModifiedLineCount;
                bool showAdded = totalAdded > 0;
                bool showRemoved = totalRemoved > 0;

                _noticeLabel.Visible = false;
                _addedLabel.Visible = showAdded;
                _removedLabel.Visible = showRemoved;
                _commaLabel.Visible = showAdded && showRemoved;

                if (showAdded) _addedLabel.Text = totalAdded + " 行新增(+)";
                if (showRemoved) _removedLabel.Text = totalRemoved + " 行删除(-)";

                string tip;
                if (showAdded && showRemoved)
                    tip = _addedLabel.Text + "，" + _removedLabel.Text;
                else if (showAdded)
                    tip = _addedLabel.Text;
                else if (showRemoved)
                    tip = _removedLabel.Text;
                else
                    tip = AppPresentation.AiSqlDiffIdenticalNotice;

                if (!showAdded && !showRemoved)
                {
                    _noticeLabel.Text = AppPresentation.AiSqlDiffIdenticalNotice;
                    _noticeLabel.Visible = true;
                    _tips.SetToolTip(_noticeLabel, tip);
                }
                else
                {
                    _tips.SetToolTip(_addedLabel, tip);
                    _tips.SetToolTip(_removedLabel, tip);
                    _tips.SetToolTip(_commaLabel, tip);
                }
            }
            finally
            {
                _summaryBar.ResumeLayout(true);
            }
        }

        private int MeasureTopBarHeight()
        {
            int toggleHeight = _ignoreToggle == null ? 0 : _ignoreToggle.GetPreferredSize(Size.Empty).Height;
            int minHeight = Math.Max(ScaleLogical(this, 36), toggleHeight + TopBarPaddingVertical());
            return minHeight;
        }

        private int TopBarPaddingVertical()
        {
            return _topBar == null ? ScaleLogical(this, 12) : _topBar.Padding.Vertical;
        }

        private void UpdateTopBarHeight(TableLayoutPanel content)
        {
            if (content == null || content.IsDisposed || IsDisposed) return;
            int height = MeasureTopBarHeight();
            if (content.RowStyles[0].Height != height)
                content.RowStyles[0].Height = height;
        }

        private void UpdateMetrics(TableLayoutPanel content)
        {
            if (_shell == null || _actionBar == null || IsDisposed) return;
            DialogActionBar.UpdateBarHeight(_shell, _actionBar, this);
            UpdateTopBarHeight(content);
        }

        private async void BeginBrowser()
        {
            if (_browserStarted || _view == null || IsDisposed) return;
            _browserStarted = true;
            try
            {
                CoreWebView2Environment environment = _sharedEnvironment
                    ?? await AiChatBrowserHost.CreateAsync(_browserData);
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
                _browserReady = true;
                _view.CoreWebView2.NavigateToString(_latestHtml);
            }
            catch (Exception exception)
            {
                if (IsDisposed) return;
                _browserReady = false;
                if (_view != null && !_view.IsDisposed) _view.Visible = false;
                _fallback.Visible = true;
                ReportBrowserError(exception);
            }
        }

        /// <summary>记录 WebView2 异常并按项目异常规范弹出完整报错，避免静默降级掩盖故障。</summary>
        private void ReportBrowserError(Exception exception)
        {
            if (exception == null || IsDisposed) return;
            _logError?.Invoke(exception);
            MessageDialog.Error(this, exception);
        }
    }
}
