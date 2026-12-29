using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using DB2Sheet.Contracts;
using DB2Sheet.UI.Shared.Presentation;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet.Excel
{
    /// <summary>为写入后的 Excel 工作表生成并应用斜向平铺背景水印。</summary>
    /// <remarks>
    /// 通过 <see cref="ExcelInterop._Worksheet.SetBackgroundPicture(string)"/> 设置白色实底 PNG 平铺图，
    /// 使水印在普通视图可见且不遮挡单元格选中与编辑；该方式不参与打印和导出 PDF。
    /// </remarks>
    internal static class WorksheetWatermarkHelper
    {
        private const int TileWidth = 360;
        private const int TileHeight = 220;
        private const float TiltAngleDegrees = -30f;
        private const float FontSizePoints = 9.5f;
        private static readonly Color WatermarkTextColor = Color.FromArgb(220, 220, 220);

        /// <summary>格式化两行工作表水印文本：第一行为应用名，第二行为用户与写入时间。</summary>
        /// <param name="osUserName">当前操作系统用户名。</param>
        /// <param name="hostUserName">Excel/WPS 宿主用户名，可为空。</param>
        /// <param name="timestamp">写入完成的本地时间。</param>
        /// <returns>两行水印文本，第一行为 <c>db-to-excel</c>，第二行为用户与 <c>yyyy-MM-dd HH:mm:ss</c>。</returns>
        public static string FormatWatermarkText(string osUserName, string hostUserName, DateTime timestamp)
        {
            string userPart = CombineUserNames(osUserName, hostUserName);
            string timePart = timestamp.ToString("yyyy-MM-dd HH:mm:ss");
            string secondLine = string.IsNullOrEmpty(userPart)
                ? timePart
                : userPart + "  " + timePart;
            return AppPresentation.DisplayName + "\n" + secondLine;
        }

        private static string CombineUserNames(string osUserName, string hostUserName)
        {
            string os = string.IsNullOrWhiteSpace(osUserName) ? string.Empty : osUserName.Trim();
            string host = string.IsNullOrWhiteSpace(hostUserName) ? string.Empty : hostUserName.Trim();
            if (os.Length == 0) return host;
            if (host.Length == 0 || string.Equals(os, host, StringComparison.OrdinalIgnoreCase)) return os;
            return os + "/" + host;
        }

        private static string ReadHostUserName(ExcelInterop.Worksheet worksheet)
        {
            try
            {
                ExcelInterop.Application app = worksheet.Application;
                return app == null ? string.Empty : app.UserName;
            }
            catch (COMException)
            {
                // 宿主未提供用户名时仅回退使用系统用户名。
                return string.Empty;
            }
            catch (InvalidComObjectException)
            {
                return string.Empty;
            }
        }

        /// <summary>生成白色实底、斜向浅灰文字的水印平铺 PNG 文件。</summary>
        /// <param name="text">要绘制的水印文本。</param>
        /// <param name="outputPath">目标 PNG 文件路径。</param>
        /// <remarks>在内存中创建 GDI+ 位图并立即释放，仅向 <paramref name="outputPath"/> 写入图片文件。</remarks>
        public static void CreateWatermarkPng(string text, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("水印文本不能为空。", nameof(text));
            if (string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("输出路径不能为空。", nameof(outputPath));

            using (Bitmap bitmap = new Bitmap(TileWidth, TileHeight, PixelFormat.Format24bppRgb))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (Font font = AppPresentation.CreateUiFont(FontSizePoints))
            using (Brush brush = new SolidBrush(WatermarkTextColor))
            using (StringFormat format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                graphics.Clear(Color.White);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                graphics.TranslateTransform(TileWidth / 2f, TileHeight / 2f);
                graphics.RotateTransform(TiltAngleDegrees);
                graphics.DrawString(text, font, brush, 0f, 0f, format);
                bitmap.Save(outputPath, ImageFormat.Png);
            }
        }

        /// <summary>为指定工作表设置背景水印，并在应用后清理临时图片文件。</summary>
        /// <param name="worksheet">目标 Excel 工作表 COM 对象，必须在 Excel UI 线程调用。</param>
        /// <param name="timestamp">写入完成的本地时间。</param>
        /// <param name="logger">文件日志记录器；非致命异常时记录警告。</param>
        /// <param name="operationId">关联同一次写入的日志操作标识。</param>
        /// <remarks>
        /// Excel/WPS 在 <c>SetBackgroundPicture</c> 返回时已嵌入图片副本，因此方法结束前会删除临时文件。
        /// 水印属于非主路径视觉增强，工作表受保护或宿主不支持时记录警告并放行，不阻断数据写入。
        /// </remarks>
        public static void ApplyWatermark(
            ExcelInterop.Worksheet worksheet,
            DateTime timestamp,
            ILogger logger,
            string operationId)
        {
            if (worksheet == null) throw new ArgumentNullException(nameof(worksheet));

            string tempPath = Path.Combine(Path.GetTempPath(), "db2sheet_wm_" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                string text = FormatWatermarkText(Environment.UserName, ReadHostUserName(worksheet), timestamp);
                CreateWatermarkPng(text, tempPath);
                worksheet.SetBackgroundPicture(tempPath);
            }
            catch (Exception exception) when (
                exception is COMException ||
                exception is InvalidComObjectException ||
                exception is IOException ||
                exception is UnauthorizedAccessException)
            {
                // 水印为非主路径视觉增强；受保护工作表或宿主环境受限时记录警告而不阻断数据写入。
                logger?.Write(
                    LogSeverity.Warning,
                    "工作表背景水印设置失败，已跳过。",
                    operationId,
                    exception);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // 临时水印文件清理失败不影响已嵌入工作簿的水印与主流程。
                }
                catch (UnauthorizedAccessException)
                {
                    // 临时水印文件清理失败不影响已嵌入工作簿的水印与主流程。
                }
            }
        }
    }
}
