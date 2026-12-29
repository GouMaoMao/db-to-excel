using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>查询和 AI 共用的下拉入口与菜单布局；仅在 UI 线程使用，控件和图像归调用方。</summary>
    internal static class CommandDropDown
    {
        /// <summary>创建独立可聚焦的箭头入口，外观与相邻主按钮一致。</summary>
        /// <param name="height">初始高度，由调用方随主按钮同步。</param>
        /// <param name="tip">悬浮说明，首行作为无障碍名称。</param>
        /// <param name="isPrimary">为 true 时使用主色，与主操作按钮成对。</param>
        public static ActionButton CreateArrow(int height, string tip, bool isPrimary = false)
        {
            return new ActionButton(string.Empty, isPrimary)
            {
                AutoSize = false,
                Compact = true,
                HasArrow = true,
                Width = 22,
                Height = Math.Max(16, height),
                Margin = new Padding(0, 2, 6, 2),
                AccessibleName = tip.Split('\r', '\n')[0]
            };
        }

        /// <summary>创建文字右侧带向下箭头的下拉按钮。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="font">按钮字体，由调用方持有并释放。</param>
        /// <param name="tip">悬浮说明，首行作为无障碍名称。</param>
        /// <returns>尚未加入容器的按钮。</returns>
        public static ActionButton CreateDropDownButton(string text, Font font, string tip)
        {
            return new ActionButton(text, false)
            {
                Font = font,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Compact = true,
                HasArrow = true,
                Margin = new Padding(0, 2, 0, 2),
                AccessibleName = (tip ?? text ?? string.Empty).Split('\r', '\n')[0]
            };
        }
        /// <summary>按入口 DPI 同步图标尺寸；SQL 指定行高时先恢复自动宽度再测量。</summary>
        public static void Prepare(ContextMenuStrip menu, Button anchor, int logicalIconSize, bool matchHeight = false)
        {
            if (!(menu.Renderer is MenuRenderer)) menu.Renderer = new MenuRenderer();
            int size = AppForm.ScaleLogical(anchor, logicalIconSize);
            menu.ImageScalingSize = new Size(size, size);
            if (!matchHeight) return;
            menu.Font = anchor.Font;
            foreach (ToolStripItem item in menu.Items)
            {
                if (item is ToolStripSeparator) continue;
                item.AutoSize = true;
            }
            menu.PerformLayout();
            foreach (ToolStripItem item in menu.Items)
            {
                if (item is ToolStripSeparator) continue;
                int width = item.Width;
                item.AutoSize = false;
                item.Size = new Size(width, anchor.Height);
            }
        }

        /// <summary>原生菜单固定行高后文字仍使用自动行高的矩形；只重定位文字，图标和勾选由系统居中。</summary>
        private sealed class MenuRenderer : ToolStripProfessionalRenderer
        {
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                Rectangle text = e.TextRectangle;
                text.Y = (e.Item.Height - text.Height) / 2;
                e.TextRectangle = text;
                base.OnRenderItemText(e);
            }
        }
    }
}
