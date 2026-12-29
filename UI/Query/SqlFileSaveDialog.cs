using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Services;
using DB2Sheet.UI.Ai;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>让用户从 SQL 文件树里选文件夹或待覆盖的文件，并填写文件名。</summary>
    /// <remarks>只返回路径和文件名，不写文件。必须在界面线程以模态方式打开。</remarks>
    internal sealed class SqlFileSaveDialog : AppForm
    {
        private const int ContentPadding = 16;
        private readonly SqlSchemeTree _folders;
        private readonly TextBox _nameBox;
        private readonly string _initialFolder;
        private readonly AiNameSuggestionBar _aiBar;
        private readonly TableLayoutPanel _contentRoot;
        private readonly TableLayoutPanel _outerRoot;
        private readonly DialogActionBar _actionBar;

        /// <summary>创建保存对话框。</summary>
        /// <param name="queries">用来列出文件夹和 SQL 文件的仓储。</param>
        /// <param name="initialFolder">默认选中的文件夹。不在树上时不预选。</param>
        /// <param name="initialName">文件名输入框的初值。</param>
        private SqlFileSaveDialog(IQueryProfileRepository queries, string initialFolder, string initialName,
            AiNameSuggestionRequest ai)
        {
            if (queries == null) throw new ArgumentNullException(nameof(queries));
            InitializeWindow(
                "保存文件",
                520,
                430,
                new Size(460, 360),
                FormStartPosition.CenterParent);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;

            _initialFolder = initialFolder ?? string.Empty;
            _folders = new SqlSchemeTree(queries, true);
            _folders.Reload();
            _folders.LoadFailed += FolderLoadFailed;
            _folders.AfterSelect += (sender, e) => FillSelectedFileName();
            // 改过文件名后再点已选中的文件不会触发 AfterSelect。
            _folders.FileChosen += (sender, e) => FillSelectedFileName();
            _folders.NodeMouseDoubleClick += FileDoubleClick;
            Label placeLabel = new Label
            {
                Text = "保存到",
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
            Label nameLabel = new Label
            {
                Text = "文件名",
                AutoSize = true,
                Margin = new Padding(0, 10, 0, 6)
            };
            _nameBox = new TextBox
            {
                Dock = DockStyle.Top,
                Margin = Padding.Empty,
                Text = initialName ?? string.Empty
            };
            DialogActionButton okButton = new DialogActionButton("确定", DialogResult.None, true);
            DialogActionButton cancelButton = new DialogActionButton("取消", DialogResult.Cancel, false);
            okButton.Click += OkClick;
            _actionBar = new DialogActionBar(okButton, cancelButton);
            _contentRoot = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100),
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.AutoSize));
            _contentRoot.Padding = new Padding(ContentPadding);
            _contentRoot.Margin = Padding.Empty;
            Control nameControl;
            if (ai != null && ai.Context != null && AiNameSuggestionService.HasAvailableModels(ai.Assistant))
            {
                _aiBar = new AiNameSuggestionBar(ai);
                _aiBar.SuggestionChosen += SuggestionChosen;
                nameControl = _aiBar.CreateInputHost(_nameBox);
            }
            else
            {
                nameControl = new InputFrame(_nameBox);
            }
            _contentRoot.Controls.Add(placeLabel, 0, 0);
            _contentRoot.Controls.Add(LightBorder.Wrap(_folders), 0, 1);
            _contentRoot.Controls.Add(nameLabel, 0, 2);
            _contentRoot.Controls.Add(nameControl, 0, 3);
            _outerRoot = DialogActionBar.CreateShell(_contentRoot, _actionBar);
            Controls.Add(_outerRoot);
            AcceptButton = okButton;
            CancelButton = cancelButton;
            Shown += SaveDialogShown;
        }

        /// <summary>树上选中文件时填入文件名；选中文件夹时保留已输入的名称。</summary>
        private void FillSelectedFileName()
        {
            string path = _folders.SelectedFilePath;
            if (path.Length > 0) _nameBox.Text = Path.GetFileName(path);
        }

        /// <summary>左键双击文件等同于填名后确定。</summary>
        private void FileDoubleClick(object sender, TreeNodeMouseClickEventArgs e)
        {
            if (e.Button != MouseButtons.Left || _folders.SelectedFilePath.Length == 0
                || e.Node != _folders.SelectedNode) return;
            FillSelectedFileName();
            // 等树处理完鼠标消息再关窗。
            BeginInvoke(new Action(() =>
            {
                if (!IsDisposed) OkClick(this, EventArgs.Empty);
            }));
        }

        /// <summary>候选被点击后填入文件名并选中主干，不自动确定。</summary>
        private void SuggestionChosen(object sender, string name)
        {
            _nameBox.Text = name + ".sql";
            _nameBox.Focus();
            _nameBox.Select(0, name.Length);
        }

        /// <summary>首次显示时按 DPI 更新内边距和底栏高度，并按复合命名条相对纯输入框的额外高度调整窗口高度。</summary>
        protected override void PrepareFirstShow()
        {
            base.PrepareFirstShow();
            UpdateDialogMetrics();
            if (_aiBar == null) return;
            int barHeight = _aiBar.GetPreferredSize(new Size(Math.Max(1, ClientSize.Width), 0)).Height + _aiBar.Margin.Vertical;
            int extraHeight = Math.Max(0, barHeight - _nameBox.PreferredHeight);
            if (extraHeight == 0) return;
            Height = Math.Min(DisplayWorkingArea.Height - 16, Height + extraHeight);
            PerformLayout();
        }

        /// <summary>显示环境变化后重新测量内边距与底栏高度。</summary>
        protected override void OnDisplayEnvironmentChanged()
        {
            base.OnDisplayEnvironmentChanged();
            UpdateDialogMetrics();
        }

        private void UpdateDialogMetrics()
        {
            if (_outerRoot == null || _contentRoot == null || _actionBar == null || IsDisposed || Disposing) return;
            Padding contentPadding = new Padding(ScaleLogical(this, ContentPadding));
            if (_contentRoot.Padding != contentPadding) _contentRoot.Padding = contentPadding;
            DialogActionBar.UpdateBarHeight(_outerRoot, _actionBar, this);
        }

        /// <summary>关闭时立即取消在途的建议请求。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_aiBar != null) _aiBar.CancelPending();
            base.OnFormClosing(e);
        }

        /// <summary>窗口显示后再展开并滚到原来的文件夹。句柄还没建好时选中留不住。</summary>
        private void SaveDialogShown(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_initialFolder)) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                try { _folders.SelectDirectory(_initialFolder); }
                catch (Exception exception) { FolderLoadFailed(_folders, exception); }
            }));
        }

        /// <summary>保存位置树的 UI 读取边界；保留文件名草稿和已有目录，完整展示错误供重试。</summary>
        private void FolderLoadFailed(object sender, Exception exception)
        {
            MessageDialog.Error(this, exception);
        }

        /// <summary>选中的文件夹完整路径。</summary>
        public string FolderPath { get; private set; }

        /// <summary>确认后的文件名，已补上 <c>.sql</c>。</summary>
        public string FileName { get; private set; }

        /// <summary>打开保存对话框。</summary>
        /// <param name="owner">父窗口。</param>
        /// <param name="queries">SQL 文件仓储。</param>
        /// <param name="initialFolder">默认文件夹。不在树上时不预选。</param>
        /// <param name="initialName">默认文件名。</param>
        /// <param name="folderPath">用户选中的文件夹。</param>
        /// <param name="fileName">用户确认的文件名。</param>
        /// <returns>用户确定时为 true。</returns>
        public static bool TryShow(
            IWin32Window owner,
            IQueryProfileRepository queries,
            string initialFolder,
            string initialName,
            out string folderPath,
            out string fileName,
            AiNameSuggestionRequest aiSuggestions = null)
        {
            using (SqlFileSaveDialog dialog = new SqlFileSaveDialog(queries, initialFolder, initialName, aiSuggestions))
            {
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                {
                    folderPath = string.Empty;
                    fileName = string.Empty;
                    return false;
                }

                folderPath = dialog.FolderPath;
                fileName = dialog.FileName;
                return true;
            }
        }

        private void OkClick(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_folders.SelectedPath))
            {
                MessageDialog.Warn(this, "请选择一个文件夹。", Text);
                return;
            }

            string name = (_nameBox.Text ?? string.Empty).Trim();
            if (name.Length == 0)
            {
                MessageDialog.Warn(this, "请输入文件名。", Text);
                return;
            }

            if (!name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                name += ".sql";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name == ".sql")
            {
                MessageDialog.Warn(this, "文件名不能包含 \\ / : * ? \" < > |。", Text);
                return;
            }

            FolderPath = _folders.SelectedPath;
            FileName = name;
            DialogResult = DialogResult.OK;
            Close();
        }

    }
}
