using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>加载数据库树彩色图标，并为非活动节点生成同尺寸灰度缓存。同一套嵌入图片也可缩放到指定像素供按钮使用。</summary>
    /// <remarks>
    /// 内部按 (文件名, 尺寸, 灰度) 缓存进程级母版位图，避免重复 PNG 解码、缩放和灰度矩阵运算。
    /// 对外仍返回调用方拥有的独立副本或新图像列表，确保调用方随所属控件释放图像时互不干扰。
    /// </remarks>
    internal static class DatabaseTreeImageCatalog
    {
        private const string DatabaseKey = "database";
        private const string TableKey = "table";
        private const string ViewKey = "view";

        private static readonly ConcurrentDictionary<IconCacheKey, Bitmap> MasterCache =
            new ConcurrentDictionary<IconCacheKey, Bitmap>();

        private static readonly IReadOnlyDictionary<string, string> ProviderResources =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["sqlserver"] = "DB_sqlserver.png",
                ["mysql"] = "DB_Mysql.png",
                ["postgresql"] = "DB_PostgreSQL.png",
                ["sqlite"] = "DB_sqlite.png",
                ["duckdb"] = "DB_DuckDB.png",
                ["jdbc"] = "DB_JDBC.png"
            };

        /// <summary>预先解码并缓存高频图标母版，可在后台线程调用，不创建 WinForms 句柄。</summary>
        public static void WarmUp()
        {
            foreach (string fileName in ProviderResources.Values)
            {
                GetMasterBitmap(fileName, 16, false);
                GetMasterBitmap(fileName, 16, true);
            }

            foreach (string name in new[] { "icon_db.png", "icon_table.png", "icon_view.png", "icon_folder.png", "icon_script.png" })
            {
                GetMasterBitmap(name, 16, false);
                GetMasterBitmap(name, 16, true);
            }

            foreach (string name in new[] { "icon_add_query.png", "icon_run.png", "icon_format.png", "icon_to_excel.png", "icon_save.png" })
            {
                GetMasterBitmap(name, 20, false);
            }
        }

        /// <summary>创建包含全部彩色和灰度图标的 16 像素图像列表。</summary>
        /// <returns>由调用方负责释放的图像列表。</returns>
        /// <exception cref="InvalidOperationException">约定的嵌入图片缺失或无法读取。</exception>
        public static ImageList CreateImageList()
        {
            ImageList images = new ImageList
            {
                ColorDepth = ColorDepth.Depth32Bit,
                ImageSize = new Size(16, 16),
                TransparentColor = Color.Transparent
            };
            try
            {
                foreach (KeyValuePair<string, string> provider in ProviderResources)
                    AddPair(images, "provider-" + provider.Key, provider.Value);
                AddPair(images, DatabaseKey, "icon_db.png");
                AddPair(images, TableKey, "icon_table.png");
                AddPair(images, ViewKey, "icon_view.png");
                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        /// <summary>获取数据库类型连接节点的图像键。没有专用图标的类型使用数据库图标。</summary>
        public static string Provider(string providerId, bool active)
        {
            string id = (providerId ?? string.Empty).ToLowerInvariant();
            if (!ProviderResources.ContainsKey(id)) return Database(active);
            return Key("provider-" + id, active);
        }

        /// <summary>获取数据库节点的图像键。</summary>
        public static string Database(bool active) => Key(DatabaseKey, active);

        /// <summary>获取表节点的图像键。</summary>
        public static string Table(bool active) => Key(TableKey, active);

        /// <summary>获取视图节点的图像键。</summary>
        public static string View(bool active) => Key(ViewKey, active);

        /// <summary>创建只含一张嵌入图标的图像列表，供页签在标题左侧显示。</summary>
        /// <param name="fileName">Resources 目录下的文件名，例如 icon_script.png。</param>
        /// <returns>调用方负责释放的 16 像素图像列表。释放列表时其中的图像一并释放。</returns>
        /// <exception cref="InvalidOperationException">嵌入图片缺失或无法读取。</exception>
        public static ImageList CreateSingleIconList(string fileName)
        {
            ImageList images = new ImageList
            {
                ColorDepth = ColorDepth.Depth32Bit,
                ImageSize = new Size(16, 16),
                TransparentColor = Color.Transparent
            };
            try
            {
                images.Images.Add(LoadActionIcon(fileName, 16));
                return images;
            }
            catch
            {
                images.Dispose();
                throw;
            }
        }

        /// <summary>读取嵌入图标并缩放到 16 像素，供窗体按钮显示在文字左侧。</summary>
        /// <param name="fileName">Resources 目录下的文件名，例如 icon_execute.png。</param>
        /// <returns>调用方负责释放的 16 像素位图。</returns>
        /// <exception cref="InvalidOperationException">嵌入图片缺失或无法读取。</exception>
        public static Image LoadActionIcon(string fileName)
        {
            return LoadActionIcon(fileName, 16);
        }

        /// <summary>创建带灰色 16 像素图标的菜单项，并把图标交给调用方释放。</summary>
        /// <param name="text">菜单文字。</param>
        /// <param name="iconFileName">Resources 目录下的文件名。</param>
        /// <param name="click">点击时在界面线程执行的动作。可为空，由调用方稍后订阅。</param>
        /// <param name="ownedImages">调用方持有的图像列表。新图加入其中，不与其他菜单项共用同一实例。</param>
        /// <returns>尚未加入菜单的项。调用方负责加入菜单，并在控件释放时释放 <paramref name="ownedImages"/>。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="ownedImages"/> 为空。</exception>
        /// <exception cref="InvalidOperationException">嵌入图片缺失或无法读取。</exception>
        public static ToolStripMenuItem CreateMenuItem(string text, string iconFileName, EventHandler click, ICollection<Image> ownedImages)
        {
            if (ownedImages == null) throw new ArgumentNullException(nameof(ownedImages));
            Image icon = LoadActionIcon(iconFileName, 16, true);
            ownedImages.Add(icon);
            return new ToolStripMenuItem(text, icon, click);
        }

        /// <summary>读取嵌入图标并缩放到指定边长的正方形。</summary>
        /// <param name="fileName">Resources 目录下的文件名，例如 icon_execute.png。</param>
        /// <param name="size">目标边长（像素）。窗体按钮用 16，功能区大按钮用 32。</param>
        /// <returns>调用方负责释放的位图。透明通道保留。</returns>
        /// <exception cref="ArgumentOutOfRangeException">边长小于 1。</exception>
        /// <exception cref="InvalidOperationException">嵌入图片缺失或无法读取。</exception>
        public static Image LoadActionIcon(string fileName, int size)
        {
            return LoadActionIcon(fileName, size, false);
        }

        /// <summary>读取嵌入图标并缩放到指定边长。需要灰色时再套一层灰度。</summary>
        /// <param name="fileName">Resources 目录下的文件名。</param>
        /// <param name="size">目标边长（像素）。</param>
        /// <param name="grayscale">为 true 时返回灰度图。</param>
        /// <returns>调用方负责释放的位图副本。由缓存长期持有时不要释放。</returns>
        public static Image LoadActionIcon(string fileName, int size, bool grayscale)
        {
            if (size < 1)
                throw new ArgumentOutOfRangeException(nameof(size));

            Bitmap master = GetMasterBitmap(fileName, size, grayscale);
            lock (master)
            {
                return (Image)master.Clone();
            }
        }

        /// <summary>按图标透明通道生成单色剪影，供主色按钮在彩底上保持可读。</summary>
        /// <param name="fileName">Resources 目录下的文件名。</param>
        /// <param name="size">目标边长（像素）。</param>
        /// <param name="color">剪影颜色，通常取按钮前景色。</param>
        /// <returns>调用方负责释放的位图。</returns>
        public static Image LoadSilhouetteIcon(string fileName, int size, Color color)
        {
            ColorMatrix matrix = new ColorMatrix(new[]
            {
                new[] { 0F, 0F, 0F, 0F, 0F },
                new[] { 0F, 0F, 0F, 0F, 0F },
                new[] { 0F, 0F, 0F, 0F, 0F },
                new[] { 0F, 0F, 0F, 1F, 0F },
                new[] { color.R / 255F, color.G / 255F, color.B / 255F, 0F, 1F }
            });
            using (Image source = LoadActionIcon(fileName, size))
                return ApplyMatrix(source, matrix);
        }

        private static Bitmap GetMasterBitmap(string fileName, int size, bool grayscale)
        {
            IconCacheKey key = new IconCacheKey(fileName ?? string.Empty, size, grayscale);
            return MasterCache.GetOrAdd(key, cacheKey =>
            {
                if (!cacheKey.Grayscale)
                {
                    using (Image source = Load(cacheKey.FileName, cacheKey.Size))
                    {
                        return source.Width == cacheKey.Size && source.Height == cacheKey.Size
                            ? new Bitmap(source)
                            : Resize(source, cacheKey.Size);
                    }
                }

                Bitmap colorMaster = GetMasterBitmap(cacheKey.FileName, cacheKey.Size, false);
                lock (colorMaster)
                {
                    return ToGray(colorMaster);
                }
            });
        }

        private static string Key(string baseKey, bool active) => baseKey + (active ? "-color" : "-gray");

        private static void AddPair(ImageList images, string key, string fileName)
        {
            images.Images.Add(Key(key, true), LoadActionIcon(fileName, 16, false));
            images.Images.Add(Key(key, false), LoadActionIcon(fileName, 16, true));
        }

        private static Image Load(string fileName, int size)
        {
            string resourceName = "DB2Sheet.Resources." + fileName;
            Assembly assembly = typeof(DatabaseTreeImageCatalog).Assembly;
            using (Stream stream = assembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("找不到嵌入图标资源：Resources/" + fileName);
                if (fileName.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
                {
                    using (Icon icon = new Icon(stream, new Size(size, size)))
                        return icon.ToBitmap();
                }
                using (Image image = Image.FromStream(stream))
                    return (Image)image.Clone();
            }
        }

        private static Bitmap Resize(Image source, int size)
        {
            Bitmap result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(result))
            {
                graphics.Clear(Color.Transparent);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(source, new Rectangle(0, 0, size, size));
            }
            return result;
        }

        private static Bitmap ToGray(Image source)
        {
            ColorMatrix matrix = new ColorMatrix(new[]
            {
                new[] { 0.30F, 0.30F, 0.30F, 0F, 0F },
                new[] { 0.59F, 0.59F, 0.59F, 0F, 0F },
                new[] { 0.11F, 0.11F, 0.11F, 0F, 0F },
                new[] { 0F, 0F, 0F, 1F, 0F },
                new[] { 0F, 0F, 0F, 0F, 1F }
            });
            return ApplyMatrix(source, matrix);
        }

        private static Bitmap ApplyMatrix(Image source, ColorMatrix matrix)
        {
            Bitmap result = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(result))
            using (ImageAttributes attributes = new ImageAttributes())
            {
                attributes.SetColorMatrix(matrix);
                graphics.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
            }
            return result;
        }

        private struct IconCacheKey : IEquatable<IconCacheKey>
        {
            public IconCacheKey(string fileName, int size, bool grayscale)
            {
                FileName = fileName;
                Size = size;
                Grayscale = grayscale;
            }

            public string FileName { get; }
            public int Size { get; }
            public bool Grayscale { get; }

            public bool Equals(IconCacheKey other)
            {
                return Size == other.Size
                    && Grayscale == other.Grayscale
                    && string.Equals(FileName, other.FileName, StringComparison.OrdinalIgnoreCase);
            }

            public override bool Equals(object obj)
            {
                return obj is IconCacheKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(FileName ?? string.Empty);
                    hash = (hash * 397) ^ Size;
                    hash = (hash * 397) ^ (Grayscale ? 1 : 0);
                    return hash;
                }
            }
        }
    }
}
