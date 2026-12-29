using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>在编辑区或工作区顶部显示非激活、鼠标穿透、停留 0.6 秒后 0.4 秒自动淡出的单行提示条。</summary>
    /// <remarks>
    /// 复用独立工具浮层穿透 WebView2 空域，确保在 SQL 代码画布与 AI 对话正文上方均清晰可见。
    /// 仅在宿主 UI 线程创建、显示、隐藏和释放；不抢占键盘焦点，不拦截鼠标点击。
    /// 持有自有字体与计时器，不拥有锚点控件或宿主窗体；宿主移动、缩放、失活或隐藏时立即收起。
    /// </remarks>
    internal sealed class WorkspaceNoticePopup : Form
    {
        private const int HoldDurationMs = 600;
        private const int FadeDurationMs = 400;
        private const int TickIntervalMs = 35;
        private const double PeakOpacity = 0.96;
        private const int WmMouseActivate = 0x0021;
        private const int WmNcHitTest = 0x0084;
        private const int MaNoActivate = 3;
        private const int HtTransparent = -1;
        private const TextFormatFlags TextFlags =
            TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

        private readonly Font _noticeFont;
        private readonly Timer _timer;
        private readonly Stopwatch _watch = new Stopwatch();
        private Form _trackedOwner;
        private string _message = string.Empty;
        private bool _disposed;

        /// <summary>创建一个可重复复用的非激活提示浮层。</summary>
        public WorkspaceNoticePopup()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.Selectable, false);
            DoubleBuffered = true;
            Opacity = PeakOpacity;

            _noticeFont = AppPresentation.CreateUiFont();
            _timer = new Timer { Interval = TickIntervalMs };
            _timer.Tick += OnTick;
        }

        /// <summary>获取当前提示条正在显示的文案。</summary>
        internal string CurrentMessage => _message;

        /// <summary>返回 true 使浮层显示时不抢占输入焦点。</summary>
        protected override bool ShowWithoutActivation => true;

        /// <summary>声明非激活、工具窗口与鼠标穿透扩展样式。</summary>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;
                return parameters;
            }
        }

        /// <summary>拒绝鼠标激活并穿透命中，保证编辑器与 WebView2 仍可正常点击。</summary>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate)
            {
                m.Result = new IntPtr(MaNoActivate);
                return;
            }
            if (m.Msg == WmNcHitTest)
            {
                m.Result = new IntPtr(HtTransparent);
                return;
            }
            base.WndProc(ref m);
        }

        /// <summary>按锚点区域、文本测量尺寸、实际 DPI 和目标工作区计算居中限位后的屏幕矩形。</summary>
        /// <param name="anchorScreen">锚点区域（如编辑区或对话正文宿主）的屏幕矩形。</param>
        /// <param name="textSize">按最终提示字体测得的单行文字尺寸。</param>
        /// <param name="deviceDpi">锚点控件的实际 DPI。</param>
        /// <param name="workingArea">目标屏幕可用工作区。</param>
        /// <returns>限位后的提示条屏幕矩形。</returns>
        internal static Rectangle ComputeBounds(Rectangle anchorScreen, Size textSize, int deviceDpi, Rectangle workingArea)
        {
            float scale = Math.Max(1f, (deviceDpi <= 0 ? 96 : deviceDpi) / 96f);
            int accentWidth = Math.Max(2, (int)Math.Round(3 * scale));
            int leftPad = Math.Max(4, (int)Math.Round(10 * scale));
            int rightPad = Math.Max(4, (int)Math.Round(12 * scale));
            int verticalPad = Math.Max(3, (int)Math.Round(6 * scale));
            int topOffset = Math.Max(4, (int)Math.Round(10 * scale));
            int outerMargin = Math.Max(4, (int)Math.Round(12 * scale));
            int maxWidthLogical = (int)Math.Round(440 * scale);
            int minHeightLogical = (int)Math.Round(28 * scale);

            int desiredWidth = accentWidth + leftPad + Math.Max(1, textSize.Width) + rightPad;
            int maxByAnchor = Math.Max(1, anchorScreen.Width - 2 * outerMargin);
            int maxByWork = Math.Max(1, workingArea.Width - 8);
            int maxWidth = Math.Min(maxWidthLogical, Math.Min(maxByAnchor, maxByWork));
            int width = Math.Max(1, Math.Min(desiredWidth, maxWidth));

            int desiredHeight = Math.Max(minHeightLogical, textSize.Height + 2 * verticalPad);
            int maxHeight = Math.Max(1, workingArea.Height - 8);
            int height = Math.Max(1, Math.Min(desiredHeight, maxHeight));

            int x = anchorScreen.Left + (anchorScreen.Width - width) / 2;
            int minX = workingArea.Left;
            int maxX = Math.Max(minX, workingArea.Right - width);
            x = Math.Max(minX, Math.Min(x, maxX));

            int y = anchorScreen.Top + topOffset;
            int minY = workingArea.Top;
            int maxY = Math.Max(minY, workingArea.Bottom - height);
            y = Math.Max(minY, Math.Min(y, maxY));

            return new Rectangle(x, y, width, height);
        }

        /// <summary>在锚点控件顶部居中显示提示条；连续调用时复用同一实例刷新文案并重置计时。</summary>
        /// <param name="anchor">锚点控件（如编辑区表面或 AI 对话区宿主）。</param>
        /// <param name="message">要展示的单行文案。</param>
        /// <param name="owner">所属顶层窗体；为空时自动从 <paramref name="anchor"/> 查找。</param>
        /// <remarks>宿主隐藏、最小化、完全透明或锚点无有效尺寸时安全跳过，不显示孤立浮层。</remarks>
        public void ShowNotice(Control anchor, string message, Form owner = null)
        {
            if (_disposed || IsDisposed || string.IsNullOrWhiteSpace(message)) return;
            if (anchor == null || anchor.IsDisposed || !anchor.IsHandleCreated || !anchor.Visible) return;
            if (anchor.ClientSize.Width <= 0 || anchor.ClientSize.Height <= 0) return;

            Form host = owner ?? anchor.FindForm();
            if (host == null || host.IsDisposed || !host.Visible
                || host.WindowState == FormWindowState.Minimized || host.Opacity <= 0d)
                return;

            AttachOwner(host);
            _message = message.Trim();

            Rectangle anchorScreen = anchor.RectangleToScreen(anchor.ClientRectangle);
            Rectangle work = Screen.FromRectangle(anchorScreen).WorkingArea;
            int dpi = anchor.DeviceDpi > 0 ? anchor.DeviceDpi : 96;
            Size textSize = TextRenderer.MeasureText(
                _message,
                _noticeFont,
                new Size(int.MaxValue, int.MaxValue),
                TextFlags);
            Rectangle bounds = ComputeBounds(anchorScreen, textSize, dpi, work);

            Bounds = bounds;
            Opacity = PeakOpacity;
            _watch.Restart();
            _timer.Start();

            if (!Visible)
            {
                Show(host);
                if (Bounds != bounds) Bounds = bounds;
            }
            Invalidate();
        }

        /// <summary>立即停止计时并隐藏提示条。</summary>
        public void Dismiss()
        {
            if (_disposed) return;
            _timer.Stop();
            _watch.Reset();
            if (!IsDisposed && Visible)
                Hide();
        }

        /// <summary>绘制柔和底色、细边框、左侧蓝色竖标与单行省略文字。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(AppPresentation.CreationNoticeBackColor);

            float scale = Math.Max(1f, (DeviceDpi <= 0 ? 96 : DeviceDpi) / 96f);
            int accentWidth = Math.Max(2, (int)Math.Round(3 * scale));
            int leftPad = Math.Max(4, (int)Math.Round(10 * scale));
            int rightPad = Math.Max(4, (int)Math.Round(12 * scale));

            using (SolidBrush accentBrush = new SolidBrush(AppPresentation.CreationNoticeAccentColor))
            {
                g.FillRectangle(accentBrush, new Rectangle(0, 0, accentWidth, ClientSize.Height));
            }

            using (Pen borderPen = new Pen(AppPresentation.CreationNoticeBorderColor))
            {
                g.DrawRectangle(borderPen, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
            }

            if (!string.IsNullOrEmpty(_message))
            {
                int textLeft = accentWidth + leftPad;
                int textWidth = Math.Max(1, ClientSize.Width - textLeft - rightPad);
                Rectangle textRect = new Rectangle(textLeft, 0, textWidth, ClientSize.Height);
                TextRenderer.DrawText(g, _message, _noticeFont, textRect, AppPresentation.CreationNoticeForeColor, TextFlags);
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (_disposed || IsDisposed || !Visible)
            {
                _timer.Stop();
                _watch.Reset();
                return;
            }

            long elapsed = _watch.ElapsedMilliseconds;
            if (elapsed <= HoldDurationMs)
            {
                if (Math.Abs(Opacity - PeakOpacity) > 0.005)
                    Opacity = PeakOpacity;
                return;
            }

            long fadeElapsed = elapsed - HoldDurationMs;
            if (fadeElapsed >= FadeDurationMs)
            {
                Dismiss();
                return;
            }

            double remaining = 1d - (double)fadeElapsed / FadeDurationMs;
            Opacity = Math.Max(0d, PeakOpacity * remaining);
        }

        private void AttachOwner(Form owner)
        {
            if (ReferenceEquals(_trackedOwner, owner)) return;
            DetachOwner();
            _trackedOwner = owner;
            _trackedOwner.Move += OnOwnerInvalidated;
            _trackedOwner.Resize += OnOwnerInvalidated;
            _trackedOwner.Deactivate += OnOwnerInvalidated;
            _trackedOwner.VisibleChanged += OnOwnerVisibleChanged;
            _trackedOwner.FormClosed += OnOwnerClosed;
        }

        private void DetachOwner()
        {
            if (_trackedOwner == null) return;
            _trackedOwner.Move -= OnOwnerInvalidated;
            _trackedOwner.Resize -= OnOwnerInvalidated;
            _trackedOwner.Deactivate -= OnOwnerInvalidated;
            _trackedOwner.VisibleChanged -= OnOwnerVisibleChanged;
            _trackedOwner.FormClosed -= OnOwnerClosed;
            _trackedOwner = null;
        }

        private void OnOwnerInvalidated(object sender, EventArgs e) => Dismiss();

        private void OnOwnerVisibleChanged(object sender, EventArgs e)
        {
            if (_trackedOwner != null && !_trackedOwner.Visible)
                Dismiss();
        }

        private void OnOwnerClosed(object sender, FormClosedEventArgs e)
        {
            Dismiss();
            DetachOwner();
        }

        /// <summary>退订宿主事件并释放自有计时器与字体。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                DetachOwner();
                _timer.Stop();
                _timer.Tick -= OnTick;
                _timer.Dispose();
                _watch.Reset();
                _noticeFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
