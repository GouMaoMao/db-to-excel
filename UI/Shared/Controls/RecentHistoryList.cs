using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>AI 与查询首页共用的最近记录列表，支持单标题及多标签切换，仅负责展示与交互，不截断业务存储。</summary>
    /// <remarks>在界面线程使用。各标签图标、日期字体、提示和行控件均由本控件持有并释放。</remarks>
    public sealed class RecentHistoryList : UserControl
    {
        private const int DefaultDisplayLimit = 10;
        private const int IconSize = 32;
        private const int TextLeft = 44;
        private readonly Panel _rows = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly HistoryTabBar _heading;
        private readonly List<TabState> _tabs = new List<TabState>();
        private readonly Image _tick = DatabaseTreeImageCatalog.LoadActionIcon("icon_tick.png", 16);
        private readonly ToolTip _tips = new ToolTip();
        private readonly Font _dateFont = AppPresentation.CreateUiFont(AppPresentation.AiComposerFontSize);
        private readonly Action<string> _open;
        private readonly Action<string> _remove;
        private int _activeTabIndex;
        private bool _releasing;
        private bool _sizingRows;
        private bool _renderDirty = true;
        private int _lastSizedWidth = -1;
        private Panel _hoveredRow;

        /// <summary>记录右键入口；在界面线程传入标识与列表内坐标，不提供多选状态。</summary>
        public Action<string, Point> ItemContextMenu { get; set; }

        /// <summary>当前激活的标签键。</summary>
        public string ActiveTabKey => _tabs[_activeTabIndex].Spec.Key;

        /// <summary>创建单标签列表（沿用「最近」标题与 10 条展示上限）。打开和移除委托由调用方处理错误及业务副作用。</summary>
        /// <remarks>必须在界面线程创建；只限制显示数量，刷新或移除后由下一条记录补位。</remarks>
        public RecentHistoryList(string icon, string emptyText, string openTip, string removeTip,
            Action<string> open, Action<string> remove)
            : this(new[]
            {
                new ViewTab
                {
                    Key = "default",
                    Title = AppPresentation.RecentHistoryTitle,
                    Icon = icon,
                    DisplayLimit = DefaultDisplayLimit,
                    EmptyText = emptyText,
                    OpenTip = openTip,
                    RemoveTip = removeTip
                }
            }, open, remove)
        {
        }

        /// <summary>创建支持多个可点击切换标签的最近记录列表。</summary>
        /// <param name="tabs">按显示顺序排列的标签定义，至少包含一项。</param>
        /// <param name="open">点击记录打开回调，在界面线程调用。</param>
        /// <param name="remove">点击右侧勾图标或按 Delete 移除回调，在界面线程调用。</param>
        public RecentHistoryList(IReadOnlyList<ViewTab> tabs, Action<string> open, Action<string> remove)
        {
            if (tabs == null || tabs.Count == 0)
                throw new ArgumentException("至少需要一个列表标签。", nameof(tabs));
            _open = open;
            _remove = remove;
            foreach (ViewTab tab in tabs)
            {
                if (tab == null) throw new ArgumentNullException(nameof(tabs), "标签定义不能为空。");
                _tabs.Add(new TabState
                {
                    Spec = tab,
                    Icon = DatabaseTreeImageCatalog.LoadActionIcon(tab.Icon, IconSize),
                    Items = new List<Entry>()
                });
            }

            Dock = DockStyle.Fill;
            BackColor = AppPresentation.WorkspaceBackColor;
            Padding = new Padding(12, 16, 12, 8);
            _rows.BackColor = BackColor;
            _heading = new HistoryTabBar(_tabs.Select(item => item.Spec.Title).ToArray(), SelectTabByIndex)
            {
                Dock = DockStyle.Top,
                Height = 32,
                Padding = new Padding(8, 0, 0, 0)
            };
            Controls.Add(_rows);
            Controls.Add(_heading);
            _heading.Height = _heading.GetPreferredSize(Size.Empty).Height;
            _heading.MouseUp += ForwardMouseUp;
            _rows.Resize += (sender, args) => SizeRows();
            _rows.MouseUp += ForwardMouseUp;
        }

        /// <summary>替换首个标签的完整展示输入并排序；仅按该标签上限渲染。</summary>
        public void SetItems(IEnumerable<Entry> items)
        {
            SetItems(_tabs[0].Spec.Key, items);
        }

        /// <summary>替换指定标签的展示输入并排序；仅在更新当前激活标签时立即重绘。</summary>
        /// <param name="tabKey">目标标签键。</param>
        /// <param name="items">完整展示条目集合。</param>
        public void SetItems(string tabKey, IEnumerable<Entry> items)
        {
            int index = _tabs.FindIndex(item => string.Equals(item.Spec.Key, tabKey, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;
            _tabs[index].Items = (items ?? Enumerable.Empty<Entry>())
                .OrderByDescending(item => item.Utc)
                .ThenBy(item => item.BatchOrder)
                .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (index == _activeTabIndex)
            {
                _renderDirty = true;
                if (Visible)
                    Render();
            }
        }

        /// <summary>重置回第一个标签并在可见时刷新列表。</summary>
        public void ResetActiveTab()
        {
            SelectTabByIndex(0);
        }

        private void SelectTabByIndex(int index)
        {
            if (index < 0 || index >= _tabs.Count || index == _activeTabIndex) return;
            _activeTabIndex = index;
            _heading.SetActiveIndex(index);
            _rows.AutoScrollPosition = Point.Empty;
            _renderDirty = true;
            if (Visible)
                Render();
        }

        private TabState ActiveTab => _tabs[_activeTabIndex];

        /// <summary>重新进入首页时仅在数据或标签已变更时重建行，避免重复显示触发无效销毁与重建。</summary>
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (_releasing || IsDisposed || Disposing || !Visible) return;
            if (_renderDirty)
                Render();
            else
                SizeRows();
        }

        /// <summary>重建当前标签原生行布局，旧行逐个释放；更新后恢复滚动位置，由系统约束有效范围。</summary>
        private void Render()
        {
            if (_releasing || IsDisposed || Disposing) return;
            _renderDirty = false;
            _lastSizedWidth = -1;
            TabState active = ActiveTab;
            int limit = active.Spec.DisplayLimit > 0 ? active.Spec.DisplayLimit : DefaultDisplayLimit;
            Point scroll = _rows.AutoScrollPosition;
            _rows.AutoScrollPosition = Point.Empty;
            _rows.SuspendLayout();
            try
            {
                _tips.RemoveAll();
                _hoveredRow = null;
                foreach (Control control in _rows.Controls.Cast<Control>().ToArray())
                    control.Dispose();
                int y = 8;
                DateTime? day = null;
                foreach (Entry item in active.Items.Take(limit))
                {
                    DateTime local = item.Utc.ToLocalTime();
                    if (day.HasValue && day.Value != local.Date)
                    {
                        _rows.Controls.Add(new Panel
                        {
                            Location = new Point(12, y + 4), Height = 1,
                            BackColor = AppPresentation.SoftBorderColor, Tag = "line"
                        });
                        y += 12;
                    }
                    day = local.Date;
                    Panel row = CreateRow(item, local, active);
                    row.Location = new Point(8, y);
                    _rows.Controls.Add(row);
                    y += row.Height;
                }
                if (active.Items.Count == 0)
                {
                    WrapLabel empty = new WrapLabel
                    {
                        Text = active.Spec.EmptyText, ForeColor = SystemColors.GrayText,
                        Location = new Point(12, y), Margin = new Padding(12, 0, 12, 0), Tag = "empty"
                    };
                    empty.MouseUp += ForwardMouseUp;
                    _rows.Controls.Add(empty);
                }
                SizeRows();
            }
            finally
            {
                _rows.ResumeLayout(true);
                _rows.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);
            }
        }

        /// <summary>按标签自身的首选尺寸布局同行标题日期及可选摘要，图标与首行居中对齐；行区域统一打开。</summary>
        private Panel CreateRow(Entry item, DateTime local, TabState tab)
        {
            string openTip = tab.Spec.OpenTip ?? string.Empty;
            string removeTip = tab.Spec.RemoveTip ?? string.Empty;
            int height = Math.Max(54, Font.Height + _dateFont.Height + 20);
            Panel row = new Panel { Height = height, Cursor = Cursors.Hand, BackColor = AppPresentation.WorkspaceBackColor };
            PictureBox icon = new PictureBox
            {
                Image = tab.Icon, SizeMode = PictureBoxSizeMode.CenterImage,
                Location = new Point(4, 8), Size = new Size(IconSize, IconSize)
            };
            LinkLabel title = new HistoryLinkLabel(() => _open(item.Id))
            {
                Text = item.Title, AutoEllipsis = true, UseMnemonic = false, LinkBehavior = LinkBehavior.HoverUnderline,
                LinkColor = SystemColors.WindowText, ActiveLinkColor = AppPresentation.LinkColor,
                Location = new Point(TextLeft, 7), Height = Font.Height + 4,
                TextAlign = ContentAlignment.MiddleLeft,
                Anchor = AnchorStyles.Top | AnchorStyles.Left
            };
            Label date = new Label
            {
                Text = local.ToString("yyyy-MM-dd HH:mm"), Font = _dateFont,
                ForeColor = SystemColors.GrayText,
                Height = _dateFont.Height + 3, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            Label subtitle = new Label
            {
                Text = item.Subtitle, Font = _dateFont, ForeColor = SystemColors.GrayText,
                Location = new Point(TextLeft, title.Bottom + 2), Height = _dateFont.Height + 3,
                AutoEllipsis = true, UseMnemonic = false, Visible = !string.IsNullOrEmpty(item.Subtitle)
            };
            Button tick = new Button
            {
                Image = _tick, FlatStyle = FlatStyle.Flat, Size = new Size(28, 28),
                Anchor = AnchorStyles.Top | AnchorStyles.Right, Visible = false,
                AccessibleName = removeTip.Split('\r')[0], Cursor = Cursors.Hand,
                UseVisualStyleBackColor = true
            };
            tick.FlatAppearance.BorderSize = 0;
            tick.FlatAppearance.MouseOverBackColor = AppPresentation.WorkspaceAccentColor;
            tick.FlatAppearance.MouseDownBackColor = AppPresentation.WorkspaceAccentColor;
            row.Controls.AddRange(new Control[] { icon, title, date, subtitle, tick });
            row.Layout += (sender, args) =>
            {
                Size titleSize = title.GetPreferredSize(Size.Empty);
                Size dateSize = date.GetPreferredSize(Size.Empty);
                int firstLineHeight = Math.Max(icon.Height, Math.Max(titleSize.Height, dateSize.Height));
                title.Height = date.Height = firstLineHeight;
                icon.Top = title.Top + (firstLineHeight - icon.Height) / 2;
                subtitle.Top = title.Bottom + 2;
                row.Height = Math.Max(54, string.IsNullOrEmpty(item.Subtitle)
                    ? title.Bottom + 8 : subtitle.Bottom + 8);
                tick.Location = new Point(Math.Max(0, row.Width - tick.Width - 4), (row.Height - tick.Height) / 2);
                int available = Math.Max(0, tick.Left - title.Left - 8);
                date.Width = Math.Min(dateSize.Width, available);
                title.Width = Math.Min(titleSize.Width,
                    Math.Max(0, available - date.Width - 8));
                date.Location = new Point(title.Right + 8, title.Top);
                subtitle.Width = available;
            };
            Action hover = () =>
            {
                bool inside = row.RectangleToScreen(row.ClientRectangle).Contains(Cursor.Position);
                if (inside) SetHoveredRow(row);
                else if (_hoveredRow == row) SetHoveredRow(null);
            };
            foreach (Control control in new Control[] { row, icon, title, date, subtitle, tick })
            {
                control.MouseEnter += (sender, args) => hover();
                control.MouseLeave += (sender, args) => hover();
                control.MouseUp += (sender, args) =>
                {
                    if (args.Button != MouseButtons.Right) return;
                    SetHoveredRow(null);
                    if (ItemContextMenu != null)
                        ItemContextMenu(item.Id, PointToClient(((Control)sender).PointToScreen(args.Location)));
                    else ForwardMouseUp(sender, args);
                };
                _tips.SetToolTip(control, control == tick ? removeTip : openTip + "\r\n" + (item.Detail ?? item.Title));
            }
            bool pressed = false;
            MouseEventHandler openRow = (sender, args) =>
            {
                bool open = pressed && args.Button == MouseButtons.Left && ((Control)sender).ClientRectangle.Contains(args.Location);
                pressed = false;
                if (open) _open(item.Id);
            };
            foreach (Control target in new Control[] { row, icon, date, subtitle })
            {
                target.MouseDown += (sender, args) => pressed = args.Button == MouseButtons.Left;
                target.MouseUp += openRow;
            }
            tick.Click += (sender, args) => _remove(item.Id);
            title.KeyDown += (sender, args) =>
            {
                if (args.KeyCode != Keys.Delete && args.KeyCode != Keys.Enter && args.KeyCode != Keys.Space) return;
                args.SuppressKeyPress = true;
                if (args.KeyCode == Keys.Delete) _remove(item.Id);
                else _open(item.Id);
            };
            return row;
        }

        /// <summary>只保留当前悬停行；菜单夺走鼠标事件时也能主动清除旧背景与动作。</summary>
        private void SetHoveredRow(Panel row)
        {
            if (_hoveredRow == row) return;
            if (_hoveredRow != null && !_hoveredRow.IsDisposed)
            {
                _hoveredRow.BackColor = AppPresentation.WorkspaceBackColor;
                _hoveredRow.Controls.OfType<Button>().Single().Visible = false;
            }
            _hoveredRow = row;
            if (row == null) return;
            row.BackColor = AppPresentation.WorkspaceAccentColor;
            row.Controls.OfType<Button>().Single().Visible = true;
        }

        /// <summary>按滚动条后的可用宽度铺开行，不创建横向滚动。</summary>
        /// <remarks>首轮布局先预留竖向滚动条宽度，避免出现竖条后旧行宽反过来撑出横条。</remarks>
        private void SizeRows()
        {
            if (_releasing || IsDisposed || Disposing || _sizingRows) return;
            int width = Math.Min(_rows.ClientSize.Width, _rows.Width - SystemInformation.VerticalScrollBarWidth);
            int targetWidth = Math.Max(0, width);
            if (targetWidth == _lastSizedWidth && (!_rows.IsHandleCreated || !_rows.HorizontalScroll.Visible))
                return;
            _sizingRows = true;
            Point scroll = _rows.AutoScrollPosition;
            _rows.SuspendLayout();
            try
            {
                _lastSizedWidth = targetWidth;
                _rows.AutoScroll = false;
                foreach (Control row in _rows.Controls)
                {
                    if (row is WrapLabel) continue;
                    row.Width = Math.Max(0, targetWidth - row.Left - 12);
                }
            }
            finally
            {
                // 缩窄时按最终行宽重新计算滚动范围，不能沿用调整前的横向范围。
                _rows.AutoScroll = true;
                _rows.ResumeLayout(true);
                _rows.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);
                _sizingRows = false;
            }
        }

        /// <summary>父级停靠布局完成后重算滚动范围，避免子面板 Resize 中留下旧的宽范围。</summary>
        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (_rows != null) SizeRows();
        }

        /// <summary>字体变化后使宽度缓存失效并在可见时重排。</summary>
        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            _lastSizedWidth = -1;
            if (!_releasing && !IsDisposed && !Disposing && Visible && _rows != null)
                SizeRows();
        }

        /// <summary>实际 DPI 变更后使宽度缓存失效并在可见时重排。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            _lastSizedWidth = -1;
            if (!_releasing && !IsDisposed && !Disposing && Visible && _rows != null)
                SizeRows();
        }

        /// <summary>保留链接焦点与 Enter 打开；鼠标按下和释放覆盖完整标题区域，不依赖链接命中范围。</summary>
        private sealed class HistoryLinkLabel : LinkLabel
        {
            private readonly Action _open;
            private bool _pressed;

            /// <summary>保存界面线程上的打开回调；业务异常仍由调用方负责显示。</summary>
            public HistoryLinkLabel(Action open)
            {
                _open = open;
            }

            /// <summary>记住左键按下，避免仅收到释放消息时误打开。</summary>
            protected override void OnMouseDown(MouseEventArgs e)
            {
                _pressed = e.Button == MouseButtons.Left;
                base.OnMouseDown(e);
            }

            /// <summary>链接只对文字发 LinkClicked；整块标题释放左键时统一打开一次，包含文字外留白。</summary>
            protected override void OnMouseUp(MouseEventArgs e)
            {
                bool open = _pressed && e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location);
                _pressed = false;
                base.OnMouseUp(e);
                if (open && !IsDisposed) _open();
            }

            /// <summary>链接可能把 Enter 作为对话键处理，在此接住以避免绕过行的键盘打开逻辑。</summary>
            protected override bool ProcessDialogKey(Keys keyData)
            {
                if (keyData == Keys.Enter)
                {
                    _open();
                    return true;
                }
                return base.ProcessDialogKey(keyData);
            }
        }

        /// <summary>用同一套文字测量绘制单标题或可点击多标签与蓝色底线，字体和 DPI 变化时保持命中区与底线精确对齐。</summary>
        private sealed class HistoryTabBar : Control
        {
            private const TextFormatFlags Flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            private readonly string[] _titles;
            private readonly Action<int> _onSelect;
            private Rectangle[] _hitRects = new Rectangle[0];
            private int _activeIndex;
            private int _hoverIndex = -1;

            /// <summary>创建标题栏。仅单个标题时不显示手型切换交互。</summary>
            public HistoryTabBar(string[] titles, Action<int> onSelect)
            {
                _titles = titles ?? new string[0];
                _onSelect = onSelect;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                BackColor = AppPresentation.WorkspaceBackColor;
            }

            /// <summary>切换当前高亮标签索引。</summary>
            public void SetActiveIndex(int index)
            {
                if (index < 0 || index >= _titles.Length || index == _activeIndex) return;
                _activeIndex = index;
                Invalidate();
            }

            /// <summary>标题文字与底线共用首选高度，32 逻辑像素只作为下限。</summary>
            public override Size GetPreferredSize(Size proposedSize)
            {
                int gap = AppForm.ScaleLogical(this, 20);
                int totalWidth = Padding.Horizontal;
                int maxHeight = 0;
                for (int i = 0; i < _titles.Length; i++)
                {
                    Size text = TextRenderer.MeasureText(_titles[i], Font, Size.Empty, Flags);
                    totalWidth += text.Width + (i > 0 ? gap : 0);
                    if (text.Height > maxHeight) maxHeight = text.Height;
                }
                return new Size(totalWidth, Math.Max(AppForm.ScaleLogical(this, 32), maxHeight + Padding.Vertical + 6));
            }

            /// <summary>最终字体变化后立即更新标题占位，避免底线被旧高度裁切。</summary>
            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                Height = GetPreferredSize(Size.Empty).Height;
                Invalidate();
            }

            /// <summary>实际 DPI 生效后更新标题行，绘制仍使用最终字体。</summary>
            protected override void OnDpiChangedAfterParent(EventArgs e)
            {
                base.OnDpiChangedAfterParent(e);
                Height = GetPreferredSize(Size.Empty).Height;
                Invalidate();
            }

            /// <summary>多标签时跟踪悬停项并切换光标。</summary>
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (_titles.Length <= 1) return;
                int hit = HitTest(e.Location);
                if (hit == _hoverIndex) return;
                _hoverIndex = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            /// <summary>鼠标移出时清除悬停态。</summary>
            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (_hoverIndex < 0) return;
                _hoverIndex = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }

            /// <summary>左键点击标签文本区域时切换当前列表。</summary>
            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (_titles.Length <= 1 || e.Button != MouseButtons.Left) return;
                int hit = HitTest(e.Location);
                if (hit >= 0 && hit != _activeIndex)
                {
                    _activeIndex = hit;
                    Invalidate();
                    _onSelect?.Invoke(hit);
                }
            }

            private int HitTest(Point point)
            {
                for (int i = 0; i < _hitRects.Length; i++)
                {
                    if (_hitRects[i].Contains(point))
                        return i;
                }
                return -1;
            }

            /// <summary>在界面线程绘制标题与当前选中项下方的两像素蓝线。</summary>
            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.Clear(BackColor);
                int gap = AppForm.ScaleLogical(this, 20);
                int x = Padding.Left;
                int y = Padding.Top;
                _hitRects = new Rectangle[_titles.Length];
                using (SolidBrush highlight = new SolidBrush(AppPresentation.PrimaryBackColor))
                {
                    for (int i = 0; i < _titles.Length; i++)
                    {
                        Size text = TextRenderer.MeasureText(e.Graphics, _titles[i], Font, Size.Empty, Flags);
                        bool active = i == _activeIndex;
                        bool hovered = _titles.Length > 1 && i == _hoverIndex;
                        Color color = active || hovered || SystemInformation.HighContrast
                            ? ForeColor
                            : SystemColors.GrayText;
                        TextRenderer.DrawText(e.Graphics, _titles[i], Font, new Point(x, y), color, Flags);
                        _hitRects[i] = new Rectangle(x - 4, y, text.Width + 8, Math.Max(Height - y, text.Height + 6));
                        if (active)
                            e.Graphics.FillRectangle(highlight, x, y + text.Height + 2, text.Width, 2);
                        x += text.Width + gap;
                    }
                }
            }
        }

        /// <summary>将右键转交给首页宿主，保留原来的新建菜单。</summary>
        private void ForwardMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right) return;
            Control source = (Control)sender;
            Point point = PointToClient(source.PointToScreen(e.Location));
            OnMouseUp(new MouseEventArgs(e.Button, e.Clicks, point.X, point.Y, e.Delta));
        }

        /// <summary>释放本控件持有的共享图像、字体和提示；子控件由基类释放。</summary>
        protected override void Dispose(bool disposing)
        {
            bool release = disposing && !_releasing;
            if (release) _releasing = true;
            base.Dispose(disposing);
            if (release)
            {
                _tips.Dispose();
                foreach (TabState tab in _tabs)
                    tab.Icon.Dispose();
                _tabs.Clear();
                _tick.Dispose();
                _dateFont.Dispose();
            }
        }

        private sealed class TabState
        {
            public ViewTab Spec;
            public Image Icon;
            public List<Entry> Items;
        }

        /// <summary>单个历史列表标签的展示与交互配置。</summary>
        public sealed class ViewTab
        {
            /// <summary>稳定标签键，供调用方按标签更新条目。</summary>
            public string Key { get; set; }
            /// <summary>顶部显示的标签标题。</summary>
            public string Title { get; set; }
            /// <summary>条目左侧嵌入资源图标文件名。</summary>
            public string Icon { get; set; }
            /// <summary>最多展示的条目数，默认 10。</summary>
            public int DisplayLimit { get; set; } = DefaultDisplayLimit;
            /// <summary>列表为空时的占位文字。</summary>
            public string EmptyText { get; set; }
            /// <summary>打开条目的悬浮提示。</summary>
            public string OpenTip { get; set; }
            /// <summary>移除条目的悬浮提示。</summary>
            public string RemoveTip { get; set; }
        }

        /// <summary>列表的只读展示输入，不携带 SQL 或对话正文。</summary>
        public sealed class Entry
        {
            /// <summary>交给业务回调的稳定标识。</summary>
            public string Id { get; set; }
            /// <summary>记录标题。</summary>
            public string Title { get; set; }
            /// <summary>分组、排序和显示使用的 UTC 时间。</summary>
            public DateTime Utc { get; set; }
            /// <summary>同一关闭批次按最后编辑顺序展示；未指定时仍按标识排序。</summary>
            public int BatchOrder { get; set; }
            /// <summary>完整路径或完整标题，用于悬浮提示。</summary>
            public string Detail { get; set; }
            /// <summary>标题下方的灰色摘要；为空时不占行。</summary>
            public string Subtitle { get; set; }
        }
    }
}
