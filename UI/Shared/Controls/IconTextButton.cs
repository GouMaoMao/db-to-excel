using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>查询窗和批量刷新工具行共用的圆角图文按钮。</summary>
    /// <remarks>外观与交互由 <see cref="ActionButton"/> 负责，本类只按实际 DPI 准备启用与禁用图标，图像交给调用方列表释放。</remarks>
    internal static class IconTextButton
    {
        /// <summary>工具按钮图标边长。</summary>
        public const int IconSize = 20;

        /// <summary>在 UI 线程创建按内容自适应的紧凑图文按钮。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="iconFileName">Resources 目录下的图标文件名。</param>
        /// <param name="ownedImages">调用方持有的图像列表。新图加入其中。</param>
        /// <param name="font">按钮字体。调用方负责释放。</param>
        /// <param name="isPrimary">为 true 时使用主色底，图标改为与文字同色的剪影。</param>
        /// <returns>尚未加入容器的按钮。调用方写悬浮说明并接上点击。</returns>
        /// <remarks>仅在 UI 线程使用。DPI 变化时先替换引用再释放旧图，当前两张图交给调用方随窗体释放。</remarks>
        public static ActionButton Create(string text, string iconFileName, ICollection<Image> ownedImages, Font font, bool isPrimary = false)
        {
            if (ownedImages == null) throw new ArgumentNullException(nameof(ownedImages));
            ActionButton button = new ActionButton(text, isPrimary)
            {
                Font = font,
                Compact = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 2, 6, 2)
            };
            Image icon = null;
            Image disabled = null;
            int currentDpi = 0;
            Action rebuild = () =>
            {
                if (button.IsDisposed || currentDpi == button.DeviceDpi) return;
                currentDpi = button.DeviceDpi;
                int size = AppForm.ScaleLogical(button, IconSize);
                Image previous = icon;
                Image previousDisabled = disabled;
                Image colored = DatabaseTreeImageCatalog.LoadActionIcon(iconFileName, size);
                disabled = GrayOf(colored);
                if (isPrimary)
                {
                    colored.Dispose();
                    colored = DatabaseTreeImageCatalog.LoadSilhouetteIcon(iconFileName, size, AppPresentation.PrimaryForeColor);
                }

                icon = colored;
                button.Image = button.Enabled ? icon : disabled;
                ownedImages.Add(icon);
                ownedImages.Add(disabled);
                if (previous == null) return;
                ownedImages.Remove(previous);
                ownedImages.Remove(previousDisabled);
                previous.Dispose();
                previousDisabled.Dispose();
            };
            button.EnabledChanged += (sender, args) =>
            {
                if (!button.IsDisposed) button.Image = button.Enabled ? icon : disabled;
            };
            button.HandleCreated += (sender, args) => rebuild();
            button.DpiChangedAfterParent += (sender, args) => rebuild();
            rebuild();
            return button;
        }
        /// <summary>为按钮附加悬停截图帮助，浮层和图片随按钮一起释放。</summary>
        /// <param name="button">要附加帮助的按钮，通常由 <see cref="Create"/> 创建。</param>
        /// <param name="owner">浮层所属窗体。</param>
        /// <param name="title">提示标题。</param>
        /// <param name="text">提示正文。</param>
        /// <param name="resourceName">完整嵌入资源名，例如 DB2Sheet.Resources.Snipaste_sql_sheet_format.png。</param>
        /// <param name="showError">资源或展示失败时接收完整异常，在 UI 线程调用。</param>
        /// <remarks>只在 UI 线程调用。按钮或宿主释放时提示会自动停止，不需要另存引用。</remarks>
        public static void AttachImageTip(
            Button button,
            Form owner,
            string title,
            string text,
            string resourceName,
            Action<Exception> showError)
        {
            if (button == null || owner == null) return;
            new ImageHoverTip(button, owner, title, text, resourceName, showError);
        }

        /// <summary>按按钮底色把图标画成禁用时的灰色。</summary>
        /// <param name="icon">原色图标。不修改、不释放。</param>
        /// <returns>调用方负责释放的灰图。</returns>
        private static Image GrayOf(Image icon)
        {
            Bitmap bitmap = new Bitmap(icon.Width, icon.Height);
            using (Graphics graphics = Graphics.FromImage(bitmap))
                ControlPaint.DrawImageDisabled(graphics, icon, 0, 0, SystemColors.Control);
            return bitmap;
        }
    }
}
