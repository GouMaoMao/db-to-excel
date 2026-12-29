using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Services;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>记住功能窗体的宽高，以及关闭时是否最大化。</summary>
    /// <remarks>在创建句柄之前恢复正常像素宽高；最大化由窗体在定位后、首帧前应用。</remarks>
    internal static class FormSizeMemory
    {
        /// <summary>恢复正常像素宽高，并在用户调整或关闭时写回；不读取屏幕或修改位置。</summary>
        /// <param name="form">要记住尺寸的窗体。调用时还不能有句柄。</param>
        /// <param name="store">会话设置存储。</param>
        /// <param name="key">该窗体在设置中的稳定名称。</param>
        /// <param name="maximized">上次是否最大化，由调用方在定位后应用。</param>
        /// <exception cref="InvalidOperationException">窗体句柄已经创建。</exception>
        /// <returns>已有有效像素尺寸记忆时为 true，调用方不得再次按 DPI 放大。</returns>
        public static bool Attach(Form form, ISettingsStore store, string key, out bool maximized)
        {
            if (form == null) throw new ArgumentNullException(nameof(form));
            if (store == null) throw new ArgumentNullException(nameof(store));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("窗体尺寸键不能为空。", nameof(key));
            if (form.IsHandleCreated)
                throw new InvalidOperationException("窗体尺寸必须在创建句柄之前恢复，否则最大化会先露出普通尺寸。");

            bool restored = TryRead(store, key, out int width, out int height, out maximized);
            if (restored)
            {
                form.MinimumSize = new Size(Math.Min(form.MinimumSize.Width, width), Math.Min(form.MinimumSize.Height, height));
                form.Size = new Size(width, height);
            }
            form.ResizeEnd += (sender, args) => Save(form, store, key);
            form.FormClosing += (sender, args) => Save(form, store, key);
            return restored;
        }

        private static void Save(Form form, ISettingsStore store, string key)
        {
            if (form.WindowState == FormWindowState.Minimized) return;
            Rectangle bounds = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            bool maximized = form.WindowState == FormWindowState.Maximized;
            string value = bounds.Width.ToString(CultureInfo.InvariantCulture)
                + ","
                + bounds.Height.ToString(CultureInfo.InvariantCulture)
                + (maximized ? ",M" : string.Empty);
            Dictionary<string, string> map = ReadMap(store);
            if (map.TryGetValue(key, out string current) && string.Equals(current, value, StringComparison.Ordinal))
                return;
            map[key] = value;
            store.Set(CoreSettings.FormBounds, WriteMap(map));
        }

        private static bool TryRead(ISettingsStore store, string key, out int width, out int height, out bool maximized)
        {
            width = 0;
            height = 0;
            maximized = false;
            Dictionary<string, string> map = ReadMap(store);
            if (!map.TryGetValue(key, out string value) || string.IsNullOrWhiteSpace(value))
                return false;
            string[] parts = value.Split(',');
            if (parts.Length < 2) return false;
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out width)) return false;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out height)) return false;
            maximized = parts.Length > 2 && string.Equals(parts[2], "M", StringComparison.OrdinalIgnoreCase);
            return width > 0 && height > 0;
        }

        private static Dictionary<string, string> ReadMap(ISettingsStore store)
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string raw = store.Get(CoreSettings.FormBounds) ?? string.Empty;
            foreach (string part in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = part.IndexOf('=');
                if (separator <= 0 || separator >= part.Length - 1) continue;
                map[part.Substring(0, separator)] = part.Substring(separator + 1);
            }
            return map;
        }

        private static string WriteMap(Dictionary<string, string> map)
        {
            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, string> pair in map)
                parts.Add(pair.Key + "=" + pair.Value);
            return string.Join(";", parts);
        }
    }
}
