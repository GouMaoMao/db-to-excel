using System;
using System.IO;
using System.Text;

namespace DB2Sheet.Infrastructure
{
    /// <summary>用临时文件替换的方式写入文本，避免写到一半留下损坏文件。</summary>
    internal static class AtomicFile
    {
        /// <summary>把文本写入目标路径。目标已存在时先写到临时文件再替换。</summary>
        /// <param name="path">目标文件路径。所在目录不存在时会创建。</param>
        /// <param name="content">完整文件内容。</param>
        /// <param name="deleteExistingBackup">是否先删除已有备份；为 false 时直接交给文件替换操作覆盖。</param>
        /// <param name="keepBackup">是否保留替换前的版本；查询草稿只保留当前内容。</param>
        /// <remarks>替换失败时临时文件可能留下。调用方负责让用户看到异常，不要吞掉。</remarks>
        public static void Write(string path, string content, bool deleteExistingBackup = true, bool keepBackup = true)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("文件路径不能为空。", nameof(path));
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string temporary = path + ".tmp";
            File.WriteAllText(temporary, content ?? string.Empty, Encoding.UTF8);
            if (!File.Exists(path))
            {
                File.Move(temporary, path);
                return;
            }

            string backup = path + ".bak";
            if (deleteExistingBackup && File.Exists(backup))
                File.Delete(backup);
            File.Replace(temporary, path, keepBackup ? backup : null, true);
        }
    }
}
