using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;

namespace DB2Sheet.Storage
{
    /// <summary>一条对话一个 JSON 文件，完整加载成功才发布集合；读取失败保留源文件，删除文件不会触碰审计日志。</summary>
    public sealed class AiConversationStore
    {
        private readonly object _syncRoot = new object();
        private readonly ApplicationPaths _paths;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private List<AiConversation> _conversations;

        /// <summary>创建存储并读取已有对话。</summary>
        /// <param name="paths">本地数据目录。</param>
        public AiConversationStore(ApplicationPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _conversations = Load();
        }

        /// <summary>对话变化后触发。在锁外调用，查询窗和弹出窗都靠它刷新列表。</summary>
        public event EventHandler Changed;

        /// <summary>返回全部对话副本。当前对话在前，归档在后。</summary>
        /// <returns>对话列表。</returns>
        public IReadOnlyList<AiConversation> GetAll()
        {
            lock (_syncRoot)
            {
                return _conversations
                    .OrderBy(item => item.Archived)
                    .ThenByDescending(item => item.UpdatedUtc, StringComparer.Ordinal)
                    .Select(Copy)
                    .ToList()
                    .AsReadOnly();
            }
        }

        /// <summary>返回不包含消息正文与请求快照的轻量对话摘要，避免首页与页签刷新产生大对象深拷贝。</summary>
        /// <returns>按当前在前、归档在后排序的轻量摘要列表。</returns>
        public IReadOnlyList<AiConversationSummary> GetSummaries()
        {
            lock (_syncRoot)
            {
                return _conversations
                    .OrderBy(item => item.Archived)
                    .ThenByDescending(item => item.UpdatedUtc, StringComparer.Ordinal)
                    .Select(item =>
                    {
                        string kind = AiConversationKinds.Normalize(item.Kind);
                        return new AiConversationSummary
                        {
                            Id = item.Id,
                            Kind = kind,
                            Title = item.Title,
                            Subtitle = AiConversationKinds.IsOther(kind)
                                ? item.Subtitle
                                : BuildChatSubtitle(item.Messages),
                            SourceKey = item.SourceKey,
                            TitleLocked = item.TitleLocked,
                            Archived = item.Archived,
                            CreatedUtc = item.CreatedUtc,
                            UpdatedUtc = item.UpdatedUtc,
                            LastChatUtc = item.LastChatUtc,
                            MessageCount = item.Messages == null ? 0 : item.Messages.Count
                        };
                    })
                    .ToList()
                    .AsReadOnly();
            }
        }

        /// <summary>根据普通对话消息动态推导列表灰色副标题（轮数 · 简短型号 · 最后一条用户提问摘要），无需迁移旧文件。</summary>
        /// <param name="messages">对话往来列表，可为空。</param>
        /// <returns>副标题文本；无消息时返回「暂无消息」。</returns>
        public static string BuildChatSubtitle(IList<AiChatTurn> messages)
        {
            if (messages == null || messages.Count == 0)
                return "暂无消息";

            int rounds = 0;
            string lastModelId = null;
            string lastUserText = null;
            string lastAnyText = null;
            foreach (AiChatTurn turn in messages)
            {
                if (turn == null) continue;
                bool isUser = string.Equals(turn.Role, "user", StringComparison.OrdinalIgnoreCase);
                if (isUser) rounds++;
                if (turn.Call != null && !string.IsNullOrWhiteSpace(turn.Call.ModelId))
                    lastModelId = turn.Call.ModelId.Trim();
                if (!string.IsNullOrWhiteSpace(turn.Text))
                {
                    lastAnyText = turn.Text;
                    if (isUser) lastUserText = turn.Text;
                }
            }

            if (rounds == 0 && string.IsNullOrEmpty(lastAnyText))
                return "暂无消息";

            List<string> parts = new List<string>();
            if (rounds > 0)
                parts.Add(rounds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " 轮");
            if (!string.IsNullOrEmpty(lastModelId))
                parts.Add(lastModelId);
            string preview = !string.IsNullOrEmpty(lastUserText) ? lastUserText : lastAnyText;
            if (!string.IsNullOrEmpty(preview))
                parts.Add(AiConversationKinds.ShortSummary(preview, 48));
            return parts.Count == 0 ? "暂无消息" : string.Join(" · ", parts);
        }

