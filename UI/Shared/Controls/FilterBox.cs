using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>单行筛选框。右侧放大镜和 Enter 才开始筛选，输入过程中不筛选。</summary>
    /// <remarks>
    /// 外层只有一条边，颜色与其他输入框一致，聚焦时高亮主色。文本框不再自带边框，放大镜贴在框内右侧，两者按同一行垂直居中，互不遮挡。
    /// 关键字去掉首尾空白。空白关键字表示清除筛选。图像在控件释放时释放。
    /// 必须在界面线程使用。
    /// </remarks>
    internal sealed class FilterBox : UserControl
    {
        private const int ButtonWidth = 24;
        private const int TextGap = 4;

        private readonly Panel _frame;
        private readonly TextBox _text;
        private readonly Button _button;
        private readonly Image _icon;
        private string _placeholder = string.Empty;

        /// <summary>创建筛选框并装入放大镜图标。</summary>
        public FilterBox()
        {
            Height = 26;
            _frame = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = SystemColors.Window
            };
            _text = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = SystemColors.Window
            };
            _icon = DatabaseTreeImageCatalog.LoadActionIcon("icon_search.png", 16);
            _button = new Button
            {
                Image = _icon,
                Text = string.Empty,
                FlatStyle = FlatStyle.Flat,
                TabStop = false,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false,
                BackColor = SystemColors.Window,
                ImageAlign = ContentAlignment.MiddleCenter
            };
            _button.FlatAppearance.BorderSize = 0;
            _button.FlatAppearance.MouseOverBackColor = AppPresentation.SecondaryButtonHoverBackColor;
            _button.FlatAppearance.MouseDownBackColor = AppPresentation.SecondaryButtonPressedBackColor;
            _text.KeyDown += TextKeyDown;
            _text.HandleCreated += (sender, args) => ApplyPlaceholder();
            _button.Click += (sender, args) => RaiseApply();
            _text.GotFocus += (sender, args) => _frame.Invalidate();
            _text.LostFocus += (sender, args) => _frame.Invalidate();
            _frame.Paint += PaintBorder;
            _frame.Resize += (sender, args) =>
            {
                ArrangeInner();
                _frame.Invalidate();
            };
            _frame.Controls.Add(_button);
            _frame.Controls.Add(_text);
            Controls.Add(_frame);
            Height = GetPreferredSize(Size.Empty).Height;
        }

        /// <summary>单行输入的完整原生高度加边线及留白，供各工具行统一测量。</summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            int inset = (int)Math.Ceiling(4 * DeviceDpi / 96D);
            int textHeight = _text == null ? Font.Height : _text.PreferredHeight;
            return new Size(proposedSize.Width > 0 ? proposedSize.Width : Width,
                Math.Max((int)Math.Ceiling(26 * DeviceDpi / 96D), textHeight + inset + 2));
        }

        /// <summary>字体变化后重测原生输入高度并通知父级重新布局。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_text == null) return;
            Height = GetPreferredSize(Size.Empty).Height;
            ArrangeInner();
        }

        /// <summary>父级 DPI 更新后保持输入完整，不重复缩放文字字号。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            Height = GetPreferredSize(Size.Empty).Height;
            ArrangeInner();
        }

        /// <summary>首次句柄取得实际 DPI 后校正设计期首选高度。</summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_text == null) return;
            Height = GetPreferredSize(Size.Empty).Height;
            ArrangeInner();
        }

        /// <summary>用户按 Enter 或点放大镜时触发。读取 <see cref="Keyword"/> 决定筛选或清除。</summary>
        public event EventHandler ApplyRequested;

        /// <summary>当前关键字。已去掉首尾空白。空白表示清除。</summary>
        public string Keyword
        {
            get { return (_text.Text ?? string.Empty).Trim(); }
        }

        /// <summary>清空输入框文字而不触发筛选事件，供常驻窗口隐藏重置使用。</summary>
        public void ClearText()
        {
            if (_text != null && _text.TextLength > 0)
                _text.Clear();
        }

        /// <summary>设置单行输入为空时的原生灰色占位符提示；句柄重建后自动重新应用。</summary>
        /// <param name="text">占位符文字；为空或 null 时不设置。</param>
        public void SetPlaceholder(string text)
        {
            _placeholder = text ?? string.Empty;
            ApplyPlaceholder();
        }

        /// <summary>给文本框和放大镜写同一条悬浮说明。</summary>
        /// <param name="tip">宿主窗体的提示组件。</param>
        /// <param name="text">概述换行详述。</param>
        public void SetTip(ToolTip tip, string text)
        {
            if (tip == null) return;
            tip.SetToolTip(_text, text);
            tip.SetToolTip(_button, text);
        }

        /// <summary>在内部文本框句柄已就绪时将当前占位符写入原生 cue banner。</summary>
        private void ApplyPlaceholder()
        {
            if (_text == null || _text.IsDisposed || !_text.IsHandleCreated || string.IsNullOrEmpty(_placeholder))
                return;
            AppPresentation.SetCueBanner(_text, _placeholder);
        }

        /// <summary>释放放大镜图像。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && _icon != null) _icon.Dispose();
            base.Dispose(disposing);
        }

        /// <summary>绘制单线外框；图标与文本框都让出边线，不会遮住它。</summary>
        private void PaintBorder(object sender, PaintEventArgs e)
        {
            if (_frame.Width <= 1 || _frame.Height <= 1) return;
            using (Pen pen = new Pen(InputFrame.BorderColor(_text)))
                e.Graphics.DrawRectangle(pen, 0, 0, _frame.Width - 1, _frame.Height - 1);
        }

        /// <summary>把放大镜放在框内右侧，文本框停在它左边并垂直居中。</summary>
        private void ArrangeInner()
        {
            int width = _frame.ClientSize.Width;
            int height = _frame.ClientSize.Height;
            if (width <= 0 || height <= 0) return;
            int buttonWidth = Math.Min((int)Math.Ceiling(ButtonWidth * DeviceDpi / 96D), width);
            _button.SetBounds(width - buttonWidth - 1, 1, buttonWidth, Math.Max(0, height - 2));
            int textHeight = Math.Min(_text.PreferredHeight, height);
            int textTop = Math.Max(0, (height - textHeight) / 2);
            int gap = 1 + (int)Math.Ceiling(TextGap * DeviceDpi / 96D);
            int textWidth = Math.Max(0, _button.Left - gap * 2);
            _text.SetBounds(gap, textTop, textWidth, textHeight);
        }

        /// <summary>Enter 触发筛选，不把换行留在文本框里。</summary>
        private void TextKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            e.Handled = true;
            RaiseApply();
        }

        /// <summary>通知宿主按当前关键字筛选。</summary>
        private void RaiseApply()
        {
            ApplyRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
