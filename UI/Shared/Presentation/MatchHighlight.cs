using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>在一段文字里给不区分大小写的包含匹配铺淡黄底。</summary>
    /// <remarks>选中行不调用这里，以免盖住选中色。没有关键字或没有命中时按普通文字画。</remarks>
    internal static class MatchHighlight
    {
        /// <summary>命中片段的底色。字仍用调用方传入的正文色。</summary>
        public static readonly Color BackColor = Color.FromArgb(255, 243, 176);

        /// <summary>判断文字里是否包含关键字。</summary>
        /// <param name="text">被查找的文字。空文字不算命中。</param>
        /// <param name="keyword">关键字。空白时视为不筛选，返回 false。</param>
        /// <returns>包含时为 true。比较不区分大小写。</returns>
        public static bool Contains(string text, string keyword)
        {
            if (string.IsNullOrEmpty(keyword) || string.IsNullOrEmpty(text)) return false;
            return text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>画出文字，并把每一处命中片段铺上淡黄底。</summary>
        /// <param name="graphics">目标画布。</param>
        /// <param name="text">整段文字。</param>
        /// <param name="font">字体。</param>
        /// <param name="bounds">文字区域。超出右缘的部分不再画。</param>
        /// <param name="fore">正文色。</param>
        /// <param name="back">未命中部分的底色，应与所在行背景一致。</param>
        /// <param name="keyword">关键字。为空或没有命中时整段按普通文字画。</param>
        /// <param name="flags">对齐方式。省略号由调用方决定；分段绘制时会去掉省略号，避免每段都带点。</param>
        public static void DrawText(
            Graphics graphics,
            string text,
            Font font,
            Rectangle bounds,
            Color fore,
            Color back,
            string keyword,
            TextFormatFlags flags)
        {
            if (graphics == null || bounds.Width <= 0 || bounds.Height <= 0) return;
            TextFormatFlags plain = flags | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            if (!Contains(text, keyword))
            {
                TextRenderer.DrawText(graphics, text ?? string.Empty, font, bounds, fore, back, plain);
                return;
            }

            TextFormatFlags piece = plain & ~TextFormatFlags.EndEllipsis;
            int x = bounds.X;
            bool rightAligned = (plain & TextFormatFlags.Right) != 0;
            GraphicsState state = null;
            if (rightAligned)
            {
                TextFormatFlags measureFlags = plain
                    & ~(TextFormatFlags.Left | TextFormatFlags.Right | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis);
                int textWidth = TextRenderer.MeasureText(
                    graphics,
                    text,
                    font,
                    new Size(int.MaxValue, bounds.Height),
                    measureFlags).Width;
                x = bounds.Right - textWidth;
                state = graphics.Save();
                graphics.SetClip(bounds, CombineMode.Intersect);
            }

            int index = 0;
            try
            {
                while (index < text.Length && x < bounds.Right)
                {
                    int found = text.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase);
                    if (found < 0) found = text.Length;
                    if (found > index)
                    {
                        x = DrawPiece(graphics, text.Substring(index, found - index), font, bounds, x, fore, back, piece);
                        index = found;
                    }

                    if (index >= text.Length || x >= bounds.Right) break;
                    int length = Math.Min(keyword.Length, text.Length - index);
                    x = DrawPiece(graphics, text.Substring(index, length), font, bounds, x, fore, BackColor, piece);
                    index += length;
                }
            }
            finally
            {
                if (state != null)
                    graphics.Restore(state);
            }
        }

        /// <summary>画一段不换行的文字并返回下一段的横坐标。</summary>
        private static int DrawPiece(
            Graphics graphics,
            string text,
            Font font,
            Rectangle bounds,
            int x,
            Color fore,
            Color back,
            TextFormatFlags flags)
        {
            int width = TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, bounds.Height), flags).Width;
            int room = Math.Max(0, bounds.Right - x);
            Rectangle rect = new Rectangle(x, bounds.Y, Math.Min(width, room), bounds.Height);
            if (rect.Width > 0)
            {
                using (SolidBrush brush = new SolidBrush(back))
                    graphics.FillRectangle(brush, rect);
                TextRenderer.DrawText(graphics, text, font, rect, fore, back, flags);
            }

            return x + width;
        }
    }
}
