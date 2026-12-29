using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>命名建议的目标类型，决定名称清洗规则。</summary>
    public enum AiNameTargetKind
    {
        /// <summary>SQL 文件名或页签名，候选不含扩展名。</summary>
        SqlFile,

        /// <summary>Excel 工作表名，最长 31 字符。</summary>
        ExcelSheet
    }

    /// <summary>一个可用于命名建议的「配置 + 型号」。</summary>
    public sealed class AiModelSelection
    {
        /// <summary>模型配置，借用不修改。</summary>
        public AiModelProfile Profile { get; set; }

        /// <summary>子型号。</summary>
        public string ModelId { get; set; }

        /// <summary>持久化键，形如「配置ID|型号」。</summary>
        public string Key { get { return (Profile == null ? string.Empty : Profile.Id) + "|" + ModelId; } }

        /// <summary>界面简称：配置显示名与型号。</summary>
        public string Caption { get { return AiModelCaption.Menu(Profile == null ? string.Empty : Profile.DisplayName, ModelId); } }
    }

    /// <summary>一次命名建议要使用的上下文。只含 SQL 与列元信息，不含数据行。</summary>
    public sealed class AiNameSuggestionContext
    {
        /// <summary>命名目标。</summary>
        public AiNameTargetKind Kind { get; set; }

        /// <summary>当前名称，可为空。</summary>
        public string CurrentName { get; set; }

        /// <summary>已知 SQL。为空且设置了 <see cref="LoadSqlAsync"/> 时在点击后再读取。</summary>
        public string SqlText { get; set; }

        /// <summary>按需读取 SQL（例如未打开的磁盘文件），在后台线程调用。</summary>
        public Func<CancellationToken, Task<string>> LoadSqlAsync { get; set; }

        /// <summary>预览结果列，仅取字段名与注释。</summary>
        public IReadOnlyList<ResultColumn> PreviewColumns { get; set; }
    }

    /// <summary>弹窗拿到的命名建议入口：助手、设置与上下文。</summary>
    public sealed class AiNameSuggestionRequest
    {
        /// <summary>AI 助手，借用。</summary>
        public AiAssistant Assistant { get; set; }

        /// <summary>设置存储，用于记住命名专用型号。</summary>
        public ISettingsStore Settings { get; set; }

        /// <summary>命名上下文。</summary>
        public AiNameSuggestionContext Context { get; set; }
    }

    /// <summary>生成 3 个命名建议。逻辑与界面分离，不访问 Excel 与数据库。</summary>
    /// <remarks>
    /// 请求带 15 秒超时并响应调用方取消；沿用 <see cref="AiAssistant.AskAsync"/> 的脱敏后审计，动作为 naming.suggest。
    /// 思考强度使用 <see cref="AiThinkingLevels.Off"/> 关闭思考以提速，不带 Skill、历史和数据行。
    /// </remarks>
    public static class AiNameSuggestionService
    {
        /// <summary>单次请求超时。</summary>
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        private const int MaxSqlChars = 2500;
        private const int MaxColumns = 25;
        private const int MaxColumnChars = 800;

        private static readonly Regex ThinkBlock = new Regex("<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex CodeFence = new Regex(@"```[^\r\n]*");
        private static readonly Regex ListPrefix = new Regex(@"^\s*(?:\d+\s*[\.\)、:：]|[-*•·])\s*");
        private static readonly Regex StylePrefix = new Regex(@"^(?:简洁版|完整版|业务完整版|业务版|维度版|口径版|带维度版|带口径版|带维度/口径版|精炼常规版|精炼版|常规版|细化版|详尽版)\s*[:：]\s*");
        private static readonly string[] Reserved =
            { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>列出已保存且通过检测的全部型号。</summary>
        public static IReadOnlyList<AiModelSelection> GetAvailableModels(AiAssistant assistant)
        {
            List<AiModelSelection> list = new List<AiModelSelection>();
            if (assistant == null) return list;
            foreach (AiModelProfile profile in assistant.Models.GetAll())
            {
                foreach (string id in AiModelCatalog.Ids(profile))
                    list.Add(new AiModelSelection { Profile = profile, ModelId = id });
            }
            return list;
        }

        /// <summary>是否至少有一个可用型号。读取失败视为不可用，不影响命名弹窗。</summary>
        public static bool HasAvailableModels(AiAssistant assistant)
        {
            try { return GetAvailableModels(assistant).Count > 0; }
            catch (Exception) { return false; }
        }

        /// <summary>按「命名专用 → 对话栏 → 第一个」顺序选型号，不改写任何设置。</summary>
        public static AiModelSelection ResolveModel(IReadOnlyList<AiModelSelection> available, ISettingsStore settings)
        {
            if (available == null || available.Count == 0) return null;
            if (settings != null)
            {
                AiModelSelection own = Match(available, settings.Get(CoreSettings.AiNamingModelChoice));
                if (own != null) return own;
                AiModelSelection chat = Match(available, settings.Get(CoreSettings.AiModelChoice));
                if (chat != null) return chat;
            }
            return available[0];
        }

        private static AiModelSelection Match(IReadOnlyList<AiModelSelection> available, string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            return available.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>记住命名专用型号。</summary>
        public static void SaveSelectedModel(ISettingsStore settings, AiModelSelection selection)
        {
            if (settings == null || selection == null) return;
            settings.Set(CoreSettings.AiNamingModelChoice, selection.Key);
        }

        /// <summary>去掉自动方案说明、脱敏并限长。</summary>
        /// <exception cref="InvalidOperationException">没有可用的 SQL 语句。</exception>
        public static string PrepareSql(string rawSql, out string note)
        {
            note = "无";
            if (QuerySchemeNote.LacksStatement(rawSql))
                throw new InvalidOperationException("没有 SQL 内容，无法生成命名建议。");
            string body = QuerySchemeNote.WithoutLeadingNote(rawSql).Trim();
            body = AiTextRedactor.Redact(body, out note);
            return Truncate(body, MaxSqlChars);
        }

        /// <summary>只取字段名与非空注释，不含数据行。</summary>
        public static string FormatPreviewColumns(IReadOnlyList<ResultColumn> columns, out string note)
        {
            note = "无";
            if (columns == null || columns.Count == 0) return string.Empty;
            StringBuilder builder = new StringBuilder("结果字段（名称：注释）：");
            foreach (ResultColumn column in columns.Take(MaxColumns))
            {
                builder.AppendLine();
                builder.Append(column.Name);
                if (!string.IsNullOrWhiteSpace(column.Comment)) builder.Append('：').Append(column.Comment.Trim());
            }
            return Truncate(AiTextRedactor.Redact(builder.ToString(), out note), MaxColumnChars);
        }

        /// <summary>解析并清洗模型回复，最多返回 3 个合规且互不重复的名称。</summary>
        /// <exception cref="InvalidOperationException">没有任何有效名称。</exception>
        public static IReadOnlyList<string> ParseSuggestions(string reply, AiNameTargetKind kind, IReadOnlyList<string> avoid = null)
        {
            string text = CodeFence.Replace(ThinkBlock.Replace(reply ?? string.Empty, string.Empty), "\n");
            List<string> lines = new List<string>();
            string trimmed = text.Trim();
            bool parsedJson = false;
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                try
                {
                    string[] items = new JavaScriptSerializer().Deserialize<string[]>(trimmed);
                    if (items != null)
                    {
                        lines.AddRange(items.Where(item => item != null));
                        parsedJson = true;
                    }
                }
                catch (Exception)
                {
                    // 非标准 JSON 数组时回退到按行解析，尽量从模型文本中提取有效候选。
                }
            }
            if (!parsedJson)
                lines.AddRange(text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));

            HashSet<string> skip = new HashSet<string>(avoid ?? new string[0], StringComparer.OrdinalIgnoreCase);
            List<string> preferred = new List<string>();
            List<string> repeated = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines)
            {
                string value = ListPrefix.Replace(line, string.Empty).Trim();
                value = StylePrefix.Replace(value, string.Empty).Trim().Trim('"', '\'', '“', '”', '「', '」', '《', '》', '`');
                value = kind == AiNameTargetKind.SqlFile ? CleanFileName(value) : CleanSheetName(value);
                if (value.Length == 0 || !seen.Add(value)) continue;
                (skip.Contains(value) ? repeated : preferred).Add(value);
            }
            List<string> result = preferred.Concat(repeated).Take(3).ToList();
            if (result.Count == 0) throw new InvalidOperationException("模型没有返回可用的名称，请重试。");
            return result;
        }

        private static string CleanFileName(string value)
        {
            if (value.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) value = value.Substring(0, value.Length - 4);
            StringBuilder builder = new StringBuilder();
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (char c in value) builder.Append(Array.IndexOf(invalid, c) >= 0 ? ' ' : c);
            value = Regex.Replace(builder.ToString(), @"\s+", " ").Trim().Trim('.').Trim();
            value = Truncate(value, 60).Trim().TrimEnd('.');
            if (Array.IndexOf(Reserved, value.ToUpperInvariant()) >= 0) return string.Empty;
            return value;
        }

        private static string CleanSheetName(string value)
        {
            foreach (char c in new[] { ':', '\\', '/', '?', '*', '[', ']' }) value = value.Replace(c.ToString(), string.Empty);
            value = Truncate(value.Trim().Trim('\''), 31).Trim().Trim('\'');
            if (string.Equals(value, "SQL", StringComparison.OrdinalIgnoreCase)) return string.Empty;
            return value;
        }

        /// <summary>按 UTF-16 截断且不拆开代理对。</summary>
        internal static string Truncate(string value, int max)
        {
            if (value == null || value.Length <= max) return value ?? string.Empty;
            int length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
            return value.Substring(0, length);
        }

        /// <summary>按命名目标选择精简模板并组装发给模型的提示词文本。</summary>
        /// <param name="context">命名上下文，决定目标类型与当前名称。</param>
        /// <param name="safeSql">已去方案说明并脱敏限长的 SQL 正文。</param>
        /// <param name="columns">已脱敏的预览字段列表，可为空。</param>
        /// <param name="previous">换一批时需避开的名称，可为空。</param>
        /// <returns>已填充全部槽位的完整命名提示词。</returns>
        internal static string BuildPrompt(AiNameSuggestionContext context, string safeSql, string columns, IReadOnlyList<string> previous)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            bool sheet = context.Kind == AiNameTargetKind.ExcelSheet;
            string avoid = previous == null || previous.Count == 0 ? string.Empty
                : "请避开这些已有候选：" + string.Join("、", previous);
            return AiPrompt.NameSuggest(sheet, context.CurrentName ?? string.Empty, columns, avoid, safeSql);
        }

        /// <summary>向所选型号请求命名建议。超时抛 <see cref="TimeoutException"/>，调用方取消抛取消异常。</summary>
        /// <param name="assistant">AI 助手。</param>
        /// <param name="model">所选型号。</param>
        /// <param name="context">命名上下文。</param>
        /// <param name="previous">换一批时需避开的名称，可为空。</param>
        /// <param name="cancellationToken">调用方取消。</param>
        public static Task<IReadOnlyList<string>> SuggestAsync(AiAssistant assistant, AiModelSelection model,
            AiNameSuggestionContext context, IReadOnlyList<string> previous, CancellationToken cancellationToken)
        {
            return SuggestAsync(assistant, model, context, previous, null, null, cancellationToken);
        }

        /// <summary>向所选型号请求命名建议并将每次交互（含失败、超时、取消）聚合写入 AI 助手「其他」记录。</summary>
        /// <param name="assistant">AI 助手。</param>
        /// <param name="model">所选型号。</param>
        /// <param name="context">命名上下文。</param>
        /// <param name="previous">换一批时需避开的名称，可为空。</param>
        /// <param name="interactionRecordId">已有聚合记录标识，同一弹窗多次触发时传入以合并为多轮记录。</param>
        /// <param name="onInteractionRecorded">落盘后回传记录标识的回调，供后续「换一批 / 重试」复用。</param>
        /// <param name="cancellationToken">调用方取消。</param>
        /// <returns>最多 3 个清洗后的合规名称。</returns>
        public static async Task<IReadOnlyList<string>> SuggestAsync(AiAssistant assistant, AiModelSelection model,
            AiNameSuggestionContext context, IReadOnlyList<string> previous, string interactionRecordId,
            Action<string> onInteractionRecorded, CancellationToken cancellationToken)
        {
            if (assistant == null) throw new ArgumentNullException(nameof(assistant));
            if (model == null) throw new ArgumentNullException(nameof(model));
            if (context == null) throw new ArgumentNullException(nameof(context));
            using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(Timeout);
                string apiKey = null;
                string prompt = null;
                string recordTitle = null;
                AiSentCall call = null;
                List<AiSentSection> sent = null;
                try
                {
                    string sql = context.SqlText;
                    if (string.IsNullOrWhiteSpace(sql) && context.LoadSqlAsync != null)
                        sql = await context.LoadSqlAsync(timeout.Token).ConfigureAwait(false);
                    string sqlNote;
                    string safeSql = PrepareSql(sql, out sqlNote);
                    string columnNote;
                    string columns = FormatPreviewColumns(context.PreviewColumns, out columnNote);
                    prompt = BuildPrompt(context, safeSql, columns, previous);
                    apiKey = AiSecretProtector.Unprotect(model.Profile.ProtectedKey);
                    bool sheet = context.Kind == AiNameTargetKind.ExcelSheet;
                    string baseTitle = sheet ? "工作表命名" : "SQL命名";
                    string currentName = (context.CurrentName ?? string.Empty).Trim();
                    recordTitle = currentName.Length == 0 ? baseTitle : baseTitle + "：" + currentName;
                    call = AiAssistant.CreateCallSnapshot(model.Profile, model.ModelId, AiThinkingLevels.Off);
                    sent = new List<AiSentSection>
                    {
                        new AiSentSection
                        {
                            Kind = AiSentSection.Question,
                            Title = sheet ? "工作表命名提示词" : "SQL 命名提示词",
                            Body = prompt
                        }
                    };
                    AiAuditEntry entry = new AiAuditEntry
                    {
                        Action = "naming.suggest",
                        ModelDisplayName = AiModelCaption.Audit(model.Profile.DisplayName, model.ModelId),
                        Protocol = model.Profile.Protocol,
                        Endpoint = AiEndpoints.Describe(model.Profile.Endpoint),
                        UserText = prompt,
                        TabName = context.CurrentName ?? string.Empty,
                        HasTab = true,
                        TabSql = safeSql,
                        IncludesPreview = false,
                        Redaction = MergeRedactionNotes(sqlNote, columnNote),
                        Detail = "target=" + context.Kind
                    };
                    AiReply reply = await assistant.AskAsync(model.Profile, apiKey, model.ModelId, entry, null, null,
                        prompt, AiThinkingLevels.Off, call, timeout.Token).ConfigureAwait(false);
                    IReadOnlyList<string> parsed;
                    try
                    {
                        parsed = ParseSuggestions(reply.Text, context.Kind, previous);
                    }
                    catch (Exception parseException)
                    {
                        call.Stage = "parse-failed";
                        call.Failure = parseException.Message;
                        string savedId = assistant.TryRecordOtherInteraction(
                            interactionRecordId,
                            null,
                            recordTitle,
                            "解析失败：" + AiAssistant.ShortSummary(parseException.Message),
                            new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                            new AiChatTurn
                            {
                                Role = "assistant",
                                Text = (reply.Text ?? string.Empty) + "\r\n\r\n（解析失败：" + parseException.Message + "）",
                                InputTokens = reply.InputTokens,
                                OutputTokens = reply.OutputTokens,
                                IsError = true
                            });
                        onInteractionRecorded?.Invoke(savedId);
                        throw;
                    }

                    string okId = assistant.TryRecordOtherInteraction(
                        interactionRecordId,
                        null,
                        recordTitle,
                        string.Join(" / ", parsed),
                        new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                        new AiChatTurn
                        {
                            Role = "assistant",
                            Text = reply.Text,
                            InputTokens = reply.InputTokens,
                            OutputTokens = reply.OutputTokens,
                            IsError = false
                        });
                    onInteractionRecorded?.Invoke(okId);
                    return parsed;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    string message = "AI命名超时（" + (int)Timeout.TotalSeconds + " 秒）。";
                    if (call != null)
                    {
                        if (string.IsNullOrWhiteSpace(call.Failure)) call.Failure = message;
                        string savedId = assistant.TryRecordOtherInteraction(
                            interactionRecordId,
                            null,
                            recordTitle,
                            "请求超时（" + (int)Timeout.TotalSeconds + " 秒）",
                            new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                            new AiChatTurn { Role = "assistant", Text = message, IsError = true });
                        onInteractionRecorded?.Invoke(savedId);
                    }
                    throw new TimeoutException(message);
                }
                catch (OperationCanceledException)
                {
                    if (call != null)
                    {
                        if (string.IsNullOrWhiteSpace(call.Failure)) call.Failure = "已取消请求。";
                        string savedId = assistant.TryRecordOtherInteraction(
                            interactionRecordId,
                            null,
                            recordTitle,
                            "已取消",
                            new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                            new AiChatTurn { Role = "assistant", Text = "已取消请求。", IsError = true });
                        onInteractionRecorded?.Invoke(savedId);
                    }
                    throw;
                }
                catch (Exception exception)
                {
                    if (call != null && !string.Equals(call.Stage, "parse-failed", StringComparison.Ordinal))
                    {
                        string reason = AiAssistant.RedactErrorText(exception.Message, apiKey);
                        if (string.IsNullOrWhiteSpace(call.Failure)) call.Failure = reason;
                        string savedId = assistant.TryRecordOtherInteraction(
                            interactionRecordId,
                            null,
                            recordTitle,
                            "请求失败：" + AiAssistant.ShortSummary(reason),
                            new AiChatTurn { Role = "user", Text = prompt, Sent = sent, Call = call },
                            new AiChatTurn { Role = "assistant", Text = "请求失败：" + reason, IsError = true });
                        onInteractionRecorded?.Invoke(savedId);
                    }
                    throw;
                }
            }
        }

        private static string MergeRedactionNotes(string first, string second)
        {
            bool hasFirst = !string.IsNullOrWhiteSpace(first) && first != "无";
            bool hasSecond = !string.IsNullOrWhiteSpace(second) && second != "无";
            if (hasFirst && hasSecond) return first + "；" + second;
            return hasFirst ? first : (hasSecond ? second : "无");
        }
    }
}
