using System.Drawing;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>把 GDI+ 位图转换为 Office 功能区与命令栏使用的 OLE 图片。</summary>
    /// <remarks>仅借用 <c>AxHost</c> 的静态转换方法，不创建 ActiveX 控件。返回的位图由调用方释放。</remarks>
    internal sealed class OfficePicture : System.Windows.Forms.AxHost
    {
        private OfficePicture() : base(string.Empty) { }

        /// <summary>从位图创建 OLE 图片。调用方可随即释放源图。</summary>
        /// <param name="bitmap">要转换的源图。</param>
        /// <returns>Office 可直接绘制的图片。</returns>
        public static stdole.IPictureDisp FromBitmap(Bitmap bitmap)
        {
            return (stdole.IPictureDisp)GetIPictureDispFromPicture(bitmap);
        }

        /// <summary>把带透明通道的图标合成到白底上，作为命令栏按钮的 <c>Picture</c>。</summary>
        /// <param name="source">源图标。</param>
        /// <returns>调用方负责释放的不透明位图。</returns>
        public static Bitmap FlattenOnWhite(Bitmap source)
        {
            Bitmap result = new Bitmap(source.Width, source.Height);
            using (Graphics graphics = Graphics.FromImage(result))
            {
                graphics.Clear(Color.White);
                graphics.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height));
            }
            return result;
        }

        /// <summary>生成命令栏按钮的透明遮罩：白色处透明，黑色处显示图标。</summary>
        /// <param name="source">带透明通道的源图标。</param>
        /// <returns>调用方负责释放的黑白位图。</returns>
        public static Bitmap CreateMask(Bitmap source)
        {
            Bitmap mask = new Bitmap(source.Width, source.Height);
            for (int y = 0; y < source.Height; y++)
            {
                for (int x = 0; x < source.Width; x++)
                    mask.SetPixel(x, y, source.GetPixel(x, y).A < 128 ? Color.White : Color.Black);
            }
            return mask;
        }
    }
}
