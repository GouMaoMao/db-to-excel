using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>为原生文本框提供舒适内边距和聚焦高亮的外框，内区与编辑器同色。</summary>
    /// <remarks>
    /// 仅在 UI 线程创建；外框拥有编辑器，但不替换其引用、字体或事件，输入、校验和焦点逻辑仍直接使用原文本框。
    /// 须在文本框加入其他容器之前包装。单行时高度随最终字体计算；多行时填满外框，高度由父布局决定。
    /// </remarks>
    internal sealed class InputFrame : Panel
    {
        private readonly TextBox _text;

        /// <summary>接管编辑器的边框和位置，不复制其字体，保持父级字体及 DPI 继承。</summary>
        /// <param name="text">尚未加入布局的文本框。</param>
        public InputFrame(TextBox text)
        {
            _text = text ?? throw new ArgumentNullException(nameof(text));
            AutoSize = !text.Multiline;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Dock = text.Multiline ? DockStyle.Fill : DockStyle.Top;
            Margin = Padding.Empty;
            Cursor = Cursors.IBeam;
            BackColor = text.Enabled ? text.BackColor : SystemColors.Control;
            text.BorderStyle = BorderStyle.None;
            text.Dock = DockStyle.None;
            text.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            text.Margin = Padding.Empty;
            text.GotFocus += OnEditorStateChanged;
            text.LostFocus += OnEditorStateChanged;
            text.EnabledChanged += OnEditorStateChanged;
            text.BackColorChanged += OnEditorBackColorChanged;
            Controls.Add(text);
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        /// <summary>单行首选高度包含完整原生文字区、上下内边距与边线；显式最小宽度予以保留。</summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            int verticalPadding = AppForm.ScaleLogical(this, 5);
            int minHeight = AppForm.ScaleLogical(this, 30);
            int width = MinimumSize.Width > 0 ? MinimumSize.Width : 2;
            return new Size(width, Math.Max(minHeight, _text.PreferredHeight + verticalPadding * 2 + 2));
        }

        /// <summary>单行编辑器垂直居中；多行编辑器填满内区，滚动条贴近右侧边线。</summary>
        protected override void OnLayout(LayoutEventArgs e)
        {
            if (_text != null)
            {
                if (_text.Multiline)
                {
                    int left = 1 + AppForm.ScaleLogical(this, 6);
                    int top = 1 + AppForm.ScaleLogical(this, 4);
                    _text.SetBounds(left, top, Math.Max(0, ClientSize.Width - left - 1), Math.Max(0, ClientSize.Height - top * 2));
                }
                else
                {
                    int left = 1 + AppForm.ScaleLogical(this, 8);
                    _text.SetBounds(left, Math.Max(1, (ClientSize.Height - _text.PreferredHeight) / 2),
                        Math.Max(0, ClientSize.Width - left * 2), _text.PreferredHeight);
                }
            }

            base.OnLayout(e);
        }

        /// <summary>点击内边距区域时将焦点转交内部文本框。</summary>
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_text.Enabled && _text.CanFocus)
                _text.Focus();
        }

        /// <summary>边框按启用和聚焦状态着色；常态柔和灰线，聚焦高亮主色。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width <= 1 || Height <= 1) return;
            using (Pen pen = new Pen(BorderColor(_text)))
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        /// <summary>返回输入控件当前状态对应的边框色，供自带内嵌按钮的输入框共用。</summary>
        /// <param name="editor">实际接收输入的控件。</param>
        internal static Color BorderColor(Control editor)
        {
            if (!editor.Enabled) return AppPresentation.SoftBorderColor;
            return editor.Focused ? AppPresentation.InputFocusBorderColor : AppPresentation.InputBorderColor;
        }

        private void OnEditorStateChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing) return;
            Cursor = _text.Enabled ? Cursors.IBeam : Cursors.Default;
            BackColor = _text.Enabled ? _text.BackColor : SystemColors.Control;
            Invalidate();
        }

        private void OnEditorBackColorChanged(object sender, EventArgs e)
        {
            if (!IsDisposed && !Disposing)
                BackColor = _text.Enabled ? _text.BackColor : SystemColors.Control;
        }

        /// <summary>先退订内部编辑器事件再释放。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing && _text != null)
            {
                _text.GotFocus -= OnEditorStateChanged;
                _text.LostFocus -= OnEditorStateChanged;
                _text.EnabledChanged -= OnEditorStateChanged;
                _text.BackColorChanged -= OnEditorBackColorChanged;
            }

            base.Dispose(disposing);
        }
    }
}
