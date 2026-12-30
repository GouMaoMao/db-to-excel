using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace DB2Sheet.Models
{
    /// <summary>模型配置使用的请求协议。协议只决定报文格式，不代表某一家厂商。</summary>
    public enum AiProtocol
    {
        /// <summary>OpenAI 兼容的 chat/completions。多数厂商和网关走这一类。</summary>
        OpenAiCompatible,

        /// <summary>Anthropic 官方 Messages 接口。</summary>
        Claude,

        /// <summary>Google 官方 generateContent 接口。</summary>
        Gemini
    }

    /// <summary>一条用户保存的模型配置。密钥只以 DPAPI 密文出现。</summary>
    public sealed class AiModelProfile
    {
        /// <summary>稳定标识。新建时由存储分配。</summary>
        public string Id { get; set; }

        /// <summary>对话里显示的名称。</summary>
        public string DisplayName { get; set; }

        /// <summary>协议存储值：openai、claude 或 gemini。</summary>
        public string Protocol { get; set; }

        /// <summary>用户填写的接口地址，不含密钥。</summary>
        public string Endpoint { get; set; }

        /// <summary>旧文件里手填的单个型号。新配置改用 <see cref="ModelIds"/>，这里留空。</summary>
        public string ModelName { get; set; }

        /// <summary>用户勾选启用的型号；只有同时具有当前版本通过快照才可聊天。</summary>
        public List<string> ModelIds { get; set; }

        /// <summary>逐项基础聊天检测语义版本。当前为 1；缺失的旧配置必须重测。</summary>
        public int CheckVersion { get; set; }

        /// <summary>本轮发现的全部型号快照，包括未启用、失败和未检测项。</summary>
        public List<AiModelCheckResult> CheckResults { get; set; }

        /// <summary>当前用户 DPAPI 保护后的密钥。明文不入库。</summary>
        public string ProtectedKey { get; set; }

    }

    /// <summary>一个型号的基础聊天检测快照；不保存完整异常或明文凭据。</summary>
    public sealed class AiModelCheckResult
    {
        /// <summary>服务返回的型号标识。</summary>
        public string ModelId { get; set; }
        /// <summary>passed、failed 或 untested。</summary>
        public string Status { get; set; }
        /// <summary>脱敏后的简短原因；完整异常仅保留在本轮批次内存中。</summary>
        public string Reason { get; set; }
        /// <summary>完成检测的 UTC 圆点往返时间；未检测时为空。</summary>
        public string CheckedUtc { get; set; }
    }

    /// <summary>受限并发检测的完整内存结果；取消和致命故障保留尚未检测项，不自动保存。</summary>
    public sealed class AiModelProbeBatchResult
    {
        /// <summary>包含所有发现型号的本轮快照。</summary>
        public List<AiModelCheckResult> Results { get; set; } = new List<AiModelCheckResult>();
        /// <summary>用户取消后为 true；已完成项仍可供页面选择。</summary>
        public bool Cancelled { get; set; }
        /// <summary>各失败型号的完整异常，仅供本轮详情查看，不可写入配置。</summary>
        public Dictionary<string, Exception> Failures { get; set; } = new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);
        /// <summary>审计等本机基础设施失败，出现即终止批次；完整异常仅留内存。</summary>
        public Exception FatalError { get; set; }
    }

    /// <summary>一份只作为上下文的 Skill。正文是用户自己的说明，不会被执行。</summary>
    public sealed class AiSkill
    {
        /// <summary>对话里显示的名称，同时作为 Markdown 文件名和稳定标识。</summary>
        public string Name { get; set; }

        /// <summary>发给模型的上下文正文。</summary>
        public string Body { get; set; }
    }

    /// <summary>对话中的一轮。只保留用户输入和助手回复，不保存模型密钥。</summary>
    public sealed class AiChatTurn
    {
        /// <summary>user 或 assistant。</summary>
        public string Role { get; set; }

        /// <summary>这一轮的可见文字。</summary>
        public string Text { get; set; }

        /// <summary>服务商返回的输入 token。只有助手轮次可能有值，缺了就不显示。</summary>
        public int? InputTokens { get; set; }

        /// <summary>服务商返回的输出 token。只有助手轮次可能有值，缺了就不显示。</summary>
        public int? OutputTokens { get; set; }

        /// <summary>这次发送前按类留存的原文。只有用户轮次可能有值，旧对话为空。</summary>
        public List<AiSentSection> Sent { get; set; }

        /// <summary>这次调用的地址、模型和响应。只有用户轮次可能有值，旧对话为空。不含密钥。</summary>
        public AiSentCall Call { get; set; }

        /// <summary>附带的图片元数据列表。只有用户轮次可能有值，不含 Base64 正文。</summary>
        public List<AiImageAttachment> Images { get; set; }

        /// <summary>标识该助手轮次是否为失败、超时或取消产生的结果说明。</summary>
        public bool IsError { get; set; }
    }

    /// <summary>AI 对话附带的图片元数据；压缩后实体落盘到图片缓存目录，Base64 仅在发送期间留存内存。</summary>
    public sealed class AiImageAttachment
    {
        /// <summary>显示用的原始文件名或截图名称。</summary>
        public string FileName { get; set; }

        /// <summary>编码后的 MIME 类型，如 image/jpeg 或 image/png。</summary>
        public string MimeType { get; set; }

        /// <summary>压缩后图片像素宽度。</summary>
        public int Width { get; set; }

        /// <summary>压缩后图片像素高度。</summary>
        public int Height { get; set; }

        /// <summary>压缩后图片字节数。</summary>
        public int ByteSize { get; set; }

        /// <summary>压缩后图片字节的小写 SHA-256 十六进制摘要。</summary>
        public string Sha256 { get; set; }

        /// <summary>缓存在图片目录下的文件名（不含路径）。</summary>
        public string StoredFile { get; set; }

        /// <summary>运行时 Base64 编码内容，不写入对话 JSON。</summary>
        [ScriptIgnore]
        public string Base64Data { get; set; }

        /// <summary>生成用于提示、审计摘要和请求详情的紧凑描述。</summary>
        public string SummaryText()
        {
            double kb = Math.Max(0.1, ByteSize / 1024.0);
            return (FileName ?? "图片")
                + " (" + Width.ToString(CultureInfo.InvariantCulture)
                + "x" + Height.ToString(CultureInfo.InvariantCulture)
                + ", " + kb.ToString("0.#", CultureInfo.InvariantCulture) + " KB)";
        }
    }

    /// <summary>查看请求与响应详情时记下的一次调用快照。</summary>
    /// <remarks>这里只能保存脱敏请求头、请求体和响应；明文 API Key 只存在于待发送的 HTTP 对象中。</remarks>
    public sealed class AiSentCall
    {
        /// <summary>实际 POST 的地址。</summary>
        public string Url { get; set; }

        /// <summary>协议存储值：openai、claude 或 gemini。</summary>
        public string Protocol { get; set; }

        /// <summary>发送当时的配置显示名。之后改名不影响这一轮。</summary>
        public string ModelDisplayName { get; set; }

        /// <summary>这次实际调用的子型号。</summary>
        public string ModelId { get; set; }

        /// <summary>发送当时选择的思考强度稳定值；旧对话为空。</summary>
        public string ThinkingLevel { get; set; }

        /// <summary>从实际请求体筛出的非内容参数 JSON；不含消息正文或认证信息。</summary>
        public string ApiParametersJson { get; set; }

        /// <summary>按实际发送顺序记录的脱敏请求头。</summary>
        public string RequestHeaders { get; set; }

        /// <summary>实际发送的请求体；密钥字段在进入这里前已不可逆掩码。</summary>
        public string RequestBody { get; set; }

        /// <summary>脱敏后请求体的 UTF-8 字节数。</summary>
        public int RequestBytes { get; set; }

        /// <summary>脱敏后请求体的 SHA-256，用于与审计日志核对。</summary>
        public string RequestSha256 { get; set; }

        /// <summary>响应头的脱敏文本。没有收到响应时为空。</summary>
        public string ResponseHeaders { get; set; }

        /// <summary>服务端返回的原始响应体；可能含敏感值时已脱敏。</summary>
        public string ResponseBody { get; set; }

        /// <summary>当前阶段：constructed、sent、network-failed、http-error、parse-failed 或 completed。</summary>
        public string Stage { get; set; }

        /// <summary>构造、网络或解析失败时的脱敏说明。</summary>
        public string Failure { get; set; }

        /// <summary>点击发送的时间，圆点往返格式的 UTC。</summary>
        public string SentUtc { get; set; }

        /// <summary>HTTP 状态码。还没返回时为空。</summary>
        public int? HttpStatus { get; set; }

        /// <summary>呼叫耗时，毫秒。还没返回时为空。</summary>
        public long? ElapsedMs { get; set; }
    }

    /// <summary>查看请求详情时的一段分类元数据。正文与实际请求体对应，且不含未脱敏密钥。</summary>
    public sealed class AiSentSection
    {
        /// <summary>用户自己写的问题。</summary>
        public const string Question = "question";

        /// <summary>嵌入的系统说明，不含 Skill。</summary>
        public const string System = "system";

        /// <summary>一条 Skill 的名称和正文。</summary>
        public const string Skill = "skill";

        /// <summary>数据库类型说明。</summary>
        public const string Dialect = "dialect";

        /// <summary>当前查询页签的 SQL。</summary>
        public const string Tab = "tab";

        /// <summary>用 @ 附上的一条引用。</summary>
        public const string Citation = "citation";

        /// <summary>此前往来里看得见的问答。</summary>
        public const string History = "history";

        /// <summary>分类，取上面的常量。</summary>
        public string Kind { get; set; }

        /// <summary>这一段的名字。Skill 是名称，引用是芯片文字，页签是页签名。</summary>
        public string Title { get; set; }

        /// <summary>实际请求中对应分类的脱敏正文。</summary>
        public string Body { get; set; }
    }

    /// <summary>一次成功回复。用量缺一边时界面不显示计数。</summary>
    public sealed class AiReply
    {
        /// <summary>助手回复的文字。</summary>
        public string Text { get; set; }

        /// <summary>服务商返回的输入 token。没有该字段时为空。</summary>
        public int? InputTokens { get; set; }

        /// <summary>服务商返回的输出 token。没有该字段时为空。</summary>
        public int? OutputTokens { get; set; }

        /// <summary>HTTP 状态码。成功回复才有。</summary>
        public int? HttpStatus { get; set; }

        /// <summary>呼叫耗时，毫秒。成功回复才有。</summary>
        public long? ElapsedMs { get; set; }
    }

    /// <summary>把输入和输出 token 写成气泡下的一行。</summary>
    public static class AiTokenText
    {
        /// <summary>写成 ↑2,987 ↓234 tokens。千分位用逗号。</summary>
        /// <param name="input">输入 token。</param>
        /// <param name="output">输出 token。</param>
        /// <returns>灰色小字用的那一行。</returns>
        public static string Format(int input, int output)
        {
            return "↑" + Group(input) + " ↓" + Group(output) + " tokens";
        }

        private static string Group(int value)
        {
            return value.ToString("#,0", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>AI 交互记录的类型标识；旧文件缺失时归一为普通对话。</summary>
    public static class AiConversationKinds
    {
        /// <summary>用户通过输入框或钻取明细发起的可继续对话。</summary>
        public const string Chat = "chat";

        /// <summary>AI 命名建议、自动重命名、模型检测等只读历史交互记录。</summary>
        public const string Other = "other";

        /// <summary>将持久化类型归一为受控常量；缺失或未知值均按普通对话处理。</summary>
        /// <param name="kind">原始类型值。</param>
        /// <returns><see cref="Other"/> 或 <see cref="Chat"/>。</returns>
        public static string Normalize(string kind)
        {
            return IsOther(kind) ? Other : Chat;
        }

        /// <summary>判断类型是否为只读「其他」交互记录。</summary>
        /// <param name="kind">记录类型值。</param>
        /// <returns>忽略大小写等于 <see cref="Other"/> 时为 true。</returns>
        public static bool IsOther(string kind)
        {
            return string.Equals(kind, Other, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断该类型记录是否为只读历史记录（不可继续对话）。</summary>
        /// <param name="kind">记录类型值。</param>
        /// <returns>只读时为 true。</returns>
        public static bool IsReadOnly(string kind)
        {
            return IsOther(kind);
        }

        /// <summary>判断该类型记录是否允许重命名。</summary>
        /// <param name="kind">记录类型值。</param>
        /// <returns>允许重命名时为 true。</returns>
        public static bool CanRename(string kind)
        {
            return !IsOther(kind);
        }

        /// <summary>判断关闭页签或结束查询会话时是否直接删除空记录。</summary>
        /// <param name="kind">记录类型值。</param>
        /// <param name="messageCount">消息条数。</param>
        /// <param name="title">记录标题。</param>
        /// <returns>非只读、无消息且标题仍为「新对话」时为 true。</returns>
        public static bool ShouldDropEmptyOnClose(string kind, int messageCount, string title)
        {
            return !IsOther(kind)
                && messageCount == 0
                && string.Equals(title, "新对话", StringComparison.Ordinal);
        }

        /// <summary>截取用于列表副标题的简短单行摘要，压平换行且不拆开 UTF-16 代理对。</summary>
        /// <param name="text">原始文本。</param>
        /// <param name="maxLength">最大 UTF-16 字符数。</param>
        /// <returns>截断后的单行摘要。</returns>
        public static string ShortSummary(string text, int maxLength = 48)
        {
            string value = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (maxLength <= 0 || value.Length <= maxLength) return value;
            int length = char.IsHighSurrogate(value[maxLength - 1]) ? maxLength - 1 : maxLength;
            return value.Substring(0, length) + "…";
        }
    }

    /// <summary>一条可归档的本地对话或只读大模型交互记录。</summary>
    public sealed class AiConversation
    {
        /// <summary>稳定标识，也是文件名。</summary>
        public string Id { get; set; }

        /// <summary>记录类型：chat 或 other。旧记录缺失时视为 chat。</summary>
        public string Kind { get; set; }

        /// <summary>用户看到的标题。</summary>
        public string Title { get; set; }

        /// <summary>列表标题下方展示的灰色摘要；「其他」持久化场景结果摘要，「最近对话」在生成摘要时动态推导。</summary>
        public string Subtitle { get; set; }

        /// <summary>场景聚合键（例如自动重命名对应的原对话标识），用于多轮合并。</summary>
        public string SourceKey { get; set; }

        /// <summary>用户改过名，或由报错入口指定标题时为 true。为 true 时不再用第一条问题覆盖标题。</summary>
        public bool TitleLocked { get; set; }

        /// <summary>归档后从当前列表收起，文件仍在。</summary>
        public bool Archived { get; set; }

        /// <summary>创建时间，圆点往返格式。</summary>
        public string CreatedUtc { get; set; }

        /// <summary>最后一次变更时间，圆点往返格式。</summary>
        public string UpdatedUtc { get; set; }

        /// <summary>最近聊天时间，UTC 圆点往返格式；只随创建和消息追加更新，不受归档或标题影响。</summary>
        public string LastChatUtc { get; set; }

        /// <summary>按时间排列的往来。为空时表示还没有发送。</summary>
        public List<AiChatTurn> Messages { get; set; }
    }

    /// <summary>不包含消息体和脱敏调用快照的轻量对话摘要，供页签栏与历史首页快速渲染使用。</summary>
    public sealed class AiConversationSummary
    {
        /// <summary>对话稳定标识。</summary>
        public string Id { get; set; }

        /// <summary>记录类型：chat 或 other。旧记录缺失时视为 chat。</summary>
        public string Kind { get; set; }

        /// <summary>用户看到的标题。</summary>
        public string Title { get; set; }

        /// <summary>列表标题下方展示的灰色摘要；「最近对话」动态推导，「其他」沿用场景摘要。</summary>
        public string Subtitle { get; set; }

        /// <summary>场景聚合键。</summary>
        public string SourceKey { get; set; }

        /// <summary>是否锁定自动改名。</summary>
        public bool TitleLocked { get; set; }

        /// <summary>是否已归档。</summary>
        public bool Archived { get; set; }

        /// <summary>创建时间（UTC ISO-8601）。</summary>
        public string CreatedUtc { get; set; }

        /// <summary>最近更新时间（UTC ISO-8601）。</summary>
        public string UpdatedUtc { get; set; }

        /// <summary>最近对话时间（UTC ISO-8601）。</summary>
        public string LastChatUtc { get; set; }

        /// <summary>对话包含的消息轮数。</summary>
        public int MessageCount { get; set; }
    }

    /// <summary>点击发送时从 SQL 编辑器读到的当前页签。</summary>
    public sealed class AiEditorSnapshot
    {
        /// <summary>有打开的页签时为 true。没有页签时 SQL 按空内容发送。</summary>
        public bool HasTab { get; set; }

        /// <summary>当前激活页签为只读表结构页时为 true。</summary>
        public bool IsStructure { get; set; }

        /// <summary>页签标题，不含未保存标记。</summary>
        public string TabName { get; set; }

        /// <summary>编辑器全文，含方案说明注释。</summary>
        public string Sql { get; set; }

        /// <summary>当前连接的提供程序标识。没有连接时为空。</summary>
        public string ProviderId { get; set; }
    }

    /// <summary>一次准备外发的审计内容。写入成功后才允许发送。</summary>
    public sealed class AiAuditEntry
    {
        /// <summary>动作名，例如 chat.send、model.test、conversation.delete。</summary>
        public string Action { get; set; }

        /// <summary>同一次调用的关联标识。待发记录和结果记录使用同一个值。</summary>
        public string OperationId { get; set; }

        /// <summary>pending 表示尚未发出；result 表示已经尝试呼叫。本地动作留空。</summary>
        public string Phase { get; set; }

        /// <summary>对话标识。与对话无关时为空。</summary>
        public string ConversationId { get; set; }

        /// <summary>对话标题。</summary>
        public string ConversationTitle { get; set; }

        /// <summary>模型配置的显示名。</summary>
        public string ModelDisplayName { get; set; }

        /// <summary>协议存储值。</summary>
        public string Protocol { get; set; }

        /// <summary>接口的主机、路径和查询参数名。不含查询参数值。</summary>
        public string Endpoint { get; set; }

        /// <summary>所选 Skill 名称。未选时为空。</summary>
        public string SkillName { get; set; }

        /// <summary>所选 Skill 全文。</summary>
        public string SkillBody { get; set; }

        /// <summary>实际放入请求的系统说明。</summary>
        public string SystemText { get; set; }

        /// <summary>用户这一次输入的全文。</summary>
        public string UserText { get; set; }

        /// <summary>此前往来，便于审计人员不必只靠哈希还原。</summary>
        public string HistoryText { get; set; }

        /// <summary>当前页签名称。</summary>
        public string TabName { get; set; }

        /// <summary>当前页签全文。没有页签时为空，并由 <see cref="HasTab"/> 标明。</summary>
        public string TabSql { get; set; }

        /// <summary>发送时是否有打开的页签。</summary>
        public bool? HasTab { get; set; }

        /// <summary>数据库类型说明。</summary>
        public string Dialect { get; set; }

        /// <summary>这次附上的查询方案、文件或预览。没有时为空。</summary>
        public string ContextText { get; set; }

        /// <summary>为 true 时这次发送包含预览结果。</summary>
        public bool? IncludesPreview { get; set; }

        /// <summary>脱敏时去掉了哪些内容。没有则为「无」。</summary>
        public string Redaction { get; set; }

        /// <summary>HTTP 请求体的 SHA256。</summary>
        public string RequestSha256 { get; set; }

        /// <summary>实际发送前记录的脱敏请求头。</summary>
        public string RequestHeaders { get; set; }

        /// <summary>实际发送的脱敏请求体。</summary>
        public string RequestBody { get; set; }

        /// <summary>脱敏请求体的 UTF-8 字节数。</summary>
        public int RequestBytes { get; set; }

        /// <summary>请求当前到达的阶段。</summary>
        public string RequestStage { get; set; }

        /// <summary>服务端响应头的脱敏文本。</summary>
        public string ResponseHeaders { get; set; }

        /// <summary>服务端原始响应体；敏感值已脱敏。</summary>
        public string ResponseBody { get; set; }

        /// <summary>HTTP 状态码。还没发出或网络失败时为空或 0。</summary>
        public int? HttpStatus { get; set; }

        /// <summary>呼叫耗时，毫秒。</summary>
        public long? ElapsedMs { get; set; }

        /// <summary>模型回复，或失败时的响应正文。</summary>
        public string AssistantText { get; set; }

        /// <summary>本地动作的补充说明，例如是否更换了密钥。</summary>
        public string Detail { get; set; }
    }

    /// <summary>集中定义聊天资格，并单独提供旧配置的重测选择意向。</summary>
    public static class AiModelCatalog
    {
        /// <summary>返回去重后的型号。配置为空时得到空列表。</summary>
        /// <param name="profile">模型配置。</param>
        /// <returns>可在对话里选择的型号。</returns>
        public static IReadOnlyList<string> Ids(AiModelProfile profile)
        {
            List<string> ids = new List<string>();
            if (profile == null || profile.CheckVersion != 1 || profile.CheckResults == null || profile.ModelIds == null) return ids;
            foreach (string id in profile.ModelIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                foreach (AiModelCheckResult result in profile.CheckResults)
                {
                    if (result != null && result.Status == "passed"
                        && string.Equals(result.ModelId, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        Add(ids, id);
                        break;
                    }
                }
            }
            return ids;
        }

        /// <summary>读取勾选意向；旧单型号只用于重测后的选择恢复，不授予聊天资格。</summary>
        /// <param name="profile">新旧配置。</param>
        /// <returns>去重的启用意向。</returns>
        public static IReadOnlyList<string> IntentIds(AiModelProfile profile)
        {
            List<string> ids = new List<string>();
            if (profile == null) return ids;
            if (profile.ModelIds != null)
            {
                foreach (string id in profile.ModelIds)
                    Add(ids, id);
            }

            if (ids.Count == 0)
                Add(ids, profile.ModelName);
            return ids;
        }

        private static void Add(List<string> ids, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string trimmed = id.Trim();
            foreach (string existing in ids)
            {
                if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            ids.Add(trimmed);
        }
    }

    /// <summary>模型在设置列表、对话菜单和审计里的文字。</summary>
    public static class AiModelCaption
    {
        /// <summary>设置列表只显示配置名称，不拼型号或默认标记。</summary>
        /// <param name="profile">模型配置。</param>
        /// <returns>显示名。配置为空时为空字符串。</returns>
        public static string Format(AiModelProfile profile)
        {
            if (profile == null) return string.Empty;
            return profile.DisplayName ?? string.Empty;
        }

        /// <summary>对话下拉里的一行：显示名和子型号。</summary>
        /// <param name="displayName">配置显示名。</param>
        /// <param name="modelId">实际调用的型号。</param>
        /// <returns>中间空一格的文字。</returns>
        public static string Menu(string displayName, string modelId)
        {
            return (displayName ?? string.Empty) + " " + (modelId ?? string.Empty);
        }

        /// <summary>审计里的名称：显示名、斜杠、实际型号。</summary>
        /// <param name="displayName">配置显示名。</param>
        /// <param name="modelId">实际调用的型号。</param>
        /// <returns>可写进日志的一行。</returns>
        public static string Audit(string displayName, string modelId)
        {
            return (displayName ?? string.Empty) + " / " + (modelId ?? string.Empty);
        }
    }

    /// <summary>输入 @ 时能选到的已保存查询，以及当前页预览是否可附上。</summary>
    public sealed class AiMentionSource
    {
        /// <summary>已保存的查询方案。没有时为空列表。</summary>
        public IReadOnlyList<AiSavedQuery> Queries { get; set; }

        /// <summary>当前页签已经有预览结果时为 true。</summary>
        public bool HasPreview { get; set; }

        /// <summary>预览芯片上的名字，一般是页签标题。</summary>
        public string PreviewLabel { get; set; }

        /// <summary>已经截断过的预览文本。没有预览时为空。</summary>
        public string PreviewText { get; set; }
    }

    /// <summary>一条可被引用的已保存查询。</summary>
    public sealed class AiSavedQuery
    {
        /// <summary>方案名称。</summary>
        public string Name { get; set; }

        /// <summary>方案 SQL 全文。</summary>
        public string Sql { get; set; }
    }

    /// <summary>协议存储值和枚举之间的转换。</summary>
    public static class AiProtocolNames
    {
        /// <summary>OpenAI 兼容协议的存储值。</summary>
        public const string OpenAi = "openai";

        /// <summary>Claude 协议的存储值。</summary>
        public const string Claude = "claude";

        /// <summary>Gemini 协议的存储值。</summary>
        public const string Gemini = "gemini";

        /// <summary>把枚举写成存储值。</summary>
        /// <param name="protocol">协议。</param>
        /// <returns>openai、claude 或 gemini。</returns>
        public static string ToStorage(AiProtocol protocol)
        {
            switch (protocol)
            {
                case AiProtocol.Claude:
                    return Claude;
                case AiProtocol.Gemini:
                    return Gemini;
                default:
                    return OpenAi;
            }

        }

        /// <summary>从存储值读协议。无法识别时当作 OpenAI 兼容。</summary>
        /// <param name="storage">配置里的协议字符串。</param>
        /// <returns>对应协议。</returns>
        public static AiProtocol Parse(string storage)
        {
            if (string.Equals(storage, Claude, StringComparison.OrdinalIgnoreCase))
                return AiProtocol.Claude;
            if (string.Equals(storage, Gemini, StringComparison.OrdinalIgnoreCase))
                return AiProtocol.Gemini;
            return AiProtocol.OpenAiCompatible;
        }

        /// <summary>协议在窗体里的名称。</summary>
        /// <param name="protocol">协议。</param>
        /// <returns>用户可见名称。</returns>
        public static string DisplayName(AiProtocol protocol)
        {
            switch (protocol)
            {
                case AiProtocol.Claude:
                    return "Claude";
                case AiProtocol.Gemini:
                    return "Gemini";
                default:
                    return "OpenAI 兼容";
            }
        }
    }

    /// <summary>AI 思考强度选择的稳定会话值和界面文字。</summary>
    public static class AiThinkingLevels
    {
        /// <summary>不额外指定思考参数的默认档位。</summary>
        public const string Automatic = "automatic";
        /// <summary>供 AI 命名等轻量短任务使用的关闭思考档位，不进入聊天栏界面选项。</summary>
        public const string Off = "off";
        /// <summary>低思考强度档位。</summary>
        public const string Low = "low";
        /// <summary>中思考强度档位。</summary>
        public const string Medium = "medium";
        /// <summary>高思考强度档位。</summary>
        public const string High = "high";

        /// <summary>把会话值转换为中文界面文字。</summary>
        /// <param name="value">automatic、off、low、medium 或 high。</param>
        /// <returns>自动、关闭、低、中或高。</returns>
        public static string DisplayName(string value)
        {
            if (string.Equals(value, Off, StringComparison.OrdinalIgnoreCase)) return "关闭";
            if (string.Equals(value, Low, StringComparison.OrdinalIgnoreCase)) return "低";
            if (string.Equals(value, Medium, StringComparison.OrdinalIgnoreCase)) return "中";
            if (string.Equals(value, High, StringComparison.OrdinalIgnoreCase)) return "高";
            return "自动";
        }

        /// <summary>把未知或空的会话值归一为默认自动档位。</summary>
        /// <param name="value">设置文件中的档位值。</param>
        /// <returns>有效的稳定档位值。</returns>
        public static string Normalize(string value)
        {
            if (string.Equals(value, Low, StringComparison.OrdinalIgnoreCase)) return Low;
            if (string.Equals(value, Medium, StringComparison.OrdinalIgnoreCase)) return Medium;
            if (string.Equals(value, High, StringComparison.OrdinalIgnoreCase)) return High;
            return Automatic;
        }
    }
}
