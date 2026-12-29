using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using DB2Sheet.Contracts;

namespace DB2Sheet.Infrastructure
{
    /// <summary>将结构化日志以 UTF-8 文本追加到按日期命名的本地文件。</summary>
    /// <remarks>
    /// 同一实例的目录准备、归档和追加在同一把锁内执行；该锁不协调其他实例或进程。
    /// 写入失败不通知调用方，避免打断插件主流程。脱敏仅覆盖已知键名和文本模式，调用方不应传入敏感原文。
    /// </remarks>
    public sealed class FileLogger : ILogger
    {
        private const long MaximumFileBytes = 5L * 1024L * 1024L;
        private static readonly string[] SensitiveKeys =
        {
            "password", "pwd", "token", "secret", "authorization", "connectionstring"
        };

        private readonly object _syncRoot = new object();
        private readonly ApplicationPaths _paths;

        /// <summary>创建文件日志记录器。</summary>
        /// <param name="paths">日志目录来源。</param>
        public FileLogger(ApplicationPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        }

        /// <inheritdoc/>
        public void Write(
            LogSeverity severity,
            string message,
            string operationId = null,
            Exception exception = null,
            IReadOnlyDictionary<string, string> properties = null)
        {
            try
            {
                lock (_syncRoot)
                {
                    _paths.EnsureDirectories();
                    string path = GetCurrentLogPath();
                    RotateIfRequired(path);
                    File.AppendAllText(path, Format(severity, message, operationId, exception, properties), Encoding.UTF8);
                }
            }
            catch (Exception)
            {
                // 日志仅用于诊断；目录、归档或写入失败都不应中断插件操作。
            }
        }

        /// <summary>按本机日期生成无产品名前缀的日志路径，不访问文件系统。</summary>
        private string GetCurrentLogPath()
        {
            return Path.Combine(_paths.LogsDirectory, DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log");
        }

        /// <summary>追加前检查现有文件大小；达到 5 MiB 时在同目录重命名归档。</summary>
        /// <param name="path">当前日志文件路径；归档后的新文件由后续追加操作创建。</param>
        private static void RotateIfRequired(string path)
        {
            if (!File.Exists(path) || new FileInfo(path).Length < MaximumFileBytes)
            {
                return;
            }

            string archive = Path.Combine(
                Path.GetDirectoryName(path),
                Path.GetFileNameWithoutExtension(path) + "-" + DateTime.Now.ToString("HHmmssfff") + ".log");
            File.Move(path, archive);
        }

        /// <summary>将日志事件及其可选属性、异常详情拼成以换行符结尾的文本，不写入文件。</summary>
        private static string Format(
            LogSeverity severity,
            string message,
            string operationId,
            Exception exception,
            IReadOnlyDictionary<string, string> properties)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append(DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            builder.Append(" [").Append(severity).Append("]");
            if (!string.IsNullOrWhiteSpace(operationId)) builder.Append(" [operation:").Append(operationId).Append("]");
            builder.Append(' ').Append(Sanitize(message));

            if (properties != null)
            {
                foreach (KeyValuePair<string, string> pair in properties.OrderBy(item => item.Key))
                {
                    builder.Append(" | ").Append(pair.Key).Append('=');
                    builder.Append(IsSensitive(pair.Key) ? "***" : Sanitize(pair.Value));
                }
            }

            if (exception != null)
            {
                builder.Append(" | exception=").Append(exception.GetType().FullName);
                builder.Append(" | detail=").Append(Sanitize(exception.ToString()));
            }

            return builder.AppendLine().ToString();
        }

        /// <summary>不区分大小写，检查属性名是否包含任一已知敏感关键词。</summary>
        private static bool IsSensitive(string key)
        {
            string normalized = key ?? string.Empty;
            return SensitiveKeys.Any(item => normalized.IndexOf(item, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>将回车和换行替换为空格，并掩盖已知标记后到分号或文本末尾的内容。</summary>
        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            string sanitized = value.Replace("\r", " ").Replace("\n", " ");
            foreach (string marker in new[] { "Password=", "Pwd=", "Token=", "Authorization=" })
            {
                int start = sanitized.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                while (start >= 0)
                {
                    int valueStart = start + marker.Length;
                    int end = sanitized.IndexOf(';', valueStart);
                    if (end < 0) end = sanitized.Length;
                    sanitized = sanitized.Substring(0, valueStart) + "***" + sanitized.Substring(end);
                    start = sanitized.IndexOf(marker, valueStart + 3, StringComparison.OrdinalIgnoreCase);
                }
            }

            return sanitized;
        }
    }
}