        /// <summary>按标识取一份副本。</summary>
        /// <param name="id">对话标识。</param>
        /// <returns>找不到时为空。</returns>
        public AiConversation Get(string id)
        {
            lock (_syncRoot)
            {
                return Copy(_conversations.FirstOrDefault(item =>
                    string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)));
            }
        }

        /// <summary>返回指定对话在本地磁盘上的 JSON 文件完整路径；不会创建目录或文件。</summary>
        /// <param name="id">对话标识。</param>
        /// <returns>对应的单对话文件完整路径；标识为空或仅空白时返回空字符串。</returns>
        public string GetFilePath(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return string.Empty;
            return FilePath(id.Trim());
        }

        /// <summary>新建一条还没有消息的对话并初始化聊天时间，落盘成功后才加入内存列表。</summary>
        /// <param name="title">标题。为空时用「新对话」。</param>
        /// <param name="titleLocked">为 true 时，第一条问题不会改掉标题。</param>
        /// <returns>新建对话的副本。</returns>
        public AiConversation Create(string title, bool titleLocked)
        {
            AiConversation created = new AiConversation
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = AiConversationKinds.Chat,
                Title = string.IsNullOrWhiteSpace(title) ? "新对话" : title.Trim(),
                TitleLocked = titleLocked,
                Archived = false,
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                UpdatedUtc = DateTime.UtcNow.ToString("o"),
                LastChatUtc = DateTime.UtcNow.ToString("o"),
                Messages = new List<AiChatTurn>()
            };
            lock (_syncRoot)
            {
                WriteUnsafe(created);
                _conversations.Add(Copy(created));
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return created;
        }

        /// <summary>新建或向已有「其他」只读交互记录追加一轮问答，原子写盘后再发布内存更新与变更事件。</summary>
        /// <param name="id">已有记录标识；为空时改按 <paramref name="sourceKey"/> 查找匹配记录。</param>
        /// <param name="sourceKey">场景聚合键（如自动重命名对应的原对话标识），可为空。</param>
        /// <param name="title">记录标题；命中已有记录且非空时覆盖原标题。</param>
        /// <param name="subtitle">列表摘要；命中已有记录且非 null 时更新。</param>
        /// <param name="userTurn">本次发给模型的用户轮次，可为空。</param>
        /// <param name="assistantTurn">本次模型回复或失败说明轮次，可为空。</param>
        /// <returns>落盘后的完整记录副本。</returns>
        /// <remarks>线程安全；命中已有记录时保留其 <see cref="AiConversation.Archived"/> 状态，新建记录默认归档且锁定标题。</remarks>
        public AiConversation RecordOtherInteraction(
            string id,
            string sourceKey,
            string title,
            string subtitle,
            AiChatTurn userTurn,
            AiChatTurn assistantTurn)
        {
            List<AiChatTurn> turns = new List<AiChatTurn>(2);
            if (userTurn != null) turns.Add(userTurn);
            if (assistantTurn != null) turns.Add(assistantTurn);
            return RecordOtherInteractions(id, sourceKey, title, subtitle, turns);
        }

