using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Providers;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>让用户检测或指定本机 java.exe，供 JDBC 查询使用。</summary>
    /// <remarks>
    /// 厂商驱动不在此配置，而在连接方案中选择。候选路径仅在保存时提交。
    /// 页面首次显示后在后台快速检查一次已提交路径或本机 Java，不弹进度、不扫描整盘、不写盘；手动「检测 Java」仍走进度窗并可扫描 C 盘。
    /// Java 路径、浏览、检测、下载与状态位于顶部卡片；配置指引通过标题问号图标查看。
    /// 保存固定在底部；宿主负责忙碌协调与页面释放。
    /// </remarks>
    public sealed class JdbcEnvironmentPage : SettingsPage
    {
        private readonly IJdbcEnvironmentStore _store;
        private readonly IOperationRunner _operationRunner;
        private readonly TextBox _javaPath;
        private readonly Button _browseJava;
        private readonly Button _detectJavaButton;
        private readonly Button _openDownloadButton;
        private readonly Label _javaStatus;
        private readonly StatusBanner _statusBanner;
        private readonly Button _saveButton;
        private string _savedPath;
        private string _verifiedPath = string.Empty;
        private string _verifiedVersion = string.Empty;
        private bool _autoCheckScheduled;
        private bool _busy;

        /// <summary>在 UI 线程创建 Java 环境卡片和页底保存栏；配置指引仅显示在标题问号的悬浮提示中。</summary>
        /// <param name="store">环境设置存储。</param>
        /// <param name="settings">宿主设置存储；页面本身不记窗口尺寸。</param>
        /// <param name="operationRunner">检测 Java 时弹出进度窗的运行器。</param>
        public JdbcEnvironmentPage(IJdbcEnvironmentStore store, ISettingsStore settings, IOperationRunner operationRunner)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));

            _javaPath = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = Padding.Empty, Text = _store.LoadJavaPath() };
            _savedPath = _javaPath.Text.Trim();
            _browseJava = CreateSecondaryButton(AppPresentation.JdbcBrowseText);
            _detectJavaButton = CreateSecondaryButton(AppPresentation.JdbcDetectText);
            _openDownloadButton = CreateSecondaryButton(AppPresentation.JdbcDownloadText);
            _javaStatus = CreateStatusLabel();
            _statusBanner = new StatusBanner(_javaStatus);
            _javaPath.TextChanged += (sender, args) => ShowUnverifiedPath();
            ShowUnverifiedPath();

            TableLayoutPanel pathBody = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize));
            pathBody.AutoSize = true;
            pathBody.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            pathBody.Controls.Add(CreatePathRow(_javaPath, _browseJava), 0, 0);
            FlowLayoutPanel environmentActions = CreateToolbar(_detectJavaButton, _openDownloadButton);
            environmentActions.WrapContents = false;
            environmentActions.Margin = new Padding(0, 12, 0, 0);
            pathBody.Controls.Add(environmentActions, 0, 1);
            pathBody.Controls.Add(_statusBanner, 0, 2);
            PictureBox guideTip = new QuestionTipIcon(AppPresentation.JdbcGuideTip)
            {
                AccessibleName = AppPresentation.JdbcGuideTipAccessibleName
            };
            TableLayoutPanel pathCard = CreateCard(
                AppPresentation.SettingsJavaPathCardTitle,
                pathBody,
                autoSize: true,
                titleHint: guideTip);
            pathCard.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);

            _saveButton = CreatePrimaryButton(AppPresentation.SettingsSaveText);
            TableLayoutPanel footer = CreatePageActions(null, _saveButton);

            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize));
            root.Controls.Add(pathCard, 0, 0);
            root.Controls.Add(footer, 0, 2);
            Controls.Add(root);

            _browseJava.Click += BrowseJava;
            _detectJavaButton.Click += DetectJava;
            _openDownloadButton.Click += (sender, args) =>
            {
                try { Process.Start(JavaRuntimeProbe.DownloadUrl); }
                catch (Exception exception) { MessageDialog.Error(this, exception); }
            };
            _saveButton.Click += SaveClick;
        }

        /// <summary>候选路径与最后成功保存的路径不同时存在草稿。</summary>
        public override bool HasChanges => !string.Equals(_savedPath, _javaPath.Text.Trim(), StringComparison.Ordinal);

        /// <summary>检测期间阻止宿主切页和关闭。</summary>
        public override bool IsBusy => _busy;

        /// <summary>页面唯一默认操作是保存；首次显示的自动检查由页面自行调度。</summary>
        public override Button DefaultButton => _saveButton;

        /// <summary>定位 Java 路径，不改变候选值或启动检测。</summary>
        public override void FocusSetting(string key) { _javaPath.Focus(); _javaPath.SelectAll(); }

        /// <summary>可见性先于句柄建立时，在 UI 线程补调度首次检查。</summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ScheduleAutoCheck();
        }

        /// <summary>页面首次可见后调度一次后台快速检查，缓存切页不重复触发。</summary>
        /// <param name="e">可见性变化参数。</param>
        /// <remarks>
        /// 用 <see cref="Control.BeginInvoke(Delegate)"/> 等首帧布局完成再启动，避免在页面构造或设置准备进度内阻塞。
        /// 自动检查不弹进度窗、不扫描整盘、不修改路径框和保存基线；页面释放后不再回写控件。
        /// </remarks>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            ScheduleAutoCheck();
        }

        /// <summary>仅在 UI 线程排队一次检查；缓存切页不重复探测。</summary>
        private void ScheduleAutoCheck()
        {
            if (!Visible || _autoCheckScheduled || IsDisposed || Disposing || !IsHandleCreated) return;
            _autoCheckScheduled = true;
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed && !Disposing) RunAutoCheck();
            }));
        }

        /// <summary>在 UI 线程开始快速检查并快照已保存路径；后台只探测，不读写控件或存储。</summary>
        /// <remarks>Excel/WPS 不一定提供 WinForms 同步上下文，结果和失败都通过控件句柄回到 UI 线程。</remarks>
        private async void RunAutoCheck()
        {
            if (_busy || IsDisposed || Disposing) return;
            SetBusy(true);
            SetNeutralStatus(AppPresentation.JdbcAutoCheckingText);
            string preferred = _savedPath;
            JavaDetectResult result = default;
            Exception failure = null;
            try
            {
                result = await Task.Run(() => CheckOnBackground(preferred)).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            try
            {
                BeginInvoke(new Action(() => CompleteAutoCheck(result, failure)));
            }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated)
            {
                // 关闭时句柄可能已销毁，没有页面需要接收结果。
            }
        }

        /// <summary>仅在 UI 线程发布快速检查结果并恢复按钮，不修改路径输入或保存基线。</summary>
        private void CompleteAutoCheck(JavaDetectResult result, Exception failure)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                if (failure == null)
                {
                    ApplyAutoCheckResult(result);
                }
                else
                {
                    _verifiedPath = string.Empty;
                    _verifiedVersion = string.Empty;
                    SetStatus(_javaStatus, false, failure.Message);
                }
            }
            finally
            {
                if (!IsDisposed && !Disposing) SetBusy(false);
            }
        }

        /// <summary>在后台解析已提交路径，找不到时按快速规则回退本机 Java，并验证能否执行。</summary>
        /// <param name="preferred">已保存的 Java 路径；为空或失效时回退发现。</param>
        /// <returns>路径查找结果和版本行；找到但不能运行时版本为空。</returns>
        private static JavaDetectResult CheckOnBackground(string preferred)
        {
            JavaResolution found = JavaRuntimeProbe.Resolve(preferred);
            if (!found.Found) return new JavaDetectResult(found, string.Empty, string.Empty);
            string version = JavaRuntimeProbe.TryReadVersion(found.Executable, out string diagnostic);
            return new JavaDetectResult(found, version, diagnostic);
        }

        /// <summary>把自动检查结果写进状态；成功时记住已验证路径供保存复用。</summary>
        /// <param name="result">后台检查结果。</param>
        private void ApplyAutoCheckResult(JavaDetectResult result)
        {
            if (!result.Resolution.Found)
            {
                _verifiedPath = string.Empty;
                _verifiedVersion = string.Empty;
                SetStatus(_javaStatus, false, AppPresentation.JdbcNoJavaText);
                return;
            }

            if (string.IsNullOrWhiteSpace(result.Version))
            {
                _verifiedPath = string.Empty;
                _verifiedVersion = string.Empty;
                SetStatus(_javaStatus, false, UnusableMessage(result));
                return;
            }

            _verifiedPath = result.Resolution.Executable;
            _verifiedVersion = result.Version;
            SetVerifiedStatus(result.Resolution.Executable, result.Version);
        }

        /// <summary>拼出「找到但不能执行」的说明，并保留进程诊断信息。</summary>
        /// <param name="result">已定位到文件但版本为空的检查结果。</param>
        /// <returns>可直接写进状态的文字。</returns>
        private static string UnusableMessage(JavaDetectResult result)
        {
            string message = string.Format(AppPresentation.JdbcUnusableFormat, result.Resolution.Executable);
            if (string.IsNullOrWhiteSpace(result.Diagnostic)) return message;
            return message + Environment.NewLine + result.Diagnostic;
        }

        /// <summary>显示已验证的版本和实际路径，并说明驱动仍在连接方案中配置。</summary>
        /// <param name="executable">实际解析到的 java.exe。</param>
        /// <param name="version">java -version 的首行。</param>
        private void SetVerifiedStatus(string executable, string version)
        {
            string pathLine = string.Format(
                string.IsNullOrWhiteSpace(_javaPath.Text)
                    ? AppPresentation.JdbcWillUsePathFormat
                    : AppPresentation.JdbcActualPathFormat,
                executable);
            SetStatus(_javaStatus, true,
                AppPresentation.JdbcEnvironmentReadyText
                + Environment.NewLine + version
                + Environment.NewLine + pathLine
                + Environment.NewLine + AppPresentation.JdbcDriverReminderText);
        }

        /// <summary>打开进度窗搜索本机 Java，仅更新页面候选值。</summary>
        /// <remarks>取消不弹错误窗。没找到时进度窗关闭，原因显示在本窗体状态文字里。检测到不同候选时提示尚未保存。</remarks>
        private async void DetectJava(object sender, EventArgs e)
        {
            if (_busy) return;
            try
            {
                SetBusy(true);
                SetNeutralStatus("正在搜索本机 Java…");
                string preferred = _javaPath.Text.Trim();
                JavaDetectResult detected = await _operationRunner.RunAsync(
                    FindForm(),
                    "检测 Java",
                    true,
                    (progress, cancellationToken) => Task.Run(
                        () => DetectOnBackground(preferred, progress, cancellationToken),
                        cancellationToken));
                if (IsDisposed || Disposing) return;
                if (!detected.Resolution.Found)
                {
                    _verifiedPath = string.Empty;
                    _verifiedVersion = string.Empty;
                    SetStatus(_javaStatus, false, detected.Resolution.Detail);
                    return;
                }

                _javaPath.Text = detected.Resolution.Executable;
                bool verified = !string.IsNullOrWhiteSpace(detected.Version);
                _verifiedPath = verified ? detected.Resolution.Executable : string.Empty;
                _verifiedVersion = verified ? detected.Version : string.Empty;
                string message = verified
                    ? "已找到 " + detected.Version + Environment.NewLine + detected.Resolution.Executable
                    : UnusableMessage(detected);
                if (verified && !string.Equals(detected.Resolution.Executable, _savedPath, StringComparison.OrdinalIgnoreCase))
                    message += Environment.NewLine + AppPresentation.JdbcCandidateNotSavedText;
                SetStatus(_javaStatus, verified, message);
            }
            catch (OperationCanceledException)
            {
                if (IsDisposed || Disposing) return;
                SetNeutralStatus("已取消检测。");
            }
            catch (Exception exception)
            {
                if (IsDisposed || Disposing) return;
                MessageDialog.Error(this, exception);
                SetStatus(_javaStatus, false, exception.Message);
            }
            finally
            {
                if (!IsDisposed && !Disposing) SetBusy(false);
            }
        }

        /// <summary>在后台搜索 java.exe 并读取版本。供进度窗里的操作调用。</summary>
        /// <param name="preferred">路径框中的当前值。</param>
        /// <param name="progress">进度窗接收器。搜索阶段和读版本都会报告。</param>
        /// <param name="cancellationToken">用户取消进度窗时触发。取消会中断搜索，正在运行的 java -version 会等到进程结束或超时。</param>
        /// <returns>查找结果和版本行。没找到时版本为空，且不抛异常。</returns>
        private static JavaDetectResult DetectOnBackground(
            string preferred,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            JavaResolution found = JavaRuntimeProbe.Search(preferred, true, progress, cancellationToken);
            if (!found.Found)
            {
                progress?.Report(new OperationProgress
                {
                    Stage = OperationStage.Completed,
                    Message = "Java 搜索完成，未找到可用的 java.exe。",
                    Percent = 100,
                    Severity = LogSeverity.Warning,
                    IsIndeterminate = false
                });
                return new JavaDetectResult(found, string.Empty, string.Empty);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (progress != null)
            {
                progress.Report(new OperationProgress
                {
                    Stage = OperationStage.Executing,
                    Message = "正在读取 Java 版本…",
                    Percent = 99,
                    IsIndeterminate = false
                });
            }
            string version = JavaRuntimeProbe.TryReadVersion(found.Executable, out string diagnostic);
            progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Completed,
                Message = string.IsNullOrWhiteSpace(version)
                    ? "已找到 java.exe，但未能读取版本信息。"
                    : "Java 检测完成：" + version,
                Percent = 100,
                Severity = string.IsNullOrWhiteSpace(version) ? LogSeverity.Warning : LogSeverity.Information,
                IsIndeterminate = false
            });
            return new JavaDetectResult(found, version, diagnostic);
        }

        /// <summary>显式保存候选值，失败不推进草稿基线，并保留完整错误详情。</summary>
        /// <remarks>
        /// 同一路径已有有效版本验证时保留绿色结论；未验证路径只显示中性「已保存，尚未验证」，不冒充环境检测成功。
        /// </remarks>
        private void SaveClick(object sender, EventArgs e)
        {
            if (_busy) return;
            try
            {
                string requested = _javaPath.Text.Trim();
                JavaResolution resolution = JavaRuntimeProbe.Resolve(requested);
                string candidate = resolution.Found ? resolution.Executable : requested;
                bool verified = !string.IsNullOrEmpty(_verifiedVersion)
                    && string.Equals(_verifiedPath, candidate, StringComparison.OrdinalIgnoreCase);
                string version = verified ? _verifiedVersion : string.Empty;
                _store.SaveJavaPath(candidate);
                if (!string.Equals(_javaPath.Text, candidate, StringComparison.Ordinal))
                    _javaPath.Text = candidate;
                _savedPath = candidate;
                _verifiedPath = verified ? candidate : string.Empty;
                _verifiedVersion = version;
                if (verified)
                    SetVerifiedStatus(candidate, version);
                else
                {
                    SetNeutralStatus(AppPresentation.JdbcSavedUnverifiedText);
                }
                NotifyAction("已保存 JDBC 环境");
            }
            catch (Exception exception)
            {
                MessageDialog.Error(this, exception);
                SetStatus(_javaStatus, false, exception.Message);
            }
        }

        /// <summary>在界面线程从有效候选文件或目录浏览；取消不改候选，确认仅更新路径，不检测或保存。</summary>
        private void BrowseJava(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog
            {
                Filter = "java.exe|java.exe|所有文件|*.*"
            })
            {
                ConfigureJavaBrowseDialog(dialog, _javaPath.Text);
                if (dialog.ShowDialog(FindForm()) == DialogResult.OK)
                {
                    _javaPath.Text = dialog.FileName;
                }
            }

        }

        /// <summary>用有效文件或目录初始化浏览位置；空白或失效路径保留系统默认位置，不访问父目录或写入文件。</summary>
        /// <param name="dialog">尚未显示的文件选择框。</param>
        /// <param name="candidate">路径框中的 Java 候选路径。</param>
        private static void ConfigureJavaBrowseDialog(OpenFileDialog dialog, string candidate)
        {
            string path = (candidate ?? string.Empty).Trim();
            if (File.Exists(path))
            {
                string fullPath = Path.GetFullPath(path);
                dialog.InitialDirectory = Path.GetDirectoryName(fullPath);
                dialog.FileName = Path.GetFileName(fullPath);
            }
            else if (Directory.Exists(path))
            {
                dialog.InitialDirectory = Path.GetFullPath(path);
            }
        }

        /// <summary>路径变化后清除旧检测结论，避免将旧结果用于新候选路径。</summary>
        private void ShowUnverifiedPath()
        {
            _verifiedPath = string.Empty;
            _verifiedVersion = string.Empty;
            SetNeutralStatus(string.IsNullOrWhiteSpace(_javaPath.Text)
                ? AppPresentation.JdbcEmptyPathText : AppPresentation.JdbcPathUnverifiedText);
        }

        /// <summary>显示中性状态条。</summary>
        private void SetNeutralStatus(string message)
        {
            if (_statusBanner != null) _statusBanner.SetTone(StatusTone.Neutral);
            _javaStatus.ForeColor = SystemColors.ControlText;
            _javaStatus.Text = message ?? string.Empty;
        }

        /// <summary>检测期间保持所有环境操作互斥，由宿主读取忙碌状态。</summary>
        private void SetBusy(bool busy)
        {
            _busy = busy;
            _saveButton.Enabled = !busy;
            _detectJavaButton.Enabled = !busy;
            _browseJava.Enabled = !busy;
            _javaPath.Enabled = !busy;
            _openDownloadButton.Enabled = !busy;
            UseWaitCursor = busy;
        }

        /// <summary>显示本次显式操作结果，错误详情由调用方保留。</summary>
        private void SetStatus(Label label, bool succeeded, string message)
        {
            if (_statusBanner != null) _statusBanner.SetTone(succeeded ? StatusTone.Success : StatusTone.Error);
            label.ForeColor = SystemInformation.HighContrast
                ? SystemColors.ControlText
                : (succeeded ? Color.FromArgb(20, 83, 45) : Color.FromArgb(153, 27, 27));
            label.Text = message ?? string.Empty;
        }

        /// <summary>创建路径卡片内的折行状态，不让检测结果覆盖路径和操作。</summary>
        private static Label CreateStatusLabel()
        {
            return new WrapLabel
            {
                Dock = DockStyle.Top,
                Margin = Padding.Empty,
                ForeColor = SystemColors.ControlText,
                Padding = Padding.Empty
            };
        }

        private enum StatusTone
        {
            Neutral,
            Success,
            Error
        }

        /// <summary>带左侧语义竖标与柔和浅底的状态条；高对比度回退系统色。</summary>
        private sealed class StatusBanner : Panel
        {
            private StatusTone _tone = StatusTone.Neutral;

            public StatusBanner(Label content)
            {
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                Dock = DockStyle.Top;
                Margin = new Padding(0, 12, 0, 0);
                Padding = new Padding(12, 9, 12, 9);
                Controls.Add(content);
                SetStyle(ControlStyles.ResizeRedraw, true);
                ApplyTone();
            }

            public void SetTone(StatusTone tone)
            {
                if (_tone == tone) return;
                _tone = tone;
                ApplyTone();
            }

            private void ApplyTone()
            {
                if (SystemInformation.HighContrast)
                {
                    BackColor = AppPresentation.WorkspaceBackColor;
                }
                else
                {
                    switch (_tone)
                    {
                        case StatusTone.Success:
                            BackColor = Color.FromArgb(232, 245, 236);
                            break;
                        case StatusTone.Error:
                            BackColor = Color.FromArgb(252, 235, 235);
                            break;
                        default:
                            BackColor = AppPresentation.WorkspaceAccentColor;
                            break;
                    }
                }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Width <= 3 || Height <= 1) return;
                Color accent;
                if (SystemInformation.HighContrast)
                {
                    accent = SystemColors.ControlDark;
                }
                else
                {
                    switch (_tone)
                    {
                        case StatusTone.Success:
                            accent = Color.FromArgb(26, 127, 55);
                            break;
                        case StatusTone.Error:
                            accent = Color.FromArgb(207, 34, 46);
                            break;
                        default:
                            accent = SystemColors.ControlDark;
                            break;
                    }
                }
                int barWidth = Math.Max(3, AppForm.ScaleLogical(this, 3));
                using (Brush brush = new SolidBrush(accent))
                    e.Graphics.FillRectangle(brush, 0, 0, barWidth, Height);
            }
        }

        /// <summary>路径标签、伸缩输入和浏览同一行，不让状态或检测按钮争抢路径宽度。</summary>
        /// <param name="editor">页面拥有的候选路径编辑器。</param>
        /// <param name="buttons">从左到右排列的浏览和检测按钮。</param>
        /// <returns>无额外外边距的路径行，由 Java 路径卡片拥有。</returns>
        private static Control CreatePathRow(Control editor, params Button[] buttons)
        {
            TableLayoutPanel row = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 1,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            row.Controls.Add(new Label { Text = AppPresentation.JdbcPathLabelText, AutoSize = true,
                Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) }, 0, 0);
            Control input = CreateInput((TextBox)editor);
            input.Dock = DockStyle.None;
            input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            row.Controls.Add(input, 1, 0);
            FlowLayoutPanel actions = CreateToolbar(buttons);
            actions.WrapContents = false;
            actions.Controls[actions.Controls.Count - 1].Margin = Padding.Empty;
            actions.Margin = new Padding(8, 0, 0, 0);
            row.Controls.Add(actions, 2, 0);

            return row;
        }

        /// <summary>一次检测带回的 java.exe、版本行和失败诊断。没找到时版本为空。</summary>
        private sealed class JavaDetectResult
        {
            /// <summary>创建检测结果。</summary>
            /// <param name="resolution">路径查找结果。</param>
            /// <param name="version">java -version 的首行。读不到时为空。</param>
            /// <param name="diagnostic">读版本失败时的进程诊断；成功时为空。</param>
            public JavaDetectResult(JavaResolution resolution, string version, string diagnostic)
            {
                Resolution = resolution;
                Version = version ?? string.Empty;
                Diagnostic = diagnostic ?? string.Empty;
            }

            /// <summary>获取路径查找结果。</summary>
            public JavaResolution Resolution { get; }

            /// <summary>获取版本行。</summary>
            public string Version { get; }

            /// <summary>获取读版本失败时的诊断信息。</summary>
            public string Diagnostic { get; }
        }
    }
}
