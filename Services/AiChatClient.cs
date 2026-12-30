using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>检查并描述用户填写的模型地址。查询参数值不进入说明。</summary>
    public static class AiEndpoints
    {
        private static readonly HashSet<string> SecretQueryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "key", "api_key", "apikey", "api-key", "access_token", "token", "secret", "password", "pwd"
        };

        /// <summary>拒绝不是 http(s)、或把密钥写在地址里的输入。</summary>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <exception cref="ArgumentException">地址不能用。</exception>
        public static void EnsureUsable(string endpoint)
        {
            if (!Uri.TryCreate((endpoint ?? string.Empty).Trim(), UriKind.Absolute, out Uri uri))
                throw new ArgumentException("接口地址必须是完整的 http 或 https 地址。");
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("接口地址只允许 http 或 https。");
            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw new ArgumentException("请把密钥填在密钥框里，不要写进地址。");
        }

        /// <summary>给审计日志用的主机、路径和查询参数名。</summary>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <returns>不含查询参数值的说明。地址无法解析时返回脱敏后的原文。</returns>
        public static string Describe(string endpoint)
        {
            if (!Uri.TryCreate((endpoint ?? string.Empty).Trim(), UriKind.Absolute, out Uri uri))
                return AiTextRedactor.Redact(endpoint, out string _);
            string names = string.Join(",", QueryNames(uri));
            return uri.Host + uri.AbsolutePath + (names.Length == 0 ? string.Empty : " query=" + names);
        }

        /// <summary>去掉查询串里的密钥参数，保留 api-version 这类普通参数。</summary>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <returns>可以实际请求的地址。</returns>
        public static string StripSecretQuery(string endpoint)
        {
            Uri uri = new Uri(endpoint.Trim());
            if (string.IsNullOrEmpty(uri.Query))
                return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            List<string> kept = new List<string>();
            string query = uri.Query.TrimStart('?');
            foreach (string pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = pair;
                int separator = pair.IndexOf('=');
                if (separator >= 0)
                    name = pair.Substring(0, separator);
                if (SecretQueryNames.Contains(Uri.UnescapeDataString(name)))
                    continue;
                kept.Add(pair);
            }

            string path = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return kept.Count == 0 ? path : path + "?" + string.Join("&", kept);
        }

        private static IEnumerable<string> QueryNames(Uri uri)
        {
            if (string.IsNullOrEmpty(uri.Query)) yield break;
            string query = uri.Query.TrimStart('?');
            foreach (string pair in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int separator = pair.IndexOf('=');
                string name = separator >= 0 ? pair.Substring(0, separator) : pair;
                yield return Uri.UnescapeDataString(name);
            }
        }
    }

    /// <summary>按三种协议把已经拼好的消息发给用户指定的地址。</summary>
    /// <remarks>
    /// 不知道数据库连接。调用方负责脱敏，并在发送前写好审计日志。
    /// 副作用：首次使用时向进程级 <see cref="ServicePointManager.SecurityProtocol"/> 追加 TLS 1.2/1.3，
    /// 并只增不减地提升进程级默认连接上限与目标主机 <see cref="ServicePoint.ConnectionLimit"/>，以支持并发检测请求。
    /// Excel 不是新版 .NET 应用，默认只协商老协议且同主机默认并发上限较低。
    /// </remarks>
    public sealed class AiChatClient
    {
        private const SecurityProtocolType Tls12 = (SecurityProtocolType)3072;
        private const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;
        private const int MinimumConnectionLimit = 16;
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(120) };
        private static readonly HashSet<string> ProtectedParameterNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "model", "messages", "system", "contents", "systeminstruction", "prompt", "input",
            "authorization", "xapikey", "apikey", "key", "accesstoken", "token", "password",
            "secret", "secretkey", "credential"
        };
        private static readonly HashSet<string> ContentOrSecretParameterNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "messages", "system", "contents", "systeminstruction", "prompt", "input",
            "authorization", "xapikey", "apikey", "key", "accesstoken", "token", "password",
            "secret", "secretkey", "credential"
        };

        static AiChatClient()
        {
            // 只增不减；当前系统不支持的协议会抛 NotSupportedException，此时保留已有设置即可，真正的失败由请求报错说明。
            foreach (SecurityProtocolType protocol in new[] { Tls12, Tls13 })
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= protocol;
                }
                catch (NotSupportedException)
                {
                }
            }

            if (ServicePointManager.DefaultConnectionLimit < MinimumConnectionLimit)
                ServicePointManager.DefaultConnectionLimit = MinimumConnectionLimit;
        }

        /// <summary>为每次 JSON 编解码创建独立实例，避免并发请求共享非线程安全的序列化器。</summary>
        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        /// <summary>只增不减地提升目标主机的 <see cref="ServicePoint.ConnectionLimit"/>，覆盖此前已创建的连接点。</summary>
        private static void EnsureConnectionLimit(Uri uri)
        {
            if (uri == null) return;
            try
            {
                ServicePoint point = ServicePointManager.FindServicePoint(uri);
                if (point.ConnectionLimit < MinimumConnectionLimit)
                    point.ConnectionLimit = MinimumConnectionLimit;
            }
            catch (Exception)
            {
                // 调整单主机连接上限属于性能增强，失败不阻断正常请求。
            }
        }

        /// <summary>一次尚未发出的 HTTP 调用。标头里的密钥不会写入审计日志。</summary>
        public sealed class OutboundCall
        {
            /// <summary>实际请求地址。</summary>
            public string Url { get; set; }

            /// <summary>请求头。值可能含密钥，只用于发送。</summary>
            public List<KeyValuePair<string, string>> Headers { get; set; }

            /// <summary>请求体 JSON。</summary>
            public string Body { get; set; }

            /// <summary>剔除消息正文和认证信息后，可显示在请求详情中的 API 参数 JSON。</summary>
            public string ApiParametersJson { get; set; }
        }

        /// <summary>模型返回的 HTTP 结果。正文尚未解析。</summary>
        public sealed class HttpResult
        {
            /// <summary>创建结果。</summary>
            /// <param name="statusCode">HTTP 状态码。</param>
            /// <param name="body">响应正文。</param>
            /// <param name="headers">响应头与内容头。</param>
            public HttpResult(int statusCode, string body, IList<KeyValuePair<string, string>> headers)
            {
                StatusCode = statusCode;
                Body = body ?? string.Empty;
                Headers = headers ?? new List<KeyValuePair<string, string>>();
            }

            /// <summary>HTTP 状态码。</summary>
            public int StatusCode { get; }

            /// <summary>响应正文。</summary>
            public string Body { get; }

            /// <summary>服务端响应头，按返回集合顺序保存。</summary>
            public IList<KeyValuePair<string, string>> Headers { get; }
        }

        /// <summary>按协议拼出请求。不访问网络。</summary>
        /// <param name="protocol">三种协议之一。</param>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <param name="apiKey">本次请求的明文密钥。</param>
        /// <param name="modelName">模型名。</param>
        /// <param name="systemText">系统说明。测试请求可以为空。</param>
        /// <param name="turns">user 与 assistant 往来，最后一轮是本次用户消息。</param>
        /// <param name="additionalParameters">已经通过用户映射配置验证的非内容请求参数。</param>
        /// <returns>待发送的调用。</returns>
        public OutboundCall Build(
            AiProtocol protocol,
            string endpoint,
            string apiKey,
            string modelName,
            string systemText,
            IList<AiChatTurn> turns,
            IDictionary<string, object> additionalParameters = null)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("请先填写密钥。");
            if (string.IsNullOrWhiteSpace(modelName))
                throw new InvalidOperationException("请先填写模型名。");
            string model = modelName.Trim();
            string url = ChatUrl(protocol, endpoint, model);
            switch (protocol)
            {
                case AiProtocol.Claude:
                    return BuildClaude(url, apiKey, model, systemText, turns, additionalParameters);
                case AiProtocol.Gemini:
                    return BuildGemini(url, apiKey, model, systemText, turns, additionalParameters);
                default:
                    return BuildOpenAi(url, apiKey, model, systemText, turns, additionalParameters);
            }
        }

        /// <summary>拼出这次实际要 POST 的地址。发送和请求详情用这一份，避免两套路径。</summary>
        /// <param name="protocol">三种协议之一。</param>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <param name="modelName">Gemini 把子型号写进路径。其他协议不使用。</param>
        /// <returns>已经去掉密钥查询参数的地址。</returns>
        /// <exception cref="ArgumentException">地址不能用。</exception>
        public static string ChatUrl(AiProtocol protocol, string endpoint, string modelName)
        {
            AiEndpoints.EnsureUsable(endpoint);
            string clean = AiEndpoints.StripSecretQuery(endpoint);
            switch (protocol)
            {
                case AiProtocol.Claude:
                    return ClaudeUrl(clean);
                case AiProtocol.Gemini:
                    return GeminiGenerateUrl(clean, (modelName ?? string.Empty).Trim());
                default:
                    return OpenAiUrl(clean);
            }
        }

        /// <summary>向厂商拉取可调用的型号。不写审计，调用方在探测对话前再写。</summary>
        /// <param name="protocol">三种协议之一。</param>
        /// <param name="endpoint">用户填写的地址。</param>
        /// <param name="apiKey">本次请求的明文密钥。</param>
        /// <param name="cancellationToken">取消当前网络请求与后续分页。</param>
        /// <returns>去重后的型号。空列表不会返回，改为抛出。</returns>
        /// <remarks>等待网络时让出调用线程。地址由聊天地址推出来，密钥只放在请求头里。</remarks>
        public async System.Threading.Tasks.Task<IReadOnlyList<string>> ListModelsAsync(
            AiProtocol protocol,
            string endpoint,
            string apiKey,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new InvalidOperationException("请先填写密钥。");
            AiEndpoints.EnsureUsable(endpoint);
            string url = ModelsUrl(protocol, AiEndpoints.StripSecretQuery(endpoint));
            List<KeyValuePair<string, string>> headers = AuthHeaders(protocol, apiKey);
            List<string> ids = new List<string>();
            HashSet<string> cursors = new HashSet<string>(StringComparer.Ordinal);
            string baseUrl = url;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                HttpResult result = await GetAsync(url, headers, cancellationToken).ConfigureAwait(false);
                if (result.StatusCode < 200 || result.StatusCode >= 300)
                    throw new InvalidOperationException(
                        "读取型号失败（HTTP " + result.StatusCode.ToString() + "）。" + ReadError(result.Body));
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(result.Body) as Dictionary<string, object>;
                if (root == null) throw new InvalidOperationException("模型列表不是可识别的内容。");
                CollectIds(ids, root, "data");
                CollectIds(ids, root, "models");
                string cursor;
                string parameter;
                if (protocol == AiProtocol.Gemini)
                {
                    cursor = TextOf(root.ContainsKey("nextPageToken") ? root["nextPageToken"] : null);
                    parameter = "pageToken";
                }
                else
                {
                    bool hasMore = root.ContainsKey("has_more") && root["has_more"] is bool && (bool)root["has_more"];
                    if (!hasMore) break;
                    cursor = TextOf(root.ContainsKey("last_id") ? root["last_id"] : null);
                    if (string.IsNullOrWhiteSpace(cursor))
                        throw new InvalidOperationException("型号列表声明还有下一页，但缺少 last_id 游标。");
                    parameter = "after_id";
                    if (protocol == AiProtocol.OpenAiCompatible) parameter = "after";
                }
                if (string.IsNullOrWhiteSpace(cursor)) break;
                if (!cursors.Add(cursor)) throw new InvalidOperationException("型号列表返回重复分页游标，无法确认清单完整。");
                url = PageUrl(baseUrl, parameter, cursor);
            }
            if (ids.Count == 0)
                throw new InvalidOperationException("接口没有返回型号。");
            return ids;
        }

        /// <summary>只在原请求地址替换游标，不接受服务返回的跳转地址，避免向其他主机泄露凭据。</summary>
        private static string PageUrl(string url, string name, string value)
        {
            UriBuilder builder = new UriBuilder(url);
            List<string> pairs = new List<string>();
            foreach (string pair in builder.Query.TrimStart('?').Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string key = pair.Split('=')[0];
                if (!string.Equals(Uri.UnescapeDataString(key), name, StringComparison.OrdinalIgnoreCase)) pairs.Add(pair);
            }
            pairs.Add(name + "=" + Uri.EscapeDataString(value));
            builder.Query = string.Join("&", pairs);
            return builder.Uri.AbsoluteUri;
        }

        /// <summary>从聊天地址推出型号列表地址。</summary>
        /// <param name="protocol">协议。</param>
        /// <param name="endpoint">已经去掉密钥查询参数的地址。</param>
        /// <returns>可直接 GET 的地址。</returns>
        public static string ModelsUrl(AiProtocol protocol, string endpoint)
        {
            Uri uri = new Uri(endpoint);
            string path = uri.AbsolutePath ?? string.Empty;
            switch (protocol)
            {
                case AiProtocol.Claude:
                    path = SwapSuffix(path, "/messages", "/models");
                    if (!EndsWith(path, "/models"))
                        path = EndsWith(path, "/v1") ? path + "/models" : TrimSlash(path) + "/v1/models";
                    break;
                case AiProtocol.Gemini:
                    int models = IndexOf(path, "/models");
                    if (models >= 0)
                        path = path.Substring(0, models + "/models".Length);
                    else if (EndsWith(path, "/v1beta") || EndsWith(path, "/v1"))
                        path = path + "/models";
                    else
                        path = TrimSlash(path) + "/v1beta/models";
                    break;
                default:
                    path = SwapSuffix(path, "/chat/completions", "/models");
                    if (!EndsWith(path, "/models"))
                        path = TrimSlash(path) + "/models";
                    break;
            }

            UriBuilder builder = new UriBuilder(uri) { Path = path };
            return builder.Uri.AbsoluteUri;
        }

        /// <summary>发送已经拼好的调用。</summary>
        /// <param name="call">由 <see cref="Build"/> 产生的调用。</param>
        /// <param name="cancellationToken">取消正在等待的 HTTP 调用；调用方拥有令牌。</param>
        /// <returns>状态码和响应正文。</returns>
        /// <remarks>在等待响应时让出调用线程。不要在后台线程接着访问 Excel。</remarks>
        public async System.Threading.Tasks.Task<HttpResult> SendAsync(OutboundCall call, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (call == null) throw new ArgumentNullException(nameof(call));
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, call.Url))
            {
                request.Content = new StringContent(call.Body ?? string.Empty, Encoding.UTF8, "application/json");
                if (call.Headers != null)
                {
                    foreach (KeyValuePair<string, string> header in call.Headers)
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                return await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>发出请求并读完响应。网络层失败统一在这里转成带地址、协议和排查提示的异常。</summary>
        /// <exception cref="InvalidOperationException">无法完成请求；原异常保留为 InnerException。</exception>
        private static async System.Threading.Tasks.Task<HttpResult> ExchangeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                EnsureConnectionLimit(request.RequestUri);
                using (HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false))
                {
                    string body = response.Content == null
                        ? string.Empty
                        : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    List<KeyValuePair<string, string>> headers = ReadHeaders(response);
                    return new HttpResult((int)response.StatusCode, body, headers);
                }

            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException || exception is TaskCanceledException)
            {
                throw new InvalidOperationException(DescribeFailure(request.Method.Method, request.RequestUri, exception), exception);
            }
        }

        /// <summary>把响应状态头与内容头按返回顺序收成可脱敏的文本条目。</summary>
        private static List<KeyValuePair<string, string>> ReadHeaders(HttpResponseMessage response)
        {
            List<KeyValuePair<string, string>> headers = new List<KeyValuePair<string, string>>();
            if (response.Headers != null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers)
                    headers.Add(new KeyValuePair<string, string>(header.Key, string.Join(", ", header.Value)));
            }
            if (response.Content != null && response.Content.Headers != null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in response.Content.Headers)
                    headers.Add(new KeyValuePair<string, string>(header.Key, string.Join(", ", header.Value)));
            }

            return headers;
        }

        /// <summary>把网络失败写成多行说明：动作与地址、内部异常链、当前环境、排查提示。不含请求头和密钥。</summary>
        /// <param name="method">HTTP 方法。</param>
        /// <param name="uri">已去掉密钥查询参数的请求地址。</param>
        /// <param name="exception">网络层抛出的异常。</param>
        /// <returns>用于异常 Message 的文字。</returns>
        public static string DescribeFailure(string method, Uri uri, Exception exception)
        {
            StringBuilder text = new StringBuilder();
            bool timeout = exception is TaskCanceledException;
            text.Append(timeout ? "请求超时（" + Http.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " 秒内没有收到响应）。" : "无法完成请求。");
            text.AppendLine();
            text.AppendLine("请求：" + method + " " + (uri == null ? string.Empty : uri.GetLeftPart(UriPartial.Path)));
            text.AppendLine("原因链：");
            bool tls = false;
            for (Exception inner = exception; inner != null; inner = inner.InnerException)
            {
                WebException web = inner as WebException;
                text.AppendLine("  " + inner.GetType().Name + (web == null ? string.Empty : "（" + web.Status.ToString() + "）") + "：" + inner.Message);
                tls |= (web != null && web.Status == WebExceptionStatus.SecureChannelFailure)
                    || inner.Message.IndexOf("SSL", StringComparison.OrdinalIgnoreCase) >= 0
                    || inner.Message.IndexOf("TLS", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            text.AppendLine("环境：已启用 TLS 协议 " + ServicePointManager.SecurityProtocol.ToString()
                + "；系统 " + Environment.OSVersion.VersionString + "；.NET " + Environment.Version.ToString());
            if (timeout)
                text.Append("提示：检查网络、代理，或服务商是否响应过慢。");
            else if (tls)
                text.Append("提示：HTTPS 握手失败。常见原因：服务商要求的 TLS 版本或加密套件本机系统不支持（旧系统需安装更新）；"
                    + "公司代理或安全软件替换了证书；系统时间不正确；地址写成 https 但服务实际是 http。");
            else
                text.Append("提示：检查接口地址是否正确、域名能否解析、网络或代理是否放行。");
            return text.ToString();
        }

        /// <summary>从成功响应里取出助手文字。</summary>
        /// <param name="protocol">与发送时相同的协议。</param>
        /// <param name="body">响应 JSON。</param>
        /// <returns>助手文字。</returns>
        /// <exception cref="InvalidOperationException">响应里没有可显示的文本。</exception>
        public string ReadReply(AiProtocol protocol, string body)
        {
            object parsed = CreateSerializer().DeserializeObject(body ?? string.Empty);
            Dictionary<string, object> root = parsed as Dictionary<string, object>;
            if (root == null)
                throw new InvalidOperationException("模型没有返回可识别的内容。");

            string reply;
            switch (protocol)
            {
                case AiProtocol.Claude:
                    reply = ReadClaude(root);
                    break;
                case AiProtocol.Gemini:
                    reply = ReadGemini(root);
                    break;
                default:
                    reply = ReadOpenAi(root);
                    break;
            }

            if (string.IsNullOrWhiteSpace(reply))
                throw new InvalidOperationException("模型没有返回文本。");
            return reply;
        }

        /// <summary>从成功响应里取出输入和输出 token。缺字段或类型不对时对应一侧为空。</summary>
        /// <param name="protocol">与发送时相同的协议。</param>
        /// <param name="body">响应 JSON。</param>
        /// <returns>两侧都可能为空。解析失败时两侧都为空，不抛异常。</returns>
        /// <remarks>用量不是回复正文。解析失败时这一轮不显示计数。</remarks>
        public AiReply ReadUsage(AiProtocol protocol, string body)
        {
            AiReply usage = new AiReply();
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(body ?? string.Empty) as Dictionary<string, object>;
                if (root == null) return usage;
                Dictionary<string, object> bag;
                string inputName;
                string outputName;
                switch (protocol)
                {
                    case AiProtocol.Claude:
                        bag = Dict(root, "usage");
                        inputName = "input_tokens";
                        outputName = "output_tokens";
                        break;
                    case AiProtocol.Gemini:
                        bag = Dict(root, "usageMetadata");
                        inputName = "promptTokenCount";
                        outputName = "candidatesTokenCount";
                        break;
                    default:
                        bag = Dict(root, "usage");
                        inputName = "prompt_tokens";
                        outputName = "completion_tokens";
                        break;
                }

                usage.InputTokens = Count(bag, inputName);
                usage.OutputTokens = Count(bag, outputName);
            }
            catch (Exception)
            {
                // 用量不是回复正文。解析失败时这一轮不显示计数。
            }

            return usage;
        }

        /// <summary>从错误响应里取一段可读说明。</summary>
        /// <param name="body">响应正文。</param>
        /// <returns>错误说明。解析不到时返回截短后的正文。</returns>
        public string ReadError(string body)
        {
            try
            {
                Dictionary<string, object> root = CreateSerializer().DeserializeObject(body ?? string.Empty) as Dictionary<string, object>;
                Dictionary<string, object> error = root == null ? null : root.ContainsKey("error") ? root["error"] as Dictionary<string, object> : null;
                if (error != null && error.ContainsKey("message") && error["message"] != null)
                    return Convert.ToString(error["message"]);
            }
            catch (Exception)
            {
                // 错误正文不一定是 JSON。下面返回截短原文。
            }

            string text = body ?? string.Empty;
            return text.Length <= 2000 ? text : text.Substring(0, 2000);
        }

        private OutboundCall BuildOpenAi(
            string url,
            string apiKey,
            string modelName,
            string systemText,
            IList<AiChatTurn> turns,
            IDictionary<string, object> additionalParameters)
        {
            List<Dictionary<string, object>> messages = new List<Dictionary<string, object>>();
            if (!string.IsNullOrWhiteSpace(systemText))
                messages.Add(Message("system", systemText));
            foreach (AiChatTurn turn in Merge(turns))
            {
                if (!HasImages(turn))
                {
                    messages.Add(Message(turn.Role, turn.Text));
                    continue;
                }

                List<object> parts = new List<object>();
                if (!string.IsNullOrEmpty(turn.Text))
                    parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", turn.Text } });
                foreach (AiImageAttachment image in turn.Images)
                {
                    if (image == null || string.IsNullOrEmpty(image.Base64Data)) continue;
                    string mime = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
                    parts.Add(new Dictionary<string, object>
                    {
                        { "type", "image_url" },
                        { "image_url", new Dictionary<string, object> { { "url", "data:" + mime + ";base64," + image.Base64Data } } }
                    });
                }

                messages.Add(new Dictionary<string, object> { { "role", turn.Role }, { "content", parts } });
            }
            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "model", modelName },
                { "messages", messages }
            };
            AddParameters(payload, additionalParameters);
            return new OutboundCall
            {
                Url = url,
                Body = CreateSerializer().Serialize(payload),
                ApiParametersJson = ApiParametersJson(payload),
                Headers = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("Authorization", "Bearer " + apiKey)
                }
            };
        }

        private void AddParameters(
            IDictionary<string, object> payload,
            IDictionary<string, object> additionalParameters)
        {
            if (additionalParameters == null) return;
            foreach (KeyValuePair<string, object> parameter in additionalParameters)
            {
                if (IsProtectedParameterKey(parameter.Key))
                    throw new InvalidOperationException("思考强度映射不能设置受保护参数：" + parameter.Key + "。");
                payload[parameter.Key] = parameter.Value;
            }
        }

        private string ApiParametersJson(IDictionary<string, object> payload)
        {
            Dictionary<string, object> visible = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> parameter in payload)
            {
                if (IsContentOrSecretKey(parameter.Key)) continue;
                visible.Add(parameter.Key, parameter.Value);
            }

            return CreateSerializer().Serialize(visible);
        }

        private static bool IsProtectedParameterKey(string key)
        {
            return ProtectedParameterNames.Contains(NormalizeParameterName(key));
        }

        private static bool IsContentOrSecretKey(string key)
        {
            return ContentOrSecretParameterNames.Contains(NormalizeParameterName(key));
        }

        private static string NormalizeParameterName(string key)
        {
            return (key ?? string.Empty)
                .Replace("_", string.Empty)
                .Replace("-", string.Empty)
                .Replace(".", string.Empty)
                .ToLowerInvariant();
        }

        private OutboundCall BuildClaude(
            string url,
            string apiKey,
            string modelName,
            string systemText,
            IList<AiChatTurn> turns,
            IDictionary<string, object> additionalParameters)
        {
            List<Dictionary<string, object>> messages = new List<Dictionary<string, object>>();
            foreach (AiChatTurn turn in Merge(turns))
            {
                string role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                if (!HasImages(turn))
                {
                    messages.Add(Message(role, turn.Text));
                    continue;
                }

                List<object> parts = new List<object>();
                foreach (AiImageAttachment image in turn.Images)
                {
                    if (image == null || string.IsNullOrEmpty(image.Base64Data)) continue;
                    string mime = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
                    parts.Add(new Dictionary<string, object>
                    {
                        { "type", "image" },
                        {
                            "source",
                            new Dictionary<string, object>
                            {
                                { "type", "base64" },
                                { "media_type", mime },
                                { "data", image.Base64Data }
                            }
                        }
                    });
                }
                if (!string.IsNullOrEmpty(turn.Text))
                    parts.Add(new Dictionary<string, object> { { "type", "text" }, { "text", turn.Text } });

                messages.Add(new Dictionary<string, object> { { "role", role }, { "content", parts } });
            }

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                { "model", modelName },
                { "max_tokens", 4096 },
                { "messages", messages }
            };
            if (!string.IsNullOrWhiteSpace(systemText))
                payload["system"] = systemText;
            AddParameters(payload, additionalParameters);
            return new OutboundCall
            {
                Url = url,
                Body = CreateSerializer().Serialize(payload),
                ApiParametersJson = ApiParametersJson(payload),
                Headers = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("x-api-key", apiKey),
                    new KeyValuePair<string, string>("anthropic-version", "2023-06-01")
                }
            };
        }

        private OutboundCall BuildGemini(
            string url,
            string apiKey,
            string modelName,
            string systemText,
            IList<AiChatTurn> turns,
            IDictionary<string, object> additionalParameters)
        {
            List<Dictionary<string, object>> contents = new List<Dictionary<string, object>>();
            foreach (AiChatTurn turn in Merge(turns))
            {
                string role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user";
                List<object> parts = new List<object>();
                if (!HasImages(turn) || !string.IsNullOrEmpty(turn.Text))
                    parts.Add(new Dictionary<string, string> { { "text", turn.Text ?? string.Empty } });
                if (HasImages(turn))
                {
                    foreach (AiImageAttachment image in turn.Images)
                    {
                        if (image == null || string.IsNullOrEmpty(image.Base64Data)) continue;
                        string mime = string.IsNullOrWhiteSpace(image.MimeType) ? "image/png" : image.MimeType;
                        parts.Add(new Dictionary<string, object>
                        {
                            {
                                "inline_data",
                                new Dictionary<string, object>
                                {
                                    { "mime_type", mime },
                                    { "data", image.Base64Data }
                                }
                            }
                        });
                    }
                }
                contents.Add(new Dictionary<string, object>
                {
                    { "role", role },
                    { "parts", parts }
                });
            }

            Dictionary<string, object> payload = new Dictionary<string, object> { { "contents", contents } };
            if (!string.IsNullOrWhiteSpace(systemText))
            {
                payload["systemInstruction"] = new Dictionary<string, object>
                {
                    { "parts", new object[] { new Dictionary<string, string> { { "text", systemText } } } }
                };
            }

            AddParameters(payload, additionalParameters);
            return new OutboundCall
            {
                Url = url,
                Body = CreateSerializer().Serialize(payload),
                ApiParametersJson = ApiParametersJson(payload),
                Headers = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("x-goog-api-key", apiKey)
                }
            };
        }

        private static string ReadOpenAi(Dictionary<string, object> root)
        {
            Dictionary<string, object> message = First(root, "choices") as Dictionary<string, object>;
            if (message != null && message.ContainsKey("message"))
                message = message["message"] as Dictionary<string, object>;
            return message == null ? null : TextOf(message.ContainsKey("content") ? message["content"] : null);
        }

        private static string ReadClaude(Dictionary<string, object> root)
        {
            return TextOf(root.ContainsKey("content") ? root["content"] : null);
        }

        private static string ReadGemini(Dictionary<string, object> root)
        {
            Dictionary<string, object> candidate = First(root, "candidates") as Dictionary<string, object>;
            if (candidate == null || !candidate.ContainsKey("content")) return null;
            Dictionary<string, object> content = candidate["content"] as Dictionary<string, object>;
            if (content == null || !content.ContainsKey("parts")) return null;
            return TextOf(content["parts"]);
        }

        private static Dictionary<string, object> Dict(Dictionary<string, object> root, string name)
        {
            if (root == null || !root.ContainsKey(name)) return null;
            return root[name] as Dictionary<string, object>;
        }

        /// <summary>读一个非负整数计数。小数、负数或超出 Int32 时当作没有。</summary>
        private static int? Count(Dictionary<string, object> bag, string name)
        {
            if (bag == null || !bag.ContainsKey(name) || bag[name] == null) return null;
            try
            {
                decimal number = Convert.ToDecimal(bag[name], CultureInfo.InvariantCulture);
                if (number < 0 || number > int.MaxValue || number != decimal.Truncate(number))
                    return null;
                return (int)number;
            }
            catch (Exception)
            {
                // 计数不是整数时当作没有这一侧，不让用量解析弄失败回复。
                return null;
            }
        }

        private static object First(Dictionary<string, object> root, string name)
        {
            if (root == null || !root.ContainsKey(name)) return null;
            IList list = root[name] as IList;
            if (list == null || list.Count == 0) return null;
            return list[0];
        }

        private static string TextOf(object value)
        {
            if (value == null) return null;
            string text = value as string;
            if (text != null) return text;
            IList list = value as IList;
            if (list == null) return null;
            StringBuilder builder = new StringBuilder();
            foreach (object item in list)
            {
                string direct = item as string;
                if (direct != null)
                {
                    builder.Append(direct);
                    continue;
                }

                Dictionary<string, object> part = item as Dictionary<string, object>;
                if (part != null && part.ContainsKey("text") && part["text"] != null)
                    builder.Append(Convert.ToString(part["text"]));
            }

            return builder.ToString();
        }

        private async System.Threading.Tasks.Task<HttpResult> GetAsync(string url, List<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
        {
            using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                if (headers != null)
                {
                    foreach (KeyValuePair<string, string> header in headers)
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                return await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }

        private static List<KeyValuePair<string, string>> AuthHeaders(AiProtocol protocol, string apiKey)
        {
            switch (protocol)
            {
                case AiProtocol.Claude:
                    return new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("x-api-key", apiKey),
                        new KeyValuePair<string, string>("anthropic-version", "2023-06-01")
                    };
                case AiProtocol.Gemini:
                    return new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("x-goog-api-key", apiKey)
                    };
                default:
                    return new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("Authorization", "Bearer " + apiKey)
                    };
            }
        }

        private static void CollectIds(List<string> ids, Dictionary<string, object> root, string key)
        {
            if (root == null || !root.ContainsKey(key)) return;
            IList list = root[key] as IList;
            if (list == null) return;
            foreach (object item in list)
            {
                string direct = item as string;
                if (!string.IsNullOrWhiteSpace(direct))
                {
                    AddModelId(ids, direct);
                    continue;
                }

                Dictionary<string, object> row = item as Dictionary<string, object>;
                if (row == null) continue;
                string id = TextOf(row.ContainsKey("id") ? row["id"] : null);
                if (string.IsNullOrWhiteSpace(id))
                    id = TextOf(row.ContainsKey("name") ? row["name"] : null);
                AddModelId(ids, id);
            }
        }

        private static void AddModelId(List<string> ids, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            string trimmed = id.Trim();
            const string prefix = "models/";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(prefix.Length);
            if (trimmed.Length == 0) return;
            foreach (string existing in ids)
            {
                if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            ids.Add(trimmed);
        }

        /// <summary>OpenAI 兼容的 chat/completions 地址。已经带这个后缀时不再追加。</summary>
        private static string OpenAiUrl(string endpoint)
        {
            UriBuilder builder = new UriBuilder(endpoint);
            if (!EndsWith(builder.Path, "/chat/completions"))
                builder.Path = TrimSlash(builder.Path) + "/chat/completions";
            return builder.Uri.AbsoluteUri;
        }

        /// <summary>Claude Messages 地址。已是 /messages 时保持不变，以 /v1 结尾时只补 /messages。</summary>
        private static string ClaudeUrl(string endpoint)
        {
            UriBuilder builder = new UriBuilder(endpoint);
            if (!EndsWith(builder.Path, "/messages"))
                builder.Path = TrimSlash(builder.Path) + (EndsWith(builder.Path, "/v1") ? "/messages" : "/v1/messages");
            return builder.Uri.AbsoluteUri;
        }

        /// <summary>用所选子型号拼 Gemini 的 generateContent 地址，不沿用地址里写死的旧型号。</summary>
        private static string GeminiGenerateUrl(string endpoint, string modelName)
        {
            Uri uri = new Uri(endpoint);
            string path = uri.AbsolutePath ?? string.Empty;
            int models = IndexOf(path, "/models");
            string prefix = models >= 0 ? path.Substring(0, models) : TrimSlash(path);
            if (!EndsWith(prefix, "/v1beta") && !EndsWith(prefix, "/v1"))
                prefix = TrimSlash(prefix) + "/v1beta";
            string next = prefix + "/models/" + Uri.EscapeDataString(modelName) + ":generateContent";
            UriBuilder builder = new UriBuilder(uri) { Path = next };
            return builder.Uri.AbsoluteUri;
        }

        private static string SwapSuffix(string path, string suffix, string replacement)
        {
            if (!EndsWith(path, suffix)) return path;
            return path.Substring(0, path.Length - suffix.Length) + replacement;
        }

        private static bool EndsWith(string path, string suffix)
        {
            return path != null && path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }

        private static int IndexOf(string path, string value)
        {
            return path == null ? -1 : path.IndexOf(value, StringComparison.OrdinalIgnoreCase);
        }

        private static string TrimSlash(string path)
        {
            return (path ?? string.Empty).TrimEnd('/');
        }

        private static Dictionary<string, object> Message(string role, string text)
        {
            return new Dictionary<string, object>
            {
                { "role", role },
                { "content", text ?? string.Empty }
            };
        }

        private static bool HasImages(AiChatTurn turn)
        {
            if (turn == null || turn.Images == null) return false;
            foreach (AiImageAttachment image in turn.Images)
            {
                if (image != null && !string.IsNullOrEmpty(image.Base64Data))
                    return true;
            }

            return false;
        }

        private static List<AiChatTurn> Merge(IList<AiChatTurn> turns)
        {
            List<AiChatTurn> merged = new List<AiChatTurn>();
            if (turns == null) return merged;
            foreach (AiChatTurn turn in turns)
            {
                bool hasImages = HasImages(turn);
                if (turn == null || (string.IsNullOrWhiteSpace(turn.Text) && !hasImages)) continue;
                string role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                if (merged.Count > 0 && string.Equals(merged[merged.Count - 1].Role, role, StringComparison.Ordinal))
                {
                    AiChatTurn last = merged[merged.Count - 1];
                    if (!string.IsNullOrWhiteSpace(turn.Text))
                        last.Text = string.IsNullOrWhiteSpace(last.Text) ? turn.Text : last.Text + "\r\n" + turn.Text;
                    if (hasImages)
                    {
                        if (last.Images == null) last.Images = new List<AiImageAttachment>();
                        foreach (AiImageAttachment image in turn.Images)
                        {
                            if (image != null && !string.IsNullOrEmpty(image.Base64Data))
                                last.Images.Add(image);
                        }
                    }
                    continue;
                }

                AiChatTurn next = new AiChatTurn { Role = role, Text = turn.Text };
                if (hasImages)
                {
                    next.Images = new List<AiImageAttachment>();
                    foreach (AiImageAttachment image in turn.Images)
                    {
                        if (image != null && !string.IsNullOrEmpty(image.Base64Data))
                            next.Images.Add(image);
                    }
                }
                merged.Add(next);
            }

            return merged;
        }
    }
}
