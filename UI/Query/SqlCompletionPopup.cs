using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.VisualStyles;
using DB2Sheet.Services;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>补全窗底部的一行读取状态。没有需要告诉用户的事时文字为空。</summary>
    internal struct SqlCompletionHint
    {
        /// <summary>要显示的短句。为空时不显示提示行。</summary>
        public string Text;

        /// <summary>目录仍在读取。没有候选时也单独显示，读完后自动换成候选。</summary>
        public bool Loading;

        /// <summary>目录读取失败。没有候选时仅在点号后或强制打开时显示，避免每次输入都弹出。</summary>
        public bool Failed;
    }

    /// <summary>
    /// 纯原生 WinForms 非激活 SQL 代码补全弹窗，支持 100 字符宽度、横向滚动、复选框多选、全选及批量逗号换行插入。
    /// </summary>
    /// <remarks>
    /// 通过 <see cref="ShowWithoutActivation"/>、WS_EX_NOACTIVATE 与 WM_MOUSEACTIVATE(MA_NOACTIVATE)
    /// 保持代码编辑焦点不被抢走。未勾选任何项时维持原有单击/回车单项快速补全；
    /// 勾选一项或多项（或点击全选）后按列表顺序逗号分隔并换行批量写入。
    /// 目录读取中、失败或没有可用库时在底部显示一行提示；没有候选时可只显示这一行。
    /// 进程级缓存 5 类 16 像素补全图标，弹窗只借用不释放；编辑器字体仅借用。
    /// </remarks>
    internal sealed class SqlCompletionPopup : Form
    {
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        private const int WmMouseActivate = 0x0021;
        private const int WmLButtonDown = 0x0201;
        private const int WmLButtonDblClk = 0x0203;
        private const int WmRButtonDown = 0x0204;
        private const int WmMButtonDown = 0x0207;
        private const int MaNoActivate = 3;
        private const int MaxVisibleItems = 10;
        private const int CompletionNameWidthInCharacters = 100;

        private static readonly object IconGate = new object();
        private static Image _keywordIcon;
        private static Image _columnIcon;
        private static Image _tableIcon;
        private static Image _schemaIcon;
        private static Image _viewIcon;

        private readonly Action<IReadOnlyList<SqlCompletionCandidate>> _accept;
        private readonly Action _restoreFocus;
        private readonly CompletionListBox _list;
        private readonly CompletionFooterBar _footer;
        private readonly Label _hintLabel;
        private readonly List<SqlCompletionCandidate> _checkedOrdered = new List<SqlCompletionCandidate>();
        private readonly HashSet<string> _checkedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private IReadOnlyList<SqlCompletionCandidate> _items = Array.Empty<SqlCompletionCandidate>();
        private Font _editorFont;
        private Font _commentFont;
        private Font _footerFont;
        private int _selectedIndex = -1;
        private int _checkboxHitRight = 26;
        private bool _includeColumnComments = true;
        private bool _multiSelectEnabled = true;
        private Point _anchor;
        private int _anchorLineHeight;

        /// <summary>创建补全弹窗。全窗共享编辑器仅创建一份实例并按需显隐复用。</summary>
        /// <param name="accept">选中一项或多项并确认上屏时的回调。</param>
        /// <param name="restoreFocus">通过弹窗键盘兜底关闭后，用于将焦点归还给编辑器的可选回调。</param>
        public SqlCompletionPopup(Action<IReadOnlyList<SqlCompletionCandidate>> accept, Action restoreFocus = null)
        {
            _accept = accept ?? throw new ArgumentNullException(nameof(accept));
            _restoreFocus = restoreFocus;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            ControlBox = false;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = SystemColors.Window;

            _footerFont = AppPresentation.CreateUiFont(8.75f);

            _footer = new CompletionFooterBar(this)
            {
                Dock = DockStyle.Bottom,
                Font = _footerFont,
                Height = 26
            };

            _hintLabel = new Label
            {
                Dock = DockStyle.Bottom,
                Font = _footerFont,
                AutoSize = false,
                AutoEllipsis = true,
                UseMnemonic = false,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                BackColor = SystemColors.Control,
                ForeColor = SystemColors.GrayText,
                Visible = false
            };

            _list = new CompletionListBox(HandleListLeftClick)
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                BackColor = SystemColors.Window,
                FullRowSelect = true,
                HeaderStyle = ColumnHeaderStyle.None,
                HideSelection = false,
                MultiSelect = false,
                OwnerDraw = true,
                ShowItemToolTips = false,
                TabStop = false,
                View = View.Details,
                VirtualMode = true
            };
            _list.Columns.Add(string.Empty, 400);
            _list.RetrieveVirtualItem += ListRetrieveVirtualItem;
            _list.DrawItem += ListDrawItem;
            _list.DrawSubItem += ListDrawSubItem;
            _list.SelectedIndexChanged += ListSelectedIndexChanged;

            Controls.Add(_list);
            Controls.Add(_hintLabel);
            Controls.Add(_footer);
        }

        /// <summary>获取当前高亮候选项索引。</summary>
        public int SelectedIndex => _selectedIndex;

        /// <summary>获取当前是否有候选项。为 false 且可见时只显示一行读取状态。</summary>
        public bool HasCandidates => _items.Count > 0;

        /// <summary>获取当前已勾选的候选项数量。</summary>
        public int CheckedCount => _checkedOrdered.Count;

        /// <summary>获取或设置插入字段时是否附带行尾注释（由外部持久化，关闭弹窗不重置）。</summary>
        public bool IncludeColumnComments
        {
            get => _includeColumnComments;
            set
            {
                if (_includeColumnComments == value) return;
                _includeColumnComments = value;
                if (_footer != null && !_footer.IsDisposed)
                    _footer.RefreshState();
            }
        }

        /// <summary>获取当前弹窗是否启用了复选框多选及底部操作栏（仅 SELECT 投影子句启用）。</summary>
        public bool MultiSelectEnabled => _multiSelectEnabled;

        /// <summary>用户在弹窗底部切换「附带注释」开关时触发。</summary>
        public event EventHandler IncludeColumnCommentsChanged;

        /// <summary>获取或设置替换起止偏移（由外部编辑器跟踪）。</summary>
        public int StartOffset { get; set; }

        /// <summary>获取或设置替换结束偏移（由外部编辑器跟踪）。</summary>
        public int EndOffset { get; set; }

        /// <inheritdoc/>
        protected override bool ShowWithoutActivation => true;

        /// <inheritdoc/>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= WsExNoActivate | WsExToolWindow;
                return parameters;
            }
        }

        /// <inheritdoc/>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate)
            {
                m.Result = (IntPtr)MaNoActivate;
                return;
            }

            base.WndProc(ref m);
        }

        /// <summary>弹窗意外获得键盘焦点时兜底处理补全导航、确认与关闭键，避免 Enter/Tab/Esc 失效。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;
            bool control = (keyData & Keys.Control) == Keys.Control;
            bool shift = (keyData & Keys.Shift) == Keys.Shift;
            bool alt = (keyData & Keys.Alt) == Keys.Alt;

            if (!control && !alt && !shift)
            {
                if (keyCode == Keys.Down)
                {
                    MoveSelection(1);
                    return true;
                }
                if (keyCode == Keys.Up)
                {
                    MoveSelection(-1);
                    return true;
                }
                if (keyCode == Keys.PageDown)
                {
                    MoveSelection(5);
                    return true;
                }
                if (keyCode == Keys.PageUp)
                {
                    MoveSelection(-5);
                    return true;
                }
                if (keyCode == Keys.Escape)
                {
                    HidePopup();
                    _restoreFocus?.Invoke();
                    return true;
                }
                if (keyCode == Keys.Enter || keyCode == Keys.Tab)
                {
                    if (AcceptCurrent())
                        return true;
                }
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>填充候选项并在指定屏幕坐标处显示或刷新补全弹窗。</summary>
        /// <param name="candidates">匹配的候选项集合。为空时只显示提示行；提示也为空则关闭。</param>
        /// <param name="caretScreenBottomLeft">插入符左下角屏幕坐标。</param>
        /// <param name="lineHeight">插入符所在行高（像素）。</param>
        /// <param name="editorFont">编辑器当前使用的代码字体（仅借用）。</param>
        /// <param name="owner">宿主顶层窗体。</param>
        /// <param name="allowMultiSelect">是否启用左侧复选框多选与底部操作栏（仅 SELECT 投影子句为 true）。</param>
        /// <param name="hint">底部提示行文字。为空时不显示。</param>
        public void ShowCandidates(
            IReadOnlyList<SqlCompletionCandidate> candidates,
            Point caretScreenBottomLeft,
            int lineHeight,
            Font editorFont,
            Form owner,
            bool allowMultiSelect = true,
            string hint = null)
        {
            candidates = candidates ?? Array.Empty<SqlCompletionCandidate>();
            if (candidates.Count == 0 && string.IsNullOrEmpty(hint))
            {
                HidePopup();
                return;
            }

            EnsureIconsLoaded();
            SyncFonts(editorFont);

            _multiSelectEnabled = allowMultiSelect && candidates.Count > 0;
            if (!_multiSelectEnabled)
            {
                _checkedOrdered.Clear();
                _checkedKeys.Clear();
            }

            _footer.Visible = _multiSelectEnabled;
            _list.Visible = candidates.Count > 0;
            ApplyHintText(hint);

            _items = candidates;
            _list.BeginUpdate();
            try
            {
                _list.VirtualListSize = candidates.Count;
                _selectedIndex = candidates.Count > 0 ? 0 : -1;
                _list.SelectedIndices.Clear();
                if (candidates.Count > 0)
                    _list.SelectedIndices.Add(0);
            }
            finally
            {
                _list.EndUpdate();
            }

            _footer.RefreshState();
            _anchor = caretScreenBottomLeft;
            _anchorLineHeight = lineHeight;
            LayoutPopup(caretScreenBottomLeft, lineHeight, owner);
        }

        /// <summary>只更换已打开弹窗的提示行，保留候选、选中项和勾选；仅在 UI 线程调用。</summary>
        /// <param name="hint">新提示。为空时收起提示行。没有候选时应改用 <see cref="ShowCandidates"/>。</param>
        public void SetHint(string hint)
        {
            if (!Visible || _hintLabel.Text == (hint ?? string.Empty)) return;
            ApplyHintText(hint);
            LayoutPopup(_anchor, _anchorLineHeight, Owner);
        }

        private void ApplyHintText(string hint)
        {
            _hintLabel.Text = hint ?? string.Empty;
            _hintLabel.Visible = _hintLabel.Text.Length > 0;
        }

        /// <summary>移动选中行（支持上下键、PageUp/PageDown 边界）。</summary>
        public void MoveSelection(int delta)
        {
            if (_items == null || _items.Count == 0 || delta == 0) return;
            int next = _selectedIndex < 0 ? 0 : _selectedIndex + delta;
            if (next < 0) next = 0;
            if (next >= _items.Count) next = _items.Count - 1;
            _selectedIndex = next;
            _list.SelectedIndices.Clear();
            _list.SelectedIndices.Add(next);
            _list.EnsureVisible(next);
            _list.Invalidate();
        }

        /// <summary>切换指定索引候选项的勾选状态，不关闭弹窗。</summary>
        public bool ToggleCheckAt(int index)
        {
            if (!_multiSelectEnabled || _items == null || index < 0 || index >= _items.Count)
                return false;

            SqlCompletionCandidate candidate = _items[index];
            string key = CandidateKey(candidate);
            if (_checkedKeys.Contains(key))
            {
                _checkedKeys.Remove(key);
                for (int i = _checkedOrdered.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(CandidateKey(_checkedOrdered[i]), key, StringComparison.OrdinalIgnoreCase))
                        _checkedOrdered.RemoveAt(i);
                }
            }
            else
            {
                _checkedKeys.Add(key);
                _checkedOrdered.Add(candidate);
            }

            _list.Invalidate();
            _footer.RefreshState();
            return true;
        }

        /// <summary>全选或取消全选当前列表中的所有可见候选项。</summary>
        public void ToggleSelectAllVisible()
        {
            if (!_multiSelectEnabled || _items == null || _items.Count == 0) return;

            bool allChecked = AreAllVisibleChecked();
            if (allChecked)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    string key = CandidateKey(_items[i]);
                    if (_checkedKeys.Remove(key))
                    {
                        for (int j = _checkedOrdered.Count - 1; j >= 0; j--)
                        {
                            if (string.Equals(CandidateKey(_checkedOrdered[j]), key, StringComparison.OrdinalIgnoreCase))
                                _checkedOrdered.RemoveAt(j);
                        }
                    }
                }
            }
            else
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    SqlCompletionCandidate item = _items[i];
                    string key = CandidateKey(item);
                    if (_checkedKeys.Add(key))
                        _checkedOrdered.Add(item);
                }
            }

            _list.Invalidate();
            _footer.RefreshState();
        }

        /// <summary>清空当前保留的勾选集合。</summary>
        public void ClearChecks()
        {
            if (_checkedOrdered.Count == 0 && _checkedKeys.Count == 0) return;
            _checkedOrdered.Clear();
            _checkedKeys.Clear();
            if (!_list.IsDisposed) _list.Invalidate();
            if (!_footer.IsDisposed) _footer.RefreshState();
        }

        /// <summary>切换「附带注释」开关并通知宿主持久化，不关闭弹窗也不抢占焦点。</summary>
        public void ToggleIncludeColumnComments()
        {
            _includeColumnComments = !_includeColumnComments;
            if (_footer != null && !_footer.IsDisposed)
                _footer.RefreshState();
            IncludeColumnCommentsChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>确认上屏：若有勾选项则按列表序批量插入全部勾选项，否则插入当前高亮单项，并关闭弹窗。</summary>
        public bool AcceptCurrent()
        {
            if (_multiSelectEnabled && _checkedOrdered.Count > 0)
            {
                List<SqlCompletionCandidate> batch = CollectCheckedInDisplayOrder();
                HidePopup();
                _accept(batch);
                return true;
            }

            if (_items == null || _selectedIndex < 0 || _selectedIndex >= _items.Count)
                return false;

            SqlCompletionCandidate chosen = _items[_selectedIndex];
            HidePopup();
            _accept(new[] { chosen });
            return true;
        }

        /// <summary>隐藏补全弹窗并清空临时候选及勾选状态。</summary>
        public void HidePopup()
        {
            if (Visible) Hide();
            if (!_hintLabel.IsDisposed) ApplyHintText(null);
            _items = Array.Empty<SqlCompletionCandidate>();
            _selectedIndex = -1;
            _checkedOrdered.Clear();
            _checkedKeys.Clear();
            if (!_list.IsDisposed)
                _list.VirtualListSize = 0;
            if (!_footer.IsDisposed)
                _footer.RefreshState();
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_commentFont != null)
                {
                    _commentFont.Dispose();
                    _commentFont = null;
                }
                if (_footerFont != null)
                {
                    _footerFont.Dispose();
                    _footerFont = null;
                }
            }

            base.Dispose(disposing);
        }

        private bool AreAllVisibleChecked()
        {
            if (_items == null || _items.Count == 0) return false;
            for (int i = 0; i < _items.Count; i++)
            {
                if (!_checkedKeys.Contains(CandidateKey(_items[i])))
                    return false;
            }
            return true;
        }

        private List<SqlCompletionCandidate> CollectCheckedInDisplayOrder()
        {
            List<SqlCompletionCandidate> result = new List<SqlCompletionCandidate>(_checkedOrdered.Count);
            HashSet<string> emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_items != null)
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    string key = CandidateKey(_items[i]);
                    if (_checkedKeys.Contains(key) && emitted.Add(key))
                        result.Add(_items[i]);
                }
            }

            for (int i = 0; i < _checkedOrdered.Count; i++)
            {
                string key = CandidateKey(_checkedOrdered[i]);
                if (emitted.Add(key))
                    result.Add(_checkedOrdered[i]);
            }

            return result;
        }

        private static string CandidateKey(SqlCompletionCandidate candidate)
        {
            if (candidate == null) return string.Empty;
            return ((int)candidate.Kind).ToString() + "|" + (candidate.InsertText ?? string.Empty) + "|" + (candidate.Label ?? string.Empty);
        }

        private void SyncFonts(Font editorFont)
        {
            Font target = editorFont ?? Font;
            if (ReferenceEquals(_editorFont, target)) return;
            _editorFont = target;
            _list.Font = target;
            if (_commentFont != null) _commentFont.Dispose();
            _commentFont = AppPresentation.DeriveFont(target, FontStyle.Italic);
        }

        private void LayoutPopup(Point caretBottomLeft, int lineHeight, Form owner)
        {
            if (!IsHandleCreated) CreateHandle();
            Font font = _editorFont ?? Font;
            Rectangle work = Screen.FromPoint(caretBottomLeft).WorkingArea;
            int hintHeight = 0;
            // 系统会限制窗口最小高度；只有提示时填满窗口，不留空白边。
            _hintLabel.Dock = HasCandidates ? DockStyle.Bottom : DockStyle.Fill;
            if (_hintLabel.Text.Length > 0)
            {
                int hintPadding = (int)Math.Ceiling(8 * DeviceDpi / 96D);
                hintHeight = Math.Max((int)Math.Ceiling(24 * DeviceDpi / 96D), _hintLabel.Font.Height + hintPadding);
                _hintLabel.Padding = new Padding(hintPadding, 0, hintPadding, 0);
                _hintLabel.Height = hintHeight;
            }

            if (!HasCandidates)
            {
                Size hintSize = SizeFromClientSize(new Size(
                    _hintLabel.GetPreferredSize(Size.Empty).Width + _hintLabel.Padding.Horizontal, hintHeight));
                PlacePopup(caretBottomLeft, lineHeight, work, Math.Min(hintSize.Width, work.Width), hintSize.Height, hintSize.Height, owner);
                return;
            }

            int minCharsWidth = TextRenderer.MeasureText(
                new string('M', CompletionNameWidthInCharacters),
                font,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            int iconWidth = Math.Max(16, (int)Math.Ceiling(16 * DeviceDpi / 96D));
            int checkWidth = _multiSelectEnabled ? Math.Max(14, (int)Math.Ceiling(14 * DeviceDpi / 96D)) : 0;
            _checkboxHitRight = _multiSelectEnabled ? (6 + checkWidth + 8) : 0;
            int rowPadding = Math.Max(6, (int)Math.Ceiling(6 * DeviceDpi / 96D));
            int rowHeight = Math.Max(iconWidth + 4, font.Height + rowPadding);

            int footerHeight = _multiSelectEnabled ? Math.Max(26, (int)Math.Ceiling(26 * DeviceDpi / 96D)) : 0;
            if (_multiSelectEnabled && _footer.Height != footerHeight)
                _footer.Height = footerHeight;

            int leadingExtra = (_multiSelectEnabled ? checkWidth + 10 : 0) + iconWidth + 28;
            int maxContentWidth = minCharsWidth + leadingExtra;
            int sampleLimit = Math.Min(_items.Count, 200);
            for (int index = 0; index < sampleLimit; index++)
            {
                SqlCompletionCandidate item = _items[index];
                string text = string.IsNullOrEmpty(item.Comment) ? item.Label : item.Label + "  " + item.Comment;
                int measured = TextRenderer.MeasureText(
                    text,
                    font,
                    new Size(int.MaxValue, rowHeight),
                    TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + leadingExtra;
                if (measured > maxContentWidth) maxContentWidth = measured;
            }

            int desiredWindowWidth = minCharsWidth + leadingExtra + 16 + SystemInformation.VerticalScrollBarWidth;
            int maxAllowedWidth = (int)(work.Width * 0.9);
            int width = Math.Max(240, Math.Min(desiredWindowWidth, maxAllowedWidth));
            int columnWidth = Math.Max(width - SystemInformation.VerticalScrollBarWidth - 6, maxContentWidth);
            if (_list.Columns[0].Width != columnWidth)
                _list.Columns[0].Width = columnWidth;

            int visibleRows = Math.Min(MaxVisibleItems, Math.Max(1, _items.Count));
            int horizontalScrollReserve = columnWidth > (width - SystemInformation.VerticalScrollBarWidth - 4)
                ? SystemInformation.HorizontalScrollBarHeight
                : 0;
            Size chrome = SizeFromClientSize(Size.Empty);
            int height = visibleRows * rowHeight + horizontalScrollReserve + footerHeight + hintHeight + chrome.Height + 4;
            PlacePopup(caretBottomLeft, lineHeight, work, width, height, rowHeight + footerHeight + hintHeight + chrome.Height, owner);
        }

        /// <summary>优先放在光标行下方，空间不足时放到上方或压低高度，并在首次定位后显示。</summary>
        private void PlacePopup(Point caretBottomLeft, int lineHeight, Rectangle work, int width, int height, int minimumHeight, Form owner)
        {
            int below = Math.Max(0, work.Bottom - caretBottomLeft.Y);
            int above = Math.Max(0, caretBottomLeft.Y - lineHeight - work.Top);
            bool placeBelow = below >= height || below >= above;
            int maxSpace = placeBelow ? below : above;
            if (height > maxSpace && maxSpace >= minimumHeight)
                height = maxSpace;

            int x = Math.Max(work.Left, Math.Min(caretBottomLeft.X, work.Right - width));
            int y = placeBelow ? caretBottomLeft.Y : caretBottomLeft.Y - lineHeight - height;
            y = Math.Max(work.Top, Math.Min(y, work.Bottom - height));
            Bounds = new Rectangle(x, y, width, height);

            if (!Visible)
            {
                if (owner != null && !owner.IsDisposed)
                    Show(owner);
                else
                    Show();
            }

            _list.Invalidate();
            _footer.Invalidate();
        }

        private void ListRetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            string label = e.ItemIndex >= 0 && e.ItemIndex < _items.Count ? _items[e.ItemIndex].Label : string.Empty;
            e.Item = new ListViewItem(label);
        }

        private void ListDrawItem(object sender, DrawListViewItemEventArgs e)
        {
            // 在 DrawSubItem 中整行绘制
        }

        private void ListDrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            if (e.ItemIndex < 0 || e.ItemIndex >= _items.Count) return;
            SqlCompletionCandidate candidate = _items[e.ItemIndex];
            bool selected = e.ItemIndex == _selectedIndex;
            bool isChecked = _checkedKeys.Contains(CandidateKey(candidate));
            Color backColor = selected ? AppPresentation.SelectionBackColor : SystemColors.Window;
            using (SolidBrush brush = new SolidBrush(backColor))
                e.Graphics.FillRectangle(brush, e.Bounds);

            int x = e.Bounds.Left + 6;
            if (_multiSelectEnabled)
            {
                Size checkSize = Application.RenderWithVisualStyles
                    ? CheckBoxRenderer.GetGlyphSize(e.Graphics, isChecked ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal)
                    : new Size(Math.Max(13, (int)Math.Ceiling(13 * DeviceDpi / 96D)), Math.Max(13, (int)Math.Ceiling(13 * DeviceDpi / 96D)));
                int cy = e.Bounds.Top + Math.Max(0, (e.Bounds.Height - checkSize.Height) / 2);
                if (Application.RenderWithVisualStyles)
                {
                    CheckBoxRenderer.DrawCheckBox(
                        e.Graphics,
                        new Point(x, cy),
                        isChecked ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal);
                }
                else
                {
                    ControlPaint.DrawCheckBox(
                        e.Graphics,
                        x,
                        cy,
                        checkSize.Width,
                        checkSize.Height,
                        isChecked ? ButtonState.Checked | ButtonState.Flat : ButtonState.Normal | ButtonState.Flat);
                }
                x += checkSize.Width + 6;
                _checkboxHitRight = Math.Max(_checkboxHitRight, x + 2);
            }

            Image icon = IconOf(candidate.Kind);
            int iconSize = Math.Max(16, (int)Math.Ceiling(16 * DeviceDpi / 96D));
            if (icon != null)
            {
                int iy = e.Bounds.Top + Math.Max(0, (e.Bounds.Height - iconSize) / 2);
                e.Graphics.DrawImage(icon, x, iy, iconSize, iconSize);
                x += iconSize + 6;
            }

            Font font = _editorFont ?? _list.Font;
            const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
            int labelWidth = TextRenderer.MeasureText(e.Graphics, candidate.Label ?? string.Empty, font, new Size(int.MaxValue, e.Bounds.Height), flags).Width;
            Rectangle labelBounds = new Rectangle(x, e.Bounds.Top, Math.Max(0, e.Bounds.Right - x), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, candidate.Label ?? string.Empty, font, labelBounds, selected ? AppPresentation.SelectionForeColor : SystemColors.WindowText, backColor, flags);

            if (!string.IsNullOrEmpty(candidate.Comment) && x + labelWidth + 8 < e.Bounds.Right)
            {
                Rectangle commentBounds = new Rectangle(
                    x + labelWidth,
                    e.Bounds.Top,
                    Math.Max(0, e.Bounds.Right - (x + labelWidth)),
                    e.Bounds.Height);
                TextRenderer.DrawText(
                    e.Graphics,
                    "  " + candidate.Comment,
                    _commentFont ?? font,
                    commentBounds,
                    selected && SystemInformation.HighContrast ? SystemColors.HighlightText : SystemColors.GrayText,
                    backColor,
                    flags);
            }
        }

        private void ListSelectedIndexChanged(object sender, EventArgs e)
        {
            if (_list.SelectedIndices.Count > 0)
            {
                int idx = _list.SelectedIndices[0];
                if (idx != _selectedIndex)
                {
                    _selectedIndex = idx;
                    _list.Invalidate();
                }
            }
        }

        private void HandleListLeftClick(int x, int y)
        {
            ListViewItem item = _list.GetItemAt(x, y);
            if (item == null) return;
            _selectedIndex = item.Index;
            _list.SelectedIndices.Clear();
            _list.SelectedIndices.Add(item.Index);
            _list.Invalidate();

            bool clickedCheckbox = _multiSelectEnabled && x <= _checkboxHitRight;
            if (_multiSelectEnabled && (clickedCheckbox || _checkedOrdered.Count > 0))
            {
                ToggleCheckAt(item.Index);
                return;
            }

            AcceptCurrent();
        }

        private static Image IconOf(SqlCompletionKind kind)
        {
            if (kind == SqlCompletionKind.Schema) return _schemaIcon;
            if (kind == SqlCompletionKind.Table) return _tableIcon;
            if (kind == SqlCompletionKind.View) return _viewIcon;
            if (kind == SqlCompletionKind.Column) return _columnIcon;
            return _keywordIcon;
        }

        private static void EnsureIconsLoaded()
        {
            if (_keywordIcon != null) return;
            lock (IconGate)
            {
                if (_keywordIcon != null) return;
                _keywordIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_code.png", 16);
                _columnIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_field_grey.png", 16);
                _tableIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_table_grey.png", 16);
                _schemaIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_db_grey.png", 16);
                _viewIcon = DatabaseTreeImageCatalog.LoadActionIcon("icon_view_grey.png", 16);
            }
        }

        /// <summary>启用双缓冲且鼠标点击不激活窗口、不抢占键盘焦点的虚拟列表视图。</summary>
        /// <remarks>
        /// 原生 Win32 SysListView32 在处理客户区鼠标按下消息时会调用 SetFocus，
        /// 即使父窗体带有 WS_EX_NOACTIVATE 也会把键盘焦点从 SQL 编辑器抢走；
        /// 因此直接在 WndProc 中拦截客户区鼠标按下并交由托管逻辑处理，非客户区滚动条仍由原生处理。
        /// </remarks>
        private sealed class CompletionListBox : ListView
        {
            private readonly Action<int, int> _onLeftClick;

            public CompletionListBox(Action<int, int> onLeftClick)
            {
                _onLeftClick = onLeftClick;
                DoubleBuffered = true;
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WmMouseActivate)
                {
                    m.Result = (IntPtr)MaNoActivate;
                    return;
                }

                if (m.Msg == WmLButtonDown || m.Msg == WmLButtonDblClk)
                {
                    int packed = unchecked((int)(long)m.LParam);
                    int x = (short)(packed & 0xFFFF);
                    int y = (short)((packed >> 16) & 0xFFFF);
                    _onLeftClick?.Invoke(x, y);
                    return;
                }

                if (m.Msg == WmRButtonDown || m.Msg == WmMButtonDown)
                    return;

                base.WndProc(ref m);
            }
        }

        /// <summary>位于补全弹窗底部的非激活操作栏，提供一键全选与批量插入动作。</summary>
        private sealed class CompletionFooterBar : Control
        {
            private readonly SqlCompletionPopup _owner;
            private Rectangle _selectAllBounds;
            private Rectangle _commentToggleBounds;
            private Rectangle _insertBounds;
            private int _hoverAction;

            public CompletionFooterBar(SqlCompletionPopup owner)
            {
                _owner = owner;
                SetStyle(
                    ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.UserPaint
                    | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw,
                    true);
                TabStop = false;
                BackColor = SystemColors.Control;
            }

            public void RefreshState()
            {
                Invalidate();
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WmMouseActivate)
                {
                    m.Result = (IntPtr)MaNoActivate;
                    return;
                }

                base.WndProc(ref m);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int nextHover = HitTest(e.Location);
                if (nextHover != _hoverAction)
                {
                    _hoverAction = nextHover;
                    Cursor = nextHover != 0 ? Cursors.Hand : Cursors.Default;
                    Invalidate();
                }
            }

            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (_hoverAction != 0)
                {
                    _hoverAction = 0;
                    Cursor = Cursors.Default;
                    Invalidate();
                }
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left) return;
                int action = HitTest(e.Location);
                if (action == 1)
                    _owner.ToggleSelectAllVisible();
                else if (action == 3)
                    _owner.ToggleIncludeColumnComments();
                else if (action == 2 && _owner.CheckedCount > 0)
                    _owner.AcceptCurrent();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Graphics g = e.Graphics;
                using (SolidBrush bg = new SolidBrush(SystemColors.Control))
                    g.FillRectangle(bg, ClientRectangle);
                using (Pen border = new Pen(AppPresentation.SoftBorderColor))
                    g.DrawLine(border, 0, 0, ClientSize.Width, 0);

                const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                int padX = 8;
                bool allChecked = _owner.AreAllVisibleChecked();
                string selectAllText = allChecked ? "取消全选" : "全选";
                Size selectAllSize = TextRenderer.MeasureText(g, selectAllText, Font, new Size(int.MaxValue, ClientSize.Height), flags);
                _selectAllBounds = new Rectangle(padX, 2, selectAllSize.Width + 10, Math.Max(18, ClientSize.Height - 4));
                if (_hoverAction == 1)
                {
                    using (SolidBrush hover = new SolidBrush(AppPresentation.WorkspaceAccentColor))
                        g.FillRectangle(hover, _selectAllBounds);
                }
                TextRenderer.DrawText(
                    g,
                    selectAllText,
                    Font,
                    new Rectangle(_selectAllBounds.X + 5, _selectAllBounds.Y, _selectAllBounds.Width - 5, _selectAllBounds.Height),
                    AppPresentation.LinkColor,
                    flags);

                const string commentToggleText = "附带注释";
                bool includeComments = _owner.IncludeColumnComments;
                Size checkSize = Application.RenderWithVisualStyles
                    ? CheckBoxRenderer.GetGlyphSize(g, includeComments ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal)
                    : new Size(Math.Max(13, (int)Math.Ceiling(13 * DeviceDpi / 96D)), Math.Max(13, (int)Math.Ceiling(13 * DeviceDpi / 96D)));
                Size commentTextSize = TextRenderer.MeasureText(g, commentToggleText, Font, new Size(int.MaxValue, ClientSize.Height), flags);
                int toggleX = _selectAllBounds.Right + 10;
                _commentToggleBounds = new Rectangle(toggleX, 2, checkSize.Width + 6 + commentTextSize.Width + 8, Math.Max(18, ClientSize.Height - 4));
                if (_hoverAction == 3)
                {
                    using (SolidBrush hover = new SolidBrush(AppPresentation.WorkspaceAccentColor))
                        g.FillRectangle(hover, _commentToggleBounds);
                }

                int checkX = _commentToggleBounds.X + 4;
                int checkY = _commentToggleBounds.Top + Math.Max(0, (_commentToggleBounds.Height - checkSize.Height) / 2);
                if (Application.RenderWithVisualStyles)
                {
                    CheckBoxRenderer.DrawCheckBox(
                        g,
                        new Point(checkX, checkY),
                        includeComments ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal);
                }
                else
                {
                    ControlPaint.DrawCheckBox(
                        g,
                        checkX,
                        checkY,
                        checkSize.Width,
                        checkSize.Height,
                        includeComments ? ButtonState.Checked | ButtonState.Flat : ButtonState.Normal | ButtonState.Flat);
                }

                TextRenderer.DrawText(
                    g,
                    commentToggleText,
                    Font,
                    new Rectangle(checkX + checkSize.Width + 4, _commentToggleBounds.Y, commentTextSize.Width + 4, _commentToggleBounds.Height),
                    SystemColors.ControlText,
                    flags);

                int checkedCount = _owner.CheckedCount;
                string insertText = checkedCount > 0
                    ? string.Format("插入已选 ({0})", checkedCount)
                    : "勾选可多选 · Enter 插入";
                Size insertSize = TextRenderer.MeasureText(g, insertText, Font, new Size(int.MaxValue, ClientSize.Height), flags);
                int desiredRightX = ClientSize.Width - padX - insertSize.Width - 12;

                if (checkedCount > 0)
                {
                    int rightX = Math.Max(_commentToggleBounds.Right + 8, desiredRightX);
                    _insertBounds = new Rectangle(rightX, 2, insertSize.Width + 12, Math.Max(18, ClientSize.Height - 4));
                    Color fill = _hoverAction == 2 ? AppPresentation.SelectionBackColor : SystemColors.Window;
                    using (SolidBrush insertBg = new SolidBrush(fill))
                        g.FillRectangle(insertBg, _insertBounds);
                    using (Pen insertBorder = new Pen(AppPresentation.LinkColor))
                        g.DrawRectangle(insertBorder, _insertBounds.X, _insertBounds.Y, _insertBounds.Width - 1, _insertBounds.Height - 1);
                    TextRenderer.DrawText(
                        g,
                        insertText,
                        Font,
                        new Rectangle(_insertBounds.X + 6, _insertBounds.Y, _insertBounds.Width - 6, _insertBounds.Height),
                        AppPresentation.LinkColor,
                        flags);
                }
                else if (desiredRightX >= _commentToggleBounds.Right + 8)
                {
                    _insertBounds = new Rectangle(desiredRightX, 2, insertSize.Width + 12, Math.Max(18, ClientSize.Height - 4));
                    TextRenderer.DrawText(
                        g,
                        insertText,
                        Font,
                        _insertBounds,
                        SystemColors.GrayText,
                        flags);
                }
                else
                {
                    _insertBounds = Rectangle.Empty;
                }
            }

            private int HitTest(Point location)
            {
                if (_selectAllBounds.Contains(location)) return 1;
                if (_commentToggleBounds.Contains(location)) return 3;
                if (_owner.CheckedCount > 0 && _insertBounds.Contains(location)) return 2;
                return 0;
            }
        }
    }
}
