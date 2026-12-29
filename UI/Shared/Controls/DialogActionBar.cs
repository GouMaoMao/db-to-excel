using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>贴底全宽弹窗底栏中的单个平面大按钮；保留原生 Button 的键盘、焦点、Accept/Cancel 和无障碍语义。</summary>
    internal sealed class DialogActionButton : FlatButtonBase
    {
        /// <summary>创建底栏动作按钮。</summary>
        /// <param name="text">按钮显示文字。</param>
        /// <param name="result">点击后返回的对话框结果。</param>
        /// <param name="isPrimary">是否为主操作高亮按钮。</param>
        public DialogActionButton(string text, DialogResult result, bool isPrimary) : base(text, isPrimary)
        {
            DialogResult = result;
        }

        /// <summary>双缓冲绘制底色、居中 GDI 文字与 2 像素内缩键盘焦点框。</summary>
        protected override void OnPaint(PaintEventArgs pevent)
        {
            Graphics graphics = pevent.Graphics;
            Color backColor = ResolveBackColor();
            Color foreColor = IsPrimary
                ? AppPresentation.PrimaryForeColor
                : AppPresentation.SecondaryButtonForeColor;

            using (SolidBrush brush = new SolidBrush(backColor))
            {
                graphics.FillRectangle(brush, ClientRectangle);
            }

            Rectangle textBounds = ClientRectangle;
            int horizontalPadding = AppForm.ScaleLogical(this, 8);
            if (textBounds.Width > horizontalPadding * 2)
                textBounds.Inflate(-horizontalPadding, 0);

            TextRenderer.DrawText(
                graphics,
                Text,
                Font,
                textBounds,
                Enabled ? foreColor : SystemColors.GrayText,
                TextFormatFlags.HorizontalCenter
                | TextFormatFlags.VerticalCenter
                | TextFormatFlags.EndEllipsis
                | TextFormatFlags.NoPrefix
                | TextFormatFlags.SingleLine);

            if (ShowFocusCues && Focused && Width > 8 && Height > 8)
            {
                Color focusColor = IsPrimary
                    ? foreColor
                    : AppPresentation.InputFocusBorderColor;
                Rectangle focusRect = Rectangle.Inflate(ClientRectangle, -3, -3);
                using (Pen pen = new Pen(focusColor, 2F))
                {
                    pen.Alignment = PenAlignment.Inset;
                    graphics.DrawRectangle(pen, focusRect);
                }
            }
        }

        private Color ResolveBackColor()
        {
            if (!Enabled)
                return SystemInformation.HighContrast
                    ? SystemColors.ButtonFace
                    : AppPresentation.MessageSecondaryBackColor;

            if (IsPrimary)
            {
                if (Pressed) return AppPresentation.PrimaryPressedBackColor;
                if (Hovered) return AppPresentation.PrimaryHoverBackColor;
                return AppPresentation.PrimaryBackColor;
            }

            if (Pressed) return AppPresentation.MessageSecondaryPressedBackColor;
            if (Hovered) return AppPresentation.MessageSecondaryHoverBackColor;
            return AppPresentation.MessageSecondaryBackColor;
        }
    }

    /// <summary>共享的贴底全宽等分弹窗底栏，按整数像素精确平分按钮宽度并在按钮间保留 1 像素分隔。</summary>
    /// <remarks>
    /// 供 <see cref="MessageDialog"/>、<see cref="TextPromptDialog"/> 及保存/批量参数等模态对话框复用。
    /// 本控件拥有并负责在 <see cref="Dispose(bool)"/> 中释放共享的按钮字体。
    /// 必须在宿主 UI 线程创建和使用。
    /// </remarks>
    internal sealed class DialogActionBar : Panel
    {
        private readonly DialogActionButton[] _buttons;
        private Font _actionFont;

        /// <summary>创建全宽等分底栏并将传入按钮按从左到右顺序排布。</summary>
        /// <param name="buttons">要放入底栏的按钮列表，至少包含一项。</param>
        /// <exception cref="ArgumentNullException"><paramref name="buttons"/> 为 null。</exception>
        public DialogActionBar(params DialogActionButton[] buttons)
        {
            if (buttons == null) throw new ArgumentNullException(nameof(buttons));

            _buttons = buttons;
            _actionFont = AppPresentation.CreateUiFont(AppPresentation.MessageActionFontSize);

            Dock = DockStyle.Fill;
            Padding = Padding.Empty;
            Margin = Padding.Empty;
            BackColor = AppPresentation.MessageActionDividerColor;

            foreach (DialogActionButton button in _buttons)
            {
                button.Font = _actionFont;
                button.Dock = DockStyle.None;
                button.Margin = Padding.Empty;
                Controls.Add(button);
            }

            Layout += (sender, args) => LayoutButtons();
            SizeChanged += (sender, args) => LayoutButtons();
            LayoutButtons();
        }

        /// <summary>按宿主 DPI 测量底栏高度，确保不小于 44 逻辑像素且完整容纳最终字体。</summary>
        /// <param name="host">用于获取当前 DPI 的宿主控件。</param>
        /// <returns>底栏应占用的像素高度。</returns>
        public int MeasureBarHeight(Control host)
        {
            int textHeight = _actionFont == null
                ? 0
                : TextRenderer.MeasureText(
                    "确定",
                    _actionFont,
                    new Size(int.MaxValue, int.MaxValue),
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Height;
            return Math.Max(
                AppForm.ScaleLogical(host, AppPresentation.MessageActionBarHeight),
                textHeight + AppForm.ScaleLogical(host, 18));
        }

        /// <summary>构建「内容区 + 1 像素浅灰分隔线 + 贴底全宽底栏」三行无外边距外层骨架。</summary>
        /// <param name="content">顶部内容容器。</param>
        /// <param name="actionBar">贴底全宽按钮栏。</param>
        /// <returns>可直接作为窗体唯一子控件添加的根表格。</returns>
        public static TableLayoutPanel CreateShell(Control content, DialogActionBar actionBar)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            if (actionBar == null) throw new ArgumentNullException(nameof(actionBar));

            Panel divider = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = Padding.Empty,
                Padding = Padding.Empty,
                BackColor = AppPresentation.SoftBorderColor
            };

            TableLayoutPanel shell = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = Padding.Empty,
                Margin = Padding.Empty,
                ColumnCount = 1,
                RowCount = 3
            };
            shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, AppPresentation.MessageActionBarHeight));
            shell.Controls.Add(content, 0, 0);
            shell.Controls.Add(divider, 0, 1);
            shell.Controls.Add(actionBar, 0, 2);
            return shell;
        }

        /// <summary>按当前 DPI 更新外层骨架的底栏行高，并返回最新高度。</summary>
        /// <param name="shell">由 <see cref="CreateShell"/> 创建的外层表格。</param>
        /// <param name="actionBar">对应的底栏控件。</param>
        /// <param name="host">用于获取当前 DPI 的宿主控件。</param>
        /// <returns>最新底栏像素高度。</returns>
        public static int UpdateBarHeight(TableLayoutPanel shell, DialogActionBar actionBar, Control host)
        {
            int actionHeight = actionBar.MeasureBarHeight(host);
            if (shell.RowStyles[2].Height != actionHeight)
                shell.RowStyles[2].Height = actionHeight;
            return actionHeight;
        }

        /// <summary>先销毁子按钮，再释放本控件持有的共享按钮字体。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && _actionFont != null)
            {
                _actionFont.Dispose();
                _actionFont = null;
            }
        }

        /// <summary>按整数像素精确平分各按钮宽度，避免表格百分比列舍入造成多按钮宽窄不一。</summary>
        private void LayoutButtons()
        {
            if (_buttons == null || _buttons.Length == 0 || IsDisposed || Disposing) return;
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width <= 0 || height <= 0) return;

            int count = _buttons.Length;
            int dividerCount = count - 1;
            int totalButtonsWidth = Math.Max(count, width - dividerCount);
            int baseWidth = totalButtonsWidth / count;
            int remainder = totalButtonsWidth % count;
            int x = 0;
            for (int index = 0; index < count; index++)
            {
                int buttonWidth = baseWidth + (index < remainder ? 1 : 0);
                Rectangle bounds = new Rectangle(x, 0, buttonWidth, height);
                DialogActionButton button = _buttons[index];
                if (button.Bounds != bounds) button.Bounds = bounds;
                x += buttonWidth + 1;
            }
        }
    }
}
