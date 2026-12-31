using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>处理 AI 对话图片的读取、等比压缩编码、SHA-256 落盘去重与 data URI 读取。</summary>
    /// <remarks>仅使用系统自带的 System.Drawing，不引入第三方包；释放内部分配的位图与流资源。</remarks>
    public static class AiImageHelper
    {
        /// <summary>单轮对话最多附带的图片数量。</summary>
        public const int MaxImagesPerTurn = 4;

        /// <summary>允许导入的原始图片文件大小上限（20 MB）。</summary>
        public const long MaxInputFileBytes = 20L * 1024 * 1024;

        /// <summary>压缩后图片长边最大像素数。</summary>
        public const int MaxEdgePixels = 1600;

        /// <summary>JPEG 输出质量。</summary>
        public const long JpegQuality = 85L;

        /// <summary>从磁盘文件读取、压缩并缓存图片，返回带 Base64 内容的附件对象。</summary>
        /// <param name="path">原始图片文件路径。</param>
        /// <param name="imagesDirectory">图片缓存目录；为空时仅在内存编码不落盘。</param>
        /// <returns>可用于发送与展示的图片附件。</returns>
        /// <exception cref="FileNotFoundException">文件不存在。</exception>
        /// <exception cref="InvalidOperationException">文件超过大小上限或无法识别为受支持的图片。</exception>
        public static AiImageAttachment FromFile(string path, string imagesDirectory)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("图片路径不能为空。", nameof(path));
            FileInfo info = new FileInfo(path);
            if (!info.Exists)
                throw new FileNotFoundException("图片文件不存在：" + path, path);
            if (info.Length <= 0)
                throw new InvalidOperationException("图片文件为空：" + info.Name);
            if (info.Length > MaxInputFileBytes)
                throw new InvalidOperationException("图片文件过大（上限 20 MB）：" + info.Name);

            byte[] rawBytes = File.ReadAllBytes(path);
            try
            {
                using (MemoryStream stream = new MemoryStream(rawBytes))
                using (Image source = Image.FromStream(stream))
                {
                    return ProcessImage(source, info.Name, imagesDirectory);
                }
            }
            catch (ArgumentException exception)
            {
                throw new InvalidOperationException("无法识别图片文件（支持 PNG/JPG/GIF/BMP）：" + info.Name, exception);
            }
        }

        /// <summary>从内存或剪贴板图像压缩并缓存图片，返回带 Base64 内容的附件对象。</summary>
        /// <param name="source">源图像；本方法不释放调用方传入的图像。</param>
        /// <param name="displayName">展示文件名。</param>
        /// <param name="imagesDirectory">图片缓存目录；为空时仅在内存编码不落盘。</param>
        /// <returns>可用于发送与展示的图片附件。</returns>
        public static AiImageAttachment FromImage(Image source, string displayName, string imagesDirectory)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            return ProcessImage(source, string.IsNullOrWhiteSpace(displayName) ? "截图.png" : displayName, imagesDirectory);
        }

        /// <summary>读取图片附件的原始压缩字节；优先解码内存 Base64，其次读取本地缓存文件。</summary>
        /// <param name="image">图片附件元数据。</param>
        /// <param name="imagesDirectory">图片缓存目录。</param>
        /// <returns>压缩后的图片字节数组；无内存数据且本地缓存已缺失时返回 null。</returns>
        public static byte[] TryLoadImageBytes(AiImageAttachment image, string imagesDirectory)
        {
            if (image == null) return null;
            if (!string.IsNullOrEmpty(image.Base64Data))
                return Convert.FromBase64String(image.Base64Data);
            if (string.IsNullOrWhiteSpace(imagesDirectory) || string.IsNullOrWhiteSpace(image.StoredFile))
                return null;
            string safeName = Path.GetFileName(image.StoredFile);
            if (string.IsNullOrEmpty(safeName)) return null;
            string fullPath = Path.Combine(imagesDirectory, safeName);
            if (!File.Exists(fullPath)) return null;
            return File.ReadAllBytes(fullPath);
        }

        /// <summary>获取可放入受限 WebView2 页面 img src 的 data URI；优先使用内存 Base64，其次读取缓存文件。</summary>
        /// <param name="image">图片附件元数据。</param>
        /// <param name="imagesDirectory">图片缓存目录。</param>
        /// <returns>data URI 字符串；无内存数据且本地缓存已缺失时返回 null。</returns>
        public static string TryLoadDataUri(AiImageAttachment image, string imagesDirectory)
        {
            if (image == null) return null;
            string mime = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
            if (!string.IsNullOrEmpty(image.Base64Data))
                return "data:" + mime + ";base64," + image.Base64Data;
            byte[] bytes = TryLoadImageBytes(image, imagesDirectory);
            return bytes == null ? null : "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }

        private static AiImageAttachment ProcessImage(Image source, string displayName, string imagesDirectory)
        {
            int targetWidth = source.Width;
            int targetHeight = source.Height;
            int maxEdge = Math.Max(targetWidth, targetHeight);
            if (maxEdge > MaxEdgePixels)
            {
                double scale = (double)MaxEdgePixels / maxEdge;
                targetWidth = Math.Max(1, (int)Math.Round(targetWidth * scale));
                targetHeight = Math.Max(1, (int)Math.Round(targetHeight * scale));
            }

            bool keepPng = Image.IsAlphaPixelFormat(source.PixelFormat);
            string mimeType = keepPng ? "image/png" : "image/jpeg";
            string extension = keepPng ? ".png" : ".jpg";
            byte[] encoded;
            using (Bitmap canvas = new Bitmap(targetWidth, targetHeight, keepPng ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    if (!keepPng)
                        g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, targetWidth, targetHeight));
                }

                encoded = keepPng ? EncodePng(canvas) : EncodeJpeg(canvas);
            }

            string sha256 = ComputeSha256Hex(encoded);
            string storedFile = sha256 + extension;
            if (!string.IsNullOrWhiteSpace(imagesDirectory))
            {
                Directory.CreateDirectory(imagesDirectory);
                string filePath = Path.Combine(imagesDirectory, storedFile);
                if (!File.Exists(filePath))
                    File.WriteAllBytes(filePath, encoded);
            }

            return new AiImageAttachment
            {
                FileName = displayName,
                MimeType = mimeType,
                Width = targetWidth,
                Height = targetHeight,
                ByteSize = encoded.Length,
                Sha256 = sha256,
                StoredFile = storedFile,
                Base64Data = Convert.ToBase64String(encoded)
            };
        }

        private static byte[] EncodePng(Bitmap bitmap)
        {
            using (MemoryStream output = new MemoryStream())
            {
                bitmap.Save(output, ImageFormat.Png);
                return output.ToArray();
            }
        }

        private static byte[] EncodeJpeg(Bitmap bitmap)
        {
            ImageCodecInfo encoder = FindEncoder(ImageFormat.Jpeg);
            using (MemoryStream output = new MemoryStream())
            {
                if (encoder == null)
                {
                    bitmap.Save(output, ImageFormat.Jpeg);
                    return output.ToArray();
                }

                using (EncoderParameters parameters = new EncoderParameters(1))
                {
                    parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
                    bitmap.Save(output, encoder, parameters);
                }

                return output.ToArray();
            }
        }

        private static ImageCodecInfo FindEncoder(ImageFormat format)
        {
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == format.Guid)
                    return codec;
            }

            return null;
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder text = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }
    }
}
