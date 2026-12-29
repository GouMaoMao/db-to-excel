using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>为悬停提示显示标题、折行说明和截图的非激活浮层。</summary>
    /// <remarks>必须在宿主 UI 线程创建和释放；只借用截图和正文字体，拥有标题字体。</remarks>
    internal sealed class ImageHintPopup : Form
    {
        private const TextFormatFlags TextFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        private string _title;
        private string _text;
        private Image _image;
        private Font _titleFont;
        private Rectangle _titleBounds;
        private Rectangle _textBounds;
        private Rectangle _imageBounds;

        /// <summary>创建无边框工具浮层，不加入任务栏或键盘导航。</summary>
        public ImageHintPopup()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.Selectable, false);
            DoubleBuffered = true;
        }

        /// <summary>使用无激活显示路径，避免触发宿主激活重扫。</summary>
        protected override bool ShowWithoutActivation => true;

        /// <summary>原生层同时禁止激活，并声明工具窗口及鼠标穿透样式。</summary>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020;
                return parameters;
            }
        }

        /// <summary>拒绝鼠标激活并把命中交给下层窗口，不截获宿主点击。</summary>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0021) { m.Result = new IntPtr(3); return; }
            if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }
            base.WndProc(ref m);
        }

        /// <summary>一次测量产生绘制矩形和工作区限位结果；截图只等比例缩小，不放大。</summary>
        /// <param name="title">提示标题。为空时不留标题高度。</param>
        /// <param name="text">折行说明。为空时不留正文高度。</param>
        /// <param name="image">借用截图。不修改、不释放。</param>
        /// <param name="font">正文字体。不修改、不释放。</param>
        /// <param name="dpi">宿主实际 DPI，用于换算逻辑像素。</param>
        /// <param name="anchor">触发控件在屏幕上的矩形，浮层优先显示在其下方。</param>
        /// <exception cref="ArgumentNullException"><paramref name="image"/> 或 <paramref name="font"/> 为空。</exception>
        /// <exception cref="InvalidOperationException">当前屏幕工作区不足以完整显示文字及图片。</exception>
        public void Prepare(string title, string text, Image image, Font font, int dpi, Rectangle anchor)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (font == null) throw new ArgumentNullException(nameof(font));
            ClearContent();
            Font = font;
            _titleFont = AppPresentation.DeriveFont(font, FontStyle.Bold);
            _title = title ?? string.Empty;
            _text = text ?? string.Empty;
            _image = image;
            Rectangle work = Screen.FromRectangle(anchor).WorkingArea;
            float scale = Math.Max(1, dpi) / 96f;
            int padding = Math.Max(1, (int)Math.Round(10 * scale));
            int gap = Math.Max(1, (int)Math.Round(8 * scale));
            int maxWidth = Math.Max(1, Math.Min((int)Math.Round(640 * scale), work.Width));
            int maxHeight = Math.Max(1, (int)Math.Floor(work.Height * 0.7));
            padding = Math.Min(padding, Math.Max(0, (Math.Min(maxWidth, maxHeight) - 1) / 4));
            int width = Math.Max(1, maxWidth - 2 * padding);
            Size titleSize = string.IsNullOrEmpty(_title)
                ? Size.Empty
                : TextRenderer.MeasureText(_title, _titleFont, new Size(width, int.MaxValue), TextFlags);
            Size textSize = string.IsNullOrEmpty(_text)
                ? Size.Empty
                : TextRenderer.MeasureText(_text, font, new Size(width, int.MaxValue), TextFlags);
            int titleHeight = string.IsNullOrEmpty(_title) ? 0 : titleSize.Height;
            int textHeight = string.IsNullOrEmpty(_text) ? 0 : textSize.Height;
            int gapCount = (titleHeight > 0 ? 1 : 0) + (textHeight > 0 ? 1 : 0);
            int available = maxHeight - 2 * padding - titleHeight - textHeight - gap * gapCount;
            if (available < 1) throw new InvalidOperationException("当前屏幕工作区不足以完整显示提示文字及图片。");
            double ratio = Math.Min(1d, Math.Min((double)width / image.Width, (double)available / image.Height));
            int imageWidth = Math.Max(1, (int)Math.Floor(image.Width * ratio));
            int imageHeight = Math.Max(1, (int)Math.Floor(image.Height * ratio));
            int top = padding;
            _titleBounds = new Rectangle(padding, top, width, titleHeight);
            if (titleHeight > 0) top += titleHeight + gap;
            _textBounds = new Rectangle(padding, top, width, textHeight);
            if (textHeight > 0) top += textHeight + gap;
            _imageBounds = new Rectangle(padding + (width - imageWidth) / 2, top, imageWidth, imageHeight);
            Size size = new Size(maxWidth, _imageBounds.Bottom + padding);
            int x = Math.Max(work.Left, Math.Min(anchor.Left, work.Right - size.Width));
            int y = anchor.Bottom + gap;
            if (y + size.Height > work.Bottom) y = anchor.Top - gap - size.Height;
            y = Math.Max(work.Top, Math.Min(y, work.Bottom - size.Height));
            Bounds = new Rectangle(new Point(x, y), size);
            Invalidate();
        }

        /// <summary>解除借用图片引用，释放本次测量创建的标题字体。</summary>
        public void ClearContent()
        {
            _image = null;
            _title = null;
            _text = null;
            if (_titleFont != null) { _titleFont.Dispose(); _titleFont = null; }
        }

        /// <summary>使用与测量一致的文字矩形和缩放结果绘制系统提示配色及单线边框。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(SystemColors.Info);
            ControlPaint.DrawBorder(e.Graphics, ClientRectangle, SystemColors.WindowFrame, ButtonBorderStyle.Solid);
            if (_image == null || _titleFont == null) return;
            if (!string.IsNullOrEmpty(_title))
                TextRenderer.DrawText(e.Graphics, _title, _titleFont, _titleBounds, SystemColors.InfoText, TextFlags);
            if (!string.IsNullOrEmpty(_text))
                TextRenderer.DrawText(e.Graphics, _text, Font, _textBounds, SystemColors.InfoText, TextFlags);
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(_image, _imageBounds);
        }

        /// <summary>先解除借用图像，再释放浮层控件。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing) ClearContent();
            base.Dispose(disposing);
        }
    }
}
