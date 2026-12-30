using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;
using DB2Sheet.Models;
using DB2Sheet.Storage;

namespace DB2Sheet.Services
{
    /// <summary>明确标识审计基础设施失败，批次必须立即停止，不能降级为单个型号不支持。</summary>
    public sealed class AiAuditFailureException : IOException
    {
        /// <summary>保留写审计失败的完整原因，供本轮错误详情显示。</summary>
        public AiAuditFailureException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>组装模型、Skill、对话、审计和三种协议的提问。</summary>
    /// <remarks>
    /// 呼叫模型时先写审计。审计写失败不会发出请求。
    /// 不读取数据库，也不执行返回的 SQL。
    /// </remarks>
    public sealed class AiAssistant
    {
        /// <summary>模型批量检测的默认最大并发数。</summary>
        public const int DefaultProbeParallelism = 6;

        /// <summary>模型检测遇到 HTTP 429 限流时的默认重试退避间隔；仅用于检测单次重试，测试可覆盖缩短等待。</summary>
        internal TimeSpan ProbeRateLimitRetryDelay { get; set; } = TimeSpan.FromMilliseconds(1500);

        private readonly AiChatClient _client = new AiChatClient();
        private readonly AiThinkingMappingStore _thinkingMappings;
        private readonly ILogger _logger;

        /// <summary>创建助手并打开本机存储。</summary>
        /// <param name="paths">本地数据目录。</param>
        /// <param name="logger">日常索引日志。</param>
        public AiAssistant(ApplicationPaths paths, ILogger logger)
        {
            if (paths == null) throw new ArgumentNullException(nameof(paths));
            _logger = logger;
            Models = new AiModelStore(paths);
            _thinkingMappings = new AiThinkingMappingStore(paths);
            Skills = new AiSkillStore(paths);
            Conversations = new AiConversationStore(paths);
            Audit = new AiAuditLog(paths, logger);
            BrowserDataDirectory = paths.WebView2UserDataDirectory;
            ConversationImagesDirectory = paths.AiConversationImagesDirectory;
        }

        /// <summary>模型配置存储。</summary>
        public AiModelStore Models { get; }

        /// <summary>Skill 存储。</summary>
        public AiSkillStore Skills { get; }

        /// <summary>对话存储。</summary>
        public AiConversationStore Conversations { get; }

        /// <summary>审计日志。</summary>
        public AiAuditLog Audit { get; }

        /// <summary>WebView2 用户数据目录。对话页的浏览器缓存写在这里。</summary>
        public string BrowserDataDirectory { get; }

        /// <summary>AI 对话图片缓存目录。按内容 SHA-256 存放压缩图片。</summary>
        public string ConversationImagesDirectory { get; }

        /// <summary>用当前输入做一次提问。测试连接时不带 Skill、页签和系统说明。</summary>
        /// <param name="profile">选中的模型配置。</param>
        /// <param name="apiKey">已经解开的密钥。</param>
        /// <param name="modelName">这次实际调用的型号。</param>
        /// <param name="entry">审计字段。方法会补上哈希、状态和回复。</param>
        /// <param name="history">此前往来。测试时为空。</param>
        /// <param name="systemText">系统说明。测试时为空。</param>
        /// <param name="finalUserText">这一次发给模型的用户消息。</param>
        /// <param name="thinkingLevel">automatic、off、low、medium 或 high。</param>
        /// <param name="callDetails">可选的本机请求详情记录，会收到已脱除消息正文的 API 参数。</param>
        /// <param name="cancellationToken">中断实际 HTTP 请求；取消仍尝试记录结果审计。</param>
        /// <returns>助手回复、可选的 token 计数，以及这次的 HTTP 状态和耗时。</returns>
        /// <exception cref="InvalidOperationException">地址、响应或结果审计失败。</exception>
        /// <remarks>
        /// 发出前的审计在调用方线程上完成。进入等待后，网络、解析和结果审计不回到该线程。
        /// 调用方只在拿到回复后更新界面，后台线程不访问 Excel。
        /// </remarks>
        public Task<AiReply> AskAsync(
            AiModelProfile profile,
            string apiKey,
            string modelName,
            AiAuditEntry entry,
            IList<AiChatTurn> history,
            string systemText,
            string finalUserText,
            string thinkingLevel,
            AiSentCall callDetails,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return AskAsync(profile, apiKey, modelName, entry, history, systemText, finalUserText, thinkingLevel, callDetails, null, cancellationToken);
        }

