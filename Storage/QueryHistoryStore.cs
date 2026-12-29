using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Security.Cryptography;
using System.Text;
using DB2Sheet.Infrastructure;

namespace DB2Sheet.Storage
{
    /// <summary>按关闭批次保留最近十个查询页的未保存正文，不操作原 SQL 文件。</summary>
    public sealed class QueryHistoryStore
    {
        private readonly string _file;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        /// <summary>使用当前用户的数据目录，构造时不创建文件。</summary>
        public QueryHistoryStore(ApplicationPaths paths)
        {
            _file = (paths ?? throw new ArgumentNullException(nameof(paths))).QueryDraftsFile;
        }

        /// <summary>按存储顺序读取；只有文件不存在视为空，损坏时禁止覆盖。</summary>
        public IReadOnlyList<Entry> GetAll()
        {
            string json;
            try { json = File.ReadAllText(_file); }
            catch (FileNotFoundException) { return Array.Empty<Entry>(); }
            catch (DirectoryNotFoundException) { return Array.Empty<Entry>(); }
            List<Entry> items = _serializer.Deserialize<List<Entry>>(json);
            if (items == null || items.Any(item => item == null || !Guid.TryParseExact(item.Id, "N", out _)
                || string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Sql) || item.ClosedUtc == default(DateTime))
                || items.Select(item => item.Id).Distinct().Count() != items.Count)
                throw new InvalidDataException("最近查询快照格式不正确。");
            return items.AsReadOnly();
        }

        /// <summary>在 UI 线程一次提交按最后编辑倒序排列的关闭页。空正文表示移除旧快照，不保留备份版本。</summary>
        internal void Commit(IEnumerable<Entry> changes)
        {
            List<Entry> batch = changes.ToList();
            if (batch.Count == 0) return;
            var ids = new HashSet<string>(batch.Select(item => item.Id));
            var previous = GetAll();
            var drafts = batch.Where(item => !string.IsNullOrWhiteSpace(item.Sql)).ToList();
            if (drafts.Count == 0 && !previous.Any(item => ids.Contains(item.Id))) return;
            DateTime closed = DateTime.UtcNow;
            foreach (Entry item in drafts) item.ClosedUtc = closed;
            var result = drafts.Concat(previous.Where(item => !ids.Contains(item.Id))).Take(10).ToList();
            AtomicFile.Write(_file, _serializer.Serialize(result), keepBackup: false);
        }

        /// <summary>只移除指定页快照，不触碰原文件。</summary>
        public void Remove(string id) => Commit(new[] { new Entry { Id = id } });

        /// <summary>与编辑器一致地统一换行后比较来源正文，不另存原文件副本。</summary>
        internal static string Fingerprint(string sql)
        {
            string text = (sql ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        /// <summary>页身份与文件路径独立；仅文件页有来源路径及基线指纹。</summary>
        public sealed class Entry
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Sql { get; set; }
            public string Path { get; set; }
            public string Baseline { get; set; }
            public DateTime ClosedUtc { get; set; }
        }
    }
}
