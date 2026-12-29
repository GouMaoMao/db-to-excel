using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>模型和 Skill 设置共用的双栏容器；拖动距离仅存于当前页面实例。</summary>
    internal sealed class AiSettingsSplit : SplitContainer
    {
        /// <summary>按卡片间距建立左右分栏；页面提供各自字体和 DPI 下的宽度约束，在 UI 线程测量。</summary>
        public AiSettingsSplit(UserControl page, FixedPanel fixedPanel,
            Func<int, int> leftMinimum, Func<int> rightMinimum, Func<int, int> initialDistance)
        {
            Dock = DockStyle.Fill;
            Orientation = Orientation.Vertical;
            SplitterWidth = AppPresentation.SettingsCardGap;
            FixedPanel = fixedPanel;
            Panel1MinSize = Panel2MinSize = 0;
            Margin = Padding.Empty;
            BackColor = AppPresentation.WorkspaceBackColor;
            bool ready = false;
            int preferred = -1;
            Action fit = () =>
            {
                if (!ready || page.Disposing || page.IsDisposed) return;
                int width = ClientSize.Width - SplitterWidth;
                if (width <= 0) return;
                int left = leftMinimum(width);
                int right = Math.Min(rightMinimum(), width - left);
                if (preferred < 0) preferred = initialDistance(width);
                Panel1MinSize = Panel2MinSize = 0;
                SplitterDistance = Math.Max(left, Math.Min(preferred, width - right));
                Panel1MinSize = left;
                Panel2MinSize = right;
            };
            SplitterMoving += (sender, args) => preferred = args.SplitX;
            SizeChanged += (sender, args) => fit();
            FontChanged += (sender, args) => fit();
            DpiChangedAfterParent += (sender, args) => fit();
            page.Load += (sender, args) => { ready = true; fit(); };
        }
    }
}
