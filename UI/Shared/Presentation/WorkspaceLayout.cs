using System;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>收敛查询与刷新分栏的有效最小值及分割条位置，始终按当前可用空间分配，不写设置。</summary>
    internal static class WorkspaceLayout
    {
        /// <summary>先清除旧约束，再按可用空间同比收敛逻辑最小值；仅在 UI 线程调用。</summary>
        /// <param name="split">要调整的分割容器；为空或已释放时不操作。</param>
        /// <param name="first">左侧或上方面板的逻辑最小尺寸。</param>
        /// <param name="second">右侧或下方面板的逻辑最小尺寸。</param>
        public static void ApplyMinimums(SplitContainer split, int first, int second)
        {
            if (split == null || split.IsDisposed) return;
            first = AppForm.ScaleLogical(split, first);
            second = AppForm.ScaleLogical(split, second);
            int total = split.Orientation == Orientation.Vertical ? split.ClientSize.Width : split.ClientSize.Height;
            int available = Math.Max(0, total - split.SplitterWidth);
            if (available < first + second)
            {
                first = (int)((long)available * first / Math.Max(1, first + second));
                second = available - first;
            }
            if (split.Panel1MinSize == first && split.Panel2MinSize == second) return;
            split.Panel1MinSize = 0;
            split.Panel2MinSize = 0;
            split.Panel1MinSize = first;
            split.Panel2MinSize = second;
        }

        /// <summary>在 UI 线程按横竖方向及面板最小尺寸夹取分割条位置，不修改约束或保存设置。</summary>
        /// <param name="split">要调整的分割容器；为空或已释放时不操作。</param>
        /// <param name="preferred">期望的左侧宽度或上方高度，单位为实际像素。</param>
        /// <remarks>尚无有效尺寸或约束间无合法位置时不操作；设置时发生的异常交由调用方处理。</remarks>
        public static void SetDistanceClamped(SplitContainer split, int preferred)
        {
            if (split == null || split.IsDisposed) return;

            int total = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
            if (total <= 0) return;

            int minimum = split.Panel1MinSize;
            int maximum = total - split.Panel2MinSize - split.SplitterWidth;
            if (maximum < minimum) return;

            int distance = Math.Max(minimum, Math.Min(maximum, preferred));
            if (split.SplitterDistance != distance) split.SplitterDistance = distance;
        }
    }
}
