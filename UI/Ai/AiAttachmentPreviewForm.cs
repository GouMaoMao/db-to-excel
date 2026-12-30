using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Ai
{
    /// <summary>AI 输入区引用芯片与对话气泡缩略图共用的轻量只读预览弹窗。</summary>
    /// <remarks>不保存窗口尺寸，按 Esc 可快速关闭；由本窗体负责释放解码后的位图与创建的代码字体。</remarks>
    internal sealed class AiAttachmentPreviewForm : AppForm
    {
        private readonly Bitmap _ownedImage;
        private readonly Font _ownedCodeFont;

        private AiAttachmentPreviewForm(string title, int width, int height, Bitmap image, string text)
        {
            KeyPreview = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            InitializeWindow(title, width, height, new Size(420, 320), FormStartPosition.CenterParent);
            KeyDown += (sender, e) =>
            {
                if (e.KeyCode == Keys.Escape)
                    Close();
            };

            if (image != null)
            {
                _ownedImage = image;
                Controls.Add(new PictureBox
                {
                    Dock = DockStyle.Fill,
                    Image = image,
                    SizeMode = PictureBoxSizeMode.Zoom,
                    BackColor = AppPresentation.WorkspaceBackColor,
                    Padding = new Padding(8)
                });
                return;
            }

            _ownedCodeFont = AppPresentation.CreateCodeFont();
            Controls.Add(new TextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                BackColor = SystemColors.Window,
                ForeColor = SystemColors.WindowText,
                Font = _ownedCodeFont,
                Text = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n")
            });
        }

        /// <summary>模态预览图片附件或历史对话图片；本地缓存缺失时提示说明。</summary>
        /// <param name="owner">所有者窗口。</param>
        /// <param name="image">图片元数据（可带内存 Base64）。</param>
        /// <param name="imagesDirectory">本地图片缓存目录。</param>
        public static void ShowImage(IWin32Window owner, AiImageAttachment image, string imagesDirectory)
        {
            if (image == null) return;
            byte[] bytes = AiImageHelper.TryLoadImageBytes(image, imagesDirectory);
            if (bytes == null || bytes.Length == 0)
            {
                MessageDialog.Info(owner, "图片缓存文件已不存在：" + (image.FileName ?? "图片"), "图片预览");
                return;
            }

            Bitmap bitmap;
            using (MemoryStream stream = new MemoryStream(bytes))
            using (Image loaded = Image.FromStream(stream))
            {
                bitmap = new Bitmap(loaded);
            }

            Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
            int maxWidth = Math.Max(420, (int)(work.Width * 0.75));
            int maxHeight = Math.Max(320, (int)(work.Height * 0.75));
            double scale = Math.Min(1.0, Math.Min((double)(maxWidth - 32) / Math.Max(1, bitmap.Width), (double)(maxHeight - 56) / Math.Max(1, bitmap.Height)));
            int width = Math.Max(420, Math.Min(maxWidth, (int)Math.Round(bitmap.Width * scale) + 32));
            int height = Math.Max(320, Math.Min(maxHeight, (int)Math.Round(bitmap.Height * scale) + 56));

            using (AiAttachmentPreviewForm form = new AiAttachmentPreviewForm(image.SummaryText(), width, height, bitmap, null))
            {
                form.ShowDialog(owner);
            }
        }

        /// <summary>模态预览文本类引用内容（文件、结果预览、已保存查询或当前页 SQL）。</summary>
        /// <param name="owner">所有者窗口。</param>
        /// <param name="title">引用标题。</param>
        /// <param name="content">要展示的纯文本内容。</param>
        public static void ShowText(IWin32Window owner, string title, string content)
        {
            string body = content ?? string.Empty;
            string caption = (string.IsNullOrWhiteSpace(title) ? "引用预览" : title)
                + "（" + body.Length.ToString("#,0", CultureInfo.InvariantCulture) + " 字符）";
            Rectangle work = Screen.FromPoint(Cursor.Position).WorkingArea;
            int width = Math.Min(720, Math.Max(420, work.Width - 80));
            int height = Math.Min(520, Math.Max(320, work.Height - 80));

            using (AiAttachmentPreviewForm form = new AiAttachmentPreviewForm(caption, width, height, null, body))
            {
                form.ShowDialog(owner);
            }
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ownedImage?.Dispose();
                _ownedCodeFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
