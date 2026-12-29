using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.Services;
using DB2Sheet.Storage;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>导入、核对和删除 Skill。正文只读，只作为发给模型的上下文，不会执行，也不会打开其中的链接。</summary>
    /// <remarks>
    /// 不在窗体里编写。名称来自文件名；文件名是 SKILL.md 时改用所在文件夹名，避免多份都叫 SKILL。
    /// 与已有 Skill 同名时问一次是否覆盖，名称本身就是标识，对话里已勾选的不会丢。同一批后选的同名文件以后选的为准。
    /// </remarks>
    public sealed class AiSkillSettingsPage : SettingsPage
    {
        private readonly AiAssistant _assistant;
        /// <summary>借用进程级缓存图像，页面及列表均不拥有它，不得在页面释放时 Dispose。</summary>
        private readonly Image _skillIcon = AiModelIcons.Skill(true);
        private readonly ToolTip _tips = new ToolTip();
        private readonly ContextMenuStrip _listMenu = new ContextMenuStrip();
        private readonly AddItemListBox _list;
        private readonly TextBox _body = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true,
            BorderStyle = BorderStyle.None,
            BackColor = AppPresentation.WorkspaceBackColor,
            Margin = Padding.Empty
        };
        private readonly Button _deleteButton;
        private readonly Button _previewButton = CreateSecondaryButton(AppPresentation.AiSkillPreview);
        private readonly Panel _bodyHost = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        private readonly AiSkillPreviewView _preview;
        private bool _previewMode = true;
        private bool _binding;
        private bool _busy;

        /// <summary>程序化改选中时，暂停列表的退选锚点跟踪。</summary>
        private bool Binding
        {
            get { return _binding; }
            set
            {
                _binding = value;
                if (_list != null)
                    _list.SuppressSelectionTracking = value;
            }
        }

        /// <summary>在 UI 线程创建顶部管理工具栏及列表、只读正文两张卡片；导入删除立即生效，宿主负责释放。</summary>
        /// <param name="assistant">Skill 存储和审计。</param>
        /// <param name="settings">宿主设置存储；页面本身不记窗口尺寸。</param>
        public AiSkillSettingsPage(AiAssistant assistant, ISettingsStore settings)
        {
            _assistant = assistant ?? throw new ArgumentNullException(nameof(assistant));
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            _list = new AddItemListBox(_skillIcon);
            _list.BorderStyle = BorderStyle.None;
            _list.BackColor = AppPresentation.WorkspaceBackColor;
            _list.Margin = Padding.Empty;
            _list.Tag = "SettingsDedicatedTip";
            _list.SelectableItem = item => item is SkillItem;
            _list.EntryDraw += ListDrawItem;
            _list.MouseUp += ListMouseUp;
            _list.SelectedIndexChanged += ListSelectedIndexChanged;
            _tips.SetToolTip(_list, AppPresentation.AiSkillListTip);

            ToolStripMenuItem deleteItem = new ToolStripMenuItem("删除", null, (sender, args) => DeleteSelected());
            deleteItem.ToolTipText = AppPresentation.AiSkillDeleteTip;
            _listMenu.Items.Add(deleteItem);

            Button importButton = CreatePrimaryButton("导入");
            _deleteButton = CreateSecondaryButton("删除");
            _deleteButton.Enabled = false;
            importButton.Click += (sender, args) =>
            {
                if (_busy) return;
                _busy = true;
                importButton.Enabled = _deleteButton.Enabled = _list.Enabled = false;
                try { Import(); }
                catch (Exception exception) { MessageDialog.Error(this, exception); }
                finally
                {
                    _busy = false;
                    importButton.Enabled = _list.Enabled = true;
                    ShowPreview((_list.SelectedItem as SkillItem)?.Skill);
                }
            };
            _deleteButton.Click += (sender, args) => DeleteSelected();
            _tips.SetToolTip(importButton, AppPresentation.AiSkillImportTip);
            _tips.SetToolTip(_deleteButton, AppPresentation.AiSkillDeleteTip);
            importButton.Tag = _deleteButton.Tag = "SettingsDedicatedTip";
            _previewButton.Enabled = false;
            _previewButton.Click += (sender, args) => SetPreviewMode(!_previewMode);
            _tips.SetToolTip(_previewButton, AppPresentation.AiSkillPreviewTip);

            FlowLayoutPanel actions = CreateToolbar(importButton, _deleteButton);
            _deleteButton.Margin = new Padding(8, 0, 0, 0);
            actions.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);
            _body.Dock = DockStyle.Fill;
            _preview = new AiSkillPreviewView(_assistant.BrowserDataDirectory);
            _preview.Failed += PreviewFailed;
            _bodyHost.Controls.Add(_body);
            _bodyHost.Controls.Add(_preview);
            _preview.Visible = false;

            SplitContainer split = new AiSettingsSplit(this, FixedPanel.None,
                width => Math.Min((int)Math.Ceiling(160 * DeviceDpi / 96D), width * 2 / 5),
                () => (int)Math.Ceiling(240 * DeviceDpi / 96D),
                width => Math.Max((int)Math.Ceiling(232 * DeviceDpi / 96D),
                    TextRenderer.MeasureText(AppPresentation.SettingsAiSkillListCardTitle, Font).Width
                    + (int)Math.Ceiling(48 * DeviceDpi / 96D)));
            split.Panel1.Controls.Add(CreateCard(AppPresentation.SettingsAiSkillListCardTitle, _list));
            split.Panel2.Controls.Add(CreateCard(
                AppPresentation.SettingsAiSkillBodyCardTitle, _bodyHost, false, _previewButton));

            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100));
            root.Controls.Add(actions, 0, 0);
            root.Controls.Add(split, 0, 1);
            Controls.Add(root);
            Reload(null);
        }

        /// <summary>导入期间阻止宿主切页及关闭，避免确认对话框重入时销毁页面。</summary>
        public override bool IsBusy => _busy;

        /// <summary>先释放列表控件，再释放页面拥有的提示和菜单；借用的 AiModelIcons 缓存图像由进程共享，不在此释放。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _tips.Dispose();
                _listMenu.Dispose();
            }
        }

        /// <summary>从外部文件导入。可多选。不关闭窗体。</summary>
        /// <remarks>
        /// 必须在界面线程调用。先读完全部文件，同名冲突只问一次；选否只跳过已存在的名称。
        /// 校验失败或写入失败的文件留在错误详情里，已经写入的保留。
        /// </remarks>
        private void Import()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Filter = "文本和 Markdown|*.txt;*.md|所有文件|*.*";
                dialog.Title = "导入 Skill";
                dialog.Multiselect = true;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;

                HashSet<string> existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (AiSkill skill in _assistant.Skills.GetAll())
                {
                    if (skill == null || string.IsNullOrWhiteSpace(skill.Name))
                        continue;
                    existing.Add(skill.Name);
                }

                List<ImportFile> pending = new List<ImportFile>();
                List<string> problems = new List<string>();
                foreach (string path in dialog.FileNames)
                {
                    try
                    {
                        string name = AiSkillStore.ValidateName(NameFromFile(path));
                        if (string.IsNullOrWhiteSpace(name))
                            throw new InvalidOperationException("名称不能为空。");
                        string body = File.ReadAllText(path, Encoding.UTF8);
                        if (string.IsNullOrWhiteSpace(body))
                            throw new InvalidOperationException("Skill 正文不能为空。");
                        if (Encoding.UTF8.GetByteCount(body) > AiSkillStore.MaxBodyBytes)
                            throw new InvalidOperationException("Skill 正文超过 32KB。");

                        ImportFile earlier = FindPending(pending, name);
                        if (earlier != null)
                        {
                            earlier.Body = body;
                            continue;
                        }

                        pending.Add(new ImportFile { Name = name, Body = body, Replaces = existing.Contains(name) });
                    }
                    catch (Exception exception)
                    {
                        problems.Add(path + "：" + exception.Message);
                    }
                }

                if (!ConfirmReplace(pending))
                    pending.RemoveAll(item => item.Replaces);

                string lastName = null;
                int importedCount = 0;
                foreach (ImportFile file in pending)
                {
                    try
                    {
                        AiSkill saved = _assistant.Skills.Save(new AiSkill
                        {
                            Name = file.Name,
                            Body = file.Body
                        });
                        lastName = saved.Name;
                        importedCount++;
                        _assistant.WriteAction("skill.import", "name=" + saved.Name + "\r\n" + saved.Body, null, null);
                    }
                    catch (Exception exception)
                    {
                        problems.Add(file.Name + "：" + exception.Message);
                    }
                }

                if (lastName != null)
                {
                    Reload(lastName);
                    NotifyAction(importedCount == 1
                        ? "已导入 Skill：" + lastName
                        : string.Format("已导入 {0} 个 Skill", importedCount));
                }
                if (problems.Count == 0) return;
                MessageDialog.Error(this, new InvalidOperationException("以下文件没有导入。" + Environment.NewLine + string.Join(Environment.NewLine, problems.ToArray())));
            }
        }

        /// <summary>已有同名 Skill 时问一次是否覆盖。没有冲突时不询问。</summary>
        /// <param name="pending">本批待导入的文件。同名已经收成一条。</param>
        /// <returns>用户同意覆盖，或没有需要覆盖的名称时为 true。</returns>
        private bool ConfirmReplace(List<ImportFile> pending)
        {
            List<string> names = new List<string>();
            foreach (ImportFile file in pending)
            {
                if (file.Replaces)
                    names.Add(file.Name);
            }

            if (names.Count == 0) return true;
            string message = "以下 Skill 已存在，是否用新文件覆盖？" + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, names.ToArray());
            return MessageDialog.Confirm(this, message, Text, MessageKind.Warning, true);
        }

        /// <summary>文件名是 SKILL.md 时用文件夹名，否则用去掉扩展名的文件名。</summary>
        /// <param name="path">用户选中的文件。</param>
        /// <returns>去掉首尾空白后的名称。取不到时为空。</returns>
        private static string NameFromFile(string path)
        {
            string file = Path.GetFileName(path);
            if (string.Equals(file, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                string directory = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(directory)) return string.Empty;
                return Path.GetFileName(directory).Trim();
            }

            return Path.GetFileNameWithoutExtension(path).Trim();
        }

        /// <summary>在本批里按名称查找。忽略大小写。</summary>
        /// <param name="pending">本批待导入的文件。</param>
        /// <param name="name">要找的名称。</param>
        /// <returns>已有的那条。没有时为 null。</returns>
        private static ImportFile FindPending(List<ImportFile> pending, string name)
        {
            foreach (ImportFile file in pending)
            {
                if (string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase))
                    return file;
            }

            return null;
        }

        /// <summary>删掉选中的 Skill。按钮和右键共用。不关闭窗体。</summary>
        /// <remarks>必须在界面线程调用。确认后删除文件并写审计。</remarks>
        private void DeleteSelected()
        {
            if (_busy) return;
            SkillItem item = _list.SelectedItem as SkillItem;
            if (item == null) return;
            if (!MessageDialog.Confirm(this, "删除 Skill「" + item.Skill.Name + "」？", Text, MessageKind.Warning, true))
                return;
            string name = item.Skill.Name;
            try
            {
                _assistant.Skills.Delete(name);
                Reload(null);
                _assistant.WriteAction("skill.delete", "name=" + name, null, null);
                NotifyAction("已删除 Skill：" + name);
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>重新读出已保存的 Skill。</summary>
        /// <param name="selectName">要选中的 Skill。为空或找不到时选第一条；一条都没有则显示导入说明。</param>
        private void Reload(string selectName)
        {
            Binding = true;
            _list.Items.Clear();
            foreach (AiSkill skill in _assistant.Skills.GetAll())
                _list.Items.Add(new SkillItem(skill));
            Binding = false;

            if (!string.IsNullOrEmpty(selectName))
            {
                for (int index = 0; index < _list.Items.Count; index++)
                {
                    SkillItem item = _list.Items[index] as SkillItem;
                    if (item == null || !string.Equals(item.Skill.Name, selectName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    _list.SelectedIndex = index;
                    return;
                }
            }

            if (_list.Items.Count == 0)
            {
                ShowPreview(null);
                return;
            }

            _list.SelectedIndex = 0;
        }

        /// <summary>选中一条时显示原文，并允许删除。</summary>
        private void ListSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_binding) return;
            SkillItem item = _list.SelectedItem as SkillItem;
            ShowPreview(item == null ? null : item.Skill);
        }

        /// <summary>右侧显示正文。没有 Skill 时改成导入说明。</summary>
        /// <param name="skill">选中的 Skill。没有时为 null。</param>
        private void ShowPreview(AiSkill skill)
        {
            if (skill == null)
            {
                _body.Text = AppPresentation.AiSkillEmpty;
                _body.ForeColor = SystemColors.GrayText;
                _deleteButton.Enabled = false;
                _previewButton.Enabled = false;
                SetPreviewMode(_previewMode);
                return;
            }

            _body.Text = skill.Body ?? string.Empty;
            _body.ForeColor = SystemColors.ControlText;
            _deleteButton.Enabled = true;
            _previewButton.Enabled = true;
            SetPreviewMode(_previewMode);
        }

        /// <summary>在当前 Skill 的完整原文和安全 Markdown 预览之间切换。</summary>
        /// <param name="enabled">为 true 时显示预览。</param>
        private void SetPreviewMode(bool enabled)
        {
            SkillItem item = _list.SelectedItem as SkillItem;
            _previewMode = enabled;
            bool showPreview = enabled && item != null;
            _previewButton.Text = showPreview ? AppPresentation.AiSkillShowSource : AppPresentation.AiSkillPreview;
            _body.Visible = !showPreview;
            _preview.Visible = showPreview;
            if (showPreview)
                _preview.Render(AiTranscriptHtml.SkillPreviewDocument(item.Skill.Body));
        }

        /// <summary>WebView2 初始化失败时回到始终可用的原文。</summary>
        private void PreviewFailed(Exception exception)
        {
            if (IsDisposed || Disposing) return;
            SetPreviewMode(false);
            _previewButton.Enabled = false;
            MessageDialog.Error(FindForm(),
                new InvalidOperationException(AppPresentation.AiSkillPreviewFailed, exception));
        }

        /// <summary>只在某一条 Skill 上弹出删除。点在空白处不弹出。</summary>
        private void ListMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            int index = _list.IndexFromPoint(e.Location);
            if (index < 0 || index >= _list.Items.Count || !(_list.Items[index] is SkillItem)) return;
            if (_list.SelectedIndex != index)
                _list.SelectedIndex = index;
            _listMenu.Show(_list, e.Location);
        }

        /// <summary>画出 Skill 行：柔和浅蓝选中与悬停底色、左侧图标与右侧名称。</summary>
        private void ListDrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _list.Items.Count) return;

            SkillItem item = _list.Items[e.Index] as SkillItem;
            if (item == null) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            AddItemListBox.DrawItemBackground(e.Graphics, e.Bounds, selected, e.Index == _list.HoverIndex, _list.BackColor);
            AddItemListBox.DrawEntry(e.Graphics, e.Font, e.Bounds, item.ToString(), _skillIcon, selected, 30, 8);
            e.DrawFocusRectangle();
        }

        /// <summary>本批里待写入的一份文件。</summary>
        private sealed class ImportFile
        {
            /// <summary>对话里显示的名称。</summary>
            public string Name { get; set; }

            /// <summary>原样发给模型的正文。</summary>
            public string Body { get; set; }

            /// <summary>导入时已有同名 Skill。</summary>
            public bool Replaces { get; set; }
        }

        /// <summary>列表中的一条已保存 Skill。</summary>
        private sealed class SkillItem
        {
            /// <summary>用已保存的 Skill 作成列表项。</summary>
            /// <param name="skill">存储里的副本。</param>
            public SkillItem(AiSkill skill) { Skill = skill; }

            /// <summary>这一行对应的 Skill。</summary>
            public AiSkill Skill { get; }

            /// <summary>列表显示名称。</summary>
            /// <returns>Skill 名称。</returns>
            public override string ToString() { return Skill.Name; }
        }
    }
}
