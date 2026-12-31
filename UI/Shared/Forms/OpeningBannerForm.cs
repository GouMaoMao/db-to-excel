using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>在功能窗体首次打开期间显示的无边框非激活启动横幅，关闭后立即释放图片。</summary>
    internal sealed class OpeningBannerForm : AppForm
    {
        private Bitmap _banner;

        /// <summary>从嵌入资源加载打开横幅并初始化无边框置顶窗口（仅 UI 线程调用）。</summary>
        public OpeningBannerForm()
        {
            using (Stream stream = typeof(OpeningBannerForm).Assembly  // 即 当前程序集 db2sheet.dll
                .GetManifestResourceStream(AppPresentation.OpeningBannerResourceName)) //从DDL中加载图片
            {
                if (stream == null)
                    throw new InvalidOperationException("找不到嵌入的打开横幅资源：" + AppPresentation.OpeningBannerResourceName);
                using (Image image = Image.FromStream(stream))
                    _banner = new Bitmap(image);
            }

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
            BackgroundImage = _banner;
            BackgroundImageLayout = ImageLayout.Stretch;
            ClientSize = _banner.Size;
        }

        /// <summary>显示时不抢占 Excel 当前焦点。</summary>
        protected override bool ShowWithoutActivation => true;

        /// <summary>附带 WS_EX_NOACTIVATE 扩展样式，防止点击或显示打断宿主焦点。</summary>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000;
                return cp;
            }
        }

        /// <summary>按实际 DPI 等比缩放并限制在当前屏幕工作区内。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            if (_banner == null) return;
            double scale = DeviceDpi / 96D;
            double width = _banner.Width * scale;
            double height = _banner.Height * scale;
            double limit = Math.Min(1.0, Math.Min((DisplayWorkingArea.Width - 16) / width, (DisplayWorkingArea.Height - 16) / height));
            if (limit > 0 && limit < 1.0)
            {
                width *= limit;
                height *= limit;
            }

            Size fitted = new Size(Math.Max(1, (int)Math.Round(width)), Math.Max(1, (int)Math.Round(height)));
            if (ClientSize != fitted)
                ClientSize = fitted;
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing) BackgroundImage = null;
            base.Dispose(disposing);
            if (disposing && _banner != null)
            {
                _banner.Dispose();
                _banner = null;
            }
        }
    }
}
