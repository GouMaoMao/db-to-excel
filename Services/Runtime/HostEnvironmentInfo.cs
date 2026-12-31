using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Services
{
    /// <summary>读取关于窗要展示的本机环境文字。</summary>
    /// <remarks>
    /// 只读注册表和已安装文件的版本信息，不启动 Office 或 WPS，也不使用宿主的 Application.Version。
    /// WPS 表格里那个值不是真实的 Office 或 WPS 版本。读不到某一项时写成「未安装」，不抛给界面。
    /// 后台合并进程内并发读取，只缓存未发生探测异常的快照；降级结果允许下次重试。
    /// </remarks>
    internal sealed class HostEnvironmentInfo
    {
        private const string WindowsVersionPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
        private const string ClickToRunPath = @"SOFTWARE\Microsoft\Office\ClickToRun\Configuration";
        private const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string WpsCommonPath = @"SOFTWARE\Kingsoft\Office\6.0\Common";
        private static readonly RegistryView[] Views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Registry32 };
        private static readonly object CacheLock = new object();
        private static HostEnvironmentInfo _snapshot;
        private static Task<HostEnvironmentInfo> _pending;
        [ThreadStatic]
        private static bool _readFailed;

        private HostEnvironmentInfo(string productVersion, string operatingSystem, string office, string wps)
        {
            ProductVersion = productVersion;
            OperatingSystem = operatingSystem;
            Office = office;
            Wps = wps;
        }

        /// <summary>当前插件产品版本，来自程序集文件版本。</summary>
        public string ProductVersion { get; private set; }

        /// <summary>操作系统名称、显示版本、内部版本和位数。</summary>
        public string OperatingSystem { get; private set; }

        /// <summary>本机 Microsoft Office 或 Microsoft 365 的版本。没有安装时为「未安装」。</summary>
        public string Office { get; private set; }

        /// <summary>本机 WPS 的版本。没有安装时为「未安装」。</summary>
        public string Wps { get; private set; }

        /// <summary>后台准备环境文字；合并并发请求，不接触控件或宿主 COM，也不提供取消。</summary>
        /// <returns>成功快照在宿主进程内复用；异常或探测降级不永久缓存。</returns>
        public static Task<HostEnvironmentInfo> ReadAsync()
        {
            lock (CacheLock)
            {
                if (_snapshot != null) return Task.FromResult(_snapshot);
                if (_pending != null) return _pending;
                _pending = Task.Run(() =>
                {
                    try
                    {
                        _readFailed = false;
                        HostEnvironmentInfo result = Read();
                        lock (CacheLock)
                            if (!_readFailed) _snapshot = result;
                        return result;
                    }
                    finally
                    {
                        lock (CacheLock) _pending = null;
                    }
                });
                return _pending;
            }
        }

        /// <summary>读取四段展示文字，仅供后台快照准备调用。</summary>
        /// <returns>可直接放进关于窗的文字。某一项探测失败时仍返回对象，对应行写「未安装」或只保留位数。</returns>
        /// <remarks>不修改注册表。单个键打不开时继续看其他安装位置。</remarks>
        private static HostEnvironmentInfo Read()
        {
            string office = ReadClickToRun();
            string wps = ReadWps();
            if (string.IsNullOrWhiteSpace(office) || string.IsNullOrWhiteSpace(wps))
                ReadUninstallVersions(ref office, ref wps);
            return new HostEnvironmentInfo(
                AppPresentation.FileVersion,
                ReadOperatingSystem(),
                office ?? AppPresentation.AboutNotInstalled,
                wps ?? AppPresentation.AboutNotInstalled);
        }

        /// <summary>从 Windows 当前版本键拼出一行系统说明。</summary>
        /// <remarks>不用 Environment.OSVersion，未声明高版本的进程会把新系统报成 6.2。内部版本达到 22000 时把仍写着 Windows 10 的产品名改成 Windows 11。</remarks>
        private static string ReadOperatingSystem()
        {
            foreach (RegistryView view in Views)
            {
                try
                {
                    string text = ReadOperatingSystem(view);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
                catch (Exception)
                {
                    _readFailed = true;
                    // 这个注册表视图不可用时换下一个。两边都失败才退回只显示位数。
                }
            }

            return FallbackOperatingSystem();
        }

        private static string ReadOperatingSystem(RegistryView view)
        {
            using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
            using (RegistryKey key = root.OpenSubKey(WindowsVersionPath))
            {
                if (key == null)
                    return null;

                string product = key.GetValue("ProductName") as string;
                string display = key.GetValue("DisplayVersion") as string;
                string buildText = key.GetValue("CurrentBuild") as string;
                if (string.IsNullOrWhiteSpace(buildText))
                    buildText = key.GetValue("CurrentBuildNumber") as string;

                int build;
                int.TryParse(buildText, NumberStyles.Integer, CultureInfo.InvariantCulture, out build);
                int major = ReadDword(key, "CurrentMajorVersionNumber");
                if (major <= 0)
                    major = 10;
                int minor = ReadDword(key, "CurrentMinorVersionNumber");
                int update = ReadDword(key, "UBR");
                if (build >= 22000 && !string.IsNullOrEmpty(product))
                    product = product.Replace("Windows 10", "Windows 11");
                if (string.IsNullOrWhiteSpace(product))
                    product = "Windows";

                string version = major.ToString(CultureInfo.InvariantCulture)
                    + "." + minor.ToString(CultureInfo.InvariantCulture)
                    + "." + build.ToString(CultureInfo.InvariantCulture);
                if (update > 0)
                    version += "." + update.ToString(CultureInfo.InvariantCulture);

                string text = product.Trim();
                if (!string.IsNullOrWhiteSpace(display))
                    text += " " + display.Trim();
                return text + "（" + version + "，" + ArchitectureText() + "）";
            }
        }

        private static string FallbackOperatingSystem()
        {
            return "Windows（" + ArchitectureText() + "）";
        }

        private static string ArchitectureText()
        {
            return Environment.Is64BitOperatingSystem
                ? AppPresentation.About64Bit
                : AppPresentation.About32Bit;
        }

        /// <summary>优先读取 Office Click-to-Run，缺失时由共享卸载扫描补充。</summary>
        private static string ReadClickToRun()
        {
            foreach (RegistryView view in Views)
            {
                try
                {
                    using (RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    using (RegistryKey key = root.OpenSubKey(ClickToRunPath))
                    {
                        if (key == null)
                            continue;
                        string text = WithBits(key.GetValue("VersionToReport") as string, key.GetValue("Platform") as string);
                        if (!string.IsNullOrWhiteSpace(text))
                            return text;
                    }
                }
                catch (Exception)
                {
                    _readFailed = true;
                    // 32 位系统没有 64 位视图，或这个视图里没有 Click-to-Run。换下一个位置。
                }
            }

            return null;
        }

        /// <summary>优先用 office6\wps.exe 的文件版本，其次用安装信息里的版本号。</summary>
        private static string ReadWps()
        {
            string registryVersion = null;
            RegistryHive[] hives = { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
            foreach (RegistryHive hive in hives)
            {
                foreach (RegistryView view in Views)
                {
                    try
                    {
                        using (RegistryKey root = RegistryKey.OpenBaseKey(hive, view))
                        using (RegistryKey key = root.OpenSubKey(WpsCommonPath))
                        {
                            if (key == null)
                                continue;
                            string rootPath = key.GetValue("InstallRoot") as string;
                            string version = key.GetValue("Version") as string;
                            string fileVersion = WpsFileVersion(rootPath);
                            if (fileVersion == null && !string.IsNullOrWhiteSpace(rootPath) && !string.IsNullOrWhiteSpace(version))
                                fileVersion = WpsFileVersion(Path.Combine(rootPath.Trim(), version.Trim()));
                            if (!string.IsNullOrWhiteSpace(fileVersion))
                                return fileVersion;
                            if (string.IsNullOrWhiteSpace(registryVersion))
                                registryVersion = version;
                        }
                    }
                    catch (Exception)
                    {
                        _readFailed = true;
                        // 某个用户或机器视图没有 WPS 时继续找。
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(registryVersion))
                return registryVersion.Trim();

            return null;
        }

        private static string WpsFileVersion(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return null;

            string[] paths =
            {
                Path.Combine(root, "office6", "wps.exe"),
                Path.Combine(root, "wps.exe")
            };
            foreach (string path in paths)
            {
                try
                {
                    if (!File.Exists(path))
                        continue;
                    FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                    string version = NormalizeFileVersion(info.FileVersion);
                    if (version == null)
                        version = NormalizeFileVersion(info.ProductVersion);
                    if (version != null)
                        return version;
                }
                catch (Exception)
                {
                    _readFailed = true;
                    // 文件被占用或版本资源损坏时改看注册表版本，不中断关于窗。
                }
            }

            return null;
        }

        /// <summary>共用一次卸载项遍历补充缺失版本，不覆盖专用探测结果。</summary>
        private static void ReadUninstallVersions(ref string office, ref string wps)
        {
            string officeBest = null;
            string wpsBest = null;
            RegistryHive[] hives = { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
            foreach (RegistryHive hive in hives)
            {
                foreach (RegistryView view in Views)
                {
                    try
                    {
                        using (RegistryKey root = RegistryKey.OpenBaseKey(hive, view))
                        using (RegistryKey uninstall = root.OpenSubKey(UninstallPath))
                        {
                            if (uninstall == null)
                                continue;
                            foreach (string name in uninstall.GetSubKeyNames())
                            {
                                using (RegistryKey item = uninstall.OpenSubKey(name))
                                {
                                    if (item == null)
                                        continue;
                                    string displayName = item.GetValue("DisplayName") as string;
                                    if (office == null && IsOfficeProduct(displayName))
                                        officeBest = BetterVersion(officeBest, item.GetValue("DisplayVersion") as string);
                                    if (wps == null && IsWpsProduct(displayName))
                                        wpsBest = BetterVersion(wpsBest, item.GetValue("DisplayVersion") as string);
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        _readFailed = true;
                        // 某个卸载视图没有权限时继续看其他位置。
                    }
                }
            }

            office = office ?? officeBest;
            wps = wps ?? wpsBest;
        }

        private static bool IsOfficeProduct(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            if (name.IndexOf("Extensibility", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (name.IndexOf("Proofing", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (name.IndexOf("MUI", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            if (name.IndexOf("Click-to-Run", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return name.IndexOf("Microsoft Office", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Microsoft 365", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsWpsProduct(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            return name.IndexOf("WPS Office", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>把文件版本资源里的逗号改成点，避免界面出现 12,1,0,29161。</summary>
        private static string NormalizeFileVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return null;
            version = version.Trim().Replace(" ", string.Empty);
            if (version.IndexOf(',') >= 0 && version.IndexOf('.') < 0)
                version = version.Replace(',', '.');
            return version;
        }

        private static string WithBits(string version, string platform)
        {
            if (string.IsNullOrWhiteSpace(version))
                return null;
            version = version.Trim();
            if (string.Equals(platform, "x64", StringComparison.OrdinalIgnoreCase))
                return version + "（" + AppPresentation.About64Bit + "）";
            if (string.Equals(platform, "x86", StringComparison.OrdinalIgnoreCase))
                return version + "（" + AppPresentation.About32Bit + "）";
            return version;
        }

        private static string BetterVersion(string current, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return current;
            candidate = candidate.Trim();
            if (string.IsNullOrWhiteSpace(current))
                return candidate;

            Version currentVersion;
            Version candidateVersion;
            bool currentOk = Version.TryParse(current, out currentVersion);
            bool candidateOk = Version.TryParse(candidate, out candidateVersion);
            if (candidateOk && (!currentOk || candidateVersion > currentVersion))
                return candidate;
            return current;
        }

        private static int ReadDword(RegistryKey key, string name)
        {
            object value = key.GetValue(name);
            if (value is int)
                return (int)value;
            int number;
            if (value != null && int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                return number;
            return 0;
        }
    }
}
