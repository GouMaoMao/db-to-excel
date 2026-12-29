using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>显示长时间任务的阶段、进度和逐行日志，并向调用方发送取消请求。</summary>
    /// <remarks>
    /// 窗体保持置顶。成功或取消时自动关闭；发生错误时保留，供用户查看日志后手动关闭。
    /// 失败态不改动原有进度日志，仅在单一只读日志框下方直接追加原样「服务端返回报错信息」与「C#调用堆栈信息」，并提供单个复制按钮。
    /// 更新方法可从后台线程调用，内部会自动切换到 UI 线程。
    /// 日志列表显示全部已上报进度行。先按快照改条和标题，再写日志；写完日志就不再改界面，避免日志重入把旧快照画回去。
    /// 批量刷新的读取条只按已结束个数占总数绘制，分母取第一次出现双条时的总数。个数达到总数后读取条钉住，后到的读取快照只进日志。
    /// 写入条的序号和填充来自同一次快照，序号只向前，改完后立即重画，不等 Excel 重画恢复。读取个数在阻塞写入之前已经画出。单次查询仍只有一条。两条都只向前，平时填充色用系统高亮色；失败时满格红色，窗体留下。
    /// 长报错在详情区和日志里按窗体宽度换行，不能把列撑出客户区，以免挡住取消和关闭。
    /// </remarks>
    public sealed class OperationProgressForm : AppForm
    {
        private readonly Label _stageLabel;
        private readonly Label _detailLabel;
        private readonly Panel _meterHost;
        private readonly ProgressBar _progressBar;
        private readonly Panel _readRow;
        private readonly Panel _writeRow;
        private readonly Label _readCaption;
        private readonly Label _writeCaption;
        private readonly CountBar _readBar;
        private readonly CountBar _writeBar;
        private readonly TableLayoutPanel _root;
        private readonly Panel _viewport;
        private readonly Panel _content;
        private readonly FlowLayoutPanel _actions;
        private readonly RichTextBox _logBox;
        private readonly Panel _logFrame;
        private readonly Button _copyButton;
        private readonly Button _cancelButton;
        private readonly Button _closeButton;
        private int _progressLineCount;
        private bool _running = true;
        private bool _dualMeters;
        private bool _readsPinned;
        private int _readTotal;
        private int _writePercentShown = -1;
        private int _readCountShown;
        private int _writeCountShown;
        private bool _layingOut;
        private Font _stageFont;
        private readonly Font _logFont;
        private readonly Font _logSectionFont;
        private Timer _copyFeedbackTimer;

        private const int ProgressBarSetState = 0x410;
        private const int ProgressBarStateError = 2;
        private const int CopyFeedbackMilliseconds = 1500;
        private const int TopScrollLineThreshold = 5;
        private static readonly Color FailedFillColor = Color.FromArgb(217, 57, 57);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>创建操作进度窗体。</summary>
        /// <param name="title">具体操作名称，直接作为窗口标题。</param>
        /// <param name="canCancel">是否允许用户请求取消。</param>
        public OperationProgressForm(string title, bool canCancel)
        {
            InitializeWindow(
                title,
                1020,
                267,
                new Size(840, 213),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.Sizable;
            TopMost = true;

            _stageFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            _logFont = AppPresentation.CreateLogFont(8F);
            _logSectionFont = AppPresentation.DeriveFont(_logFont, FontStyle.Bold);
            _stageLabel = new WrapLabel { Text = "正在准备…", Font = _stageFont, AutoSize = false, AutoEllipsis = true };
            _detailLabel = new WrapLabel { Text = string.Empty, AutoSize = false, AutoEllipsis = true };
            _progressBar = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee, Height = 18 };
            _readRow = CreateMeterRow("读取", out _readCaption, out _readBar);
            _writeRow = CreateMeterRow("写入", out _writeCaption, out _writeBar);
            _readRow.Visible = false;
            _writeRow.Visible = false;
            _meterHost = new Panel { Dock = DockStyle.Fill, Height = 22 };
            _meterHost.Controls.Add(_progressBar);
            _meterHost.Controls.Add(_writeRow);
            _meterHost.Controls.Add(_readRow);
            _logBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = SystemColors.Window,
                ForeColor = SystemColors.WindowText,
                BorderStyle = BorderStyle.None,
                Font = _logFont,
                WordWrap = true,
                DetectUrls = false,
                ScrollBars = RichTextBoxScrollBars.Vertical
            };
            _logFrame = LightBorder.Wrap(_logBox);
            _copyButton = new ActionButton(AppPresentation.ProgressCopyText, false) { Visible = false };
            _cancelButton = new ActionButton("取消", false) { Enabled = canCancel };
            _closeButton = new ActionButton("关闭", false) { Enabled = false, DialogResult = DialogResult.OK };

            _copyButton.Click += (sender, args) => CopyLogText();
            _cancelButton.Click += (sender, args) =>
            {
                _cancelButton.Enabled = false;
                _stageLabel.Text = "正在取消…";
                CancelRequested?.Invoke(this, EventArgs.Empty);
            };
            _closeButton.Click += (sender, args) => Close();

            _root = CreateRootTable(
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize));
            _viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            _content = new Panel { Margin = Padding.Empty };
            _content.Controls.AddRange(new Control[] { _stageLabel, _detailLabel, _meterHost, _logFrame });
            _viewport.Controls.Add(_content);
            _meterHost.Dock = DockStyle.None;
            _logFrame.Dock = DockStyle.None;
            _actions = CreateActionBar(_closeButton, _cancelButton, _copyButton);
            _actions.AutoSize = false;
            _root.RowStyles[1].SizeType = SizeType.Absolute;
            _root.Controls.Add(_viewport, 0, 0);
            _root.Controls.Add(_actions, 0, 1);
            Controls.Add(_root);
            _viewport.SizeChanged += (sender, args) => LayoutContent();
            _viewport.Layout += (sender, args) => LayoutContent();
            _stageLabel.TextChanged += (sender, args) => LayoutContent();
            _detailLabel.TextChanged += (sender, args) => LayoutContent();
            _readCaption.TextChanged += (sender, args) => LayoutContent();
            _writeCaption.TextChanged += (sender, args) => LayoutContent();
            _logBox.FontChanged += (sender, args) => LayoutContent();
            LayoutContent();
        }

        /// <summary>首帧按最终字体计算首选外框，日志至少容纳三行；不保存窗口尺寸。</summary>
        protected override void PrepareFirstShow()
        {
            base.PrepareFirstShow();
            MeasureWindow(true);
        }

        /// <summary>在公共显示环境通知后重测逻辑留白及有效最小外框，不重新居中。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            if (_root == null || IsDisposed || Disposing) return;
            MeasureWindow(false);
        }

        /// <summary>正文使用最终界面字体，标题粗体由本窗拥有，替换后释放旧字体。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_stageLabel == null) return;
            Font previous = _stageFont;
            _stageFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            _stageLabel.Font = _stageFont;
            if (previous != null) previous.Dispose();
            if (_root != null) MeasureWindow(false);
        }

        /// <summary>控件释放前停止定时器，释放后释放本窗创建的标题与日志字体。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing && _copyFeedbackTimer != null)
            {
                _copyFeedbackTimer.Stop();
                _copyFeedbackTimer.Dispose();
                _copyFeedbackTimer = null;
            }

            base.Dispose(disposing);
            if (!disposing) return;
            if (_stageFont != null) { _stageFont.Dispose(); _stageFont = null; }
            if (_logSectionFont != null) _logSectionFont.Dispose();
            if (_logFont != null) _logFont.Dispose();
        }

        /// <summary>区分客户区与外框；设计尺寸只是逻辑下限，工作区不足时由内容滚动承担。</summary>
        private void MeasureWindow(bool initial)
        {
            if (_viewport == null || _layingOut || IsDisposed || Disposing) return;
            int padding = ScaleLogical(this, 12);
            _root.Padding = new Padding(padding);
            _actions.Padding = new Padding(0, ScaleLogical(this, 8), 0, 0);
            int actionHeight = 0;
            foreach (Button button in new[] { _closeButton, _cancelButton, _copyButton })
            {
                button.Margin = new Padding(ScaleLogical(this, 3));
                int buttonHeight = button.GetPreferredSize(Size.Empty).Height + button.Margin.Vertical;
                if (buttonHeight > actionHeight) actionHeight = buttonHeight;
            }
            LayoutContent();
            Size frame = SizeFromClientSize(Size.Empty);
            actionHeight += _actions.Padding.Vertical;
            _root.RowStyles[1].Height = actionHeight;
            int contentHeight = MinimumContentHeight(3);
            Rectangle work = DisplayWorkingArea;
            MinimumSize = new Size(
                Math.Min(work.Width, ScaleLogical(this, 840)),
                Math.Min(work.Height, Math.Max(ScaleLogical(this, 213), contentHeight + actionHeight + padding * 2 + frame.Height)));
            if (initial)
                Size = new Size(Math.Min(work.Width, Math.Max(Width, ScaleLogical(this, 1020))),
                    Math.Min(work.Height, Math.Max(ScaleLogical(this, 267), contentHeight + actionHeight + padding * 2 + frame.Height)));
            LayoutContent();
        }

        /// <summary>实际字体行高用于日志三行保障，不把磅字号再次乘 DPI。</summary>
        private int LogMinimumHeight()
        {
            return TextRenderer.MeasureText("Ag", _logBox.Font).Height * 3 + ScaleLogical(this, 8);
        }

        /// <summary>根据单/双条及摘要行数计算滚动内容最低高度。</summary>
        /// <param name="detailLines">当前可为详情保留的行数。</param>
        private int MinimumContentHeight(int detailLines)
        {
            int gap = ScaleLogical(this, 6);
            return TextRenderer.MeasureText("Ag", _stageLabel.Font).Height * 2
                + TextRenderer.MeasureText("Ag", _detailLabel.Font).Height * detailLines
                + MeterHeight() + LogMinimumHeight() + gap * 3;
        }

        /// <summary>原生条首选高度和计数字体共同确定行高，双条另留行间距。</summary>
        private int MeterHeight()
        {
            int row = Math.Max(_progressBar.GetPreferredSize(Size.Empty).Height,
                TextRenderer.MeasureText("Ag", _readCaption.Font).Height + ScaleLogical(this, 4));
            return _dualMeters ? row * 2 + ScaleLogical(this, 4) : row;
        }

        /// <summary>在固定按钮栏上方排布摘要、条和日志；极短内容区滚动，日志本身仍至少三行。</summary>
        /// <remarks>只改控件几何，不修改快照、不调整外框，也不追加日志；重入时立即返回。</remarks>
        private void LayoutContent()
        {
            if (_viewport == null || _layingOut || IsDisposed || Disposing) return;
            _layingOut = true;
            try
            {
                int gap = ScaleLogical(this, 6);
                int detailLines = _viewport.ClientSize.Height < MinimumContentHeight(3) ? 1 : 3;
                int minHeight = MinimumContentHeight(detailLines);
                int height = Math.Max(_viewport.ClientSize.Height, minHeight);
                _viewport.AutoScrollMinSize = new Size(0, minHeight);
                int width = Math.Max(1, _viewport.ClientSize.Width);
                _content.Size = new Size(width, height);
                int y = 0;
                foreach (Label label in new[] { _stageLabel, _detailLabel })
                {
                    int lines = label == _stageLabel ? 2 : detailLines;
                    int measured = string.IsNullOrEmpty(label.Text) ? 0 : TextRenderer.MeasureText(label.Text, label.Font,
                        new Size(width, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                    int bounded = Math.Min(measured, TextRenderer.MeasureText("Ag", label.Font).Height * lines);
                    label.SetBounds(0, y, width, bounded);
                    y += bounded + (bounded > 0 ? gap : 0);
                }
                int meterHeight = MeterHeight();
                _meterHost.SetBounds(0, y, width, meterHeight);
                if (_dualMeters)
                {
                    string largest = Math.Max(0, _readTotal).ToString();
                    int captionWidth = Math.Max(TextRenderer.MeasureText("读取 " + largest + "/" + largest, _readCaption.Font).Width,
                        TextRenderer.MeasureText("写入 " + largest + "/" + largest, _writeCaption.Font).Width) + gap;
                    captionWidth = Math.Max(captionWidth, Math.Max(_readCaption.GetPreferredSize(Size.Empty).Width,
                        _writeCaption.GetPreferredSize(Size.Empty).Width) + gap);
                    _readCaption.Width = _writeCaption.Width = captionWidth;
                    int rowHeight = (meterHeight - ScaleLogical(this, 4)) / 2;
                    _readRow.SetBounds(0, 0, width, rowHeight);
                    _writeRow.SetBounds(0, rowHeight + ScaleLogical(this, 4), width, rowHeight);
                }
                y += meterHeight + gap;
                _logFrame.SetBounds(0, y, width, Math.Max(LogMinimumHeight(), height - y));
            }
            finally { _layingOut = false; }
        }

        /// <summary>用户点击取消按钮时触发；订阅方应取消对应令牌。</summary>
        public event EventHandler CancelRequested;

        /// <summary>使用最新进度快照更新阶段、日志和进度条。</summary>
        /// <param name="progress">后台操作报告的状态快照。</param>
        /// <remarks>先改条和标题，再追加日志。日志控件会重入界面队列，因此本方法在写日志之后不再改界面。</remarks>
        public void UpdateProgress(OperationProgress progress)
        {
            if (progress == null || IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<OperationProgress>(UpdateProgress), progress);
                return;
            }

            ApplySnapshot(progress);
            AppendLog(progress);
        }

        /// <summary>按快照推进读取条、写入条、标题和详情。不写日志。</summary>
        /// <param name="progress">后台操作报告的状态快照。</param>
        /// <remarks>
        /// 读取个数达到总数后，阶段仍是读取的快照到此为止，只留给调用方写日志。
        /// 写入条只按当前快照的序号和填充向前画。
        /// </remarks>
        private void ApplySnapshot(OperationProgress progress)
        {
            if (progress.ReadTaskCount.HasValue || progress.WritePercent.HasValue)
            {
                ShowDualMeters(progress.TotalTasks);
                if (progress.ReadTaskCount.HasValue)
                    ApplyReadCount(progress.ReadTaskCount.Value, progress.TotalTasks);
                if (IsStaleReadSnapshot(progress)) return;
                if (progress.WritePercent.HasValue && !TryApplyWriteMeter(progress)) return;
                ApplyStage(progress);
                return;
            }

            if (_dualMeters)
            {
                if (_readsPinned && progress.Stage == OperationStage.Reading) return;
                if (!_readsPinned) _detailLabel.Text = progress.Message ?? string.Empty;
                return;
            }

            ApplyStage(progress);
            if (progress.TotalTasks > 1)
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = Math.Max(_progressBar.Value, OverallPercent(progress));
                return;
            }

            if (progress.IsIndeterminate || !progress.Percent.HasValue)
            {
                _progressBar.Style = ProgressBarStyle.Marquee;
            }
            else
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = Math.Max(_progressBar.Value, Math.Max(0, Math.Min(100, progress.Percent.Value)));
            }
        }

        /// <summary>读取已经到总数，且这条快照仍是读取阶段、又不带写入百分比。</summary>
        /// <param name="progress">当前快照。</param>
        /// <returns>为 true 时不能改标题、详情和读取条。</returns>
        private bool IsStaleReadSnapshot(OperationProgress progress)
        {
            return _readsPinned
                && progress.Stage == OperationStage.Reading
                && !progress.WritePercent.HasValue;
        }

        /// <summary>把快照写进阶段标题和详情。</summary>
        /// <param name="progress">当前快照。</param>
        private void ApplyStage(OperationProgress progress)
        {
            _detailLabel.Text = progress.Message ?? string.Empty;
            _stageLabel.Text = progress.TotalTasks > 0 ? OverallStageText(progress) : StageText(progress.Stage);
        }

        /// <summary>结束进度交互并根据结果关闭或保留窗体。</summary>
        /// <param name="error">任务异常；为空表示没有错误。</param>
        /// <param name="cancelled">任务是否被取消。</param>
        /// <remarks>失败时把进度条画成满格红色、在单一日志框内分三块呈现并留下窗口；成功或取消关闭窗口。</remarks>
        public void Complete(Exception error, bool cancelled)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<Exception, bool>(Complete), error, cancelled);
                return;
            }

            _running = false;
            if (_dualMeters)
            {
                if (error != null)
                {
                    _readBar.MarkFailed();
                    _writeBar.MarkFailed();
                }
                else if (!cancelled)
                {
                    _writeBar.SetPercent(100);
                }
            }
            else
            {
                _progressBar.Style = ProgressBarStyle.Continuous;
                _progressBar.Value = 100;
                if (error != null)
                    SendMessage(_progressBar.Handle, ProgressBarSetState, (IntPtr)ProgressBarStateError, IntPtr.Zero);
            }
            _stageLabel.Text = cancelled ? "已取消" : error == null ? "已完成" : "执行失败";
            _cancelButton.Enabled = false;

            if (error == null)
            {
                Close();
                return;
            }

            _detailLabel.Text = error.Message;
            AppendFailureSections(error);

            _copyButton.Visible = true;
            _closeButton.Enabled = true;
            AcceptButton = _closeButton;
            CancelButton = _closeButton;
            AdjustWindowHeightForFailure();
        }

        /// <summary>保留原有进度日志不动，在下方直接追加原样「服务端返回报错信息」与「C#调用堆栈信息」。</summary>
        private void AppendFailureSections(Exception error)
        {
            if (_logBox.TextLength > 0)
                AppendPlainLine(string.Empty);

            int serverSectionStart = _logBox.TextLength;
            string serverMessage = NormalizeLineEndings(string.IsNullOrWhiteSpace(error.Message) ? error.GetType().Name : error.Message);
            AppendSectionHeading(AppPresentation.ProgressSectionServerErrorTitle);
            AppendPlainLine(serverMessage);

            AppendPlainLine(string.Empty);
            AppendSectionHeading(AppPresentation.ProgressSectionStackTraceTitle);
            AppendPlainLine(NormalizeLineEndings(error.ToString()));

            int scrollTarget = _progressLineCount <= TopScrollLineThreshold ? 0 : serverSectionStart;
            _logBox.SelectionStart = scrollTarget;
            _logBox.SelectionLength = 0;
            _logBox.ScrollToCaret();
        }

        /// <summary>将换行统一规范为 <see cref="Environment.NewLine"/>，保留原始报错内容不做加工拆分。</summary>
        private static string NormalizeLineEndings(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", Environment.NewLine);
        }

        /// <summary>以粗体写入分区标题行并恢复正文字体。</summary>
        private void AppendSectionHeading(string title)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.SelectionLength = 0;
            _logBox.SelectionFont = _logSectionFont;
            _logBox.AppendText(title + Environment.NewLine);
            _logBox.SelectionFont = _logFont;
        }

        /// <summary>以常规日志字体追加一行内容，保留真实换行。</summary>
        private void AppendPlainLine(string text)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.SelectionLength = 0;
            _logBox.SelectionFont = _logFont;
            _logBox.AppendText((text ?? string.Empty) + Environment.NewLine);
        }

        /// <summary>失败后在当前屏幕工作区内适度增高窗口，不跨屏、不水平重居中。</summary>
        private void AdjustWindowHeightForFailure()
        {
            int targetHeight = ScaleLogical(this, 440);
            if (Height >= targetHeight) return;
            Rectangle work = DisplayWorkingArea;
            int clampedHeight = Math.Max(MinimumSize.Height, Math.Min(work.Height, targetHeight));
            int top = Top;
            if (top + clampedHeight > work.Bottom)
                top = Math.Max(work.Top, work.Bottom - clampedHeight);
            SetBounds(Left, top, Width, clampedHeight);
        }

        /// <summary>复制日志框全文（规范为 CRLF 换行），并在按钮上短暂显示「已复制」。</summary>
        private void CopyLogText()
        {
            string text = NormalizeLineEndings(_logBox.Text);
            if (text.Length == 0) return;
            try
            {
                Clipboard.SetText(text);
            }
            catch (Exception)
            {
                // 剪贴板偶发被其他程序占用；复制失败不阻断用户继续操作。
                return;
            }

            if (IsDisposed || Disposing || _copyButton.IsDisposed) return;
            _copyButton.Text = AppPresentation.MessageCopiedText;
            if (_copyFeedbackTimer == null)
            {
                _copyFeedbackTimer = new Timer { Interval = CopyFeedbackMilliseconds };
                _copyFeedbackTimer.Tick += (timerSender, timerArgs) =>
                {
                    if (_copyFeedbackTimer != null) _copyFeedbackTimer.Stop();
                    if (!IsDisposed && !Disposing && !_copyButton.IsDisposed)
                        _copyButton.Text = AppPresentation.ProgressCopyText;
                };
            }
            else
            {
                _copyFeedbackTimer.Stop();
            }

            _copyFeedbackTimer.Start();
        }

        /// <summary>运行期间把用户关闭窗口转换为取消请求，防止任务失去进度界面。</summary>
        /// <param name="e">窗体关闭事件参数。</param>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_running)
            {
                e.Cancel = true;
                if (_cancelButton.Enabled) _cancelButton.PerformClick();
                return;
            }
            base.OnFormClosing(e);
        }

        /// <summary>将已上报快照追加到界面日志，不按严重程度筛选。</summary>
        /// <param name="progress">保留严重程度数据的进度快照。</param>
        private void AppendLog(OperationProgress progress)
        {
            string scope = !string.IsNullOrWhiteSpace(progress.TargetSheetName)
                ? progress.TargetSheetName
                : progress.ConnectionName;
            AppendLog(progress.TotalTasks > 0 ? OverallStageText(progress) : StageText(progress.Stage), scope, progress.Message);
        }

        /// <summary>把一条进度写入日志列表并累计行数。</summary>
        /// <param name="stage">已转换为用户可见文字的阶段。</param>
        /// <param name="scope">工作表或连接名称，可为空。</param>
        /// <param name="message">状态消息，可为空。</param>
        /// <remarks>仅更新 UI 日志，不改变快照严重程度或文件日志语义。</remarks>
        private void AppendLog(string stage, string scope, string message)
        {
            string line = FormatLogLine(stage, scope, message);
            _progressLineCount++;
            _logBox.AppendText(line + Environment.NewLine);
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }

        /// <summary>格式化单行时间戳进度日志，将显式换行收成空格。</summary>
        private static string FormatLogLine(string stage, string scope, string message)
        {
            string scopeText = string.IsNullOrWhiteSpace(scope) ? string.Empty : " [" + NormalizeLogText(scope) + "]";
            string messageText = string.IsNullOrWhiteSpace(message) ? string.Empty : "  " + NormalizeLogText(message);
            return string.Format("{0:HH:mm:ss}  {1}{2}{3}", DateTime.Now, stage, scopeText, messageText);
        }

        /// <summary>保留全文字符并把显式换行收成空格，由日志按当前宽度重新折行。</summary>
        private static string NormalizeLogText(string value)
        {
            return value.Replace("\r", " ").Replace("\n", " ");
        }

        /// <summary>批量刷新改成读取、写入两条。单条进度条保持不动，直到出现读取个数或写入百分比。</summary>
        /// <remarks>总数只取第一次的值。后到快照不能把分母改掉。</remarks>
        private void ShowDualMeters(int totalTasks)
        {
            if (_readTotal < 1 && totalTasks > 0) _readTotal = totalTasks;
            if (_dualMeters) return;
            _dualMeters = true;
            _progressBar.Visible = false;
            _readRow.Visible = true;
            _writeRow.Visible = true;
            int total = _readTotal > 0 ? _readTotal : totalTasks;
            if (total > 0)
            {
                _readCaption.Text = "读取 0/" + total.ToString();
                _writeCaption.Text = "写入 0/" + total.ToString();
            }
            MeasureWindow(false);
        }

        /// <summary>用已结束个数同时更新读取文字和读取条。个数没有变大就不重画。</summary>
        /// <remarks>分母固定。个数达到总数时写成总数/总数并钉住。个数变化后立即重画，不等界面线程从阻塞写入里返回。</remarks>
        private void ApplyReadCount(int count, int totalTasks)
        {
            if (_readTotal < 1 && totalTasks > 0) _readTotal = totalTasks;
            int total = _readTotal > 0 ? _readTotal : totalTasks;
            if (total < 1 || count <= _readCountShown) return;
            if (count > total) count = total;
            _readCountShown = count;
            if (count >= total)
            {
                _readsPinned = true;
                _readCountShown = total;
                count = total;
            }

            _readCaption.Text = string.Format("读取 {0}/{1}", count, total);
            _readBar.SetCount(count, total);
            if (_readCaption.IsHandleCreated) _readCaption.Update();
            if (_readBar.IsHandleCreated) _readBar.Update();
        }

        /// <summary>按当前快照更新写入条和左侧序号。序号小于 1 时不画。</summary>
        /// <param name="progress">带写入百分比的快照。</param>
        /// <returns>已画出写入条时为 true。序号还没到 1 时为 false，调用方不要改标题。</returns>
        /// <remarks>序号和填充来自同一次快照，只向前。</remarks>
        private bool TryApplyWriteMeter(OperationProgress progress)
        {
            int? taskCount = progress.WriteTaskCount;
            if (!taskCount.HasValue || taskCount.Value < 1) return false;
            return PaintWriteMeter(taskCount.Value, progress.WritePercent ?? 0);
        }

        /// <summary>按同一次快照的序号和百分比画写入条。序号或百分比退回时不改。</summary>
        /// <param name="taskCount">从 1 开始的写入序号。</param>
        /// <param name="percent">0 到 100 的写入百分比。</param>
        /// <returns>这次快照推进了序号或填充时为 true。</returns>
        /// <remarks>改完后立即重画，不等界面线程从关闭了 Excel 重画的写入里返回。必须在写日志之前调用。</remarks>
        private bool PaintWriteMeter(int taskCount, int percent)
        {
            int total = _readTotal;
            if (taskCount < 1 || total < 1 || taskCount < _writeCountShown) return false;
            if (taskCount == _writeCountShown && percent < _writePercentShown) return false;
            if (percent >= _writePercentShown)
            {
                _writePercentShown = percent;
                _writeBar.SetPercent(percent);
            }

            _writeCountShown = taskCount;
            _writeCaption.Text = string.Format("写入 {0}/{1}", taskCount, total);
            if (_writeCaption.IsHandleCreated) _writeCaption.Update();
            if (_writeBar.IsHandleCreated) _writeBar.Update();
            return true;
        }

        /// <summary>左侧文字加一条主色填充条。先加入条再停靠文字，避免文字被盖住。</summary>
        private static Panel CreateMeterRow(string caption, out Label label, out CountBar bar)
        {
            label = new Label
            {
                Text = caption,
                Dock = DockStyle.Left,
                TextAlign = ContentAlignment.MiddleLeft
            };
            bar = new CountBar { Dock = DockStyle.Fill };
            Panel row = new Panel();
            row.Controls.Add(bar);
            row.Controls.Add(label);
            return row;
        }

        /// <summary>按分子分母宽度填充。平时用主色，失败后改用满格红色。</summary>
        /// <remarks>不用系统进度条，避免接近满格时被画成已经完成，也与其他窗体的主色一致。</remarks>
        private sealed class CountBar : Control
        {
            private int _count;
            private int _total;
            private Color _fill = AppPresentation.PrimaryBackColor;

            /// <summary>创建一条空白的填充条。</summary>
            public CountBar()
            {
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint,
                    true);
                Height = 18;
            }

            /// <summary>记下个数和总数并重画。个数不会超过总数。</summary>
            /// <param name="count">已经结束的个数。</param>
            /// <param name="total">总数。小于 1 时不画填充。</param>
            public void SetCount(int count, int total)
            {
                if (count < 0) count = 0;
                if (total < 1) total = 0;
                if (count > total) count = total;
                _count = count;
                _total = total;
                Invalidate();
            }

            /// <summary>按 0 到 100 的百分比填充并重画。</summary>
            /// <param name="percent">完成百分比。</param>
            public void SetPercent(int percent)
            {
                if (percent < 0) percent = 0;
                if (percent > 100) percent = 100;
                SetCount(percent, 100);
            }

            /// <summary>改成满格红色并重画。失败后窗体留下，不再接收进度快照。</summary>
            public void MarkFailed()
            {
                _fill = FailedFillColor;
                SetPercent(100);
            }

            /// <summary>背景留空，填充宽度等于个数乘以内宽再除以总数。失败后用红色，否则用主色。</summary>
            /// <param name="e">绘制参数。</param>
            protected override void OnPaint(PaintEventArgs e)
            {
                Rectangle bounds = ClientRectangle;
                if (bounds.Width <= 0 || bounds.Height <= 0) return;
                using (SolidBrush back = new SolidBrush(SystemColors.Control))
                    e.Graphics.FillRectangle(back, bounds);
                ControlPaint.DrawBorder(e.Graphics, bounds, AppPresentation.SoftBorderColor, ButtonBorderStyle.Solid);
                if (_total < 1 || _count <= 0) return;
                int innerWidth = bounds.Width - 2;
                if (innerWidth <= 0) return;
                int fill = (int)(_count * (long)innerWidth / _total);
                if (fill <= 0) return;
                Rectangle bar = new Rectangle(bounds.X + 1, bounds.Y + 1, fill, bounds.Height - 2);
                using (SolidBrush fore = new SolidBrush(_fill))
                    e.Graphics.FillRectangle(fore, bar);
            }
        }

        /// <summary>批次进度写在进度条上方。日志仍只用阶段名，避免每一行都重复任务序号。</summary>
        private static string OverallStageText(OperationProgress progress)
        {
            string sheet = string.IsNullOrWhiteSpace(progress.TargetSheetName)
                ? string.Empty
                : progress.TargetSheetName.Trim() + "  ";
            return string.Format(
                "{0}/{1}  {2}{3}",
                Math.Max(0, progress.CurrentTask),
                progress.TotalTasks,
                sheet,
                StageText(progress.Stage));
        }

        /// <summary>用已完成任务数加上当前任务自己的百分比，得到整批进度。</summary>
        private static int OverallPercent(OperationProgress progress)
        {
            if (progress.Stage == OperationStage.Completed) return 100;
            int completed = progress.CurrentTask < 1 ? 0 : progress.CurrentTask - 1;
            if (completed > progress.TotalTasks) completed = progress.TotalTasks;
            int inner = progress.Percent.HasValue ? progress.Percent.Value : 0;
            if (inner < 0) inner = 0;
            if (inner > 100) inner = 100;
            long overall = (completed * 100L + inner) / progress.TotalTasks;
            if (overall < 0) overall = 0;
            if (overall > 100) overall = 100;
            return (int)overall;
        }

        private static string StageText(OperationStage stage)
        {
            switch (stage)
            {
                case OperationStage.Preparing: return "准备";
                case OperationStage.Connecting: return "连接";
                case OperationStage.Executing: return "执行";
                case OperationStage.Reading: return "读取";
                case OperationStage.Writing: return "写入";
                case OperationStage.Cancelling: return "取消中";
                case OperationStage.Completed: return "完成";
                case OperationStage.Failed: return "失败";
                case OperationStage.Cancelled: return "已取消";
                default: return stage.ToString();
            }
        }
    }
}
