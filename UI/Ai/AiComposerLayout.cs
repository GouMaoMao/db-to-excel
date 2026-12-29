using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace DB2Sheet.UI.Ai
{
    /// <summary>测量 AI 芯片标题，箭头由独立按钮承载；文本测量只在界面线程执行。</summary>
    internal static class AiComposerLayout
    {
        private const TextFormatFlags CaptionFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        /// <summary>测量完整型号。</summary>
        public static int CaptionWidth(string text, Font font) => Measure(text, font);

        /// <summary>按文字元素省略型号名称，不拆开代理对或组合字。</summary>
        public static string FitCaption(string text, Font font, int width)
        {
            if (CaptionWidth(text, font) <= width) return text;
            const string ellipsis = "…";
            if (CaptionWidth(ellipsis, font) > width) return string.Empty;
            int[] starts = StringInfo.ParseCombiningCharacters(text);
            int low = 0;
            int high = starts.Length;
            while (low + 1 < high)
            {
                int mid = low + (high - low) / 2;
                if (CaptionWidth(text.Substring(0, starts[mid]) + ellipsis, font) <= width) low = mid;
                else high = mid;
            }
            return (low == 0 ? string.Empty : text.Substring(0, starts[low])) + ellipsis;
        }

        private static int Measure(string text, Font font) => TextRenderer.MeasureText(text, font, Size.Empty, CaptionFlags).Width;
    }
}
