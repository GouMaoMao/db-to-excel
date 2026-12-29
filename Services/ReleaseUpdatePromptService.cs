using System;
using System.Diagnostics;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;
using DB2Sheet.Storage;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>在 Excel / WPS 退出卸载加载项时协调新版本主动弹窗提醒，复用共享 <see cref="MessageDialog"/>。</summary>
    /// <remarks>
    /// 仅在宿主 UI 线程卸载阶段调用，不访问任何 Excel COM 对象，也不发起额外网络请求。
    /// 若整个会话未触发服务初始化但后台已检测到新版本，仅按需轻量读取设置存储与日志，不初始化数据库、AI 或 JDBC 宿主。
    /// 插件仍只通过系统浏览器打开经白名单校验的官方安装包地址，不自行下载或执行安装程序。
    /// </remarks>
    internal static class ReleaseUpdatePromptService
    {
        /// <summary>判断当前版本快照和用户设置是否满足退出弹窗提醒条件。</summary>
        /// <param name="snapshot">本次会话的版本检查快照。</param>
        /// <param name="promptEnabled">用户是否启用「退出时提醒新版本」开关。</param>
        /// <param name="skippedVersion">用户此前选择跳过的版本号（可带或不带前缀 v）。</param>
        /// <returns>需要弹窗提醒时返回 true。</returns>
        internal static bool ShouldPrompt(ReleaseUpdateSnapshot snapshot, bool promptEnabled, string skippedVersion)
        {
            if (!promptEnabled)
                return false;
            if (snapshot == null || snapshot.State != ReleaseUpdateState.UpdateAvailable)
                return false;

            string latest = NormalizeVersionText(snapshot.LatestVersion);
            if (string.IsNullOrEmpty(latest))
                return false;

            string skipped = NormalizeVersionText(skippedVersion);
            if (!string.IsNullOrEmpty(skipped) && string.Equals(latest, skipped, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        /// <summary>规范化版本文本，移除首尾空白和可选的 v/V 前缀以便比较与持久化。</summary>
        /// <param name="version">原始版本字符串。</param>
        /// <returns>规范化后的版本号；空或空白时返回空字符串。</returns>
        internal static string NormalizeVersionText(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return string.Empty;

            string trimmed = version.Trim();
            if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
                trimmed = trimmed.Substring(1).Trim();
            return trimmed;
        }

        /// <summary>为退出新版本提醒构造复用 <see cref="MessageDialog"/> 的弹窗配置。</summary>
        /// <param name="snapshot">确认存在新版本的快照。</param>
        /// <param name="currentVersion">本机当前产品版本号。</param>
        /// <returns>带双层标题、更新内容滚动明细及底栏按钮的弹窗配置。</returns>
        internal static MessageOptions BuildDialogOptions(ReleaseUpdateSnapshot snapshot, string currentVersion)
        {
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));

            string latest = NormalizeVersionText(snapshot.LatestVersion);
            bool hasInstaller = !string.IsNullOrWhiteSpace(snapshot.DownloadUrl)
                && ReleaseUpdateMonitor.IsAllowedInitialUrl(snapshot.DownloadUrl);
            string detail = string.IsNullOrWhiteSpace(snapshot.ReleaseNotes)
                ? AppPresentation.UpdatePromptEmptyNotes
                : snapshot.ReleaseNotes;

            MessageButton[] buttons = hasInstaller
                ? new[]
                {
                    new MessageButton(AppPresentation.UpdatePromptDownloadButton, DialogResult.Yes, MessageButtonRole.Primary),
                    new MessageButton(AppPresentation.UpdatePromptSkipButton, DialogResult.Ignore, MessageButtonRole.Secondary),
                    new MessageButton(AppPresentation.UpdatePromptLaterButton, DialogResult.Cancel, MessageButtonRole.Secondary)
                }
                : new[]
                {
                    new MessageButton(AppPresentation.UpdatePromptSkipButton, DialogResult.Ignore, MessageButtonRole.Secondary),
                    new MessageButton(AppPresentation.UpdatePromptLaterButton, DialogResult.Cancel, MessageButtonRole.Primary)
                };

            return new MessageOptions
            {
                Kind = MessageKind.Info,
                Title = AppPresentation.UpdatePromptTitle,
                Body = AppPresentation.UpdatePromptBody(latest, currentVersion, hasInstaller),
                DetailText = detail,
                DetailMonospace = false,
                ShowCopyButton = false,
                TopMost = true,
                Buttons = buttons,
                DefaultButton = hasInstaller ? 0 : 1
            };
        }

        /// <summary>在加载项卸载阶段按设置决定是否弹出新版本提醒，并处理下载或跳过此版本。</summary>
        /// <param name="settings">已初始化的设置存储；若本次会话未初始化可为 null，内部按需轻量读取。</param>
        /// <param name="logger">已初始化的日志写入器；为空时在需要记录异常前按需创建。</param>
        /// <remarks>仅在发现新版本时读取设置与弹窗，确保无更新时不拖慢 Excel / WPS 退出。</remarks>
        public static void PromptOnShutdown(ISettingsStore settings, ILogger logger)
        {
            ReleaseUpdateSnapshot snapshot = ReleaseUpdateMonitor.Current;
            if (snapshot == null || snapshot.State != ReleaseUpdateState.UpdateAvailable)
                return;

            try
            {
                ISettingsStore effectiveSettings = settings;
                ILogger effectiveLogger = logger;
                if (effectiveSettings == null)
                {
                    ApplicationPaths paths = new ApplicationPaths();
                    if (effectiveLogger == null)
                        effectiveLogger = new FileLogger(paths);
                    effectiveSettings = new JsonSettingsStore(paths, SettingsRegistry.CreateDefault());
                }

                bool promptEnabled = effectiveSettings.Get(CoreSettings.PromptUpdateOnExit);
                string skippedVersion = effectiveSettings.Get(CoreSettings.SkippedUpdateVersion);
                if (!ShouldPrompt(snapshot, promptEnabled, skippedVersion))
                    return;

                MessageOptions options = BuildDialogOptions(snapshot, AppPresentation.FileVersion);
                DialogResult result = MessageDialog.Show(null, options);
                HandlePromptResult(result, snapshot, effectiveSettings, effectiveLogger);
            }
            catch (Exception exception)
            {
                // 卸载阶段的意外读取或弹窗异常不能阻塞宿主退出与其他资源释放；保留完整异常写入日志。
                WriteWarning(logger, "退出时弹出新版本提醒失败。", exception);
            }
        }

        /// <summary>执行用户在退出更新弹窗中的选择。</summary>
        private static void HandlePromptResult(
            DialogResult result,
            ReleaseUpdateSnapshot snapshot,
            ISettingsStore settings,
            ILogger logger)
        {
            if (result == DialogResult.Yes)
            {
                if (string.IsNullOrWhiteSpace(snapshot.DownloadUrl)
                    || !ReleaseUpdateMonitor.IsAllowedInitialUrl(snapshot.DownloadUrl))
                    return;

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = snapshot.DownloadUrl,
                        UseShellExecute = true
                    });
                }
                catch (Exception exception)
                {
                    WriteError(logger, "打开新版本下载地址失败。", exception);
                    MessageDialog.Error(null, exception);
                }

                return;
            }

            if (result == DialogResult.Ignore)
            {
                try
                {
                    settings.Set(CoreSettings.SkippedUpdateVersion, NormalizeVersionText(snapshot.LatestVersion));
                }
                catch (Exception exception)
                {
                    WriteError(logger, "保存已跳过版本失败。", exception);
                    MessageDialog.Error(null, exception);
                }
            }
        }

        private static void WriteWarning(ILogger logger, string message, Exception exception)
        {
            try
            {
                ILogger target = logger ?? new FileLogger(new ApplicationPaths());
                target.Write(LogSeverity.Warning, message, exception: exception);
            }
            catch (Exception)
            {
                // 卸载清理阶段日志写入失败不再向外抛出，避免影响宿主退出。
            }
        }

        private static void WriteError(ILogger logger, string message, Exception exception)
        {
            try
            {
                ILogger target = logger ?? new FileLogger(new ApplicationPaths());
                target.Write(LogSeverity.Error, message, exception: exception);
            }
            catch (Exception)
            {
                // 日志写失败不掩盖用户界面的错误详情展示。
            }
        }
    }
}
