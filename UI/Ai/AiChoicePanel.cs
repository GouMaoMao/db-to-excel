using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>AI 芯片共用的原生级联菜单。仅在 UI 线程使用，拥有菜单项及菜单字体，借用入口按钮。</summary>
    internal sealed class AiChoicePanel : ContextMenuStrip
    {
        private readonly Font _menuFont = AppPresentation.CreateUiFont(AppPresentation.AiChoiceFontSize);
        private readonly List<Control> _tracked = new List<Control>();
        private Button _anchor;
        private bool _keepOpen;

        public AiChoicePanel()
        {
            Font = _menuFont;
            ShowImageMargin = true;
            ShowCheckMargin = false;
            ShowItemToolTips = true;
        }

        /// <summary>按当前设置重建菜单；重复点击入口时只收起，不写入选择。</summary>
        public void Toggle(Button anchor, Action<AiChoicePanel> populate)
        {
            bool same = Visible && _anchor == anchor;
            Close();
            if (same) return;
            while (Items.Count != 0) Items[0].Dispose();
            _anchor = anchor;
            try
            {
                CommandDropDown.Prepare(this, anchor, 16);
                populate(this);
                for (Control c = anchor; c != null; c = c.Parent)
                {
                    _tracked.Add(c);
                    c.LocationChanged += Reposition;
                    c.SizeChanged += Reposition;
                    c.VisibleChanged += Reposition;
                }
                Show(anchor, anchor.PointToClient(MenuLocation()));
                if (Visible && Items.Count > 0) Items[0].Select();
            }
            finally { if (!Visible) DetachAnchor(); }
        }

        private Point MenuLocation()
        {
            Rectangle anchor = _anchor.RectangleToScreen(_anchor.ClientRectangle);
            Rectangle area = Screen.FromControl(_anchor).WorkingArea;
            int above = Math.Max(0, anchor.Top - area.Top), below = Math.Max(0, area.Bottom - anchor.Bottom);
            MaximumSize = new Size(area.Width, Math.Max(1, Math.Max(above, below)));
            Size size = GetPreferredSize(Size.Empty);
            bool up = above >= size.Height || above >= below;
            return new Point(Math.Max(area.Left, Math.Min(anchor.Left, area.Right - size.Width)),
                up ? Math.Max(area.Top, anchor.Top - size.Height) : anchor.Bottom);
        }

        private void Reposition(object sender, EventArgs e)
        {
            if (!Visible || _anchor == null) return;
            if (!_anchor.Visible) Close();
            else Location = MenuLocation();
        }

        /// <summary>创建只展开的配置项；子项沿用系统菜单的边界翻转和键盘导航。</summary>
        public ToolStripItemCollection AddGroup(string text)
        {
            var group = AddItem(Items, text);
            group.DropDown.ShowItemToolTips = true;
            return group.DropDownItems;
        }

        /// <summary>添加选定后收起的动作；图像借自对话控件，不由菜单释放。</summary>
        public void AddAction(string text, Action select, bool selected = false, ToolStripItemCollection items = null, Image image = null)
        {
            var item = AddItem(items ?? Items, text);
            item.Checked = selected;
            item.Image = image;
            item.Click += (sender, e) => { Close(true); select(); };
        }

        /// <summary>切换勾选立即回调，允许逐项取消至未选择。</summary>
        public void AddCheck(string text, bool selected, Action<bool> select)
        {
            var item = AddItem(Items, text);
            item.Checked = selected;
            item.CheckOnClick = true;
            item.Tag = true;
            item.Click += (sender, e) => select(item.Checked);
        }

        private ToolStripMenuItem AddItem(ToolStripItemCollection items, string text)
        {
            int limit = AppForm.ScaleLogical(_anchor, 360);
            string label = text;
            if (TextRenderer.MeasureText(text, Font).Width > limit)
            {
                int lo = 0, hi = text.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (TextRenderer.MeasureText(text.Substring(0, mid) + "…", Font).Width <= limit) lo = mid;
                    else hi = mid - 1;
                }
                label = text.Substring(0, lo) + "…";
            }
            var item = new ToolStripMenuItem(label.Replace("&", "&&")) { AccessibleName = text, ToolTipText = text };
            items.Add(item);
            return item;
        }

        /// <summary>只阻止连续多选引起的自动关闭，不影响外部点击及宿主失活。</summary>
        protected override void OnItemClicked(ToolStripItemClickedEventArgs e)
        {
            _keepOpen = Equals(e.ClickedItem.Tag, true);
            try { base.OnItemClicked(e); }
            finally { _keepOpen = false; }
        }

        protected override void OnClosing(ToolStripDropDownClosingEventArgs e)
        {
            if ((_keepOpen && e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) ||
                (e.CloseReason == ToolStripDropDownCloseReason.AppClicked && _anchor != null &&
                _anchor.RectangleToScreen(_anchor.ClientRectangle).Contains(Cursor.Position))) e.Cancel = true;
            base.OnClosing(e);
        }

        public void Close(bool restoreFocus)
        {
            Button anchor = _anchor;
            Close();
            if (restoreFocus && anchor != null && anchor.CanFocus) anchor.Focus();
        }

        protected override void OnClosed(ToolStripDropDownClosedEventArgs e)
        {
            DetachAnchor();
            base.OnClosed(e);
        }

        private void DetachAnchor()
        {
            foreach (Control c in _tracked)
            {
                c.LocationChanged -= Reposition;
                c.SizeChanged -= Reposition;
                c.VisibleChanged -= Reposition;
            }
            _tracked.Clear();
            _anchor = null;
        }

        /// <summary>撤销借用的控件订阅并释放自有资源。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing) DetachAnchor();
            base.Dispose(disposing);
            if (disposing) _menuFont.Dispose();
        }
    }
}
