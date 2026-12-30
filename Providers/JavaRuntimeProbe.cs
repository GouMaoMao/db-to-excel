using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Models;

namespace DB2Sheet.Providers
{
    /// <summary>表示一次 Java 可执行文件查找的结果。</summary>
    internal sealed class JavaResolution
    {
        private JavaResolution(string executable, string detail)
        {
            Executable = executable ?? string.Empty;
            Detail = detail ?? string.Empty;
        }

        /// <summary>获取找到的 java.exe 路径；未找到时为空。</summary>
        public string Executable { get; }

        /// <summary>获取未找到时给用户看的说明。</summary>
        public string Detail { get; }

        /// <summary>获取是否已经定位到 java.exe。</summary>
        public bool Found => !string.IsNullOrEmpty(Executable);

        /// <summary>创建成功结果。</summary>
        /// <param name="executable">java.exe 的完整路径。</param>
        /// <returns>成功结果。</returns>
        public static JavaResolution Success(string executable)
        {
            return new JavaResolution(executable, string.Empty);
        }

        /// <summary>创建失败结果。</summary>
        /// <param name="detail">说明文字。</param>
        /// <returns>失败结果。</returns>
        public static JavaResolution Failure(string detail)
        {
            return new JavaResolution(string.Empty, detail);
        }
    }

    /// <summary>按快速顺序解析本机 java.exe，并支持带超时的版本探测。</summary>
    /// <remarks>
    /// 顺序为：用户配置路径 → JAVA_HOME → PATH → 常见安装目录（一层子目录）。
    /// 不递归扫描整盘或注册表树；非常规目录安装的 JDK 请用户在界面中点击「浏览」指定。
    /// </remarks>
    internal static class JavaRuntimeProbe
    {
        /// <summary>未找到 Java 时引导用户打开 JDBC 环境的说明。</summary>
        public const string MissingJavaMessage =
            "未找到可用的 Java。请打开「JDBC 环境」，点击「检测 Java」，或浏览指定 java.exe。";

        /// <summary>Eclipse Temurin 下载页，供用户自行安装 JDK。</summary>
        public const string DownloadUrl = "https://adoptium.net/temurin/releases/?os=windows&arch=x64&package=jdk";

        private const string NotFoundDetail =
            "未在常见位置找到 java.exe。请点击「打开 JDK 下载页」安装后再次检测，或点击「浏览」指定路径。";

        private const int VersionProcessTimeoutMilliseconds = 10000;
        private const int VersionStreamTimeoutMilliseconds = 2000;

        private static readonly string[] VendorDirectories =
        {
            "Java",
            "Eclipse Adoptium",
            "Microsoft",
            "Zulu",
            "Amazon Corretto",
            "AdoptOpenJDK",
            "BellSoft",
            "Liberica"
        };

        /// <summary>按已保存路径解析；为空或无效时回退到常见位置查找。</summary>
        /// <param name="configuredPath">用户保存的 java.exe 或 JDK 目录。</param>
        /// <returns>查找结果。</returns>
        public static JavaResolution Resolve(string configuredPath)
        {
            return Discover(configuredPath);
        }

        /// <summary>按常见位置顺序搜索本机 java.exe。</summary>
        /// <param name="preferredPath">优先尝试的路径，可为 java.exe 或 JDK 目录。</param>
        /// <returns>可用结果；均未命中时返回失败说明。</returns>
        public static JavaResolution Discover(string preferredPath = null)
        {
            return Search(preferredPath, false, null, CancellationToken.None);
        }

