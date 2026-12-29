using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>扁平自绘按钮的公共交互状态，保留原生 Button 的键盘、焦点、Accept/Cancel 与无障碍语义。</summary>
    /// <remarks>只在宿主 UI 线程使用；派生类只负责绘制与测量，不重复维护悬停和按压状态。</remarks>
    internal abstract class FlatButtonBase : Button
    {
        /// <summary>创建无系统边框的双缓冲按钮。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="isPrimary">是否为主操作。</param>
        protected FlatButtonBase(string text, bool isPrimary)
        {
            IsPrimary = isPrimary;
            Text = text;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            Cursor = Cursors.Hand;
            SetStyle(
                ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);
        }

        /// <summary>是否为主操作高亮按钮。</summary>
        internal bool IsPrimary { get; }

        /// <summary>鼠标是否停在可用按钮上。</summary>
        protected bool Hovered { get; private set; }

        /// <summary>鼠标左键或空格是否正按住按钮。</summary>
        protected bool Pressed { get; private set; }

        /// <summary>鼠标进入时切换到悬停配色。</summary>
        protected override void OnMouseEnter(EventArgs e)
        {
            if (!Enabled) return;
            Hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        /// <summary>鼠标离开时清除悬停与按压状态。</summary>
        protected override void OnMouseLeave(EventArgs e)
        {
            Hovered = false;
            Pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        /// <summary>鼠标左键按下时切换到按压配色。</summary>
        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (!Enabled) return;
            if (mevent.Button == MouseButtons.Left) SetPressed(true);
            base.OnMouseDown(mevent);
        }

        /// <summary>鼠标松开时恢复常态或悬停配色。</summary>
        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            SetPressed(false);
            base.OnMouseUp(mevent);
        }

        /// <summary>捕获丢失时清除按压状态。</summary>
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            SetPressed(false);
            base.OnMouseCaptureChanged(e);
        }

        /// <summary>键盘空格按下时同步按压反馈。</summary>
        protected override void OnKeyDown(KeyEventArgs kevent)
        {
            if (kevent.KeyCode == Keys.Space) SetPressed(true);
            base.OnKeyDown(kevent);
        }

        /// <summary>键盘空格松开时清除按压反馈。</summary>
        protected override void OnKeyUp(KeyEventArgs kevent)
        {
            if (kevent.KeyCode == Keys.Space) SetPressed(false);
            base.OnKeyUp(kevent);
        }

        /// <summary>获取焦点时重绘以显示键盘焦点框。</summary>
        protected override void OnGotFocus(EventArgs e)
        {
            Invalidate();
            base.OnGotFocus(e);
        }

        /// <summary>失去焦点时清除按压状态并重绘。</summary>
        protected override void OnLostFocus(EventArgs e)
        {
            Pressed = false;
            Invalidate();
            base.OnLostFocus(e);
        }

        /// <summary>文字变更时重绘，例如复制按钮切换为「已复制」。</summary>
        protected override void OnTextChanged(EventArgs e)
        {
            Invalidate();
            base.OnTextChanged(e);
        }

        /// <summary>禁用时清除悬停与按压态，并恢复默认指针。</summary>
        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled)
            {
                Hovered = false;
                Pressed = false;
            }

            Cursor = Enabled ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnEnabledChanged(e);
        }

        private void SetPressed(bool pressed)
        {
            if (Pressed == pressed) return;
            Pressed = pressed;
            Invalidate();
        }
    }

    /// <summary>各窗体共用的扁平圆角按钮，可带左侧图标和右侧下拉箭头。</summary>
    /// <remarks>
    /// 图标借用 <see cref="ButtonBase.Image"/>，按图像自身像素绘制，由调用方按 DPI 提供并释放。
    /// 图标、文字和箭头都由本类绘制，不触发 <see cref="Control.Paint"/> 事件，外部不能靠订阅该事件追加内容。
    /// </remarks>
    internal sealed class ActionButton : FlatButtonBase
    {
        private const int CornerRadius = 4;
        private const int IconTextGap = 8;
        private const int ArrowSpace = 16;

        /// <summary>创建默认随内容自适应尺寸的按钮。</summary>
        /// <param name="text">按钮文字；为空时可只显示图标或箭头。</param>
        /// <param name="isPrimary">为 true 时使用主色底白字，否则为浅底柔和边框。</param>
        public ActionButton(string text, bool isPrimary) : base(text, isPrimary)
        {
            AutoSize = true;
        }

        /// <summary>用于工具栏和行内的紧凑尺寸：不强制最小宽度，高度下限略低。</summary>
        public bool Compact { get; set; }

        /// <summary>是否绘制向下箭头；有文字时位于右侧，无文字时居中。</summary>
        public bool HasArrow { get; set; }

        /// <summary>按最终文字、图标、箭头与 DPI 留白测量，防止内容裁切。</summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            Size text = MeasureCaption();
            int width = text.Width;
            int height = text.Height;
            if (Image != null)
            {
                width += Image.Width + (text.Width > 0 ? AppForm.ScaleLogical(this, IconTextGap) : 0);
                height = Math.Max(height, Image.Height);
            }

            if (HasArrow) width += AppForm.ScaleLogical(this, ArrowSpace);
            int paddingX = AppForm.ScaleLogical(this, Compact ? 10 : 16);
            int paddingY = AppForm.ScaleLogical(this, Compact ? 5 : 6);
            int minWidth = Compact ? 0 : AppForm.ScaleLogical(this, AppPresentation.ActionButtonWidth);
            int minHeight = AppForm.ScaleLogical(this,
                Compact ? AppPresentation.CompactButtonHeight : AppPresentation.ActionButtonHeight);
            return new Size(
                Math.Max(Math.Max(MinimumSize.Width, minWidth), width + paddingX * 2),
                Math.Max(Math.Max(MinimumSize.Height, minHeight), height + paddingY * 2));
        }

        /// <summary>绘制圆角底、图标、文字、箭头和键盘焦点框；高对比度使用系统色。</summary>
        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics graphics = pevent.Graphics;
            graphics.Clear(Parent != null ? Parent.BackColor : AppPresentation.WorkspaceBackColor);
            if (Width <= 1 || Height <= 1) return;

            Color foreColor = ResolveForeColor();
            PaintSurface(graphics);
            PaintContent(graphics, foreColor);
            if (!ShowFocusCues || !Focused || Width <= 8 || Height <= 8) return;
            using (Pen pen = new Pen(IsPrimary ? foreColor : AppPresentation.InputFocusBorderColor, 1F))
            {
                pen.DashStyle = DashStyle.Dot;
                graphics.DrawRectangle(pen, Rectangle.Inflate(ClientRectangle, -3, -3));
            }
        }

        private void PaintSurface(Graphics graphics)
        {
            SmoothingMode previous = graphics.SmoothingMode;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using (GraphicsPath path = RoundedShape.Create(
                    new Rectangle(0, 0, Width - 1, Height - 1), AppForm.ScaleLogical(this, CornerRadius)))
                using (SolidBrush brush = new SolidBrush(ResolveBackColor()))
                {
                    graphics.FillPath(brush, path);
                    Color border = ResolveBorderColor();
                    if (border.IsEmpty) return;
                    using (Pen pen = new Pen(border))
                        graphics.DrawPath(pen, path);
                }
            }
            finally
            {
                graphics.SmoothingMode = previous;
            }
        }

        /// <summary>把图标和文字作为一组居中，箭头固定占用右侧空间。</summary>
        private void PaintContent(Graphics graphics, Color foreColor)
        {
            Rectangle area = ClientRectangle;
            bool hasText = !string.IsNullOrEmpty(Text);
            if (HasArrow)
            {
                if (!hasText && Image == null)
                {
                    PaintArrow(graphics, foreColor, Width / 2, Height / 2);
                    return;
                }

                int arrow = AppForm.ScaleLogical(this, ArrowSpace);
                PaintArrow(graphics, foreColor, Width - AppForm.ScaleLogical(this, 14), Height / 2);
                area.Width = Math.Max(0, area.Width - arrow);
            }

            int inset = AppForm.ScaleLogical(this, 6);
            if (area.Width > inset * 2) area.Inflate(-inset, 0);
            if (Image != null)
            {
                int gap = hasText ? AppForm.ScaleLogical(this, IconTextGap) : 0;
                int used = Math.Min(area.Width, Image.Width + gap + MeasureCaption().Width);
                int left = area.Left + (area.Width - used) / 2;
                graphics.DrawImage(Image, new Rectangle(left, (Height - Image.Height) / 2, Image.Width, Image.Height));
                area = Rectangle.FromLTRB(left + Image.Width + gap, area.Top, Math.Max(left + Image.Width + gap, left + used), area.Bottom);
            }

            if (!hasText) return;
            TextRenderer.DrawText(graphics, Text, Font, area, foreColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        private void PaintArrow(Graphics graphics, Color color, int x, int y)
        {
            int dx = AppForm.ScaleLogical(this, 4);
            int dy = AppForm.ScaleLogical(this, 2);
            SmoothingMode previous = graphics.SmoothingMode;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using (Pen pen = new Pen(color, 1.25F * DeviceDpi / 96F))
                {
                    pen.StartCap = pen.EndCap = LineCap.Round;
                    graphics.DrawLines(pen, new[] { new Point(x - dx, y - dy), new Point(x, y + dy), new Point(x + dx, y - dy) });
                }
            }
            finally
            {
                graphics.SmoothingMode = previous;
            }
        }

        private Size MeasureCaption()
        {
            Size size = TextRenderer.MeasureText(string.IsNullOrEmpty(Text) ? " " : Text, Font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            return string.IsNullOrEmpty(Text) ? new Size(0, size.Height) : size;
        }

        private Color ResolveBackColor()
        {
            if (!Enabled)
                return SystemInformation.HighContrast ? SystemColors.ButtonFace : AppPresentation.MessageSecondaryBackColor;
            if (IsPrimary)
            {
                if (Pressed) return AppPresentation.PrimaryPressedBackColor;
                return Hovered ? AppPresentation.PrimaryHoverBackColor : AppPresentation.PrimaryBackColor;
            }

            if (Pressed) return AppPresentation.SecondaryButtonPressedBackColor;
            return Hovered ? AppPresentation.SecondaryButtonHoverBackColor : AppPresentation.SecondaryButtonBackColor;
        }

        private Color ResolveBorderColor()
        {
            if (!Enabled) return AppPresentation.SoftBorderColor;
            if (IsPrimary) return SystemInformation.HighContrast ? SystemColors.WindowFrame : Color.Empty;
            return AppPresentation.InputBorderColor;
        }

        private Color ResolveForeColor()
        {
            if (!Enabled) return SystemColors.GrayText;
            return IsPrimary ? AppPresentation.PrimaryForeColor : AppPresentation.SecondaryButtonForeColor;
        }
    }
}
