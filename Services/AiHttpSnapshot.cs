using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace DB2Sheet.Services
{
    /// <summary>把实际 HTTP 请求和响应转成仅含脱敏值的本机快照。</summary>
    /// <remarks>快照只接收将要落盘或展示的内容；明文密钥仅保留在发送路径中，且不会从这里还原。</remarks>
    internal static class AiHttpSnapshot
    {
        private static readonly HashSet<string> SecretHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Authorization",
            "Proxy-Authorization",
            "x-api-key",
            "x-goog-api-key",
            "Cookie",
            "Set-Cookie"
        };
        private static readonly Regex JsonSecret = new Regex(
            "(?<prefix>\"(?:api[_-]?key|apikey|access[_-]?token|token|secret|secret[_-]?key|password|authorization|cookie)\"\\s*:\\s*\")(?<value>(?:\\\\.|[^\"\\\\])*)(?<suffix>\")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HeaderPair = new Regex(
            "(?im)^(?<name>Authorization|Proxy-Authorization|x-api-key|x-goog-api-key|Cookie|Set-Cookie)\\s*:\\s*(?<value>[^\\r\\n]+)",
            RegexOptions.Compiled);
        private static readonly Regex InlineSecret = new Regex(
            "(?<prefix>(?:api[_-]?key|access[_-]?token|authorization|x-api-key|x-goog-api-key)\\s*[:=]\\s*)(?<value>[^\\s,;\"}]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DataUriImageBase64 = new Regex(
            "data:(?<mime>image/[a-zA-Z0-9.+-]+);base64,(?<b64>[A-Za-z0-9+/=]{64,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex JsonImageBase64 = new Regex(
            "(?<prefix>\"data\"\\s*:\\s*\")(?<b64>[A-Za-z0-9+/=]{128,})(?<suffix>\")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>生成与发送逻辑一致的脱敏请求头文本，保留显式头的原顺序。</summary>
        /// <param name="url">实际请求地址，用于补充传输层发送的 Host。</param>
        /// <param name="headers">认证和协议头。</param>
        /// <param name="body">实际 UTF-8 JSON 请求体。</param>
        /// <returns>逐行 HTTP 请求头文本。</returns>
        public static string RequestHeaders(string url, IList<KeyValuePair<string, string>> headers, string body)
        {
            StringBuilder text = new StringBuilder();
            if (Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
                Line(text, "Host", uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                    Line(text, header.Key, header.Value);
            }

            int bytes = Encoding.UTF8.GetByteCount(body ?? string.Empty);
            Line(text, "Content-Type", "application/json; charset=utf-8");
            Line(text, "Content-Length", bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return text.ToString().TrimEnd();
        }

        /// <summary>把响应头脱敏为逐行文本。</summary>
        /// <param name="headers">状态与内容头。</param>
        /// <returns>逐行响应头文本。</returns>
        public static string ResponseHeaders(IEnumerable<KeyValuePair<string, string>> headers)
        {
            StringBuilder text = new StringBuilder();
            if (headers != null)
            {
                foreach (KeyValuePair<string, string> header in headers)
                    Line(text, header.Key, header.Value);
            }

            return text.ToString().TrimEnd();
        }

        /// <summary>把 JSON 或任意响应文字中的已知敏感字段掩码。</summary>
        /// <param name="text">原始文字。</param>
        /// <returns>仅替换敏感值、不改其他内容的文字。</returns>
        public static string RedactText(string text)
        {
            string current = text ?? string.Empty;
            current = JsonSecret.Replace(current, match =>
                match.Groups["prefix"].Value
                + Mask(match.Groups["value"].Value)
                + match.Groups["suffix"].Value);
            current = HeaderPair.Replace(current, match =>
                match.Groups["name"].Value + ": " + Mask(match.Groups["value"].Value));
            current = InlineSecret.Replace(current, match =>
                match.Groups["prefix"].Value + Mask(match.Groups["value"].Value));
            current = DataUriImageBase64.Replace(current, match =>
                "data:" + match.Groups["mime"].Value + ";base64,[omitted " + match.Groups["b64"].Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " chars]");
            current = JsonImageBase64.Replace(current, match =>
                match.Groups["prefix"].Value + "[image base64 omitted, " + match.Groups["b64"].Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " chars]" + match.Groups["suffix"].Value);
            return current;
        }

        /// <summary>给敏感值保留前后各四个字符，中间使用星号。</summary>
        /// <param name="value">未转义的敏感值。</param>
        /// <returns>不可还原的显示值。</returns>
        public static string Mask(string value)
        {
            string current = value ?? string.Empty;
            if (current.Length == 0) return string.Empty;
            int space = current.IndexOf(' ');
            if (space > 0 && space < current.Length - 1
                && (current.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    || current.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)))
            {
                string prefix = current.Substring(0, space + 1);
                return prefix + MaskCore(current.Substring(space + 1));
            }

            return MaskCore(current);
        }

        private static string MaskCore(string value)
        {
            int keep = value.Length > 12 ? 4 : value.Length > 4 ? 2 : 1;
            if (value.Length <= keep * 2)
                return value.Substring(0, 1) + "****" + value.Substring(value.Length - 1);
            return value.Substring(0, keep)
                + new string('*', Math.Max(4, value.Length - keep * 2))
                + value.Substring(value.Length - keep);
        }

        private static void Line(StringBuilder text, string name, string value)
        {
            string safe = SecretHeaders.Contains(name ?? string.Empty)
                ? Mask(value)
                : value ?? string.Empty;
            text.Append(name ?? string.Empty).Append(": ").AppendLine(safe);
        }
    }
}