        /// <summary>按阶段搜索 java.exe 并可选上报进度。</summary>
        /// <param name="preferredPath">优先尝试的路径。</param>
        /// <param name="scanDriveC">保留参数（已不再执行全盘/C 盘递归扫描）。</param>
        /// <param name="progress">进度接收器，可为空。</param>
        /// <param name="cancellationToken">取消标记。</param>
        /// <returns>选定的 java.exe；未找到时 Found 为 false。</returns>
        public static JavaResolution Search(
            string preferredPath,
            bool scanDriveC,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, 15, "正在检查已配置路径…");
            string hit = FindInLocation(preferredPath);
            if (hit != null) return JavaResolution.Success(hit);

            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, 40, "正在检查 JAVA_HOME 环境变量…");
            hit = FindInLocation(Environment.GetEnvironmentVariable("JAVA_HOME"));
            if (hit != null) return JavaResolution.Success(hit);

            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, 65, "正在检查 PATH 环境变量…");
            foreach (string dir in CurrentPathDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();
                hit = FindInLocation(dir);
                if (hit != null) return JavaResolution.Success(hit);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, 85, "正在检查常见 JDK 安装目录…");
            hit = FindInInstallRoots(DefaultInstallRoots());
            if (hit != null) return JavaResolution.Success(hit);

            return JavaResolution.Failure(NotFoundDetail);
        }

        /// <summary>读取当前进程 PATH 中的非空目录列表。</summary>
        public static IReadOnlyList<string> CurrentPathDirectories()
        {
            string raw = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            List<string> dirs = new List<string>();
            foreach (string part in raw.Split(Path.PathSeparator))
            {
                string trimmed = part.Trim().Trim('"');
                if (trimmed.Length > 0) dirs.Add(trimmed);
            }

            return dirs;
        }

        /// <summary>在给定安装根目录及其一层子目录下查找 java.exe（兼容根直接含 java.exe 或 bin\java.exe）。</summary>
        /// <param name="roots">安装根目录集合。</param>
        /// <returns>命中的 java.exe 完整路径；未找到返回 null。</returns>
        public static string FindInInstallRoots(IEnumerable<string> roots)
        {
            if (roots == null) return null;
            foreach (string root in roots)
            {
                string direct = FindInLocation(root);
                if (direct != null) return direct;

                string[] children;
                try
                {
                    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                    children = Directory.GetDirectories(root);
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                foreach (string child in children)
                {
                    string nested = FindInLocation(child);
                    if (nested != null) return nested;
                }
            }

            return null;
        }

        /// <summary>运行 java -version 并返回首行文本。失败时返回空字符串，不抛出。</summary>
        /// <param name="javaExecutable">java.exe 路径。</param>
        /// <returns>版本行；失败时为空。</returns>
        public static string TryReadVersion(string javaExecutable)
        {
            return TryReadVersion(javaExecutable, out _);
        }

        /// <summary>运行 java -version，返回首行文本并输出失败诊断。</summary>
        /// <param name="javaExecutable">java.exe 路径。</param>
        /// <param name="diagnostic">失败说明；成功时为空。</param>
        /// <returns>版本行；未能确认可用时为空。</returns>
        /// <remarks>stdout 与 stderr 并发读取并设进程/流超时，防止管道缓冲满导致死锁。</remarks>
        public static string TryReadVersion(string javaExecutable, out string diagnostic)
        {
            diagnostic = string.Empty;
            if (string.IsNullOrWhiteSpace(javaExecutable) || !File.Exists(javaExecutable))
            {
                diagnostic = "指定的 java.exe 不存在。";
                return string.Empty;
            }

            try
            {
                ProcessStartInfo start = new ProcessStartInfo
                {
                    FileName = javaExecutable,
                    Arguments = "-version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process process = Process.Start(start))
                {
                    if (process == null)
                    {
                        diagnostic = "无法启动 java -version。";
                        return string.Empty;
                    }

                    Task<string> errorTask = process.StandardError.ReadToEndAsync();
                    Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                    if (!process.WaitForExit(VersionProcessTimeoutMilliseconds))
                    {
                        StopProcess(process);
                        diagnostic = "读取 java -version 超时，已结束进程。";
                        return string.Empty;
                    }

                    if (!Task.WaitAll(new Task[] { errorTask, outputTask }, VersionStreamTimeoutMilliseconds))
                    {
                        StopProcess(process);
                        diagnostic = "java -version 的输出未在限定时间内结束。";
                        return string.Empty;
                    }

                    string error = errorTask.Status == TaskStatus.RanToCompletion ? errorTask.Result : string.Empty;
                    string output = outputTask.Status == TaskStatus.RanToCompletion ? outputTask.Result : string.Empty;
                    if (process.ExitCode != 0)
                    {
                        string detail = FirstLine(error);
                        if (string.IsNullOrEmpty(detail)) detail = FirstLine(output);
                        diagnostic = string.IsNullOrEmpty(detail)
                            ? "java -version 退出码 " + process.ExitCode + "。"
                            : "java -version 退出码 " + process.ExitCode + "：" + detail;
                        return string.Empty;
                    }

                    string line = FirstLine(string.IsNullOrWhiteSpace(error) ? output : error);
                    if (string.IsNullOrEmpty(line))
                    {
                        diagnostic = "java -version 没有有效版本输出。";
                        return string.Empty;
                    }

                    return line;
                }
            }
            catch (Exception exception)
            {
                diagnostic = exception.Message;
                return string.Empty;
            }
        }

        private static IEnumerable<string> DefaultInstallRoots()
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] bases =
            {
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            };
            foreach (string baseDir in bases)
            {
                if (string.IsNullOrWhiteSpace(baseDir)) continue;
                foreach (string vendor in VendorDirectories)
                {
                    string path = Path.Combine(baseDir, vendor);
                    if (seen.Add(path)) yield return path;
                }
            }
        }

        private static string FindInLocation(string rawLocation)
        {
            string location = (rawLocation ?? string.Empty).Trim().Trim('"');
            if (location.Length == 0) return null;
            try
            {
                if (File.Exists(location)) return Path.GetFullPath(location);
                if (!Directory.Exists(location)) return null;
                string direct = Path.Combine(location, "java.exe");
                if (File.Exists(direct)) return Path.GetFullPath(direct);
                string nested = Path.Combine(location, "bin", "java.exe");
                return File.Exists(nested) ? Path.GetFullPath(nested) : null;
            }
            catch (IOException) { return null; }
            catch (ArgumentException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            using (StringReader reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length > 0) return trimmed;
                }
            }

            return string.Empty;
        }

        private static void StopProcess(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (Exception)
            {
                // 超时清理阶段忽略进程已退出的竞争异常。
            }
        }

        private static void Report(IProgress<OperationProgress> progress, int percent, string message)
        {
            progress?.Report(new OperationProgress
            {
                Stage = OperationStage.Executing,
                Message = message,
                Percent = percent,
                IsIndeterminate = false
            });
        }
    }
}