        /// <summary>用当前输入和可选图片附件做一次提问。仅本轮用户消息附带图片，不重传历史轮次图片。</summary>
        /// <param name="profile">选中的模型配置。</param>
        /// <param name="apiKey">已经解开的密钥。</param>
        /// <param name="modelName">这次实际调用的型号。</param>
        /// <param name="entry">审计字段。方法会补上哈希、状态和回复。</param>
        /// <param name="history">此前往来。历史图片不会重发。</param>
        /// <param name="systemText">系统说明。测试时为空。</param>
        /// <param name="finalUserText">这一次发给模型的用户消息。</param>
        /// <param name="thinkingLevel">automatic、off、low、medium 或 high。</param>
        /// <param name="callDetails">可选的本机请求详情记录，会收到已脱除消息正文和 Base64 图片的 API 参数。</param>
        /// <param name="images">可选的本轮图片附件列表；仅发送带 Base64 内容的项。</param>
        /// <param name="cancellationToken">中断实际 HTTP 请求；取消仍尝试记录结果审计。</param>
        /// <returns>助手回复、可选的 token 计数，以及这次的 HTTP 状态和耗时。</returns>
        public async Task<AiReply> AskAsync(
            AiModelProfile profile,
            string apiKey,
            string modelName,
            AiAuditEntry entry,
            IList<AiChatTurn> history,
            string systemText,
            string finalUserText,
            string thinkingLevel,
            AiSentCall callDetails,
            IList<AiImageAttachment> images,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (string.IsNullOrWhiteSpace(modelName))
                throw new InvalidOperationException("请先选择型号。");

            List<AiChatTurn> turns = new List<AiChatTurn>();
            if (history != null)
            {
                foreach (AiChatTurn item in history)
                {
                    if (item == null) continue;
                    // 仅保留文字历史，避免追问时重复发送旧图 Base64。
                    turns.Add(new AiChatTurn { Role = item.Role, Text = item.Text });
                }
            }

            List<AiImageAttachment> sendImages = images == null
                ? null
                : images.Where(item => item != null && !string.IsNullOrEmpty(item.Base64Data)).ToList();
            bool hasImages = sendImages != null && sendImages.Count > 0;
            turns.Add(new AiChatTurn
            {
                Role = "user",
                Text = finalUserText ?? string.Empty,
                Images = hasImages ? sendImages : null
            });

            AiProtocol protocol = AiProtocolNames.Parse(profile.Protocol);
            IDictionary<string, object> parameters = _thinkingMappings.Resolve(
                profile.Protocol,
                profile.Endpoint,
                modelName.Trim(),
                thinkingLevel);
            AiChatClient.OutboundCall call = _client.Build(
                protocol,
                profile.Endpoint,
                apiKey,
                modelName.Trim(),
                systemText,
                turns,
                parameters);
            int requestBytes = Encoding.UTF8.GetByteCount(call.Body ?? string.Empty);
            string requestHeaders = AiHttpSnapshot.RequestHeaders(call.Url, call.Headers, call.Body);
            string requestBody = AiHttpSnapshot.RedactText(call.Body);
            string requestSha256 = AiAuditLog.Sha256(call.Body);
            if (callDetails != null)
            {
                callDetails.ApiParametersJson = call.ApiParametersJson;
                callDetails.RequestHeaders = requestHeaders;
                callDetails.RequestBody = requestBody;
                callDetails.RequestBytes = requestBytes;
                callDetails.RequestSha256 = requestSha256;
                callDetails.Stage = "constructed";
                callDetails.Failure = null;
            }
            entry.OperationId = string.IsNullOrWhiteSpace(entry.OperationId) ? Guid.NewGuid().ToString("N") : entry.OperationId;
            entry.RequestSha256 = requestSha256;
            entry.RequestHeaders = requestHeaders;
            entry.RequestBody = requestBody;
            entry.RequestBytes = requestBytes;
            entry.RequestStage = "constructed";
            entry.ResponseHeaders = null;
            entry.ResponseBody = null;
            entry.Phase = "pending";
            entry.HttpStatus = null;
            entry.ElapsedMs = null;
            entry.AssistantText = null;
            WriteRequestAudit(entry);

            Stopwatch watch = Stopwatch.StartNew();
            AiChatClient.HttpResult result;
            try
            {
                if (callDetails != null) callDetails.Stage = "sent";
                entry.RequestStage = "sent";
                result = await _client.SendAsync(call, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                watch.Stop();
                entry.Phase = "result";
                entry.ElapsedMs = watch.ElapsedMilliseconds;
                entry.HttpStatus = 0;
                entry.AssistantText = AiTextRedactor.Redact(exception.Message, out string _);
                entry.RequestStage = "network-failed";
                if (callDetails != null)
                {
                    callDetails.Stage = "network-failed";
                    callDetails.Failure = entry.AssistantText;
                    callDetails.HttpStatus = 0;
                    callDetails.ElapsedMs = watch.ElapsedMilliseconds;
                }
                WriteRequestAudit(entry);
                throw;
            }

            watch.Stop();
            string redactedBody = AiHttpSnapshot.RedactText(result.Body);
            string responseHeaders = AiHttpSnapshot.ResponseHeaders(result.Headers);
            entry.Phase = "result";
            entry.ElapsedMs = watch.ElapsedMilliseconds;
            entry.HttpStatus = result.StatusCode;
            entry.ResponseHeaders = responseHeaders;
            entry.ResponseBody = redactedBody;
            if (callDetails != null)
            {
                callDetails.ResponseHeaders = responseHeaders;
                callDetails.ResponseBody = redactedBody;
                callDetails.HttpStatus = result.StatusCode;
                callDetails.ElapsedMs = watch.ElapsedMilliseconds;
                callDetails.Stage = "received";
            }
            if (result.StatusCode < 200 || result.StatusCode >= 300)
            {
                entry.AssistantText = AiTextRedactor.Redact(_client.ReadError(redactedBody), out string _);
                entry.RequestStage = "http-error";
                if (callDetails != null)
                {
                    callDetails.Stage = "http-error";
                    callDetails.Failure = entry.AssistantText;
                }
                WriteRequestAudit(entry);
                string message = "模型请求失败（HTTP " + result.StatusCode.ToString() + "）。" + entry.AssistantText;
                if (hasImages && (result.StatusCode == 400 || result.StatusCode == 422))
                    message += Environment.NewLine + "（若当前模型不支持图片输入，请切换支持视觉的模型后重试。）";
                throw new InvalidOperationException(message);
            }

            string reply;
            try
            {
                reply = _client.ReadReply(protocol, result.Body);
            }
            catch (Exception exception)
            {
                entry.AssistantText = redactedBody;
                entry.RequestStage = "parse-failed";
                if (callDetails != null)
                {
                    callDetails.Stage = "parse-failed";
                    callDetails.Failure = AiHttpSnapshot.RedactText(exception.Message);
                }
                WriteRequestAudit(entry);
                throw new InvalidOperationException(exception.Message, exception);
            }

            entry.AssistantText = reply;
            entry.RequestStage = "completed";
            if (callDetails != null)
            {
                callDetails.Stage = "completed";
                callDetails.Failure = null;
            }
            AiReply usage = _client.ReadUsage(protocol, result.Body);
            try
            {
                WriteRequestAudit(entry);
            }
            catch (Exception logException)
            {
                throw new AiAuditFailureException(
                    "模型已返回，但审计日志写入失败。回复如下：" + Environment.NewLine + reply,
                    logException);
            }

            return new AiReply
            {
                Text = reply,
                InputTokens = usage.InputTokens,
                OutputTokens = usage.OutputTokens,
                HttpStatus = result.StatusCode,
                ElapsedMs = watch.ElapsedMilliseconds
            };
        }

        /// <summary>为所有请求审计失败添加稳定类型；调用方不得把它当成厂商或型号失败。</summary>
        private void WriteRequestAudit(AiAuditEntry entry)
        {
            try
            {
                Audit.Write(entry);
            }
            catch (Exception exception)
            {
                throw new AiAuditFailureException("AI 审计日志写入失败，已终止请求流程。", exception);
            }
        }

        /// <summary>向厂商拉取型号列表。</summary>
        /// <param name="protocol">协议。</param>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <param name="apiKey">明文密钥。</param>
        /// <param name="cancellationToken">中断当前请求与后续分页；清单读取取消以取消异常结束。</param>
        /// <returns>型号列表。</returns>
        /// <remarks>不写审计。测试窗体在随后的探测对话里写。</remarks>
        public Task<IReadOnlyList<string>> ListModelsAsync(AiProtocol protocol, string endpoint, string apiKey,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return _client.ListModelsAsync(protocol, endpoint, apiKey, cancellationToken);
        }

        /// <summary>按完整清单受限并发检测基础聊天（默认最多 <see cref="DefaultProbeParallelism"/> 并发）；优先使用 off 思考强度并在参数拒绝时回退 automatic。</summary>
        /// <param name="profile">本轮连接参数；调用期间调用方不得修改。</param>
        /// <param name="apiKey">本轮明文密钥，仅用于网络认证。</param>
        /// <param name="ids">本轮已完整读取的型号清单，由调用方在同一可取消进度中直接交付。</param>
        /// <param name="progress">可选进度接收者；调用方负责切回 UI 线程。</param>
        /// <param name="cancellationToken">真实取消当前 HTTP 请求；返回已完成项与其余未检测项。</param>
        /// <returns>按原始清单顺序排列的全量结果与仅驻留内存的完整异常；本机审计失败终止批次。</returns>
        public Task<AiModelProbeBatchResult> ProbeModelsAsync(AiModelProfile profile, string apiKey,
            IReadOnlyList<string> ids, IProgress<OperationProgress> progress, CancellationToken cancellationToken)
        {
            return ProbeModelsAsync(profile, apiKey, ids, progress, cancellationToken, DefaultProbeParallelism);
        }

        /// <summary>按完整清单受限并发检测基础聊天；不保存、不携带业务上下文、不按名称筛选，结束后按原始清单顺序单次写入「其他」历史记录。</summary>
        /// <param name="profile">本轮连接参数；调用期间调用方不得修改。</param>
        /// <param name="apiKey">本轮明文密钥，仅用于网络认证。</param>
        /// <param name="ids">本轮已完整读取的型号清单，由调用方在同一可取消进度中直接交付。</param>
        /// <param name="progress">可选进度接收者；调用方负责切回 UI 线程。</param>
        /// <param name="cancellationToken">真实取消当前与待排队的 HTTP 请求；返回已完成项与其余未检测项。</param>
        /// <param name="maxParallelism">最大并发检测数，小于 1 时按 1 处理。</param>
        /// <returns>按原始清单顺序排列的全量结果与仅驻留内存的完整异常；本机审计或思考映射配置失败终止批次。</returns>
        public async Task<AiModelProbeBatchResult> ProbeModelsAsync(AiModelProfile profile, string apiKey,
            IReadOnlyList<string> ids, IProgress<OperationProgress> progress, CancellationToken cancellationToken,
            int maxParallelism)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (ids == null || ids.Count == 0) throw new ArgumentException("接口没有返回型号。", nameof(ids));
            int parallelism = Math.Max(1, maxParallelism);
            AiModelProbeBatchResult batch = new AiModelProbeBatchResult();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in ids)
            {
                if (!string.IsNullOrWhiteSpace(id) && seen.Add(id.Trim()))
                    batch.Results.Add(new AiModelCheckResult { ModelId = id.Trim(), Status = "untested" });
            }
            if (batch.Results.Count == 0)
                return batch;

