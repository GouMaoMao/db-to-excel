using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>按钮、卡片、导航胶囊和关闭标记共用的圆角矩形路径。</summary>
    internal static class RoundedShape
    {
        /// <summary>创建圆角矩形路径；半径超出短边一半时自动收敛，半径为零时为直角。</summary>
        /// <param name="bounds">目标矩形，宽高为零时返回空路径。</param>
        /// <param name="radius">最终像素半径，不在此处换算 DPI。</param>
        /// <returns>由调用方释放的路径。</returns>
        public static GraphicsPath Create(RectangleF bounds, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            if (bounds.Width <= 0 || bounds.Height <= 0) return path;
            float diameter = Math.Min(Math.Max(0F, radius) * 2F, Math.Min(bounds.Width, bounds.Height));
            if (diameter <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }

            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180F, 90F);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270F, 90F);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0F, 90F);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90F, 90F);
            path.CloseFigure();
            return path;
        }
    }
}
