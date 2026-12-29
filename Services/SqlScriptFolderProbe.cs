using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>在 Navicat、DBeaver、DataGrip 的默认位置里查找含 SQL 文件的文件夹。</summary>
    /// <remarks>
    /// 不扫描整台电脑。某个默认位置不存在或读不了时跳过。调用方把已加入的根传进来，重复或互相包含的不再列出。
    /// </remarks>
    public sealed class SqlScriptFolderProbe
    {
        /// <summary>查找尚未加入的默认 SQL 目录。</summary>
        /// <param name="existingRoots">已经在树上的根。为空表示还没有。</param>
        /// <param name="progress">进度窗。每查看一处写一行说明。</param>
        /// <param name="cancellationToken">用户取消时停止，并抛出 <see cref="OperationCanceledException"/>。</param>
        /// <returns>可以提示导入的文件夹。没有时为空列表。</returns>
        public IReadOnlyList<KnownSqlFolder> Find(
            IReadOnlyList<string> existingRoots,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            List<KnownSqlFolder> found = new List<KnownSqlFolder>();
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            ProbeDBeaver(Path.Combine(appData, "DBeaverData"), found, progress, cancellationToken);
            ProbeDataGrip(Path.Combine(appData, "JetBrains"), found, progress, cancellationToken);
            ProbeNavicat(Path.Combine(documents, "Navicat"), found, progress, cancellationToken);
            return Filter(found, existingRoots);
        }

        private static void ProbeDBeaver(
            string dataRoot,
            List<KnownSqlFolder> found,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            Report(progress, "正在查看 DBeaver…");
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string workspace in SafeDirectories(dataRoot, "workspace*"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (string project in SafeDirectories(workspace, "*"))
                {
                    string scripts = Path.Combine(project, "Scripts");
                    if (!ContainsSql(scripts, cancellationToken)) continue;
                    found.Add(new KnownSqlFolder("DBeaver", scripts));
                }
            }
        }

        private static void ProbeDataGrip(
            string jetBrains,
            List<KnownSqlFolder> found,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            Report(progress, "正在查看 DataGrip…");
            cancellationToken.ThrowIfCancellationRequested();
            foreach (string version in SafeDirectories(jetBrains, "DataGrip*"))
            {
                string consoles = Path.Combine(version, "consoles");
                if (!ContainsSql(consoles, cancellationToken)) continue;
                found.Add(new KnownSqlFolder("DataGrip", consoles));
            }
        }

        private static void ProbeNavicat(
            string navicat,
            List<KnownSqlFolder> found,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken)
        {
            Report(progress, "正在查看 Navicat…");
            cancellationToken.ThrowIfCancellationRequested();
            if (!ContainsSql(navicat, cancellationToken)) return;
            found.Add(new KnownSqlFolder("Navicat", navicat));
        }

        private static void Report(IProgress<OperationProgress> progress, string message)
        {
            if (progress == null) return;
            progress.Report(new OperationProgress
            {
                Stage = OperationStage.Reading,
                Message = message,
                IsIndeterminate = true
            });
        }

        /// <summary>第三方默认位置允许跳过不可读目录；父目录属性未知时不继续枚举。</summary>
        private static IEnumerable<string> SafeDirectories(string parent, string pattern)
        {
            if (string.IsNullOrWhiteSpace(parent) || IsReparsePoint(parent))
                yield break;
            string[] directories;
            try
            {
                directories = Directory.GetDirectories(parent, pattern);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is System.Security.SecurityException)
            {
                yield break;
            }

            foreach (string directory in directories)
            {
                if (!IsReparsePoint(directory))
                    yield return directory;
            }
        }

        private static bool ContainsSql(string directory, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(directory) || IsReparsePoint(directory))
                return false;
            Stack<string> pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string current = pending.Pop();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(current, "*.sql"))
                    {
                        if (!string.IsNullOrEmpty(file)) return true;
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                    || exception is System.Security.SecurityException)
                {
                    // 第三方候选目录不可读时允许跳过，不影响用户已登记目录的读取契约。
                    continue;
                }

                try
                {
                    foreach (string child in Directory.EnumerateDirectories(current))
                    {
                        if (!IsReparsePoint(child))
                            pending.Push(child);
                    }
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                    || exception is System.Security.SecurityException)
                {
                    // 第三方目录在探测期间消失或拒绝访问时，不再深入该分支。
                    continue;
                }
            }

            return false;
        }

        private static IReadOnlyList<KnownSqlFolder> Filter(List<KnownSqlFolder> found, IReadOnlyList<string> existingRoots)
        {
            List<string> roots = new List<string>();
            if (existingRoots != null)
            {
                foreach (string root in existingRoots)
                {
                    if (!string.IsNullOrWhiteSpace(root))
                        roots.Add(Normalize(root));
                }
            }

            found.Sort((left, right) => left.Path.Length.CompareTo(right.Path.Length));
            List<KnownSqlFolder> accepted = new List<KnownSqlFolder>();
            foreach (KnownSqlFolder folder in found)
            {
                string path = Normalize(folder.Path);
                if (Overlaps(roots, path) || OverlapsAccepted(accepted, path)) continue;
                accepted.Add(new KnownSqlFolder(folder.Product, path));
                roots.Add(path);
            }

            return accepted.AsReadOnly();
        }

        private static bool OverlapsAccepted(List<KnownSqlFolder> accepted, string path)
        {
            foreach (KnownSqlFolder folder in accepted)
            {
                if (IsSameOrInside(folder.Path, path) || IsSameOrInside(path, folder.Path))
                    return true;
            }

            return false;
        }

        private static bool Overlaps(List<string> roots, string path)
        {
            foreach (string root in roots)
            {
                if (IsSameOrInside(root, path) || IsSameOrInside(path, root))
                    return true;
            }

            return false;
        }

        private static bool IsSameOrInside(string parent, string child)
        {
            if (string.Equals(parent, child, StringComparison.OrdinalIgnoreCase)) return true;
            return child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        /// <summary>属性不可读的第三方路径按不可递归处理，不把未知属性视为安全目录。</summary>
        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                || exception is System.Security.SecurityException)
            {
                // 默认位置探测允许降级，但未知属性不允许递归。
                return true;
            }
        }
    }

    /// <summary>一处可导入的默认 SQL 目录。</summary>
    public sealed class KnownSqlFolder
    {
        /// <summary>记下软件名和文件夹路径。</summary>
        /// <param name="product">软件名称，例如 DBeaver。</param>
        /// <param name="path">含 SQL 文件的文件夹。</param>
        public KnownSqlFolder(string product, string path)
        {
            Product = product ?? string.Empty;
            Path = path ?? string.Empty;
        }

        /// <summary>获取软件名称。</summary>
        public string Product { get; }

        /// <summary>获取文件夹完整路径。</summary>
        public string Path { get; }

        /// <summary>勾选列表里显示的一行。</summary>
        /// <returns>软件名和路径。</returns>
        public override string ToString()
        {
            return Product + "    " + Path;
        }
    }
}
