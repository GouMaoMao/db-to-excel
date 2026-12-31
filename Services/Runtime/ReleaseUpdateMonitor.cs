using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>一次 Excel 会话里的版本检查结果。</summary>
    internal enum ReleaseUpdateState
    {
        /// <summary>还没有结果。</summary>
        Checking,

        /// <summary>远端不高于本机。</summary>
        UpToDate,

        /// <summary>远端 Release 高于本机产品版本。</summary>
        UpdateAvailable,

        /// <summary>两个地址都没有在时限内给出可用版本。</summary>
        Failed
    }

    /// <summary>版本检查的不可变结果，供功能区和关于窗同时读取。</summary>
    internal sealed class ReleaseUpdateSnapshot
    {
        private ReleaseUpdateSnapshot(ReleaseUpdateState state, string latestVersion, string downloadUrl,
            long? downloadSize = null, string downloadSha256 = null, string releaseNotes = null)
        {
            State = state;
            LatestVersion = latestVersion;
            DownloadUrl = downloadUrl;
            DownloadSize = downloadSize;
            DownloadSha256 = downloadSha256;
            ReleaseNotes = releaseNotes;
        }

        /// <summary>当前结论。</summary>
        public ReleaseUpdateState State { get; private set; }

        /// <summary>远端三段版本，不含前缀 v。没有新版本时为空。</summary>
        public string LatestVersion { get; private set; }

        /// <summary>已核对主机名的安装包地址。没有附件时为空，关于窗不显示下载按钮。</summary>
        public string DownloadUrl { get; private set; }

        /// <summary>同一安装附件提供的字节数；源未提供时为空。</summary>
        public long? DownloadSize { get; private set; }

        /// <summary>同一安装附件提供的 SHA-256；源未提供时为空，不代表发布者签名。</summary>
        public string DownloadSha256 { get; private set; }

        /// <summary>远端 Release 的更新说明正文（已统一换行符并裁剪首尾空白）；为空时表示未提供说明。</summary>
        public string ReleaseNotes { get; private set; }

        /// <summary>检查尚未结束。</summary>
        public static ReleaseUpdateSnapshot Checking()
        {
            return new ReleaseUpdateSnapshot(ReleaseUpdateState.Checking, null, null);
        }

        /// <summary>本机已经不低于已发布版本。</summary>
        public static ReleaseUpdateSnapshot UpToDate()
        {
            return new ReleaseUpdateSnapshot(ReleaseUpdateState.UpToDate, null, null);
        }

        /// <summary>两个源都没有给出可比的版本。</summary>
        public static ReleaseUpdateSnapshot Failed()
        {
            return new ReleaseUpdateSnapshot(ReleaseUpdateState.Failed, null, null);
        }

        /// <summary>记录更高的版本、可选的安装包地址和更新说明。</summary>
        /// <param name="latestVersion">去掉 v 之后的版本文字。</param>
        /// <param name="downloadUrl">安装包地址。为空时只提示有新版。</param>
        /// <param name="downloadSize">同一附件的可选字节数。</param>
        /// <param name="downloadSha256">同一附件的可选 SHA-256。</param>
        /// <param name="releaseNotes">远端 Release 正文，可为空。</param>
        public static ReleaseUpdateSnapshot Available(string latestVersion, string downloadUrl,
            long? downloadSize = null, string downloadSha256 = null, string releaseNotes = null)
        {
            return new ReleaseUpdateSnapshot(ReleaseUpdateState.UpdateAvailable, latestVersion, downloadUrl,
                downloadSize, downloadSha256, releaseNotes);
        }
    }

    /// <summary>在后台比较 GitHub 与 Gitee 的最新 Release，并把结论交回界面线程。</summary>
    /// <remarks>
    /// 一次会话只请求一次。两个地址各等 2 秒，同时发出，总等待约 2 秒。
    /// 2 秒内连不上就当作网络问题，功能区保持原来的版本号。
    /// 失败只写日志，不弹错误窗。必须在界面线程调用 <see cref="Start"/>，这样完成回调能回到同一线程刷新功能区。
    /// </remarks>
    internal static class ReleaseUpdateMonitor
    {
        private const string InstallerName = "db-to-excel.exe";
        private const string GitHubApi = "https://api.github.com/repos/GouMaoMao/db-to-excel/releases/latest";
        private const string GiteeApi = "https://gitee.com/api/v5/repos/GouMaoMao/db-to-excel/releases/latest";
        private const SecurityProtocolType Tls12 = (SecurityProtocolType)3072;
        private const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;

        private static readonly HttpClient Http = CreateClient();
        private static int _started;
        private static ILogger _logger;
        private static SynchronizationContext _ui;
        private static volatile ReleaseUpdateSnapshot _current = ReleaseUpdateSnapshot.Checking();

        /// <summary>结果从检查中变成最终状态时触发。回调在启动检查的界面线程上执行。</summary>
        public static event Action Changed;

        /// <summary>最近一次结论。检查开始前也是「正在检查」。</summary>
        public static ReleaseUpdateSnapshot Current
        {
            get { return _current; }
        }

        /// <summary>远端版本已经确认高于本机。</summary>
        public static bool HasNewer
        {
            get { return _current.State == ReleaseUpdateState.UpdateAvailable; }
        }

        /// <summary>开始检查。重复调用只补充日志写入器，不发出第二次请求。</summary>
        /// <param name="logger">失败时写入警告。可以为空，稍后由加载项再传入。</param>
        /// <remarks>在界面线程调用。请求本身在线程池执行，不挡住功能区。</remarks>
        public static void Start(ILogger logger)
        {
            if (logger != null)
                _logger = logger;

            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                return;

            SynchronizationContext context = SynchronizationContext.Current;
            if (context == null)
            {
                context = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(context);
            }

            _ui = context;
            ThreadPool.QueueUserWorkItem(delegate { Check(); });
        }

        private static HttpClient CreateClient()
        {
            // Excel 进程默认可能只协商旧协议，GitHub 和 Gitee 只接受 TLS 1.2 及以上。只增不减。
            foreach (SecurityProtocolType protocol in new[] { Tls12, Tls13 })
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= protocol;
                }
                catch (NotSupportedException)
                {
                    // 当前系统没有该协议时保留已经启用的协议，真正的失败由请求超时说明。
                }
            }

            HttpClient client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(2);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("db-to-excel");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return client;
        }

        private static void Check()
        {
            try
            {
                Task<Probe> githubTask = Task.Run(delegate { return Fetch(GitHubApi); });
                Task<Probe> giteeTask = Task.Run(delegate { return Fetch(GiteeApi); });
                Task.WaitAll(githubTask, giteeTask);
                Probe github = githubTask.Result;
                Probe gitee = giteeTask.Result;
                Probe chosen = Choose(github, gitee);
                if (chosen == null)
                {
                    WriteFailure(github.Error ?? gitee.Error);
                    Publish(ReleaseUpdateSnapshot.Failed());
                    return;
                }

                Version local;
                string ignored;
                if (!TryParseTag(AppPresentation.FileVersion, out local, out ignored))
                    local = null;

                if (local != null && chosen.Version > local)
                {
                    WriteInformation("发现新版本 " + chosen.VersionText + "。");
                    Publish(ReleaseUpdateSnapshot.Available(chosen.VersionText, chosen.DownloadUrl,
                        chosen.DownloadSize, chosen.DownloadSha256, chosen.ReleaseNotes));
                    return;
                }

                WriteInformation("当前已是已发布的最新版本。");
                Publish(ReleaseUpdateSnapshot.UpToDate());
            }
            catch (Exception exception)
            {
                WriteFailure(exception);
                Publish(ReleaseUpdateSnapshot.Failed());
            }
        }

        /// <summary>取更高的版本。版本相同时保留第二个结果，调用方把 Gitee 放在后面，这样下载地址优先国内。</summary>
        private static Probe Choose(Probe github, Probe gitee)
        {
            Probe left = Usable(github);
            Probe right = Usable(gitee);
            if (left == null)
                return right;
            if (right == null)
                return left;

            int compared = left.Version.CompareTo(right.Version);
            if (compared > 0)
                return left;
            if (compared < 0)
                return right;
            Probe selected = !string.IsNullOrEmpty(right.DownloadUrl)
                ? right
                : !string.IsNullOrEmpty(left.DownloadUrl) ? left : right;
            Probe fallback = ReferenceEquals(selected, right) ? left : right;
            if (string.IsNullOrEmpty(selected.ReleaseNotes) && !string.IsNullOrEmpty(fallback.ReleaseNotes))
                selected.ReleaseNotes = fallback.ReleaseNotes;
            return selected;
        }

        private static Probe Usable(Probe probe)
        {
            if (probe == null || probe.Version == null)
                return null;
            return probe;
        }

        private static Probe Fetch(string url)
        {
            Probe probe = new Probe();
            try
            {
                string json = Http.GetStringAsync(url).GetAwaiter().GetResult();
                ReadRelease(json, probe);
            }
            catch (Exception exception)
            {
                probe.Error = exception;
            }

            return probe;
        }

        private static void ReadRelease(string json, Probe probe)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            Dictionary<string, object> root = serializer.Deserialize<Dictionary<string, object>>(json);
            if (root == null)
                throw new InvalidOperationException("版本信息不是对象。");

            object tagValue;
            if (!root.TryGetValue("tag_name", out tagValue) || tagValue == null)
                throw new InvalidOperationException("版本信息没有标签。");

            Version version;
            string text;
            if (!TryParseTag(Convert.ToString(tagValue, CultureInfo.InvariantCulture), out version, out text))
                throw new InvalidOperationException("无法识别版本标签。");

            probe.Version = version;
            probe.VersionText = text;
            object bodyValue;
            if (root.TryGetValue("body", out bodyValue) && bodyValue != null)
                probe.ReleaseNotes = NormalizeReleaseNotes(Convert.ToString(bodyValue, CultureInfo.InvariantCulture));
            FindInstaller(root, probe);
        }

        /// <summary>规范化远端 Release 更新说明文本：统一为 CRLF 换行并裁剪首尾空白，纯空白返回 null。</summary>
        /// <param name="raw">远端 JSON 中的原始 body 文本。</param>
        /// <returns>适合在 WinForms 多行只读文本框中展示的文本，或 null。</returns>
        internal static string NormalizeReleaseNotes(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (normalized.Length == 0)
                return null;

            return normalized.Replace("\n", "\r\n");
        }

        /// <summary>从单条 Release JSON 中解析版本、安装包地址和更新说明，供单元测试直接验证解析规则。</summary>
        internal static bool TryParseReleaseJson(string json, out string versionText, out string downloadUrl, out string releaseNotes)
        {
            versionText = null;
            downloadUrl = null;
            releaseNotes = null;
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                Probe probe = new Probe();
                ReadRelease(json, probe);
                versionText = probe.VersionText;
                downloadUrl = probe.DownloadUrl;
                releaseNotes = probe.ReleaseNotes;
                return probe.Version != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>从同一个附件同时提取地址、长度和摘要，避免不同来源的元数据混用。</summary>
        private static void FindInstaller(Dictionary<string, object> root, Probe probe)
        {
            object assetsValue;
            if (!root.TryGetValue("assets", out assetsValue))
                return;

            IEnumerable assets = assetsValue as IEnumerable;
            if (assets == null || assetsValue is string)
                return;

            foreach (object item in assets)
            {
                Dictionary<string, object> asset = item as Dictionary<string, object>;
                if (asset == null)
                    continue;

                object nameValue;
                object urlValue;
                if (!asset.TryGetValue("name", out nameValue) || !asset.TryGetValue("browser_download_url", out urlValue))
                    continue;
                string name = Convert.ToString(nameValue, CultureInfo.InvariantCulture);
                if (!string.Equals(name, InstallerName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string url = Convert.ToString(urlValue, CultureInfo.InvariantCulture);
                if (!IsAllowedInitialUrl(url))
                    continue;

                probe.DownloadUrl = url;
                object size;
                long length;
                if (asset.TryGetValue("size", out size)
                    && long.TryParse(Convert.ToString(size, CultureInfo.InvariantCulture), out length) && length >= 0)
                    probe.DownloadSize = length;
                object digest;
                if (asset.TryGetValue("digest", out digest))
                {
                    string value = Convert.ToString(digest, CultureInfo.InvariantCulture);
                    if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        probe.DownloadSha256 = value.Substring(7);
                }
                return;
            }
        }

        /// <summary>只接受本仓库官方 Release 中的固定安装包附件，其他地址不进入关于页。</summary>
        internal static bool IsAllowedInitialUrl(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
                && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
                && (uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                    || uri.IdnHost.Equals("gitee.com", StringComparison.OrdinalIgnoreCase))
                && string.IsNullOrEmpty(uri.Query)
                && Regex.IsMatch(uri.AbsolutePath,
                    @"^/GouMaoMao/db-to-excel/releases/download/[A-Za-z0-9._-]+/db-to-excel\.exe$",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        }

        private static bool TryParseTag(string tag, out Version version, out string text)
        {
            version = null;
            text = null;
            if (string.IsNullOrWhiteSpace(tag))
                return false;

            text = tag.Trim();
            if (text.Length > 1 && (text[0] == 'v' || text[0] == 'V'))
                text = text.Substring(1);
            return Version.TryParse(text, out version);
        }

        private static void Publish(ReleaseUpdateSnapshot snapshot)
        {
            _current = snapshot;
            SynchronizationContext ui = _ui;
            if (ui == null)
            {
                Raise();
                return;
            }

            ui.Post(delegate { Raise(); }, null);
        }

        private static void Raise()
        {
            Action handler = Changed;
            if (handler != null)
                handler();
        }

        private static void WriteInformation(string message)
        {
            try
            {
                ILogger logger = _logger;
                if (logger != null)
                    logger.Write(LogSeverity.Information, message);
            }
            catch (Exception)
            {
                // 日志写失败不能挡住版本结论。后台检查不是用户点的操作。
            }
        }

        private static void WriteFailure(Exception exception)
        {
            try
            {
                ILogger logger = _logger;
                if (logger != null)
                    logger.Write(LogSeverity.Warning, "检查新版本失败。", exception: exception);
            }
            catch (Exception)
            {
                // 日志写失败不能再抛到线程池，否则会变成未观察到的异常。
            }
        }

        /// <summary>单个发布源的解析结果，附件元数据始终随该源一起参与选择。</summary>
        private sealed class Probe
        {
            public Version Version;
            public string VersionText;
            public string DownloadUrl;
            public long? DownloadSize;
            public string DownloadSha256;
            public string ReleaseNotes;
            public Exception Error;
        }
    }
}