            int passed = 0;
            int failed = 0;
            int total = batch.Results.Count;
            if (cancellationToken.IsCancellationRequested)
            {
                batch.Cancelled = true;
                ReportProbeProgress(progress, batch, null, null, passed, failed, TimeSpan.Zero, true);
                return batch;
            }

            // 启动并发 worker 前先校验一次思考映射配置，避免配置损坏或 I/O 故障对几十个型号重复报错。
            try
            {
                _thinkingMappings.Resolve(profile.Protocol, profile.Endpoint, batch.Results[0].ModelId, AiThinkingLevels.Off);
            }
            catch (Exception exception)
            {
                batch.FatalError = exception;
                ReportProbeProgress(progress, batch, null, null, passed, failed, TimeSpan.Zero, true);
                return batch;
            }

            string recordTitle = string.IsNullOrWhiteSpace(profile.DisplayName)
                ? "模型检测"
                : "模型检测：" + profile.DisplayName.Trim();
            ProbeTurnPair[] recordedTurns = new ProbeTurnPair[total];
            object stateLock = new object();
            Stopwatch watch = Stopwatch.StartNew();

            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (SemaphoreSlim semaphore = new SemaphoreSlim(parallelism, parallelism))
            {
                Task[] workers = batch.Results.Select((check, index) => Task.Run(async () =>
                {
                    try
                    {
                        await semaphore.WaitAsync(linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    try
                    {
                        if (linked.IsCancellationRequested) return;

                        List<AiSentSection> sent = new List<AiSentSection>
                        {
                            new AiSentSection
                            {
                                Kind = AiSentSection.Question,
                                Title = "检测提示词",
                                Body = AiPrompt.ProbeText
                            }
                        };
                        AiSentCall call = null;
                        bool hasOffParameters;
                        try
                        {
                            hasOffParameters = _thinkingMappings.Resolve(
                                profile.Protocol, profile.Endpoint, check.ModelId, AiThinkingLevels.Off).Count > 0;
                        }
                        catch (Exception exception)
                        {
                            bool firstFatal;
                            string reason = RedactErrorText(exception.Message, apiKey);
                            lock (stateLock)
                            {
                                firstFatal = batch.FatalError == null;
                                if (firstFatal) batch.FatalError = exception;
                                recordedTurns[index] = new ProbeTurnPair(
                                    new AiChatTurn
                                    {
                                        Role = "user",
                                        Text = AiPrompt.ProbeText,
                                        Sent = sent,
                                        Call = CreateCallSnapshot(profile, check.ModelId, AiThinkingLevels.Off)
                                    },
                                    new AiChatTurn { Role = "assistant", Text = "检测中止：" + reason, IsError = true });
                                if (recordedTurns[index].User.Call != null)
                                    recordedTurns[index].User.Call.Failure = reason;
                            }
                            if (firstFatal) linked.Cancel();
                            return;
                        }

                        try
                        {
                            ProbeAttemptResult outcome = await ExecuteProbeWithFallbackAsync(
                                profile, apiKey, check.ModelId, hasOffParameters, linked.Token).ConfigureAwait(false);
                            call = outcome.Call;
                            AiReply reply = outcome.Reply;
                            check.Status = "passed";
                            check.CheckedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                            lock (stateLock)
                            {
                                passed++;
                                recordedTurns[index] = new ProbeTurnPair(
                                    new AiChatTurn { Role = "user", Text = AiPrompt.ProbeText, Sent = sent, Call = call },
                                    new AiChatTurn
                                    {
                                        Role = "assistant",
                                        Text = reply == null ? string.Empty : reply.Text,
                                        InputTokens = reply == null ? (int?)null : reply.InputTokens,
                                        OutputTokens = reply == null ? (int?)null : reply.OutputTokens,
                                        IsError = false
                                    });
                                ReportProbeProgress(progress, batch, check.ModelId, "通过", passed, failed, watch.Elapsed, false);
                            }
                        }
                        catch (ProbeAttemptException attemptError)
                        {
                            call = attemptError.Call;
                            Exception exception = attemptError.InnerException;
                            if (exception is OperationCanceledException)
                            {
                                if (!cancellationToken.IsCancellationRequested)
                                    return;
                                if (call != null && string.IsNullOrWhiteSpace(call.Failure))
                                    call.Failure = "已取消检测。";
                                lock (stateLock)
                                {
                                    batch.Cancelled = true;
                                    recordedTurns[index] = new ProbeTurnPair(
                                        new AiChatTurn { Role = "user", Text = AiPrompt.ProbeText, Sent = sent, Call = call },
                                        new AiChatTurn { Role = "assistant", Text = "已取消检测。", IsError = true });
                                }
                            }
                            else if (IsFatalProbeException(exception))
                            {
                                string reason = RedactErrorText(exception.Message, apiKey);
                                if (call != null && string.IsNullOrWhiteSpace(call.Failure))
                                    call.Failure = reason;
                                bool shouldCancel;
                                lock (stateLock)
                                {
                                    shouldCancel = batch.FatalError == null;
                                    if (shouldCancel) batch.FatalError = exception;
                                    recordedTurns[index] = new ProbeTurnPair(
                                        new AiChatTurn { Role = "user", Text = AiPrompt.ProbeText, Sent = sent, Call = call },
                                        new AiChatTurn { Role = "assistant", Text = "检测中止：" + reason, IsError = true });
                                }
                                if (shouldCancel) linked.Cancel();
                            }
                            else
                            {
                                check.Status = "failed";
                                string reason = RedactErrorText(exception.Message, apiKey);
                                check.Reason = reason.Length > 300 ? reason.Substring(0, 300) : reason;
                                if (call != null && string.IsNullOrWhiteSpace(call.Failure))
                                    call.Failure = check.Reason;
                                check.CheckedUtc = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                                lock (stateLock)
                                {
                                    batch.Failures[check.ModelId] = exception;
                                    failed++;
                                    recordedTurns[index] = new ProbeTurnPair(
                                        new AiChatTurn { Role = "user", Text = AiPrompt.ProbeText, Sent = sent, Call = call },
                                        new AiChatTurn { Role = "assistant", Text = "检测失败：" + check.Reason, IsError = true });
                                    ReportProbeProgress(progress, batch, check.ModelId, "失败", passed, failed, watch.Elapsed, false);
                                }
                            }
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                })).ToArray();

                await Task.WhenAll(workers).ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested && batch.FatalError == null)
                batch.Cancelled = true;

            List<AiChatTurn> allTurns = new List<AiChatTurn>(total * 2);
            foreach (ProbeTurnPair pair in recordedTurns)
            {
                if (pair == null) continue;
                allTurns.Add(pair.User);
                allTurns.Add(pair.Assistant);
            }
            if (allTurns.Count > 0)
            {
                string suffix = batch.FatalError != null ? "已中止" : batch.Cancelled ? "已取消" : null;
                string subtitle = FormatProbeSubtitle(passed, failed, total, suffix);
                TryRecordOtherInteractions(null, null, recordTitle, subtitle, allTurns);
            }

            ReportProbeProgress(progress, batch, null, null, passed, failed, watch.Elapsed, true);
            return batch;
        }

        /// <summary>先按 off 档检测；若命中非空 off 参数且被 HTTP 400/422 拒绝，自动回退 automatic 重试一次。</summary>
        private async Task<ProbeAttemptResult> ExecuteProbeWithFallbackAsync(
            AiModelProfile profile, string apiKey, string modelId, bool hasOffParameters, CancellationToken cancellationToken)
        {
            try
            {
                return await ExecuteProbeAttemptAsync(profile, apiKey, modelId, AiThinkingLevels.Off, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ProbeAttemptException firstError)
            {
                Exception cause = firstError.InnerException;
                bool canFallback = hasOffParameters
                    && !cancellationToken.IsCancellationRequested
                    && !(cause is OperationCanceledException)
                    && !IsFatalProbeException(cause)
                    && firstError.Call != null
                    && (firstError.Call.HttpStatus == 400 || firstError.Call.HttpStatus == 422);
                if (!canFallback)
                    throw;

                return await ExecuteProbeAttemptAsync(profile, apiKey, modelId, AiThinkingLevels.Automatic, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>执行单档位探测请求；遇到 HTTP 429 限流时按可控取消短退避重试一次。</summary>
        private async Task<ProbeAttemptResult> ExecuteProbeAttemptAsync(
            AiModelProfile profile, string apiKey, string modelId, string thinkingLevel, CancellationToken cancellationToken)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                AiSentCall call = CreateCallSnapshot(profile, modelId, thinkingLevel);
                AiAuditEntry entry = new AiAuditEntry
                {
                    Action = "model.test",
                    ModelDisplayName = AiModelCaption.Audit(profile.DisplayName, modelId),
                    Protocol = profile.Protocol,
                    Endpoint = AiEndpoints.Describe(profile.Endpoint),
                    UserText = AiPrompt.ProbeText,
                    Redaction = "无",
                    HasTab = false,
                    Detail = "基础聊天检测，不含业务文本。"
                };
                try
                {
                    AiReply reply = await AskAsync(profile, apiKey, modelId, entry, null, null, entry.UserText,
                        thinkingLevel, call, cancellationToken).ConfigureAwait(false);
                    return new ProbeAttemptResult(call, reply);
                }
                catch (Exception exception)
                {
                    bool canRetry429 = attempt == 0
                        && !cancellationToken.IsCancellationRequested
                        && !(exception is OperationCanceledException)
                        && !IsFatalProbeException(exception)
                        && call != null
                        && call.HttpStatus == 429;
                    if (!canRetry429)
                        throw new ProbeAttemptException(call, exception);

                    if (ProbeRateLimitRetryDelay > TimeSpan.Zero)
                    {
                        try
                        {
                            await Task.Delay(ProbeRateLimitRetryDelay, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException cancelException)
                        {
                            throw new ProbeAttemptException(call, cancelException);
                        }
                    }
                }
            }

            throw new InvalidOperationException("模型检测重试流程异常结束。");
        }

        /// <summary>判断是否为审计、文件系统或权限等必须立即中止整批检测的致命异常。</summary>
        private static bool IsFatalProbeException(Exception exception)
        {
            return exception is IOException
                || exception is UnauthorizedAccessException
                || exception is System.Security.SecurityException;
        }

        /// <summary>报告本轮累计结果，不将未检测项或取消计作型号失败。</summary>
        private static void ReportProbeProgress(IProgress<OperationProgress> progress, AiModelProbeBatchResult batch,
            string modelId, string outcome, int passed, int failed, TimeSpan elapsed, bool finished)
        {
            if (progress == null) return;
            int completed = passed + failed;
            string tail = modelId == null
                ? string.Empty
                : "，" + modelId + (string.IsNullOrEmpty(outcome) ? string.Empty : "（" + outcome + "）");
            progress.Report(new OperationProgress
            {
                Stage = !finished ? OperationStage.Executing : batch.FatalError != null ? OperationStage.Failed
                    : batch.Cancelled ? OperationStage.Cancelled : OperationStage.Completed,
                Message = string.Format("已检测 {0} / {1}，通过 {2}，失败 {3}{4}", completed, batch.Results.Count,
                    passed, failed, tail),
                TotalTasks = batch.Results.Count,
                CurrentTask = completed,
                SucceededTasks = passed,
                FailedTasks = failed,
                SkippedTasks = finished ? batch.Results.Count - completed : 0,
                Percent = batch.Results.Count == 0 ? 0 : completed * 100 / batch.Results.Count,
                Elapsed = elapsed
            });
        }

        private sealed class ProbeTurnPair
        {
            public ProbeTurnPair(AiChatTurn user, AiChatTurn assistant)
            {
                User = user;
                Assistant = assistant;
            }

            public AiChatTurn User { get; }
            public AiChatTurn Assistant { get; }
        }

        private sealed class ProbeAttemptResult
        {
            public ProbeAttemptResult(AiSentCall call, AiReply reply)
            {
                Call = call;
                Reply = reply;
            }

            public AiSentCall Call { get; }
            public AiReply Reply { get; }
        }

        private sealed class ProbeAttemptException : Exception
        {
            public ProbeAttemptException(AiSentCall call, Exception innerException)
                : base(innerException == null ? string.Empty : innerException.Message, innerException)
            {
                Call = call;
            }

            public AiSentCall Call { get; }
        }

        /// <summary>记下一条不含正文以外字段的本地动作。</summary>
        /// <param name="action">动作名。</param>
        /// <param name="detail">补充说明。</param>
        /// <param name="conversationId">对话标识，可为空。</param>
        /// <param name="conversationTitle">对话标题，可为空。</param>
        public void WriteAction(string action, string detail, string conversationId, string conversationTitle)
        {
            Audit.Write(new AiAuditEntry
            {
                Action = action,
                Detail = detail,
                ConversationId = conversationId,
                ConversationTitle = conversationTitle,
                OperationId = Guid.NewGuid().ToString("N")
            });
        }

        /// <summary>构造不包含明文密钥的调用详情快照骨架。</summary>
        /// <param name="profile">模型配置。</param>
        /// <param name="modelId">本次实际调用的型号。</param>
        /// <param name="thinkingLevel">本次思考强度稳定值。</param>
        /// <returns>供 <see cref="AskAsync"/> 填充请求/响应快照的实例。</returns>
        public static AiSentCall CreateCallSnapshot(AiModelProfile profile, string modelId, string thinkingLevel)
        {
            if (profile == null) return null;
            return new AiSentCall
            {
                Url = AiChatClient.ChatUrl(
                    AiProtocolNames.Parse(profile.Protocol),
                    profile.Endpoint,
                    modelId),
                Protocol = profile.Protocol,
                ModelDisplayName = profile.DisplayName,
                ModelId = modelId,
                ThinkingLevel = thinkingLevel,
                SentUtc = DateTime.UtcNow.ToString("o")
            };
        }

        /// <summary>对异常或错误说明执行密钥替换与文本脱敏，并压平换行。</summary>
        /// <param name="text">原始错误文本。</param>
        /// <param name="apiKey">当前明文密钥，可为空。</param>
        /// <returns>脱敏后的单行说明。</returns>
        public static string RedactErrorText(string text, string apiKey)
        {
            string value = text ?? string.Empty;
            if (!string.IsNullOrEmpty(apiKey))
                value = value.Replace(apiKey, "[REDACTED]");
            value = AiTextRedactor.Redact(value, out string _);
            return value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        /// <summary>截取用于列表副标题的简短单行摘要，避免拆开代理对。</summary>
        /// <param name="text">原始文本。</param>
        /// <param name="maxLength">最大 UTF-16 字符数。</param>
        /// <returns>截断后的单行摘要。</returns>
        public static string ShortSummary(string text, int maxLength = 48)
        {
            return AiConversationKinds.ShortSummary(text, maxLength);
        }

        /// <summary>尽力将非对话大模型交互写入「其他」历史记录；失败仅记警告日志，不阻断主业务流程。</summary>
        /// <param name="recordId">已有聚合记录标识，可为空。</param>
        /// <param name="sourceKey">场景聚合键，可为空。</param>
        /// <param name="title">记录标题。</param>
        /// <param name="subtitle">列表摘要。</param>
        /// <param name="userTurn">用户轮次。</param>
        /// <param name="assistantTurn">助手回复或失败轮次。</param>
        /// <returns>成功落盘后的记录标识；失败时保留传入的 <paramref name="recordId"/>。</returns>
        /// <remarks>AI 审计日志仍由 <see cref="AskAsync"/> 强制写盘失败即中断；此处仅为次要历史展示记录，故吞异常并记警告。</remarks>
        public string TryRecordOtherInteraction(
            string recordId,
            string sourceKey,
            string title,
            string subtitle,
            AiChatTurn userTurn,
            AiChatTurn assistantTurn)
        {
            try
            {
                AiConversation saved = Conversations.RecordOtherInteraction(
                    recordId,
                    sourceKey,
                    title,
                    subtitle,
                    userTurn,
                    assistantTurn);
                return saved == null ? recordId : saved.Id;
            }
            catch (Exception exception)
            {
                // 次要历史展示记录写盘失败不得阻断命名、自动标题或模型检测主流程，审计强边界不受影响。
                try
                {
                    _logger?.Write(
                        LogSeverity.Warning,
                        "记录 AI 其他历史交互失败：" + exception.Message,
                        null,
                        exception,
                        null);
                }
                catch (Exception)
                {
                    // 诊断日志写入失败不影响主流程。
                }
                return recordId;
            }
        }

        /// <summary>尽力将非对话大模型交互批量写入「其他」历史记录；失败仅记警告日志，不阻断主业务流程。</summary>
        /// <param name="recordId">已有聚合记录标识，可为空。</param>
        /// <param name="sourceKey">场景聚合键，可为空。</param>
        /// <param name="title">记录标题。</param>
        /// <param name="subtitle">列表摘要。</param>
        /// <param name="turns">待按顺序追加的轮次集合。</param>
        /// <returns>成功落盘后的记录标识；失败时保留传入的 <paramref name="recordId"/>。</returns>
        /// <remarks>AI 审计日志仍由 <see cref="AskAsync"/> 强制写盘失败即中断；此处仅为次要历史展示记录，故吞异常并记警告。</remarks>
        public string TryRecordOtherInteractions(
            string recordId,
            string sourceKey,
            string title,
            string subtitle,
            IList<AiChatTurn> turns)
        {
            try
            {
                AiConversation saved = Conversations.RecordOtherInteractions(
                    recordId,
                    sourceKey,
                    title,
                    subtitle,
                    turns);
                return saved == null ? recordId : saved.Id;
            }
            catch (Exception exception)
            {
                // 次要历史展示记录写盘失败不得阻断命名、自动标题或模型检测主流程，审计强边界不受影响。
                try
                {
                    _logger?.Write(
                        LogSeverity.Warning,
                        "记录 AI 其他历史交互失败：" + exception.Message,
                        null,
                        exception,
                        null);
                }
                catch (Exception)
                {
                    // 诊断日志写入失败不影响主流程。
                }
                return recordId;
            }
        }

        private static string FormatProbeSubtitle(int passed, int failed, int total, string suffix)
        {
            string summary = string.Format("通过 {0} / 失败 {1}（共 {2}）", passed, failed, total);
            return string.IsNullOrEmpty(suffix) ? summary : summary + "，" + suffix;
        }

        /// <summary>结束全部尚未归档的对话：没有消息且标题为「新对话」的普通对话直接删除，其余（含只读「其他」记录）归档并写审计。</summary>
        /// <remarks>不依赖 UI 控件。查询窗未创建右侧 AI 面板时也可直接调用以维持会话边界一致。</remarks>
        public void EndOpenConversations()
        {
            EndOpenConversations(null);
        }

        /// <summary>将 WebView2 等界面组件初始化异常写入应用日志，供排查现场环境问题；日志自身失败不二次抛出。</summary>
        /// <param name="message">错误上下文说明。</param>
        /// <param name="exception">原始异常对象。</param>
        internal void LogBrowserError(string message, Exception exception)
        {
            if (exception == null) return;
            try
            {
                _logger?.Write(LogSeverity.Error, message ?? exception.Message, null, exception);
            }
            catch (Exception)
            {
                // 日志写入失败不得掩盖原始界面报错或引发二次崩溃。
            }
        }

        /// <summary>结束全部尚未归档的对话，并在每条记录处理完成后执行回调以便宿主同步清理界面状态。</summary>
        /// <param name="onClosed">可选回调，参数为已删除或归档的记录标识。</param>
        /// <remarks>调用方须确保回调符合自身线程要求（UI 状态清理须在界面线程执行）。</remarks>
        public void EndOpenConversations(Action<string> onClosed)
        {
            List<AiConversationSummary> open = new List<AiConversationSummary>();
            foreach (AiConversationSummary summary in Conversations.GetSummaries())
            {
                if (summary != null && !summary.Archived)
                    open.Add(summary);
            }

            foreach (AiConversationSummary conversation in open)
            {
                bool drop = AiConversationKinds.ShouldDropEmptyOnClose(
                    conversation.Kind,
                    conversation.MessageCount,
                    conversation.Title);
                if (drop)
                {
                    Conversations.Delete(conversation.Id);
                    WriteAction(
                        "conversation.delete",
                        "title=" + conversation.Title + "\r\nmessages=" + conversation.MessageCount.ToString(),
                        conversation.Id,
                        conversation.Title);
                }
                else
                {
                    Conversations.SetArchived(conversation.Id, true);
                    WriteAction("conversation.archive", "title=" + conversation.Title, conversation.Id, conversation.Title);
                }

                onClosed?.Invoke(conversation.Id);
            }
        }

        /// <summary>拼出这一次用户消息，带上数据库类型和当前页签。正文来自嵌入的提示词。</summary>
        /// <param name="dialect">数据库类型说明。</param>
        /// <param name="hasTab">是否有打开的页签。</param>
        /// <param name="tabName">页签名称。</param>
        /// <param name="tabSql">已经脱敏的页签全文。</param>
        /// <param name="userText">已经脱敏的用户输入。</param>
        /// <param name="context">已经脱敏的额外引用。没有时为空。</param>
        /// <returns>发给模型的用户消息。</returns>
        public static string ComposeUserMessage(string dialect, bool hasTab, string tabName, string tabSql, string userText, string context)
        {
            return AiPrompt.User(dialect, hasTab, tabName, tabSql, userText, context);
        }

        /// <summary>把 Skill 接到系统说明后面。没有 Skill 时只返回已填入模型信息的系统说明。</summary>
        /// <param name="modelId">对话里选中的子型号。</param>
        /// <param name="skillName">Skill 名称。</param>
        /// <param name="skillBody">Skill 正文。</param>
        /// <returns>请求里的系统说明。子型号已经写入，不会留下未替换的占位。</returns>
        public static string ComposeSystem(string modelId, string skillName, string skillBody)
        {
            string system = AiPrompt.SystemText(modelId);
            if (string.IsNullOrWhiteSpace(skillBody)) return system;
            return system + "\r\n\r\n" + AiPrompt.Skill(skillName, skillBody);
        }

        /// <summary>把 Skill 接到带模型配置显示名、子型号和思考强度的系统说明后面。</summary>
        /// <param name="modelDisplayName">模型配置显示名。</param>
        /// <param name="modelId">对话里选中的子型号。</param>
        /// <param name="thinkingLevel">自动、低、中或高。</param>
        /// <param name="skillName">Skill 名称。</param>
        /// <param name="skillBody">Skill 正文。</param>
        /// <returns>已填入本次模型信息和可选 Skill 的系统说明。</returns>
        public static string ComposeSystem(
            string modelDisplayName,
            string modelId,
            string thinkingLevel,
            string skillName,
            string skillBody)
        {
            string system = AiPrompt.SystemText(modelDisplayName, modelId, thinkingLevel);
            if (string.IsNullOrWhiteSpace(skillBody)) return system;
            return system + "\r\n\r\n" + AiPrompt.Skill(skillName, skillBody);
        }

        /// <summary>把此前往来收成审计可读的文本。</summary>
        /// <param name="history">已保存的往来。</param>
        /// <returns>多行文本。没有往来时为空。</returns>
        public static string FormatHistory(IList<AiChatTurn> history)
        {
            if (history == null || history.Count == 0) return string.Empty;
            StringBuilder builder = new StringBuilder();
            foreach (AiChatTurn turn in history)
            {
                if (turn == null) continue;
                builder.Append(turn.Role ?? "user").AppendLine(":");
                builder.AppendLine(turn.Text ?? string.Empty);
            }

            return builder.ToString();
        }

        /// <summary>从末尾截取看得见的问答，供生成标题。不含发送快照。</summary>
        /// <param name="messages">已保存的往来。</param>
        /// <param name="maxChars">最多保留的字符数。</param>
        /// <returns>近期问答。没有往来时为空。</returns>
        /// <remarks>标题请求单独计费，所以只带截断后的可见文字，不带 SQL、Skill 和引用。</remarks>
        public static string RecentVisible(IList<AiChatTurn> messages, int maxChars)
        {
            if (messages == null || messages.Count == 0 || maxChars <= 0) return string.Empty;
            List<string> parts = new List<string>();
            int used = 0;
            for (int index = messages.Count - 1; index >= 0; index--)
            {
                AiChatTurn turn = messages[index];
                if (turn == null) continue;
                string role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "助手" : "用户";
                string block = role + "：\r\n" + (turn.Text ?? string.Empty);
                if (parts.Count > 0 && used + block.Length > maxChars)
                    break;
                if (block.Length > maxChars)
                    block = block.Substring(block.Length - maxChars);
                parts.Add(block);
                used += block.Length;
                if (used >= maxChars) break;
            }

            parts.Reverse();
            return string.Join("\r\n\r\n", parts);
        }

    }
}
