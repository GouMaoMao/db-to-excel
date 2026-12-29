using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>显式对齐图标和文字的圆角胶囊设置导航按钮，保留按钮键盘和辅助功能行为。</summary>
    /// <remarks>图像与选中粗体字体均由设置宿主持有，按钮借用，不在自身释放时销毁。</remarks>
    internal sealed class SettingsNavigationButton : Button
    {
        private bool _hover;
        /// <summary>是否为当前设置页，离开鼠标后仍保持选中态。</summary>
        public bool Selected { get; set; }

        /// <summary>宿主测量后共享的最终像素指标，不在绘制期间再次乘 DPI。</summary>
        internal int IconSize { get; set; } = AppPresentation.SettingsNavigationIconSize;
        /// <summary>图标左缘的最终像素位置。</summary>
        internal int IconLeft { get; set; } = AppPresentation.SettingsNavigationIconLeft;
        /// <summary>文字左缘的最终像素位置。</summary>
        internal int TextLeft { get; set; } = AppPresentation.SettingsNavigationTextLeft;
        /// <summary>文字右侧保留空间的最终像素值。</summary>
        internal int TextRight { get; set; } = AppPresentation.SettingsNavigationTextRightPadding;
        /// <summary>当前页左侧竖标的最终像素宽度，由宿主按 DPI 提供。</summary>
        internal int IndicatorWidth { get; set; } = AppPresentation.SettingsNavigationIndicatorWidth;
        /// <summary>胶囊背景左右内缩的最终像素值，由宿主按 DPI 提供。</summary>
        internal int PillInsetX { get; set; } = AppPresentation.SettingsNavigationPillInsetX;
        /// <summary>胶囊背景圆角半径的最终像素值，由宿主按 DPI 提供。</summary>
        internal int PillRadius { get; set; } = AppPresentation.SettingsNavigationPillRadius;
        /// <summary>当前选中项使用的粗体字体，由宿主拥有并释放，本按钮仅借用。</summary>
        internal Font SelectedFont { get; set; }

        /// <summary>创建无边框平面导航，启用双缓冲与手形指针。</summary>
        public SettingsNavigationButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            Margin = new Padding(0);
            Dock = DockStyle.Fill;
            SetStyle(
                ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);
        }

        /// <summary>悬停只改变反馈，不改变导航选中项。</summary>
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        /// <summary>移出后恢复当前项背景。</summary>
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        /// <summary>绘制圆角胶囊背景、居中短竖标、高质量图标与文字；高对比度优先可读性。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.Clear(AppPresentation.WorkspaceBackColor);

            int insetX = Math.Max(0, Math.Min(PillInsetX, Math.Max(0, (Width - 4) / 2)));
            Rectangle pill = new Rectangle(insetX, 0, Math.Max(0, Width - insetX * 2), Height);
            Color pillBack = Selected
                ? AppPresentation.SettingsNavigationSelectedBackColor
                : (_hover ? AppPresentation.SettingsNavigationHoverBackColor : AppPresentation.WorkspaceBackColor);
            Color foreground = Selected
                ? AppPresentation.SettingsNavigationSelectedForeColor
                : SystemColors.ControlText;

            if ((Selected || _hover) && pill.Width > 0 && pill.Height > 0)
            {
                SmoothingMode previousSmoothing = graphics.SmoothingMode;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                try
                {
                    using (GraphicsPath path = RoundedShape.Create(pill, PillRadius))
                    using (SolidBrush brush = new SolidBrush(pillBack))
                    {
                        graphics.FillPath(brush, path);
                    }
                }
                finally
                {
                    graphics.SmoothingMode = previousSmoothing;
                }
            }

            if (Selected && IndicatorWidth > 0 && Height > 0)
            {
                int indicatorHeight = Math.Max(IndicatorWidth * 2, (int)Math.Round(Height * 0.52));
                indicatorHeight = Math.Min(indicatorHeight, Height);
                int indicatorTop = (Height - indicatorHeight) / 2;
                int indicatorLeft = insetX + (insetX > 0 ? 2 : 0);
                Rectangle indicatorRect = new Rectangle(indicatorLeft, indicatorTop, IndicatorWidth, indicatorHeight);
                SmoothingMode previousSmoothing = graphics.SmoothingMode;
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                try
                {
                    using (GraphicsPath path = RoundedShape.Create(indicatorRect, IndicatorWidth))
                    using (SolidBrush indicator = new SolidBrush(AppPresentation.SettingsNavigationIndicatorColor))
                    {
                        graphics.FillPath(indicator, path);
                    }
                }
                finally
                {
                    graphics.SmoothingMode = previousSmoothing;
                }
            }

            if (Image != null && IconSize > 0)
            {
                InterpolationMode previousInterpolation = graphics.InterpolationMode;
                PixelOffsetMode previousOffset = graphics.PixelOffsetMode;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                try
                {
                    graphics.DrawImage(Image, new Rectangle(IconLeft, (Height - IconSize) / 2, IconSize, IconSize));
                }
                finally
                {
                    graphics.InterpolationMode = previousInterpolation;
                    graphics.PixelOffsetMode = previousOffset;
                }
            }

            Font textFont = Selected && SelectedFont != null ? SelectedFont : Font;
            TextRenderer.DrawText(
                graphics,
                Text,
                textFont,
                new Rectangle(TextLeft, 0, Math.Max(0, Width - TextLeft - TextRight), Height),
                foreground,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine
                    | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (Focused && ShowFocusCues && pill.Width > 6 && pill.Height > 6)
            {
                Rectangle focusRect = Rectangle.Inflate(pill, -3, -3);
                ControlPaint.DrawFocusRectangle(graphics, focusRect, foreground, pillBack);
            }
        }
    }
}
