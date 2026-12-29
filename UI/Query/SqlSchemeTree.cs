using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>用树显示用户加入的 SQL 文件夹。展开时只读下一层。</summary>
    /// <remarks>
    /// 点加号展开、点减号折叠。右键点在节点上时选中该项。左键点 <c>.sql</c> 才通知打开。
    /// 选中用浅灰整行。根节点在名称后用灰色小字画路径，超出可见宽度时省略。必须在界面线程使用。
    /// </remarks>
    internal sealed class SqlSchemeTree : TreeView
    {
        private const string PendingChild = "\0";
        private const int TvmFirst = 0x1100;
        private const int TvmSetExtendedStyle = TvmFirst + 44;
        private const int TvsExDoubleBuffer = 0x0004;

        private readonly IQueryProfileRepository _queries;
        private readonly ISettingsStore _settings;
        private Font _pathFont;
        private readonly HashSet<string> _userExpanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _openFilePath = string.Empty;
        private string _filterKeyword = string.Empty;
        private TreeNode _hoverNode;
        private bool _restoring;
        private int _reloadGeneration;

        /// <summary>创建树并装入文件夹与脚本图标；查询树使用工作区底色，保存位置树保持原有外观。</summary>
        /// <param name="queries">SQL 文件仓储。列出和判断根都走这里。</param>
        /// <param name="savePicker">为 true 时用于保存窗口选择位置或待覆盖文件：保持默认底色，不读写展开记录。</param>
        /// <param name="settings">记住展开文件夹的会话设置。保存对话框不传，不读也不写。</param>
        public SqlSchemeTree(IQueryProfileRepository queries, bool savePicker = false, ISettingsStore settings = null)
        {
            _queries = queries ?? throw new ArgumentNullException(nameof(queries));
            BorderStyle = BorderStyle.None;
            if (!savePicker) BackColor = AppPresentation.WorkspaceBackColor;
            _settings = savePicker ? null : settings;
            LoadExpandedSetting();
            Dock = DockStyle.Fill;
            HideSelection = false;
            ShowLines = true;
            ShowPlusMinus = true;
            ShowRootLines = true;
            ShowNodeToolTips = true;
            DrawMode = TreeViewDrawMode.OwnerDrawText;
            PathSeparator = "\n";
            ImageList = new ImageList { ImageSize = new Size(16, 16), ColorDepth = ColorDepth.Depth32Bit };
            ImageList.Images.Add("folder", DatabaseTreeImageCatalog.LoadActionIcon("icon_folder.png"));
            ImageList.Images.Add("file", DatabaseTreeImageCatalog.LoadActionIcon("icon_script.png"));
            UpdateRowMetrics();
            BeforeExpand += SchemeBeforeExpand;
            AfterExpand += SchemeAfterExpand;
            AfterCollapse += SchemeAfterCollapse;
            NodeMouseClick += SchemeNodeMouseClick;
            MouseDown += SchemeMouseDown;
            MouseMove += SchemeMouseMove;
            MouseLeave += SchemeMouseLeave;
            DrawNode += SchemeDrawNode;
        }

        /// <summary>左键点中一个 <c>.sql</c> 时触发。打开路径见 <see cref="OpenFilePath"/>。</summary>
        public event EventHandler FileChosen;

        /// <summary>展开文件夹读磁盘失败时触发。调用方弹出错误详情。</summary>
        public event EventHandler<Exception> LoadFailed;

        /// <summary>右键命中的节点。点在空白处时为空。</summary>
        public TreeNode MenuNode { get; private set; }

        /// <summary>当前打开的 SQL 文件路径。没有时为空。</summary>
        public string OpenFilePath
        {
            get { return _openFilePath ?? string.Empty; }
        }

        /// <summary>当前选中的文件夹路径；选中文件时为它所在的文件夹。没有选中时为空。</summary>
        public string SelectedPath
        {
            get
            {
                TreeNode node = SelectedNode;
                if (node != null && !IsDirectory(node)) node = node.Parent;
                return PathOf(node);
            }
        }

        /// <summary>当前选中的 SQL 文件路径。选中的不是文件时为空。</summary>
        public string SelectedFilePath
        {
            get { return IsDirectory(SelectedNode) ? string.Empty : PathOf(SelectedNode); }
        }

        /// <summary>按已保存的根重画整棵树。筛选中则按当前关键字重筛，否则恢复用户展开的文件夹。</summary>
        public void Reload()
        {
            _reloadGeneration++;
            try { ReloadSnapshot(); }
            catch (Exception exception) when (LoadFailed != null) { LoadFailed.Invoke(this, exception); }
        }

        /// <summary>在首屏阶段异步读取 SQL 根目录与记忆展开节点，避免磁盘或网络目录阻塞打开窗体。</summary>
        /// <param name="onRootsKnown">在 UI 线程读取到根列表是否为空后的回调。</param>
        public void ReloadAsync(Action<bool> onRootsKnown = null)
        {
            if (_filterKeyword.Length > 0)
            {
                Reload();
                onRootsKnown?.Invoke(Nodes.Count == 0);
                return;
            }

            int generation = ++_reloadGeneration;
            IReadOnlyList<string> roots;
            try
            {
                roots = _queries.GetRoots();
            }
            catch (Exception exception)
            {
                if (LoadFailed != null) LoadFailed.Invoke(this, exception);
                onRootsKnown?.Invoke(Nodes.Count == 0);
                return;
            }

            if (roots == null || roots.Count == 0)
            {
                _restoring = true;
                BeginUpdate();
                try
                {
                    Nodes.Clear();
                }
                finally
                {
                    EndUpdate();
                    _restoring = false;
                }
                onRootsKnown?.Invoke(true);
                return;
            }

            // 首帧先放入折叠根占位，零磁盘枚举开销
            _restoring = true;
            BeginUpdate();
            try
            {
                List<TreeNode> placeholders = new List<TreeNode>(roots.Count);
                foreach (string root in roots)
                {
                    string name = System.IO.Path.GetFileName(root);
                    TreeNode node = new TreeNode(string.IsNullOrEmpty(name) ? root : name)
                    {
                        ImageKey = "folder",
                        SelectedImageKey = "folder",
                        ToolTipText = root,
                        Tag = "root",
                        Name = root
                    };
                    node.Nodes.Add(PendingChild);
                    placeholders.Add(node);
                }

                Nodes.Clear();
                Nodes.AddRange(placeholders.ToArray());
            }
            finally
            {
                EndUpdate();
                _restoring = false;
            }

            onRootsKnown?.Invoke(false);

            HashSet<string> expanded = new HashSet<string>(_userExpanded, StringComparer.OrdinalIgnoreCase);
            string open = _openFilePath;
            Task.Run(() =>
            {
                List<AsyncDirSnapshot> snapshots = new List<AsyncDirSnapshot>(roots.Count);
                Exception error = null;
                try
                {
                    foreach (string root in roots)
                    {
                        string name = System.IO.Path.GetFileName(root);
                        snapshots.Add(BuildAsyncDirSnapshot(root, name, true, expanded, new List<string>()));
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                if (IsDisposed || Disposing) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (IsDisposed || Disposing || generation != _reloadGeneration || _filterKeyword.Length > 0)
                            return;

                        if (error != null)
                        {
                            LoadFailed?.Invoke(this, error);
                            return;
                        }

                        ApplyAsyncSnapshots(snapshots, open);
                    }));
                }
                catch (InvalidOperationException)
                {
                    // 窗口释放与后台枚举竞争时忽略发布。
                }
            });
        }

        private AsyncDirSnapshot BuildAsyncDirSnapshot(
            string path,
            string name,
            bool root,
            HashSet<string> expanded,
            List<string> ancestors)
        {
            string normalized = Normalize(path);
            AsyncDirSnapshot snapshot = new AsyncDirSnapshot
            {
                Path = path,
                Name = string.IsNullOrEmpty(name) ? path : name,
                IsRoot = root
            };

            ancestors.Add(normalized);
            try
            {
                IReadOnlyList<QuerySchemeNode> children = _queries.List(path);
                List<QuerySchemeNode> visible = new List<QuerySchemeNode>();
                foreach (QuerySchemeNode child in children)
                {
                    string childNorm = Normalize(child.FullPath);
                    if (string.Equals(childNorm, normalized, StringComparison.OrdinalIgnoreCase)) continue;
                    if (child.IsDirectory && ContainsIgnoreCase(ancestors, childNorm)) continue;
                    visible.Add(child);
                }

                snapshot.HasVisibleChild = visible.Count > 0;
                if (visible.Count > 0 && expanded.Contains(path))
                {
                    snapshot.Expanded = true;
                    foreach (QuerySchemeNode child in visible)
                    {
                        if (child.IsDirectory)
                            snapshot.Directories.Add(BuildAsyncDirSnapshot(child.FullPath, child.Name, false, expanded, ancestors));
                        else
                            snapshot.Files.Add(child);
                    }
                }
            }
            finally
            {
                ancestors.RemoveAt(ancestors.Count - 1);
            }

            return snapshot;
        }

        private void ApplyAsyncSnapshots(List<AsyncDirSnapshot> snapshots, string open)
        {
            _restoring = true;
            BeginUpdate();
            try
            {
                List<TreeNode> nodes = new List<TreeNode>(snapshots.Count);
                foreach (AsyncDirSnapshot snapshot in snapshots)
                    nodes.Add(CreateNodeFromSnapshot(snapshot));

                Nodes.Clear();
                Nodes.AddRange(nodes.ToArray());
                _openFilePath = open;
                SelectOpenFile();
            }
            finally
            {
                EndUpdate();
                _restoring = false;
            }
        }

        private static TreeNode CreateNodeFromSnapshot(AsyncDirSnapshot snapshot)
        {
            TreeNode node = new TreeNode(snapshot.Name)
            {
                ImageKey = "folder",
                SelectedImageKey = "folder",
                ToolTipText = snapshot.Path,
                Tag = snapshot.IsRoot ? "root" : "dir",
                Name = snapshot.Path
            };

            if (snapshot.Expanded)
            {
                foreach (AsyncDirSnapshot sub in snapshot.Directories)
                    node.Nodes.Add(CreateNodeFromSnapshot(sub));
                foreach (QuerySchemeNode file in snapshot.Files)
                    node.Nodes.Add(CreateFileNode(file.FullPath, file.Name));
                if (node.Nodes.Count > 0)
                    node.Expand();
            }
            else if (snapshot.HasVisibleChild)
            {
                node.Nodes.Add(PendingChild);
            }

            return node;
        }

        private static bool ContainsIgnoreCase(List<string> items, string target)
        {
            for (int index = 0; index < items.Count; index++)
            {
                if (string.Equals(items[index], target, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private sealed class AsyncDirSnapshot
        {
            public string Path;
            public string Name;
            public bool IsRoot;
            public bool HasVisibleChild;
            public bool Expanded;
            public readonly List<AsyncDirSnapshot> Directories = new List<AsyncDirSnapshot>();
            public readonly List<QuerySchemeNode> Files = new List<QuerySchemeNode>();
        }

        /// <summary>准备整树与展开快照，失败向操作边界上抛并保留旧节点。</summary>
        private void ReloadSnapshot()
        {
            if (_filterKeyword.Length > 0)
            {
                RebuildFilter();
                return;
            }

            string open = _openFilePath;
            _restoring = true;
            BeginUpdate();
            try
            {
                List<TreeNode> prepared = new List<TreeNode>();
                foreach (string root in _queries.GetRoots())
                {
                    TreeNode node = CreateDirectoryNode(root, System.IO.Path.GetFileName(root), true, null);
                    RestoreExpanded(node, _userExpanded);
                    prepared.Add(node);
                }
                Nodes.Clear();
                Nodes.AddRange(prepared.ToArray());
                _openFilePath = open;
                SelectOpenFile();
            }
            finally
            {
                EndUpdate();
                _restoring = false;
            }
        }

        /// <summary>按名称筛选。空白关键字清除筛选并回到筛选前的展开。</summary>
        /// <param name="keyword">文件夹名或文件名中的一段。首尾空白会去掉。</param>
        /// <remarks>必须在界面线程调用。会读取各根下的文件夹。读失败时触发 <see cref="LoadFailed"/>。</remarks>
        public void ApplyFilter(string keyword)
        {
            string previous = _filterKeyword;
            keyword = (keyword ?? string.Empty).Trim();
            try
            {
                if (keyword.Length == 0)
                {
                    if (_filterKeyword.Length == 0) return;
                    _filterKeyword = string.Empty;
                    ReloadSnapshot();
                    return;
                }

                _filterKeyword = keyword;
                RebuildFilter();
            }
            catch (Exception exception)
            {
                _filterKeyword = previous;
                if (LoadFailed == null) throw;
                LoadFailed.Invoke(this, exception);
            }
        }

        /// <summary>重读一个文件夹的下一层，并保持它下面已经展开的文件夹。</summary>
        /// <param name="node">要刷新的文件夹节点。</param>
        public void RefreshDirectory(TreeNode node)
        {
            if (_filterKeyword.Length > 0)
            {
                Reload();
                return;
            }

            if (node == null || !IsDirectory(node)) return;
            HashSet<string> expanded = CollectExpanded(node);
            _restoring = true;
            BeginUpdate();
            try
            {
                TreeNode prepared = CreateDirectoryNode(PathOf(node), node.Text, IsRoot(node), node.Parent);
                LoadChildren(prepared);
                foreach (TreeNode child in prepared.Nodes)
                    RestoreExpanded(child, expanded);
                TreeNode[] children = new TreeNode[prepared.Nodes.Count];
                prepared.Nodes.CopyTo(children, 0);
                prepared.Nodes.Clear();
                node.Nodes.Clear();
                node.Nodes.AddRange(children);
                if (expanded.Contains(PathOf(node)) && children.Length > 0)
                {
                    node.Expand();
                }
                else if (node.IsExpanded)
                {
                    node.Collapse();
                }

            }
            catch (Exception exception) when (LoadFailed != null)
            {
                LoadFailed?.Invoke(this, exception);
                return;
            }
            finally
            {
                EndUpdate();
                _restoring = false;
            }

            SelectOpenFile();
            SyncExpanded();
        }

        /// <summary>展开并选中指定文件夹。路径不在树上时不改选中。</summary>
        /// <param name="path">文件夹完整路径。</param>
        public void SelectDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            TreeNode node = RevealDirectory(path);
            if (node == null) return;
            SelectedNode = node;
            node.EnsureVisible();
        }

        /// <summary>记下当前打开的文件并在树上选中它。节点还没展开到时不改选中。</summary>
        /// <param name="path">文件完整路径。为空时取消选中。</param>
        public void SetOpenFile(string path)
        {
            _openFilePath = path ?? string.Empty;
            if (_openFilePath.Length > 0)
                RevealDirectory(System.IO.Path.GetDirectoryName(_openFilePath));
            SelectOpenFile();
        }

        /// <summary>展开到指定文件夹，并返回那个节点。</summary>
        /// <param name="directory">文件夹完整路径。</param>
        /// <returns>找到的节点。不在已加入的根里时为空。</returns>
        private TreeNode RevealDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return null;
            string target = Normalize(directory);
            foreach (TreeNode root in Nodes)
            {
                string rootPath = Normalize(PathOf(root));
                if (!string.Equals(target, rootPath, StringComparison.OrdinalIgnoreCase)
                    && !target.StartsWith(rootPath + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                TreeNode current = root;
                if (string.Equals(target, rootPath, StringComparison.OrdinalIgnoreCase))
                {
                    current.Expand();
                    return current;
                }

                string rest = target.Substring(rootPath.Length).Trim(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                foreach (string part in rest.Split(new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    current.Expand();
                    TreeNode next = null;
                    foreach (TreeNode child in current.Nodes)
                    {
                        if (string.Equals(child.Text, part, StringComparison.OrdinalIgnoreCase))
                        {
                            next = child;
                            break;
                        }
                    }

                    if (next == null) return null;
                    current = next;
                }

                current.Expand();
                return current;
            }

            return null;
        }

        /// <summary>判断路径是不是某个已加入根本身或其子路径。</summary>
        /// <param name="path">文件夹或文件路径。</param>
        /// <returns>落在某个根里时为 true。</returns>
        public bool IsInsideRoots(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string full = Normalize(path);
            foreach (string root in _queries.GetRoots())
            {
                if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
                if (full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>收集已经出现在树上的 <c>.sql</c> 文件名，供新建页签避开重名。</summary>
        /// <returns>文件名集合。未展开的文件夹里的文件不在其中。</returns>
        public IEnumerable<string> LoadedFileNames()
        {
            List<string> names = new List<string>();
            if (_filterKeyword.Length > 0)
            {
                foreach (string root in _queries.GetRoots())
                    CollectAllFileNames(root, names, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                return names;
            }

            foreach (TreeNode node in Nodes)
                CollectFileNames(node, names);
            return names;
        }

        /// <summary>句柄就绪后打开树的双缓冲，避免悬停换行时整棵树闪一下。</summary>
        /// <param name="e">句柄已创建。</param>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateRowMetrics();
            SendMessage(Handle, TvmSetExtendedStyle, (IntPtr)TvsExDoubleBuffer, (IntPtr)TvsExDoubleBuffer);
        }

        /// <summary>释放路径字体和图标。</summary>
        /// <param name="disposing">为 true 时释放托管资源。</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_pathFont != null) _pathFont.Dispose();
                _pathFont = null;
                ImageList list = ImageList;
                ImageList = null;
                if (list != null) list.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>继承字体变化时替换自有路径字体，防止构造期字体长期滞留。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            UpdateRowMetrics();
        }

        /// <summary>在父容器完成 DPI 更新后按最终字体和图标重测行高。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            UpdateRowMetrics();
        }

        /// <summary>仅在 UI 线程替换本树拥有的字体并确定单行高度，不改变文件或展开记录。</summary>
        private void UpdateRowMetrics()
        {
            if (Disposing || IsDisposed) return;
            Font previous = _pathFont;
            _pathFont = AppPresentation.DeriveFont(Font, FontStyle.Regular, Math.Max(7f, Font.Size - 1f));
            if (previous != null) previous.Dispose();
            int iconHeight = ImageList == null ? 16 : ImageList.ImageSize.Height;
            ItemHeight = Math.Max((int)Math.Ceiling(24 * DeviceDpi / 96D),
                Math.Max(iconHeight, Math.Max(Font.Height, _pathFont.Height)) + (int)Math.Ceiling(6 * DeviceDpi / 96D));
            Invalidate();
        }

        /// <summary>用户展开的 UI 异常边界；失败保留占位与已有节点，允许重试。</summary>
        private void SchemeBeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            if (_filterKeyword.Length > 0) return;
            try { LoadChildren(e.Node); }
            catch (Exception exception) when (LoadFailed != null)
            {
                e.Cancel = true;
                LoadFailed?.Invoke(this, exception);
            }
        }

        /// <summary>用户展开文件夹后记住。筛选和恢复展开时不写。</summary>
        private void SchemeAfterExpand(object sender, TreeViewEventArgs e)
        {
            if (_restoring || _filterKeyword.Length > 0) return;
            SyncExpanded();
        }

        /// <summary>用户折叠文件夹后记住。筛选和恢复展开时不写。</summary>
        private void SchemeAfterCollapse(object sender, TreeViewEventArgs e)
        {
            if (_restoring || _filterKeyword.Length > 0) return;
            SyncExpanded();
        }

        private void SchemeNodeMouseClick(object sender, TreeNodeMouseClickEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.Node == null || e.Clicks != 1 || IsDirectory(e.Node)) return;
            _openFilePath = PathOf(e.Node);
            SelectedNode = e.Node;
            FileChosen?.Invoke(this, EventArgs.Empty);
        }

        private void SchemeMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            MenuNode = GetNodeAt(e.Location);
            if (MenuNode != null)
                SelectedNode = MenuNode;
        }

        private void SchemeMouseMove(object sender, MouseEventArgs e)
        {
            TreeNode node = GetNodeAt(e.Location);
            if (node == _hoverNode) return;
            TreeNode previous = _hoverNode;
            _hoverNode = node;
            InvalidateNodeRow(previous);
            InvalidateNodeRow(node);
        }

        private void SchemeMouseLeave(object sender, EventArgs e)
        {
            if (_hoverNode == null) return;
            TreeNode previous = _hoverNode;
            _hoverNode = null;
            InvalidateNodeRow(previous);
        }

        /// <summary>只重画一行，避免悬停换行时整棵树闪一下。</summary>
        /// <param name="node">要重画的节点。为空时不画。</param>
        private void InvalidateNodeRow(TreeNode node)
        {
            if (node == null) return;
            Rectangle bounds = node.Bounds;
            Invalidate(new Rectangle(0, bounds.Y, ClientSize.Width, bounds.Height));
        }

        /// <summary>绘制名称与路径；选中用统一浅蓝，悬停用强调灰。</summary>
        private void SchemeDrawNode(object sender, DrawTreeNodeEventArgs e)
        {
            if (e.Node == null || e.Node.Text == PendingChild)
            {
                e.DrawDefault = true;
                return;
            }

            bool selected = (e.State & TreeNodeStates.Selected) == TreeNodeStates.Selected;
            bool hover = !selected && e.Node == _hoverNode;
            Color back = selected ? AppPresentation.SelectionBackColor
                : hover ? AppPresentation.WorkspaceAccentColor : BackColor;
            Color fore = selected ? AppPresentation.SelectionForeColor : ForeColor;
            TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            Rectangle row = new Rectangle(e.Bounds.X, e.Bounds.Y, Math.Max(0, ClientSize.Width - e.Bounds.X), e.Bounds.Height);
            using (SolidBrush brush = new SolidBrush(back))
                e.Graphics.FillRectangle(brush, row);

            if (!IsRoot(e.Node))
            {
                DrawNodeName(e.Graphics, e.Node.Text, Font, row, fore, back, flags | TextFormatFlags.EndEllipsis, selected);
                return;
            }

            int nameWidth = TextRenderer.MeasureText(e.Graphics, e.Node.Text, Font, new Size(int.MaxValue, row.Height), flags).Width;
            Rectangle nameBounds = new Rectangle(row.X, row.Y, Math.Min(nameWidth, row.Width), row.Height);
            Rectangle pathBounds = new Rectangle(row.X + nameBounds.Width, row.Y, Math.Max(0, row.Width - nameBounds.Width), row.Height);
            DrawNodeName(e.Graphics, e.Node.Text, Font, nameBounds, fore, back, flags, selected);
            if (pathBounds.Width <= 8) return;
            TextRenderer.DrawText(
                e.Graphics,
                "  " + PathOf(e.Node),
                _pathFont,
                pathBounds,
                selected && SystemInformation.HighContrast ? SystemColors.HighlightText : SystemColors.GrayText,
                back,
                flags | TextFormatFlags.EndEllipsis);
        }

        /// <summary>先完整准备下一层，再替换节点；读取失败上抛且不清除旧占位。</summary>
        private void LoadChildren(TreeNode node)
        {
            if (node == null || !IsDirectory(node) || node.Nodes.Count != 1 || node.Nodes[0].Text != PendingChild)
                return;
            IReadOnlyList<QuerySchemeNode> children = _queries.List(PathOf(node));
            List<TreeNode> prepared = new List<TreeNode>();

            foreach (QuerySchemeNode child in children)
            {
                if (child.IsDirectory && IsAncestor(node, child.FullPath)) continue;
                TreeNode created = child.IsDirectory
                    ? CreateDirectoryNode(child.FullPath, child.Name, false, node)
                    : CreateFileNode(child.FullPath, child.Name);
                prepared.Add(created);
            }

            node.Nodes.Clear();
            node.Nodes.AddRange(prepared.ToArray());

            if (node.Nodes.Count == 0 && node.IsExpanded)
                node.Collapse();
        }

        private TreeNode CreateDirectoryNode(string path, string name, bool root, TreeNode parent)
        {
            TreeNode node = new TreeNode(string.IsNullOrEmpty(name) ? path : name)
            {
                ImageKey = "folder",
                SelectedImageKey = "folder",
                ToolTipText = path,
                Tag = root ? "root" : "dir"
            };
            node.Name = path;
            if (HasVisibleChild(path, parent))
                node.Nodes.Add(PendingChild);
            return node;
        }

        /// <summary>下一层是否有要显示的子项。空文件夹不挂占位，因此没有加减号。</summary>
        /// <param name="directory">要查看的文件夹。</param>
        /// <param name="parent">它的上级节点。用来跳过指回上级的循环链接。</param>
        /// <returns>有子文件夹或 <c>.sql</c> 时为 true。</returns>
        private bool HasVisibleChild(string directory, TreeNode parent)
        {
            IReadOnlyList<QuerySchemeNode> children = _queries.List(directory);

            foreach (QuerySchemeNode child in children)
            {
                if (child.IsDirectory && parent != null && IsAncestor(parent, child.FullPath)) continue;
                if (string.Equals(Normalize(child.FullPath), Normalize(directory), StringComparison.OrdinalIgnoreCase))
                    continue;
                return true;
            }

            return false;
        }

        private static TreeNode CreateFileNode(string path, string name)
        {
            TreeNode node = new TreeNode(name)
            {
                ImageKey = "file",
                SelectedImageKey = "file",
                Tag = "file"
            };
            node.Name = path;
            return node;
        }

        private void SelectOpenFile()
        {
            SelectedNode = string.IsNullOrEmpty(_openFilePath) ? null : FindFile(_openFilePath);
        }

        private TreeNode FindFile(string path)
        {
            foreach (TreeNode node in Nodes)
            {
                TreeNode found = FindFile(node, path);
                if (found != null) return found;
            }

            return null;
        }

        private TreeNode FindFile(TreeNode node, string path)
        {
            if (!IsDirectory(node) && string.Equals(PathOf(node), path, StringComparison.OrdinalIgnoreCase))
                return node;
            foreach (TreeNode child in node.Nodes)
            {
                if (child.Text == PendingChild) continue;
                TreeNode found = FindFile(child, path);
                if (found != null) return found;
            }

            return null;
        }

        private HashSet<string> CollectExpanded()
        {
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TreeNode node in Nodes)
                CollectExpanded(node, paths);
            return paths;
        }

        private HashSet<string> CollectExpanded(TreeNode node)
        {
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectExpanded(node, paths);
            return paths;
        }

        private void CollectExpanded(TreeNode node, HashSet<string> paths)
        {
            if (node.IsExpanded) paths.Add(PathOf(node));
            foreach (TreeNode child in node.Nodes)
            {
                if (child.Text == PendingChild) continue;
                CollectExpanded(child, paths);
            }
        }

        private void RestoreExpanded(HashSet<string> expanded)
        {
            foreach (TreeNode node in Nodes)
                RestoreExpanded(node, expanded);
        }

        private void RestoreExpanded(TreeNode node, HashSet<string> expanded)
        {
            if (!expanded.Contains(PathOf(node)) || node.Nodes.Count == 0) return;
            LoadChildren(node);
            node.Expand();
            foreach (TreeNode child in node.Nodes)
            {
                if (child.Text == PendingChild || !IsDirectory(child)) continue;
                RestoreExpanded(child, expanded);
            }
        }

        private static void CollectFileNames(TreeNode node, List<string> names)
        {
            if (!IsDirectory(node) && node.Text != PendingChild)
                names.Add(node.Text);
            foreach (TreeNode child in node.Nodes)
            {
                if (child.Text == PendingChild) continue;
                CollectFileNames(child, names);
            }
        }

        private static bool IsAncestor(TreeNode node, string childPath)
        {
            string child = Normalize(childPath);
            for (TreeNode current = node; current != null; current = current.Parent)
            {
                if (string.Equals(Normalize(PathOf(current)), child, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static bool IsDirectory(TreeNode node)
        {
            return node != null && (IsRoot(node) || string.Equals(node.Tag as string, "dir", StringComparison.Ordinal));
        }

        private static bool IsRoot(TreeNode node)
        {
            return node != null && string.Equals(node.Tag as string, "root", StringComparison.Ordinal);
        }

        private static string PathOf(TreeNode node)
        {
            return node == null ? string.Empty : node.Name ?? string.Empty;
        }

        private static string Normalize(string path)
        {
            return System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        }

        /// <summary>画节点名称。未选中且命中筛选时，命中片段用黄底。</summary>
        private void DrawNodeName(Graphics graphics, string text, Font font, Rectangle bounds, Color fore, Color back, TextFormatFlags flags, bool selected)
        {
            if (!selected && _filterKeyword.Length > 0)
            {
                MatchHighlight.DrawText(graphics, text, font, bounds, fore, back, _filterKeyword, flags);
                return;
            }

            TextRenderer.DrawText(graphics, text, font, bounds, fore, back, flags);
        }

        /// <summary>完整准备筛选快照后再替换可见节点，读取失败不交付部分结果。</summary>
        private void RebuildFilter()
        {
            string open = _openFilePath;
            _restoring = true;
            BeginUpdate();
            try
            {
                List<TreeNode> prepared = new List<TreeNode>();
                List<string> ancestors = new List<string>();
                foreach (string root in _queries.GetRoots())
                {
                    string name = System.IO.Path.GetFileName(root);
                    if (string.IsNullOrEmpty(name)) name = root;
                    TreeNode node = BuildFilteredDirectory(root, name, true, ancestors);
                    if (node != null) prepared.Add(node);
                }

                Nodes.Clear();
                Nodes.AddRange(prepared.ToArray());
                _openFilePath = open;
                SelectOpenFile();
            }
            finally
            {
                EndUpdate();
                _restoring = false;
            }
        }

        /// <summary>建一棵只含命中项和上级文件夹的子树。自身和后代都未命中时返回空。</summary>
        /// <param name="path">文件夹完整路径。</param>
        /// <param name="name">显示名。</param>
        /// <param name="root">为 true 时标成根节点。</param>
        /// <param name="ancestors">从根到当前文件夹的路径，用来跳过指回上级的循环链接。</param>
        private TreeNode BuildFilteredDirectory(string path, string name, bool root, List<string> ancestors)
        {
            string normalized = Normalize(path);
            for (int index = 0; index < ancestors.Count; index++)
            {
                if (string.Equals(ancestors[index], normalized, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            ancestors.Add(normalized);
            List<TreeNode> children = new List<TreeNode>();
            try
            {
                IReadOnlyList<QuerySchemeNode> listed = _queries.List(path);

                if (listed != null)
                {
                    foreach (QuerySchemeNode child in listed)
                    {
                        if (string.Equals(Normalize(child.FullPath), normalized, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (child.IsDirectory)
                        {
                            TreeNode sub = BuildFilteredDirectory(child.FullPath, child.Name, false, ancestors);
                            if (sub != null) children.Add(sub);
                        }
                        else if (MatchHighlight.Contains(child.Name, _filterKeyword))
                        {
                            children.Add(CreateFileNode(child.FullPath, child.Name));
                        }
                    }
                }
            }
            finally
            {
                ancestors.RemoveAt(ancestors.Count - 1);
            }

            if (!MatchHighlight.Contains(name, _filterKeyword) && children.Count == 0)
                return null;

            TreeNode node = new TreeNode(string.IsNullOrEmpty(name) ? path : name)
            {
                ImageKey = "folder",
                SelectedImageKey = "folder",
                ToolTipText = path,
                Tag = root ? "root" : "dir",
                Name = path
            };
            foreach (TreeNode child in children)
                node.Nodes.Add(child);
            if (children.Count > 0)
                node.Expand();
            return node;
        }

        /// <summary>把当前展开的文件夹写进会话，并更新内存中的展开集合。</summary>
        private void SyncExpanded()
        {
            if (_settings == null || _filterKeyword.Length > 0) return;
            _userExpanded.Clear();
            foreach (string path in CollectExpanded())
                _userExpanded.Add(path);
            StringBuilder builder = new StringBuilder();
            foreach (string path in _userExpanded)
            {
                if (builder.Length > 0) builder.Append('\n');
                builder.Append(path);
            }

            _settings.Set(CoreSettings.QuerySchemeExpanded, builder.ToString());
        }

        /// <summary>读出上次展开的文件夹。保存对话框不读。</summary>
        private void LoadExpandedSetting()
        {
            if (_settings == null) return;
            string raw = _settings.Get(CoreSettings.QuerySchemeExpanded) ?? string.Empty;
            string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
                _userExpanded.Add(line.Trim());
        }

        /// <summary>筛选时列出根下全部 SQL 文件名，避免被藏起的文件让新建查询重名。</summary>
        /// <param name="directory">要列出的文件夹。</param>
        /// <param name="names">收集到的文件名。调用方持有。</param>
        /// <param name="visited">已经进入过的路径，用来跳过循环链接。</param>
        /// <remarks>列目录失败时少算几个名字，不打断新建查询。这不是用户点下的读取，所以不弹错误详情。</remarks>
        private void CollectAllFileNames(string directory, List<string> names, HashSet<string> visited)
        {
            string normalized;
            try
            {
                normalized = Normalize(directory);
            }
            catch (Exception)
            {
                return;
            }

            if (!visited.Add(normalized)) return;
            IReadOnlyList<QuerySchemeNode> children;
            try
            {
                children = _queries.List(directory);
            }
            catch (Exception)
            {
                return;
            }

            foreach (QuerySchemeNode child in children)
            {
                if (child.IsDirectory)
                    CollectAllFileNames(child.FullPath, names, visited);
                else
                    names.Add(child.Name);
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
