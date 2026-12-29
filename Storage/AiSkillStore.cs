using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;

namespace DB2Sheet.Storage
{
    /// <summary>按一份 Skill 一个文件保存上下文。文件只被读取为文本，不会执行。</summary>
    /// <remarks>单份正文的 UTF-8 字节数不得超过 32KB。</remarks>
    public sealed class AiSkillStore
    {
        /// <summary>正文上限。超过时拒绝保存。</summary>
        public const int MaxBodyBytes = 32 * 1024;

        private readonly object _syncRoot = new object();
        private readonly ApplicationPaths _paths;
        private List<AiSkill> _skills;
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>创建存储并读取已有 Skill。</summary>
        /// <param name="paths">本地数据目录。</param>
        public AiSkillStore(ApplicationPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _skills = Load();
        }

        /// <summary>Skill 变化后触发。在锁外调用。</summary>
        public event EventHandler Changed;

        /// <summary>按名称返回 Skill 副本。</summary>
        /// <returns>当前全部 Skill。</returns>
        public IReadOnlyList<AiSkill> GetAll()
        {
            lock (_syncRoot)
            {
                return _skills
                    .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(Copy)
                    .ToList()
                    .AsReadOnly();
            }
        }

        /// <summary>按名称保存 Markdown Skill。同名文件（忽略大小写）原位覆盖。</summary>
        /// <param name="skill">名称和正文都不能为空。</param>
        /// <returns>保存后的副本。</returns>
        /// <exception cref="ArgumentException">名称不是合法文件名、正文为空，或正文超过 32KB。</exception>
        public AiSkill Save(AiSkill skill)
        {
            if (skill == null) throw new ArgumentNullException(nameof(skill));
            string name = ValidateName(skill.Name);
            if (string.IsNullOrWhiteSpace(skill.Body))
                throw new ArgumentException("Skill 正文不能为空。", nameof(skill));
            if (Encoding.UTF8.GetByteCount(skill.Body) > MaxBodyBytes)
                throw new ArgumentException("Skill 正文超过 32KB。", nameof(skill));

            AiSkill saved;
            lock (_syncRoot)
            {
                saved = Copy(skill);
                int index = _skills.FindIndex(item =>
                    string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                    saved.Name = _skills[index].Name;
                else
                    saved.Name = name;
                string path = FilePath(saved.Name);
                AtomicFile.Write(path, saved.Body);
                if (index >= 0) _skills[index] = Copy(saved);
                else _skills.Add(Copy(saved));
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return saved;
        }

        /// <summary>删除一份 Skill 文件。</summary>
        /// <param name="name">Skill 名称。</param>
        public void Delete(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (_syncRoot)
            {
                AiSkill existing = _skills.FirstOrDefault(item =>
                    string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    string path = FilePath(existing.Name);
                    if (File.Exists(path))
                        File.Delete(path);
                }
                _skills.RemoveAll(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        private List<AiSkill> Load()
        {
            List<AiSkill> skills = new List<AiSkill>();
            if (!Directory.Exists(_paths.AiSkillsDirectory)) return skills;
            string[] files = Directory.GetFiles(_paths.AiSkillsDirectory, "*.md")
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal)
                .ToArray();
            foreach (string file in files)
            {
                string name = ValidateName(Path.GetFileNameWithoutExtension(file));
                if (skills.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                string body;
                try { body = File.ReadAllText(file, Encoding.UTF8); }
                catch (IOException exception)
                {
                    throw new IOException("读取 Skill 文件失败：" + file, exception);
                }
                catch (UnauthorizedAccessException exception)
                {
                    throw new UnauthorizedAccessException("读取 Skill 文件失败：" + file, exception);
                }
                if (string.IsNullOrWhiteSpace(body))
                    throw new InvalidDataException("Skill 文件为空：" + file);
                if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
                    throw new InvalidDataException("Skill 文件超过 32KB：" + file);
                skills.Add(new AiSkill { Name = name, Body = body });
            }

            return skills;
        }

        private string FilePath(string name)
        {
            return Path.Combine(_paths.AiSkillsDirectory, name + ".md");
        }

        /// <summary>校验并规范 Skill 名称，结果可直接作为单个 Markdown 文件名。</summary>
        /// <param name="name">用户导入文件推导出的名称。</param>
        /// <returns>去掉首尾空白后的名称。</returns>
        /// <exception cref="ArgumentException">名称为空、包含路径字符、以点结尾或是 Windows 保留名。</exception>
        public static string ValidateName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Skill 名称不能为空。", nameof(name));
            string trimmed = name.Trim();
            if (trimmed == "." || trimmed == ".." || trimmed.EndsWith(".", StringComparison.Ordinal)
                || trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException("Skill 名称不能包含无效文件名字符。", nameof(name));
            int dot = trimmed.IndexOf('.');
            string stem = dot < 0 ? trimmed : trimmed.Substring(0, dot);
            if (ReservedNames.Contains(stem))
                throw new ArgumentException("Skill 名称不能使用 Windows 保留名称。", nameof(name));
            return trimmed;
        }

        private static AiSkill Copy(AiSkill skill)
        {
            if (skill == null) return null;
            return new AiSkill
            {
                Name = skill.Name,
                Body = skill.Body
            };
        }
    }
}
