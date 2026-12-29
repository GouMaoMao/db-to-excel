using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>查询与刷新共用的区域标题；拥有粗体字体，在 UI 线程按实际文字与子控件测量。</summary>
    internal sealed class SectionHeader : Panel
    {
        private readonly Label _title;
        private Font _titleFont;
        private bool _measuring;

        /// <summary>在 UI 线程创建保留调用方背景的标题，文字垂直居中；标题拥有子控件及粗体字体。</summary>
        /// <param name="title">区域标题文字。</param>
        /// <param name="backColor">调用方指定的背景色。</param>
        public SectionHeader(string title, Color backColor)
        {
            Dock = DockStyle.Top;
            BackColor = backColor;
            Margin = Padding.Empty;
            _title = new Label { Text = title, Dock = DockStyle.Fill, AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Margin = Padding.Empty };
            Controls.Add(_title);
            UpdateTitleFont();
        }

        /// <summary>组装带强调灰标题和柔和单线外框的工作区区域，查询窗与批量刷新窗共用。</summary>
        /// <param name="title">区域标题文字。</param>
        /// <param name="content">已设置停靠方式的区域内容，由返回的外框拥有。</param>
        /// <returns>调用方负责加入父容器的外框。</returns>
        public static Panel CreateSection(string title, Control content)
        {
            Panel panel = new Panel { Dock = DockStyle.Fill, BackColor = AppPresentation.WorkspaceBackColor };
            panel.Controls.Add(content);
            panel.Controls.Add(new SectionHeader(title, AppPresentation.WorkspaceAccentColor));
            return LightBorder.Wrap(panel);
        }

        /// <summary>供调用方在 UI 线程直接测量或布局的标题标签；由本标题拥有，调用方不得单独释放。</summary>
        public Label TitleLabel
        {
            get { return _title; }
        }

        /// <summary>字体变化后替换并释放自有粗体，不释放调用方字体。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_title != null) UpdateTitleFont();
        }

        /// <summary>按最终字体与右侧输入框等内容高度收敛，不保留固定文字坐标。</summary>
        protected override void OnLayout(LayoutEventArgs e)
        {
            if (!_measuring && _title != null)
            {
                _measuring = true;
                try
                {
                    _title.Padding = new Padding(AppForm.ScaleLogical(this, 8), 0, AppForm.ScaleLogical(this, 8), 0);
                    int height = Math.Max(MinimumSize.Height, Math.Max(AppForm.ScaleLogical(this, 30), _title.Font.Height + AppForm.ScaleLogical(this, 12)));
                    foreach (Control child in Controls)
                        if (child != _title)
                        {
                            int needed = child.MinimumSize.Height;
                            if (child is Panel)
                                foreach (Control nested in child.Controls)
                                    needed = Math.Max(needed, nested.GetPreferredSize(Size.Empty).Height + child.Padding.Vertical);
                            else needed = Math.Max(needed, child.GetPreferredSize(Size.Empty).Height);
                            height = Math.Max(height, needed + child.Margin.Vertical);
                        }
                    if (Height != height) Height = height;
                }
                finally { _measuring = false; }
            }
            base.OnLayout(e);
        }

        /// <summary>向页签测量返回实际标题高度，避免普通 Panel 的默认首选值。</summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            return new Size(0, Math.Max(AppForm.ScaleLogical(this, 30), _title.Font.Height + AppForm.ScaleLogical(this, 12)));
        }

        /// <summary>更新由标题持有的字体，旧字体在替换后释放。</summary>
        private void UpdateTitleFont()
        {
            Font old = _titleFont;
            _titleFont = AppPresentation.DeriveFont(Font, FontStyle.Bold);
            _title.Font = _titleFont;
            if (old != null) old.Dispose();
            PerformLayout();
        }

        /// <summary>子控件释放后释放标题自有字体。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && _titleFont != null) { _titleFont.Dispose(); _titleFont = null; }
        }
    }
}
