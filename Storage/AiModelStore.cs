using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;

namespace DB2Sheet.Storage
{
    /// <summary>把模型配置保存到 ai-models.json。密钥字段必须已经是密文。</summary>
    /// <remarks>读写都加锁。仅文件或父目录明确不存在时使用初始集合；读取失败不修改源文件。</remarks>
    public sealed class AiModelStore
    {
        private readonly object _syncRoot = new object();
        private readonly ApplicationPaths _paths;
        private readonly JavaScriptSerializer _serializer = CreateSerializer();
        private List<AiModelProfile> _profiles;

        /// <summary>创建存储并立即读取磁盘。</summary>
        /// <param name="paths">本地数据目录。</param>
        public AiModelStore(ApplicationPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _profiles = Load();
        }

        /// <summary>配置被保存或删除后触发。在锁外调用，便于界面刷新。</summary>
        public event EventHandler Changed;

        /// <summary>按显示名返回配置副本。</summary>
        /// <returns>当前全部配置。</returns>
        public IReadOnlyList<AiModelProfile> GetAll()
        {
            lock (_syncRoot)
            {
                return _profiles
                    .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    .Select(Copy)
                    .ToList()
                    .AsReadOnly();
            }
        }

        /// <summary>将通过检测的候选配置先写盘，再替换内存；写盘失败不发布变更。</summary>
        /// <param name="profile">要保存的配置。标识为空时分配新标识。</param>
        public void Save(AiModelProfile profile)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.DisplayName))
                throw new ArgumentException("显示名不能为空。", nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.Endpoint))
                throw new ArgumentException("接口地址不能为空。", nameof(profile));
            IReadOnlyList<string> enabled = AiModelCatalog.IntentIds(profile);
            IReadOnlyList<string> usable = AiModelCatalog.Ids(profile);
            if (profile.CheckVersion != 1 || usable.Count == 0 || usable.Count != enabled.Count)
                throw new ArgumentException("请重新检测，并仅勾选检测通过的型号。", nameof(profile));

            lock (_syncRoot)
            {
                AiModelProfile copy = Copy(profile);
                if (string.IsNullOrWhiteSpace(copy.Id))
                    copy.Id = Guid.NewGuid().ToString("N");
                copy.ModelName = null;
                copy.ModelIds = usable.ToList();
                List<AiModelProfile> candidate = _profiles.Select(Copy).ToList();
                int index = candidate.FindIndex(item =>
                    string.Equals(item.Id, copy.Id, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) candidate[index] = copy;
                else candidate.Add(copy);
                SaveUnsafe(candidate);
                _profiles = candidate;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>先写盘再删除内存配置；失败时内存和变更通知均保持原样。</summary>
        /// <param name="id">配置标识。</param>
        public void Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            lock (_syncRoot)
            {
                List<AiModelProfile> candidate = _profiles.Select(Copy).ToList();
                candidate.RemoveAll(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                SaveUnsafe(candidate);
                _profiles = candidate;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>读取完整模型集合，保留旧模型可选字段；结构或访问失败原样上抛，不发布空配置。</summary>
        private List<AiModelProfile> Load()
        {
            string json;
            try
            {
                json = File.ReadAllText(_paths.AiModelsFile, System.Text.Encoding.UTF8);
            }
            catch (FileNotFoundException)
            {
                return new List<AiModelProfile>();
            }
            catch (DirectoryNotFoundException)
            {
                return new List<AiModelProfile>();
            }

            AiModelDocument document = _serializer.Deserialize<AiModelDocument>(json);
            if (document == null || document.Models == null)
                throw new InvalidDataException("ai-models.json 必须包含非空的 Models 集合。");
            List<AiModelProfile> profiles = new List<AiModelProfile>();
            foreach (AiModelProfile profile in document.Models)
            {
                AiModelProfile copy = Normalize(profile);
                if (copy != null) profiles.Add(copy);
            }

            return profiles;
        }

        private static AiModelProfile Normalize(AiModelProfile profile)
        {
            if (profile == null || string.IsNullOrWhiteSpace(profile.DisplayName)) return null;
            AiModelProfile copy = Copy(profile);
            if (string.IsNullOrWhiteSpace(copy.Id))
                copy.Id = Guid.NewGuid().ToString("N");
            copy.Protocol = AiProtocolNames.ToStorage(AiProtocolNames.Parse(copy.Protocol));
            return copy;
        }

        private void SaveUnsafe(List<AiModelProfile> candidate)
        {
            AiModelDocument document = new AiModelDocument
            {
                Version = 2,
                Models = candidate
            };
            AtomicFile.Write(_paths.AiModelsFile, _serializer.Serialize(document));
        }

        private static AiModelProfile Copy(AiModelProfile profile)
        {
            if (profile == null) return null;
            return new AiModelProfile
            {
                Id = profile.Id,
                DisplayName = profile.DisplayName,
                Protocol = profile.Protocol,
                Endpoint = profile.Endpoint,
                ModelName = profile.ModelName,
                ModelIds = profile.ModelIds == null ? null : new List<string>(profile.ModelIds),
                ProtectedKey = profile.ProtectedKey,
                CheckVersion = profile.CheckVersion,
                CheckResults = profile.CheckResults == null ? null : profile.CheckResults
                    .Where(item => item != null).Select(item => new AiModelCheckResult
                    {
                        ModelId = item.ModelId,
                        Status = item.Status,
                        Reason = item.Reason,
                        CheckedUtc = item.CheckedUtc
                    }).ToList()
            };
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        private sealed class AiModelDocument
        {
            public int Version { get; set; }
            public List<AiModelProfile> Models { get; set; }
        }
    }
}
