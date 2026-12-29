using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;

namespace DB2Sheet.Storage
{
    /// <summary>把 SQL 文件留在用户加入的文件夹里，根路径记在设置中。</summary>
    /// <remarks>
    /// 不读取旧的 JSON 方案。列出某一层时不递归；<see cref="GetAll"/> 才走完每个根，并跳过重解析点，避免循环链接。
    /// 保存使用无 BOM 的 UTF-8 和临时文件替换。移动文件不改写字节。
    /// </remarks>
    public sealed class QueryProfileRepository : IQueryProfileRepository
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
        private readonly object _syncRoot = new object();
        private readonly ISettingsStore _settings;

        /// <summary>创建仓储。根文件夹从设置读取，不在这时扫描文件。</summary>
        /// <param name="settings">保存根文件夹列表的设置存储。</param>
        public QueryProfileRepository(ISettingsStore settings)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        /// <inheritdoc/>
        public IReadOnlyList<string> GetRoots()
        {
            lock (_syncRoot)
            {
                return ReadRoots().AsReadOnly();
            }
        }

        /// <inheritdoc/>
        public bool TryAddRoot(string path, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "请选择一个已经存在的文件夹。";
                return false;
            }

            string full = Normalize(path);
            FileAttributes? attributes = ReadAttributes(full);
            if (!attributes.HasValue || (attributes.Value & FileAttributes.Directory) == 0)
            {
                error = "请选择一个已经存在的文件夹。";
                return false;
            }
            lock (_syncRoot)
            {
                List<string> roots = ReadRoots();
                foreach (string root in roots)
                {
                    if (IsSameOrInside(root, full) || IsSameOrInside(full, root))
                    {
                        error = "这个文件夹已经在树里。";
                        return false;
                    }
                }

                roots.Add(full);
                WriteRoots(roots);
                return true;
            }
        }

        /// <inheritdoc/>
        public void RemoveRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string full = Normalize(path);
            lock (_syncRoot)
            {
                List<string> roots = ReadRoots();
                roots.RemoveAll(item => string.Equals(item, full, StringComparison.OrdinalIgnoreCase));
                WriteRoots(roots);
            }
        }

        /// <inheritdoc/>
        public IReadOnlyList<QuerySchemeNode> List(string directory)
        {
            List<QuerySchemeNode> nodes = new List<QuerySchemeNode>();
            if (string.IsNullOrWhiteSpace(directory))
                return nodes.AsReadOnly();
            directory = Normalize(directory);
            FileAttributes? attributes = ReadAttributes(directory);
            if (!attributes.HasValue || (attributes.Value & FileAttributes.Directory) == 0
                || (attributes.Value & FileAttributes.ReparsePoint) != 0)
                return nodes.AsReadOnly();

            List<QuerySchemeNode> folders = new List<QuerySchemeNode>();
            List<QuerySchemeNode> files = new List<QuerySchemeNode>();
            foreach (string folder in Directory.GetDirectories(directory))
            {
                if (IsReparsePoint(folder)) continue;
                folders.Add(new QuerySchemeNode(Normalize(folder), Path.GetFileName(folder), true));
            }

            foreach (string file in Directory.GetFiles(directory, "*.sql"))
            {
                // .NET Framework 的三字符扩展名通配符会连 .sqlite、.sqlproj 一起返回。
                if (!string.Equals(Path.GetExtension(file), ".sql", StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(new QuerySchemeNode(Normalize(file), Path.GetFileName(file), false));
            }

            folders.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
            files.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
            nodes.AddRange(folders);
            nodes.AddRange(files);
            return nodes.AsReadOnly();
        }

        /// <inheritdoc/>
        public IReadOnlyList<QueryProfile> GetAll()
        {
            List<QueryProfile> profiles = new List<QueryProfile>();
            foreach (string root in GetRoots())
                CollectFiles(root, profiles, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return profiles.AsReadOnly();
        }

        /// <inheritdoc/>
        public QueryProfile GetById(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            string path = Normalize(id);
            try
            {
                return ReadFile(path);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        /// <inheritdoc/>
        public void Save(QueryProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.Id)) throw new ArgumentException("SQL 文件路径不能为空。", nameof(profile));
            string path = Normalize(profile.Id);
            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) throw new ArgumentException("SQL 文件路径不能为空。", nameof(profile));
            Directory.CreateDirectory(directory);
            AtomicWrite(path, profile.QueryText ?? string.Empty);
        }

        /// <inheritdoc/>
        public void Move(string sourcePath, string destinationPath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath)) throw new ArgumentException("原文件路径不能为空。", nameof(sourcePath));
            if (string.IsNullOrWhiteSpace(destinationPath)) throw new ArgumentException("新文件路径不能为空。", nameof(destinationPath));
            string source = Normalize(sourcePath);
            string destination = Normalize(destinationPath);
            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return;
            string directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.Delete(destination);
            File.Move(source, destination);
        }

        /// <inheritdoc/>
        public void Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string path = Normalize(id);
            try { File.Delete(path); }
            catch (DirectoryNotFoundException) { /* 明确缺失仍按已删除处理，不掩盖权限或 I/O 错误。 */ }
        }

        /// <summary>收集完整读取结果；明确缺失的目录跳过，属性或读取失败交由调用方处理。</summary>
        private void CollectFiles(string directory, List<QueryProfile> profiles, HashSet<string> visited)
        {
            string full = Normalize(directory);
            if (!visited.Add(full)) return;
            foreach (QuerySchemeNode node in List(full))
            {
                if (node.IsDirectory) CollectFiles(node.FullPath, profiles, visited);
                else profiles.Add(ReadFile(node.FullPath));
            }
        }

        private static QueryProfile ReadFile(string path)
        {
            string text;
            using (StreamReader reader = new StreamReader(path, Utf8, true))
                text = reader.ReadToEnd();
            return new QueryProfile
            {
                Id = path,
                Name = Path.GetFileName(path),
                QueryText = text ?? string.Empty
            };
        }

        private static void AtomicWrite(string path, string content)
        {
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, content ?? string.Empty, Utf8);
            if (File.Exists(path)) File.Replace(temporary, path, null, true);
            else File.Move(temporary, path);
        }

        private List<string> ReadRoots()
        {
            string stored = _settings.Get(CoreSettings.QuerySchemeFolders) ?? string.Empty;
            List<string> roots = new List<string>();
            foreach (string line in stored.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                roots.Add(Normalize(trimmed));
            }

            return roots;
        }

        private void WriteRoots(List<string> roots)
        {
            _settings.Set(CoreSettings.QuerySchemeFolders, string.Join(Environment.NewLine, roots));
        }

        /// <summary>规范化登记路径；保留卷根分隔符，格式错误直接上抛，不返回未经验证的原路径。</summary>
        private static string Normalize(string path)
        {
            string full = Path.GetFullPath(path);
            return full.Length == Path.GetPathRoot(full).Length
                ? full : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsSameOrInside(string parent, string child)
        {
            if (string.Equals(parent, child, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = parent.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? parent : parent + Path.DirectorySeparatorChar;
            return child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>读取路径属性，仅明确不存在返回空；权限、I/O 和路径错误保留原异常。</summary>
        private static FileAttributes? ReadAttributes(string path)
        {
            try
            {
                return File.GetAttributes(path);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        /// <summary>仅已成功读取的属性可判定是否为重解析点；未知属性不得当作安全目录。</summary>
        private static bool IsReparsePoint(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
    }
}
