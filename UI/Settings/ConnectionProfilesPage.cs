using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>列出连接方案，并提供新建、编辑、复制和删除操作。</summary>
    /// <remarks>
    /// 编辑、复制和删除立即保存到仓储，关闭设置中心不会撤销；页面由宿主在 UI 线程创建和释放。
    /// 列表显示名称、数据源类型和操作三列，名称与类型按约 280:180 分配剩余宽度，操作列显示编辑、复制、删除三个文字链接。
    /// 名称左侧使用与连接树相同的彩色数据库图标。方案标识保存在行数据里，不出现在界面上。
    /// 表格样式由 <see cref="SimpleTable"/> 统一提供，行内链接的命中和绘制只在本页完成，不改变共享表格。
    /// </remarks>
    public sealed class ConnectionProfilesPage : SettingsPage
    {
        private const int OperationColumn = 2;
        private static readonly string[] OperationTexts = { "编辑", "复制", "删除" };
        private static Color OperationLinkColor => SystemInformation.HighContrast ? SystemColors.ControlText : AppPresentation.PrimaryBackColor;

        private readonly IConnectionProfileRepository _repository;
        private readonly IProviderRegistry _providers;
        private readonly IDataSourceExecutionService _executionService;
        private readonly IOperationRunner _operationRunner;
        private readonly IJdbcEnvironmentStore _jdbcEnvironment;
        private readonly Action _openJdbcEnvironment;
        private readonly DataGridView _profiles;
        private readonly ImageList _profileImages;
        private readonly ToolTip _operationTips = new ToolTip();
        private int _operationHover = -1;
        private int _operationHoverRow = -1;
        private int _operationFocus;
        private bool _updating;

        /// <summary>在单张卡片中创建顶部管理工具栏和无内框列表并订阅仓储；宿主负责在 UI 线程释放页面。</summary>
        /// <param name="repository">连接方案仓储。</param>
        /// <param name="providers">数据源提供程序注册表。</param>
        /// <param name="executionService">连接测试服务。</param>
        /// <param name="operationRunner">连接测试进度运行器。</param>
        /// <param name="settings">宿主设置存储；页面本身不记窗口尺寸。</param>
        /// <param name="jdbcEnvironment">本机 Java 路径，传给连接编辑窗做 JDBC 检查。</param>
        /// <param name="selectedProfileId">打开时优先选中的方案标识。</param>
        /// <param name="openJdbcEnvironment">打开 JDBC 环境窗体的操作。</param>
        public ConnectionProfilesPage(
            IConnectionProfileRepository repository,
            IProviderRegistry providers,
            IDataSourceExecutionService executionService,
            IOperationRunner operationRunner,
            ISettingsStore settings,
            IJdbcEnvironmentStore jdbcEnvironment,
            string selectedProfileId = null,
            Action openJdbcEnvironment = null)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _providers = providers ?? throw new ArgumentNullException(nameof(providers));
            _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
            _operationRunner = operationRunner ?? throw new ArgumentNullException(nameof(operationRunner));
            _jdbcEnvironment = jdbcEnvironment ?? throw new ArgumentNullException(nameof(jdbcEnvironment));
            _openJdbcEnvironment = openJdbcEnvironment;
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            _profiles = SimpleTable.Create(new MessageTable
            {
                Columns = new[] { "名称", "数据源类型", "操作" },
                Weights = new[] { 280F, 180F, 120F }
            });
            _profiles.BorderStyle = BorderStyle.None;
            _profiles.Margin = Padding.Empty;
            _profiles.Columns[OperationColumn].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            _profiles.FontChanged += ProfilesMetricsChanged;
            _profiles.HandleCreated += ProfilesMetricsChanged;
            _profiles.DpiChangedAfterParent += ProfilesMetricsChanged;
            _profiles.Columns[0].DefaultCellStyle.Padding = new Padding(30, 7, 8, 7);
            _profiles.Tag = "SettingsDedicatedTip";
            _profileImages = DatabaseTreeImageCatalog.CreateImageList();
            _profiles.CellPainting += ProfilesCellPainting;

            Button addButton = CreatePrimaryButton("新建");

            FlowLayoutPanel toolbar = CreateToolbar(addButton);
            toolbar.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardGap);

            TableLayoutPanel tableCard = CreateCard(null, _profiles);
            tableCard.Padding = new Padding(6, 4, 6, 6);

            TableLayoutPanel root = CreateRootTable(
                new RowStyle(SizeType.AutoSize),
                new RowStyle(SizeType.Percent, 100));
            root.Controls.Add(toolbar, 0, 0);
            root.Controls.Add(tableCard, 0, 1);
            Controls.Add(root);

            addButton.Click += (sender, args) => EditProfile(null);
            _profiles.CellDoubleClick += ProfilesCellDoubleClick;
            _profiles.CellMouseClick += ProfilesCellMouseClick;
            _profiles.CellMouseMove += ProfilesCellMouseMove;
            _profiles.CellMouseLeave += ProfilesCellMouseLeave;
            _profiles.CellEnter += ProfilesCellEnter;
            _profiles.KeyDown += ProfilesKeyDown;
            _repository.Changed += RepositoryChanged;

            ReloadProfiles(selectedProfileId);
            ProfilesMetricsChanged(this, EventArgs.Empty);
        }

        /// <summary>操作列按与绘制及命中相同的三个链接尺寸保留宽度，其余两列继续按权重填满剩余空间。</summary>
        private void ProfilesMetricsChanged(object sender, EventArgs e)
        {
            if (_profiles == null || _profiles.IsDisposed || _profiles.Disposing) return;
            using (Graphics graphics = _profiles.CreateGraphics())
            {
                Rectangle[] links = OperationLinkBounds(new Rectangle(0, 0, int.MaxValue, 1), graphics, CellFont(null));
                int width = links[links.Length - 1].Right + Math.Max(8, _profiles.Font.Height / 2);
                _profiles.Columns[OperationColumn].MinimumWidth = width;
                _profiles.Columns[OperationColumn].Width = width;
            }
        }

        /// <summary>获取列表中当前选中方案的标识；没有选择时为空。</summary>
        public string SelectedProfileId => SelectedProfile?.Id;

        /// <summary>退订外部事件并释放页面拥有的图标；仅在 UI 线程释放。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _repository.Changed -= RepositoryChanged;
                _profiles.CellPainting -= ProfilesCellPainting;
                _profiles.CellDoubleClick -= ProfilesCellDoubleClick;
                _profiles.CellMouseClick -= ProfilesCellMouseClick;
                _profiles.CellMouseMove -= ProfilesCellMouseMove;
                _profiles.CellMouseLeave -= ProfilesCellMouseLeave;
                _profiles.CellEnter -= ProfilesCellEnter;
                _profiles.KeyDown -= ProfilesKeyDown;
            }
            base.Dispose(disposing);
            if (disposing)
            {
                _operationTips.Dispose();
                _profileImages.Dispose();
            }
        }

        private ConnectionProfileSnapshot SelectedProfile =>
            _profiles.SelectedRows.Count == 1
                ? _profiles.SelectedRows[0].Tag as ConnectionProfileSnapshot
                : null;

        /// <summary>在名称列绘制数据源图标，在操作列绘制三个文字链接。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">当前单元格的绘制参数。</param>
        /// <remarks>链接文字、选中态和高对比度颜色都由本页处理，不改变 <see cref="SimpleTable"/> 的其他消费者。</remarks>
        private void ProfilesCellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0) return;
            if (e.ColumnIndex == OperationColumn)
            {
                PaintOperationCell(e);
                return;
            }
            if (e.ColumnIndex != 0) return;

            ConnectionProfileSnapshot profile =
                _profiles.Rows[e.RowIndex].Tag as ConnectionProfileSnapshot;
            if (profile == null) return;

            string imageKey = DatabaseTreeImageCatalog.Provider(profile.ProviderId, true);
            if (!_profileImages.Images.ContainsKey(imageKey)) return;

            e.Paint(e.CellBounds, DataGridViewPaintParts.All);
            int imageSize = _profileImages.ImageSize.Width;
            int imageX = e.CellBounds.Left + 8;
            int imageY = e.CellBounds.Top + (e.CellBounds.Height - imageSize) / 2;
            _profileImages.Draw(e.Graphics, imageX, imageY, _profileImages.Images.IndexOfKey(imageKey));
            e.Handled = true;
        }

        /// <summary>绘制操作列里的三个链接，并在悬停或键盘当前项上给出反馈；删除链接悬停时切换危险红。</summary>
        /// <param name="e">操作列的绘制参数。</param>
        private void PaintOperationCell(DataGridViewCellPaintingEventArgs e)
        {
            e.Paint(e.CellBounds, DataGridViewPaintParts.All);
            bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
            Rectangle[] links = OperationLinkBounds(e.CellBounds, e.Graphics, CellFont(e.CellStyle));
            bool current = _profiles.CurrentCell != null
                && _profiles.CurrentCell.RowIndex == e.RowIndex
                && _profiles.CurrentCell.ColumnIndex == OperationColumn;
            for (int index = 0; index < links.Length; index++)
            {
                bool active = index == _operationHover && e.RowIndex == _operationHoverRow
                    || current && index == _operationFocus;
                Color color = index == 2 && active && !SystemInformation.HighContrast
                    ? AppPresentation.DangerForeColor
                    : LinkColor(selected);
                TextRenderer.DrawText(
                    e.Graphics,
                    OperationTexts[index],
                    CellFont(e.CellStyle),
                    links[index],
                    color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                if (!active) continue;
                int textHeight = MeasureLinkText(e.Graphics, OperationTexts[index], CellFont(e.CellStyle)).Height;
                int underline = links[index].Top + (links[index].Height + textHeight) / 2;
                using (Pen pen = new Pen(color))
                    e.Graphics.DrawLine(pen, links[index].Left + 4, underline, links[index].Right - 4, underline);
            }

            if (current && _profiles.Focused)
            {
                Rectangle focus = links[Math.Max(0, Math.Min(_operationFocus, links.Length - 1))];
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(focus, -2, -4));
            }
            e.Handled = true;
        }

        /// <summary>按三个链接实际文字依次布局，列宽保障、命中与绘制共用同一套计算。</summary>
        /// <param name="cellBounds">操作列单元格边界。</param>
        /// <param name="graphics">用于测量文字的绘图表面。</param>
        /// <param name="font">链接字体。</param>
        /// <returns>三个链接的可点击矩形，从左到右排列。</returns>
        private static Rectangle[] OperationLinkBounds(Rectangle cellBounds, Graphics graphics, Font font)
        {
            Rectangle[] links = new Rectangle[OperationTexts.Length];
            int gap = Math.Max(8, font.Height / 2);
            int x = cellBounds.Left + 8;
            for (int index = 0; index < OperationTexts.Length; index++)
            {
                Size size = MeasureLinkText(graphics, OperationTexts[index], font);
                int width = size.Width + gap;
                links[index] = new Rectangle(x, cellBounds.Top, width, cellBounds.Height);
                x += width + gap;
            }
            return links;
        }

        /// <summary>按当前 DPI 测量链接文字，供绘制、命中和下划线共用。</summary>
        /// <param name="graphics">用于测量文字的绘图表面。</param>
        /// <param name="text">链接文字。</param>
        /// <param name="font">链接字体。</param>
        /// <returns>不额外留白的文字尺寸。</returns>
        private static Size MeasureLinkText(Graphics graphics, string text, Font font)
        {
            return TextRenderer.MeasureText(graphics, text, font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }

        /// <summary>获取操作列当前应使用的链接颜色。</summary>
        /// <param name="selected">该行是否处于选中态。</param>
        /// <returns>高对比度下使用系统选中文字色，常态使用系统可读的蓝色链接色。</returns>
        private static Color LinkColor(bool selected)
        {
            if (!SystemInformation.HighContrast) return OperationLinkColor;
            return selected ? SystemColors.HighlightText : SystemColors.ControlText;
        }

        /// <summary>取得单元格实际使用的字体，不释放继承来的字体。</summary>
        /// <param name="style">单元格样式。</param>
        /// <returns>样式字体；未单独设置时使用表格字体。</returns>
        private Font CellFont(DataGridViewCellStyle style)
        {
            return style == null || style.Font == null ? _profiles.Font : style.Font;
        }

        /// <summary>把鼠标位置换成操作列里的链接序号。</summary>
        /// <param name="e">单元格鼠标参数，位置相对于单元格左上角。</param>
        /// <returns>链接序号；不在操作列或不在链接上时为 -1。</returns>
        private int OperationLinkAt(DataGridViewCellMouseEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex != OperationColumn) return -1;
            Rectangle cellBounds = _profiles.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
            if (cellBounds.IsEmpty) return -1;
            using (Graphics graphics = _profiles.CreateGraphics())
            {
                Rectangle[] links = OperationLinkBounds(cellBounds, graphics, CellFont(null));
                Point location = new Point(cellBounds.Left + e.Location.X, cellBounds.Top + e.Location.Y);
                for (int index = 0; index < links.Length; index++)
                {
                    if (links[index].Contains(location)) return index;
                }
            }
            return -1;
        }

        /// <summary>悬停到不同链接时切换手形指针和专属说明，并重画操作列。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">鼠标所在单元格。</param>
        private void ProfilesCellMouseMove(object sender, DataGridViewCellMouseEventArgs e)
        {
            int index = OperationLinkAt(e);
            int row = index >= 0 ? e.RowIndex : -1;
            if (index == _operationHover && row == _operationHoverRow) return;
            _operationHover = index;
            _operationHoverRow = row;
            _profiles.Cursor = index >= 0 ? Cursors.Hand : Cursors.Default;
            _operationTips.SetToolTip(_profiles,
                index >= 0 ? AppPresentation.ConnectionOperationTip(index) : string.Empty);
            _profiles.InvalidateColumn(OperationColumn);
        }

        /// <summary>鼠标离开表格时清除悬停高亮和指针。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">空事件参数。</param>
        private void ProfilesCellMouseLeave(object sender, DataGridViewCellEventArgs e)
        {
            if (_operationHover < 0) return;
            _operationHover = -1;
            _operationHoverRow = -1;
            _profiles.Cursor = Cursors.Default;
            _operationTips.SetToolTip(_profiles, string.Empty);
            _profiles.InvalidateColumn(OperationColumn);
        }

        /// <summary>单击链接时执行该行对应的编辑、复制或删除，忽略双击的第二下。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">鼠标所在单元格和点击次数。</param>
        private void ProfilesCellMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.Clicks > 1) return;
            int index = OperationLinkAt(e);
            if (index >= 0) InvokeProfileAction(e.RowIndex, index);
        }

        /// <summary>操作列不参与双击编辑，名称和类型列保留双击编辑。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">双击所在单元格。</param>
        private void ProfilesCellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex == OperationColumn) return;
            EditProfile(_profiles.Rows[e.RowIndex].Tag as ConnectionProfileSnapshot);
        }

        /// <summary>键盘进入操作列时把焦点重置到第一个链接。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">当前单元格。</param>
        private void ProfilesCellEnter(object sender, DataGridViewCellEventArgs e)
        {
            if (e.ColumnIndex != OperationColumn) return;
            _operationFocus = 0;
            _profiles.InvalidateColumn(OperationColumn);
        }

        /// <summary>在操作列用左右键切换链接，用 Enter 或空格激活当前链接。</summary>
        /// <param name="sender">连接方案表格。</param>
        /// <param name="e">键盘事件。</param>
        private void ProfilesKeyDown(object sender, KeyEventArgs e)
        {
            if (_profiles.CurrentCell == null || _profiles.CurrentCell.ColumnIndex != OperationColumn) return;
            if (e.KeyCode == Keys.Left)
            {
                _operationFocus = Math.Max(0, _operationFocus - 1);
                _profiles.InvalidateColumn(OperationColumn);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Right)
            {
                _operationFocus = Math.Min(OperationTexts.Length - 1, _operationFocus + 1);
                _profiles.InvalidateColumn(OperationColumn);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space)
            {
                InvokeProfileAction(_profiles.CurrentCell.RowIndex, _operationFocus);
                e.Handled = true;
            }
        }

        /// <summary>按点击行执行操作；读取行 Tag，不依赖上一次的选择。</summary>
        /// <param name="rowIndex">被点击的行号。</param>
        /// <param name="action">0 编辑，1 复制，2 删除。</param>
        private void InvokeProfileAction(int rowIndex, int action)
        {
            if (rowIndex < 0 || rowIndex >= _profiles.Rows.Count) return;
            ConnectionProfileSnapshot profile = _profiles.Rows[rowIndex].Tag as ConnectionProfileSnapshot;
            if (profile == null) return;
            switch (action)
            {
                case 0:
                    EditProfile(profile);
                    break;
                case 1:
                    CopyProfile(profile);
                    break;
                case 2:
                    DeleteProfile(profile);
                    break;
            }
        }

        private void ReloadProfiles(string selectedProfileId = null)
        {
            string targetId = selectedProfileId ?? SelectedProfileId;
            bool selectedTarget = false;
            _operationHover = -1;
            _operationHoverRow = -1;
            _operationFocus = 0;
            _profiles.Cursor = Cursors.Default;
            _profiles.SuspendLayout();
            try
            {
                _profiles.Rows.Clear();
                foreach (ConnectionProfileSnapshot profile in _repository.GetAll())
                {
                    IDataSourceProvider provider = _providers.GetById(profile.ProviderId);
                    int rowIndex = _profiles.Rows.Add(
                        profile.Name,
                        provider == null
                            ? AppPresentation.ConnectionProviderTitle(profile.ProviderId)
                            : AppPresentation.ConnectionProviderTitle(provider.ProviderId),
                        string.Empty);
                    DataGridViewRow row = _profiles.Rows[rowIndex];
                    row.Tag = profile;
                    if (string.Equals(profile.Id, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        _profiles.CurrentCell = row.Cells[0];
                        row.Selected = true;
                        selectedTarget = true;
                    }
                }
                if (!selectedTarget)
                    _profiles.ClearSelection();
            }
            finally
            {
                _profiles.ResumeLayout();
            }
        }

        /// <summary>打开连接编辑窗并保存结果；选择 JDBC 环境时交给宿主导航。</summary>
        /// <param name="profile">要编辑的方案；为空时新建。</param>
        private void EditProfile(ConnectionProfileSnapshot profile)
        {
            try
            {
                using (ConnectionProfileEditForm form = new ConnectionProfileEditForm(
                    _providers,
                    _executionService,
                    _operationRunner,
                    _repository,
                    _jdbcEnvironment,
                    profile))
                {
                    DialogResult result = form.ShowDialog(FindForm());
                    if (form.JdbcSettingsRequested)
                    {
                        _openJdbcEnvironment?.Invoke();
                        return;
                    }
                    if (result != DialogResult.OK || form.Profile == null) return;
                    SaveProfile(form.Profile);
                    ReloadProfiles(form.Profile.Id);
                    NotifyAction(profile == null ? "已创建连接" : "已更新连接");
                }
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>立即创建带新标识和最新 _copy 名称的副本，写盘成功后定位到副本。</summary>
        /// <param name="source">被复制的方案。</param>
        private void CopyProfile(ConnectionProfileSnapshot source)
        {
            try
            {
                if (source == null) return;

                string copyName = AllocateCopyName(source.Name);
                Dictionary<string, string> parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (source.Parameters != null)
                {
                    foreach (KeyValuePair<string, string> pair in source.Parameters)
                    {
                        parameters[pair.Key] = pair.Value ?? string.Empty;
                    }
                }

                ConnectionProfile copy = new ConnectionProfile
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = copyName,
                    ProviderId = source.ProviderId,
                    Parameters = parameters
                };
                SaveProfile(copy);
                ReloadProfiles(copy.Id);
                NotifyAction("已复制连接");
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>在原名后追加 _copy，已占用则继续追加直到唯一。</summary>
        private string AllocateCopyName(string sourceName)
        {
            string baseName = string.IsNullOrWhiteSpace(sourceName) ? "连接方案" : sourceName.Trim();
            string candidate = baseName + "_copy";
            HashSet<string> existing = new HashSet<string>(
                _repository.GetAll().Select(item => item.Name ?? string.Empty),
                StringComparer.CurrentCultureIgnoreCase);
            while (existing.Contains(candidate))
            {
                candidate += "_copy";
            }

            return candidate;
        }

        /// <summary>确认后立即删除方案，默认选中「否」；失败保留完整错误详情。</summary>
        /// <param name="profile">要删除的方案。</param>
        private void DeleteProfile(ConnectionProfileSnapshot profile)
        {
            if (profile == null) return;

            bool confirmed = MessageDialog.Confirm(
                this,
                "确定删除连接方案“" + profile.Name + "”吗？",
                "删除连接方案",
                MessageKind.Warning,
                true);
            if (!confirmed) return;

            try
            {
                DeleteProfileById(profile.Id);
                ReloadProfiles();
                NotifyAction("已删除连接");
            }
            catch (Exception exception) { MessageDialog.Error(this, exception); }
        }

        /// <summary>保存时暂不响应仓储通知，由调用方在写盘后统一刷新一次。</summary>
        /// <param name="profile">要保存的方案。</param>
        private void SaveProfile(ConnectionProfile profile)
        {
            _updating = true;
            try { _repository.Save(profile); }
            finally { _updating = false; }
        }

        /// <summary>删除时暂不响应仓储通知，由调用方在删除后统一刷新一次。</summary>
        /// <param name="id">要删除的方案标识。</param>
        private void DeleteProfileById(string id)
        {
            _updating = true;
            try { _repository.Delete(id); }
            finally { _updating = false; }
        }

        private void RepositoryChanged(object sender, ConnectionProfilesChangedEventArgs e)
        {
            if (IsDisposed || Disposing || _updating) return;
            if (InvokeRequired)
            {
                if (IsHandleCreated)
                    BeginInvoke(new Action(() =>
                    {
                        if (!IsDisposed && !Disposing) ReloadProfiles(e.ProfileId);
                    }));
                return;
            }
            ReloadProfiles(e.ProfileId);
        }
    }
}
