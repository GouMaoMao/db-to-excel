using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>在功能窗体首次实际打开期间显示无边框非激活横幅，展示嵌入的打开图片。</summary>
    /// <remarks>
    /// 进程级缓存解码后的 PNG 母版位图，每个窗体实例持有独立克隆并在释放时销毁。
    /// 调用方须在 UI 线程创建、显示、刷新和关闭该窗体；主窗完成首帧呈现后立即关闭。
    /// 窗体不抢占焦点、不承载输入、不记窗口尺寸。
    /// </remarks>
    internal sealed class OpeningBannerForm : AppForm
    {
        private static readonly Lazy<Bitmap> MasterBanner =
            new Lazy<Bitmap>(LoadMasterBanner, LazyThreadSafetyMode.ExecutionAndPublication);

        private Bitmap _banner;

        /// <summary>创建一个展示打开横幅的无边框非激活窗体。</summary>
        public OpeningBannerForm()
        {
            Bitmap master = MasterBanner.Value;
            lock (master)
            {
                _banner = (Bitmap)master.Clone();
            }

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            ControlBox = false;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Text = string.Empty;
            MinimumSize = Size.Empty;
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.Opaque,
                true);

            ClientSize = new Size(_banner.Width, _banner.Height);
        }

        /// <summary>在后台线程提前解码并缓存打开横幅母版位图，不创建 WinForms 句柄。</summary>
        internal static void WarmUp()
        {
            Bitmap unused = MasterBanner.Value;
        }

        /// <summary>按实际 DPI 等比缩放横幅尺寸，并在超出目标工作区时留边等比缩小。</summary>
        /// <param name="imageSize">原始图片像素尺寸。</param>
        /// <param name="deviceDpi">目标窗体实际 DPI。</param>
        /// <param name="workingArea">目标屏幕可用工作区。</param>
        /// <returns>适配后的客户区像素尺寸。</returns>
        internal static Size ComputeFittedSize(Size imageSize, int deviceDpi, Rectangle workingArea)
        {
            if (imageSize.Width <= 0 || imageSize.Height <= 0)
                return Size.Empty;

            double scale = (deviceDpi <= 0 ? 96 : deviceDpi) / 96D;
            double width = imageSize.Width * scale;
            double height = imageSize.Height * scale;

            int maxWidth = workingArea.Width - 16;
            int maxHeight = workingArea.Height - 16;
            if (maxWidth > 0 && maxHeight > 0 && (width > maxWidth || height > maxHeight))
            {
                double ratio = Math.Min(maxWidth / width, maxHeight / height);
                width *= ratio;
                height *= ratio;
            }

            return new Size(Math.Max(1, (int)Math.Round(width)), Math.Max(1, (int)Math.Round(height)));
        }

        /// <summary>返回 true 使窗口显示时不抢占焦点。</summary>
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        /// <summary>添加不激活扩展样式，防止打断 Excel 当前输入焦点。</summary>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;
                return cp;
            }
        }

        /// <summary>在实际 DPI 和目标工作区确定后按比例调整横幅尺寸，不改变既有非激活行为。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            if (_banner == null) return;
            Size fitted = ComputeFittedSize(_banner.Size, DeviceDpi, DisplayWorkingArea);
            if (!fitted.IsEmpty && ClientSize != fitted)
                ClientSize = fitted;
        }

        /// <summary>使用高质量插值将横幅图片完整铺满无边框客户区。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            if (_banner == null)
            {
                base.OnPaint(e);
                return;
            }

            Graphics g = e.Graphics;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.DrawImage(_banner, ClientRectangle);
        }

        /// <summary>先销毁窗体句柄，再释放本实例持有的独立横幅位图克隆。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && _banner != null)
            {
                _banner.Dispose();
                _banner = null;
            }
        }

        private static Bitmap LoadMasterBanner()
        {
            using (Stream stream = typeof(OpeningBannerForm).Assembly
                .GetManifestResourceStream(AppPresentation.OpeningBannerResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("找不到嵌入的打开横幅资源：" + AppPresentation.OpeningBannerResourceName);

                using (Image image = Image.FromStream(stream))
                {
                    return new Bitmap(image);
                }
            }
        }
    }
}