        /// <summary>新建或向已有「其他」只读交互记录一次性追加多轮问答，原子写盘后再发布内存更新与变更事件。</summary>
        /// <param name="id">已有记录标识；为空时改按 <paramref name="sourceKey"/> 查找匹配记录。</param>
        /// <param name="sourceKey">场景聚合键（如自动重命名对应的原对话标识），可为空。</param>
        /// <param name="title">记录标题；命中已有记录且非空时覆盖原标题。</param>
        /// <param name="subtitle">列表摘要；命中已有记录且非 null 时更新。</param>
        /// <param name="turns">待按顺序追加的轮次集合，忽略其中的空项。</param>
        /// <returns>落盘后的完整记录副本。</returns>
        /// <remarks>线程安全；命中已有记录时保留其 <see cref="AiConversation.Archived"/> 状态，新建记录默认归档且锁定标题。</remarks>
        public AiConversation RecordOtherInteractions(
            string id,
            string sourceKey,
            string title,
            string subtitle,
            IList<AiChatTurn> turns)
        {
            string now = DateTime.UtcNow.ToString("o");
            AiConversation saved;
            lock (_syncRoot)
            {
                int index = -1;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    index = _conversations.FindIndex(item =>
                        AiConversationKinds.IsOther(item.Kind)
                        && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                }

                if (index < 0 && !string.IsNullOrWhiteSpace(sourceKey))
                {
                    index = _conversations
                        .Select((item, pos) => new { item, pos })
                        .Where(x => AiConversationKinds.IsOther(x.item.Kind)
                            && string.Equals(x.item.SourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(x => x.item.UpdatedUtc, StringComparer.Ordinal)
                        .Select(x => x.pos)
                        .DefaultIfEmpty(-1)
                        .First();
                }

                if (index >= 0)
                {
                    AiConversation updated = Copy(_conversations[index]);
                    updated.Kind = AiConversationKinds.Other;
                    updated.TitleLocked = true;
                    if (!string.IsNullOrWhiteSpace(title))
                        updated.Title = title.Trim();
                    if (subtitle != null)
                        updated.Subtitle = subtitle;
                    if (!string.IsNullOrWhiteSpace(sourceKey))
                        updated.SourceKey = sourceKey;
                    if (updated.Messages == null)
                        updated.Messages = new List<AiChatTurn>();
                    AppendTurns(updated.Messages, turns);
                    updated.UpdatedUtc = now;
                    updated.LastChatUtc = now;
                    WriteUnsafe(updated);
                    _conversations[index] = updated;
                    saved = Copy(updated);
                }
                else
                {
                    AiConversation created = new AiConversation
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Kind = AiConversationKinds.Other,
                        Title = string.IsNullOrWhiteSpace(title) ? "其他交互" : title.Trim(),
                        Subtitle = subtitle ?? string.Empty,
                        SourceKey = sourceKey,
                        TitleLocked = true,
                        Archived = true,
                        CreatedUtc = now,
                        UpdatedUtc = now,
                        LastChatUtc = now,
                        Messages = new List<AiChatTurn>()
                    };
                    AppendTurns(created.Messages, turns);
                    WriteUnsafe(created);
                    _conversations.Add(Copy(created));
                    saved = Copy(created);
                }
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return saved;
        }

        private static void AppendTurns(List<AiChatTurn> target, IList<AiChatTurn> turns)
        {
            if (turns == null) return;
            foreach (AiChatTurn turn in turns)
            {
                if (turn != null)
                    target.Add(CopyTurn(turn));
            }
        }

        /// <summary>修改标题并锁定，避免随后的问题再覆盖它。只读「其他」交互记录禁止重命名。</summary>
        /// <param name="id">对话标识。</param>
        /// <param name="title">新标题。</param>
        /// <exception cref="InvalidOperationException">目标为只读「其他」历史交互记录或不存在。</exception>
        public void Rename(string id, string title)
        {
            if (string.IsNullOrWhiteSpace(title))
                throw new ArgumentException("对话标题不能为空。", nameof(title));
            Update(id, conversation =>
            {
                if (!AiConversationKinds.CanRename(conversation.Kind))
                    throw new InvalidOperationException("历史交互记录仅支持查看，不能重命名。");
                conversation.Title = title.Trim();
                conversation.TitleLocked = true;
            });
        }

        /// <summary>归档或取消归档。</summary>
        /// <param name="id">对话标识。</param>
        /// <param name="archived">归档时为 true。</param>
        public void SetArchived(string id, bool archived)
        {
            Update(id, conversation => conversation.Archived = archived);
        }

        /// <summary>追加一轮并更新聊天时间。标题仍是「新对话」且未锁定时，用这条用户消息的前几个字占位。</summary>
        /// <param name="id">对话标识。</param>
        /// <param name="turn">这一轮。用户轮次可带发送原文，助手轮次可带 token。</param>
        public void Append(string id, AiChatTurn turn)
        {
            if (turn == null) throw new ArgumentNullException(nameof(turn));
            Update(id, conversation =>
            {
                if (conversation.Messages == null)
                    conversation.Messages = new List<AiChatTurn>();
                conversation.Messages.Add(CopyTurn(turn));
                conversation.LastChatUtc = DateTime.UtcNow.ToString("o");
                if (!conversation.TitleLocked
                    && string.Equals(conversation.Title, "新对话", StringComparison.Ordinal)
                    && string.Equals(turn.Role, "user", StringComparison.Ordinal))
                {
                    conversation.Title = ShortTitle(turn.Text);
                }
            });
        }

        /// <summary>用模型给出的标题替换现有标题。已锁定或整理后为空时不改。</summary>
        /// <param name="id">对话标识。</param>
        /// <param name="title">模型返回的原文。</param>
        /// <remarks>不设置 <see cref="AiConversation.TitleLocked"/>，后面的标题请求还可以再改。</remarks>
        public void SetGeneratedTitle(string id, string title)
        {
            string cleaned = NormalizeGeneratedTitle(title);
            if (cleaned == null) return;
            AiConversation current = Get(id);
            if (current == null || current.TitleLocked) return;
            if (string.Equals(current.Title, cleaned, StringComparison.Ordinal)) return;
            Update(id, conversation =>
            {
                if (conversation.TitleLocked) return;
                conversation.Title = cleaned;
            });
        }

        /// <summary>取模型返回的第一行，去掉引号，最长 18 个字。</summary>
        /// <param name="raw">模型原文。</param>
        /// <returns>可用标题。空的返回 null。</returns>
        public static string NormalizeGeneratedTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string line = raw.Trim();
            int breakAt = line.IndexOfAny(new[] { '\r', '\n' });
            if (breakAt >= 0)
                line = line.Substring(0, breakAt).Trim();
            line = line.Trim(' ', '\t', '"', '\'', '「', '」', '“', '”', '『', '』', '*', '#', '。', '.', '！', '!', '？', '?');
            if (line.Length == 0) return null;
            if (line.Length > 18)
                line = line.Substring(0, 18).Trim();
            return line.Length == 0 ? null : line;
        }

        /// <summary>先删除对话文件，再移除内存记录；失败保留原记录，不删除审计日志。</summary>
        /// <param name="id">对话标识。</param>
        public void Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            lock (_syncRoot)
            {
                string path = FilePath(id);
                if (File.Exists(path))
                    File.Delete(path);
                _conversations.RemoveAll(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>先将修改后的副本落盘，再替换内存记录，写入失败时不发布未保存的状态。</summary>
        private void Update(string id, Action<AiConversation> change)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("对话标识不能为空。", nameof(id));
            lock (_syncRoot)
            {
                int index = _conversations.FindIndex(item =>
                    string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                    throw new InvalidOperationException("对话不存在。");
                AiConversation conversation = Copy(_conversations[index]);
                change(conversation);
                conversation.UpdatedUtc = DateTime.UtcNow.ToString("o");
                WriteUnsafe(conversation);
                _conversations[index] = conversation;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>在局部集合完整加载所有对话；任一文件失败即上抛，修复后可重新构造重试。</summary>
        private List<AiConversation> Load()
        {
            List<AiConversation> conversations = new List<AiConversation>();
            string[] files;
            try
            {
                files = Directory.GetFiles(_paths.AiConversationsDirectory, "*.json");
            }
            catch (DirectoryNotFoundException)
            {
                return conversations;
            }

            foreach (string file in files)
            {
                AiConversation conversation = _serializer.Deserialize<AiConversation>(File.ReadAllText(file, Encoding.UTF8));
                if (conversation == null || conversation.Messages == null)
                    throw new InvalidDataException("对话文件必须包含非空的 Messages 集合：" + file);
                if (string.IsNullOrWhiteSpace(conversation.Id))
                    conversation.Id = Path.GetFileNameWithoutExtension(file);
                conversation.Kind = AiConversationKinds.Normalize(conversation.Kind);
                if (string.IsNullOrWhiteSpace(conversation.Title))
                    conversation.Title = "新对话";
                conversations.Add(Copy(conversation));
            }

            return conversations;
        }

        private void WriteUnsafe(AiConversation conversation)
        {
            AtomicFile.Write(FilePath(conversation.Id), _serializer.Serialize(Copy(conversation)));
        }

        private string FilePath(string id)
        {
            return Path.Combine(_paths.AiConversationsDirectory, id + ".json");
        }

        private static string ShortTitle(string text)
        {
            string flat = (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (flat.Length == 0) return "新对话";
            return flat.Length <= 18 ? flat : flat.Substring(0, 18);
        }

        /// <summary>复制对话及独立聊天时间，防止调用方修改尚未落盘的内存状态。</summary>
        private static AiConversation Copy(AiConversation source)
        {
            if (source == null) return null;
            AiConversation copy = new AiConversation
            {
                Id = source.Id,
                Kind = AiConversationKinds.Normalize(source.Kind),
                Title = source.Title,
                Subtitle = source.Subtitle,
                SourceKey = source.SourceKey,
                TitleLocked = source.TitleLocked,
                Archived = source.Archived,
                CreatedUtc = source.CreatedUtc,
                UpdatedUtc = source.UpdatedUtc,
                LastChatUtc = source.LastChatUtc,
                Messages = new List<AiChatTurn>()
            };
            if (source.Messages == null) return copy;
            foreach (AiChatTurn turn in source.Messages)
            {
                if (turn == null) continue;
                copy.Messages.Add(CopyTurn(turn));
            }

            return copy;
        }

        private static AiChatTurn CopyTurn(AiChatTurn turn)
        {
            AiChatTurn copy = new AiChatTurn
            {
                Role = turn.Role,
                Text = turn.Text,
                InputTokens = turn.InputTokens,
                OutputTokens = turn.OutputTokens,
                IsError = turn.IsError,
                Sent = new List<AiSentSection>(),
                Call = CopyCall(turn.Call)
            };
            if (turn.Images != null && turn.Images.Count > 0)
            {
                copy.Images = new List<AiImageAttachment>();
                foreach (AiImageAttachment image in turn.Images)
                {
                    if (image == null) continue;
                    copy.Images.Add(new AiImageAttachment
                    {
                        FileName = image.FileName,
                        MimeType = image.MimeType,
                        Width = image.Width,
                        Height = image.Height,
                        ByteSize = image.ByteSize,
                        Sha256 = image.Sha256,
                        StoredFile = image.StoredFile
                    });
                }
            }
            if (turn.Sent == null) return copy;
            foreach (AiSentSection section in turn.Sent)
            {
                if (section == null) continue;
                copy.Sent.Add(new AiSentSection
                {
                    Kind = section.Kind,
                    Title = section.Title,
                    Body = section.Body
                });
            }

            return copy;
        }

        /// <summary>复制调用信息，避免界面上的对象和文件里的对象互相改到。</summary>
        private static AiSentCall CopyCall(AiSentCall call)
        {
            if (call == null) return null;
            return new AiSentCall
            {
                Url = call.Url,
                Protocol = call.Protocol,
                ModelDisplayName = call.ModelDisplayName,
                ModelId = call.ModelId,
                ThinkingLevel = call.ThinkingLevel,
                ApiParametersJson = call.ApiParametersJson,
                RequestHeaders = call.RequestHeaders,
                RequestBody = call.RequestBody,
                RequestBytes = call.RequestBytes,
                RequestSha256 = call.RequestSha256,
                ResponseHeaders = call.ResponseHeaders,
                ResponseBody = call.ResponseBody,
                Stage = call.Stage,
                Failure = call.Failure,
                SentUtc = call.SentUtc,
                HttpStatus = call.HttpStatus,
                ElapsedMs = call.ElapsedMs
            };
        }
    }
}
