using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>单个控件悬停时展示标题、说明和嵌入截图的非激活提示。</summary>
    /// <remarks>
    /// 必须在宿主 UI 线程创建和释放；拥有定时器、浮层和克隆图片，不拥有传入控件。
    /// 指针进入后等待约 500 毫秒再加载并显示图片；离开、按下、失焦、移动或缩放宿主时隐藏。
    /// </remarks>
    internal sealed class ImageHoverTip : IDisposable
    {
        private const int ShowDelayMilliseconds = 500;
        private readonly Control _control;
        private readonly Form _owner;
        private readonly string _title;
        private readonly string _text;
        private readonly string _resourceName;
        private readonly Action<Exception> _showError;
        private readonly Timer _timer;
        private readonly ImageHintPopup _popup;
        private Image _image;
        private bool _attempted;
        private bool _disposed;

        /// <summary>订阅控件和宿主的悬停、失效事件；图片延迟到首次实际展示时加载。</summary>
        /// <param name="control">触发提示的控件，通常是工具行按钮。</param>
        /// <param name="owner">浮层所属窗体；失焦、移动、缩放或关闭时取消提示。</param>
        /// <param name="title">提示标题。</param>
        /// <param name="text">折行说明；可为空。</param>
        /// <param name="resourceName">完整嵌入资源名，例如 DB2Sheet.Resources.Snipaste_sql_sheet_format.png。</param>
        /// <param name="showError">接收资源或展示失败的完整异常，在 UI 线程调用。</param>
        /// <exception cref="ArgumentNullException">控件、宿主或资源名为空。</exception>
        public ImageHoverTip(
            Control control,
            Form owner,
            string title,
            string text,
            string resourceName,
            Action<Exception> showError)
        {
            _control = control ?? throw new ArgumentNullException(nameof(control));
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            if (string.IsNullOrEmpty(resourceName)) throw new ArgumentNullException(nameof(resourceName));
            _title = title ?? string.Empty;
            _text = text ?? string.Empty;
            _resourceName = resourceName;
            _showError = showError;
            _popup = new ImageHintPopup();
            _timer = new Timer { Interval = ShowDelayMilliseconds };
            _timer.Tick += OnTick;
            _control.MouseEnter += OnMouseEnter;
            _control.MouseLeave += OnInvalidated;
            _control.MouseDown += OnMouseDown;
            _control.EnabledChanged += OnInvalidated;
            _control.VisibleChanged += OnInvalidated;
            _control.Disposed += OnDisposed;
            _owner.Move += OnInvalidated;
            _owner.Resize += OnInvalidated;
            _owner.Deactivate += OnInvalidated;
            _owner.VisibleChanged += OnInvalidated;
            _owner.FormClosed += OnFormClosed;
            _owner.Disposed += OnDisposed;
        }

        /// <summary>指针进入控件后开始倒计时；同一控件内移动不重新计时。</summary>
        private void OnMouseEnter(object sender, EventArgs e)
        {
            if (!_disposed) _timer.Start();
        }

        /// <summary>延迟到期重新命中；展示后继续检查位置，覆盖鼠标离开但没有移动通知的情况。</summary>
        private void OnTick(object sender, EventArgs e)
        {
            if (_disposed) return;
            if (!Hit()) { Hide(); return; }
            if (_attempted) return;
            _attempted = true;
            try
            {
                if (_image == null)
                {
                    using (Stream stream = typeof(ImageHoverTip).Assembly.GetManifestResourceStream(_resourceName))
                    {
                        if (stream == null) throw new InvalidOperationException("找不到悬停提示嵌入资源：" + _resourceName);
                        _image = HintImageDecoder.DecodeBitmap(stream);
                    }
                }
                if (_disposed || !Hit()) return;
                Rectangle anchor = _control.RectangleToScreen(_control.ClientRectangle);
                _popup.Prepare(_title, _text, _image, _control.Font, _control.DeviceDpi, anchor);
                _popup.Show(_owner);
            }
            catch (Exception exception)
            {
                if (_disposed) return;
                // 保留本次命中状态，错误对话框关闭后同一控件不会反复弹错。
                _timer.Stop();
                _popup.Hide();
                _popup.ClearContent();
                _showError?.Invoke(exception);
            }
        }

        /// <summary>指针仍须在可见、可用的控件上，且宿主保持前台且没有按下鼠标。</summary>
        private bool Hit()
        {
            if (_disposed || _control.IsDisposed || !_control.IsHandleCreated || !_control.Visible || !_control.Enabled) return false;
            if (_owner.IsDisposed || !_owner.Visible || !_owner.ContainsFocus) return false;
            if (Control.MouseButtons != MouseButtons.None) return false;
            Point point = _control.PointToClient(Cursor.Position);
            return _control.ClientRectangle.Contains(point);
        }

        /// <summary>取消待显示操作并解除浮层对图片的引用；缓存保留至组件释放。</summary>
        private void Hide()
        {
            _timer.Stop();
            _attempted = false;
            _popup.Hide();
            _popup.ClearContent();
        }

        /// <summary>控件、宿主或环境变化使当前提示失效，等待下次进入重新计时。</summary>
        private void OnInvalidated(object sender, EventArgs e) { if (!_disposed) Hide(); }
        /// <summary>按下控件时关闭提示，不参与按钮点击处理。</summary>
        private void OnMouseDown(object sender, MouseEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>宿主关闭后停止所有回调并释放资源。</summary>
        private void OnFormClosed(object sender, FormClosedEventArgs e) { Dispose(); }
        /// <summary>控件或宿主释放时同步终止组件。</summary>
        private void OnDisposed(object sender, EventArgs e) { Dispose(); }

        /// <summary>在 UI 线程幂等释放：停止计时、退订事件、释放浮层，最后释放自有图片。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _control.MouseEnter -= OnMouseEnter;
            _control.MouseLeave -= OnInvalidated;
            _control.MouseDown -= OnMouseDown;
            _control.EnabledChanged -= OnInvalidated;
            _control.VisibleChanged -= OnInvalidated;
            _control.Disposed -= OnDisposed;
            _owner.Move -= OnInvalidated;
            _owner.Resize -= OnInvalidated;
            _owner.Deactivate -= OnInvalidated;
            _owner.VisibleChanged -= OnInvalidated;
            _owner.FormClosed -= OnFormClosed;
            _owner.Disposed -= OnDisposed;
            _timer.Dispose();
            _popup.ClearContent();
            _popup.Dispose();
            if (_image != null) { _image.Dispose(); _image = null; }
        }
    }

    /// <summary>为悬停提示解码独立于资源流的位图，不缓存图片。</summary>
    internal static class HintImageDecoder
    {
        /// <summary>在调用线程解码并释放临时图像；解码失败时保留原异常。</summary>
        /// <param name="stream">由调用方保持打开并负责关闭的图片流。</param>
        /// <returns>关闭输入流后仍可绘制的独立位图，由调用方释放。</returns>
        internal static Bitmap DecodeBitmap(Stream stream)
        {
            using (Image source = Image.FromStream(stream))
                return new Bitmap(source);
        }
    }
}
