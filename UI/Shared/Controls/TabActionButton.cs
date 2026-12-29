using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>页签条上的扁平图标按钮，查询窗与 AI 对话栏共用标题强调灰背景。</summary>
    /// <remarks>
    /// 首选高度不依赖停靠后的当前高度，避免页签条共享测量反复累加外距。
    /// 仅在 UI 线程使用；图像由创建者持有和释放，按钮只借用。
    /// </remarks>
    internal sealed class TabActionButton : Button
    {
        /// <summary>创建尚未设置图像、停靠和宽度的按钮。</summary>
        public TabActionButton()
        {
            FlatStyle = FlatStyle.Flat;
            BackColor = AppPresentation.WorkspaceAccentColor;
            Cursor = Cursors.Hand;
            Text = string.Empty;
            UseVisualStyleBackColor = false;
            FlatAppearance.BorderSize = 0;
            FlatAppearance.MouseOverBackColor = AppPresentation.WorkspaceAccentColor;
            FlatAppearance.MouseDownBackColor = AppPresentation.WorkspaceAccentColor;
        }

        /// <summary>只测图标及逻辑留白，实际高度由页签宿主统一分配。</summary>
        public override Size GetPreferredSize(Size proposedSize)
        {
            int padding = AppForm.ScaleLogical(this, 4);
            return new Size(AppForm.ScaleLogical(this, 40), (Image == null ? Font.Height : Image.Height) + padding);
        }
    }
}
