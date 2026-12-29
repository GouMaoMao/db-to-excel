using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using DB2Sheet.Contracts;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>为插件独立 WinForms 窗体统一应用外观和开窗定位。</summary>
    /// <remarks>功能窗体应继承此类；跟随控件定位的弹层不使用独立开窗策略。</remarks>
    public abstract class AppForm : Form
    {
        private static readonly Icon ApplicationIcon = LoadApplicationIcon();
        private bool _preparedFirstShow;
        private bool _displayUpdatePending;
        private bool _updatingDisplay;
        private bool _displayInitialized;
        private Size _logicalDefaultSize;
        private Size _logicalMinimumSize;
        private Size _restoredSize;
        private Rectangle? _openingWorkingArea;
        private bool _restoreMaximized;
        private bool _hasWindowDesign;

        /// <summary>初始化公共字体和窗体图标。</summary>
        protected AppForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            Font = AppPresentation.CreateUiFont();
            Icon = ApplicationIcon;
        }

        /// <summary>
        /// 句柄已按最终尺寸创建，布局已完成。
        /// 子类在这里摆分割条或填第一帧数据，避免窗口画出后再改布局留下残影。
        /// </summary>
        /// <remarks>
        /// 只在 UI 线程、首次 <see cref="SetVisibleCore"/> 变为可见时调用一次。
        /// <see cref="DeferFirstShow"/> 为 true 时，窗口已经显示但完全透明，客户区是最终尺寸。
        /// </remarks>
        protected virtual void PrepareFirstShow()
        {
        }

        /// <summary>为 true 时，首次显示先保持完全透明，由 <see cref="RevealFirstShow"/> 再画出来。</summary>
        /// <remarks>只有打开时会改分栏或填表的窗体需要。进度窗和模态小窗保持 false，否则它们自己也会晚一拍。</remarks>
        protected virtual bool DeferFirstShow
        {
            get { return false; }
        }

        /// <summary>透明显示之前。子类可在这里挡住紧接着的激活，避免把准备阶段再做一遍。</summary>
        /// <remarks>只在界面线程、推迟显示的窗体首次显示时调用一次。</remarks>
        protected virtual void OnFirstShowOpening()
        {
        }

        /// <summary>窗口已经不透明并完成一次同步重画。子类在这里弹出准备阶段延后的提示。</summary>
        /// <remarks>
        /// 只在界面线程由 <see cref="RevealFirstShow"/> 调用。
        /// 调用方传入的横幅清理回调会在本方法之前执行，避免打开横幅遮挡延后的模态提示。
        /// </remarks>
        protected virtual void OnFirstShowRevealed()
        {
        }

        /// <summary>在 WinForms 创建模态句柄之前确定目标和定位方式，仍由 WinForms 管理模态所有者。</summary>
        public new DialogResult ShowDialog() { return ShowDialog(null); }

        /// <summary>在 UI 线程按鼠标所在屏幕打开模态窗，所有者仍由 WinForms 管理。</summary>
        public new DialogResult ShowDialog(IWin32Window owner)
        {
            try
            {
                SelectOpening();
                return base.ShowDialog(owner);
            }
            finally { ClearOpening(); }
        }

        /// <summary>在 UI 线程显示有所有者的非模态窗体，不移动已显示的实例。</summary>
        public new void Show(IWin32Window owner)
        {
            try
            {
                SelectOpening();
                if (owner == null) base.Show();
                else base.Show(owner);
            }
            finally { ClearOpening(); }
        }

        /// <summary>在 UI 线程显示无显式所有者的非模态窗体。</summary>
        public new void Show() { Show(null); }

        /// <summary>首次创建句柄前把普通外框移到目标屏，防止原生居中或最大化选择另一块屏幕。</summary>
        private void SelectOpening()
        {
            if (Visible || _openingWorkingArea.HasValue || !TopLevel || IsDisposed || Disposing) return;
            _openingWorkingArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            if (!_preparedFirstShow)
            {
                if (_restoredSize.IsEmpty) _logicalDefaultSize = Size;
                if (_logicalMinimumSize.IsEmpty) _logicalMinimumSize = MinimumSize;
            }
            StartPosition = FormStartPosition.Manual;
            _restoreMaximized |= WindowState == FormWindowState.Maximized;
            if (_restoreMaximized) WindowState = FormWindowState.Normal;
            ClampOpeningBounds();
        }

        /// <summary>将普通外框居中并限制在本次显示选定的工作区内。</summary>
        private void ClampOpeningBounds()
        {
            if (_openingWorkingArea.HasValue)
                ClampToWorkingArea(_openingWorkingArea.Value, _openingWorkingArea.Value);
        }

        /// <summary>结束本次定位；后续显示环境通知改用窗体实际所在屏幕。</summary>
        private void ClearOpening() { _openingWorkingArea = null; }

        /// <summary>把逻辑像素转换为目标控件的实际像素；字体由原生控件测量，不再乘此比例。</summary>
        public static int ScaleLogical(Control control, int value)
        {
            return (int)Math.Round(value * (control == null ? 96 : control.DeviceDpi) / 96D);
        }

        /// <summary>透明准备期间不处理排队的显示刷新；交付后恢复普通边界处理。</summary>
        protected virtual bool IsDisplayPreparation { get { return false; } }

        /// <summary>开窗期间使用已选工作区；显示后使用窗口所在屏幕，不跟随鼠标。</summary>
        protected Rectangle DisplayWorkingArea
        {
            get
            {
                if (_openingWorkingArea.HasValue) return _openingWorkingArea.Value;
                return _displayInitialized ? Screen.FromRectangle(Bounds).WorkingArea : Screen.FromPoint(Cursor.Position).WorkingArea;
            }
        }

        /// <summary>在实际 DPI 可用后测量局部布局；仅 UI 线程调用，不遍历缩放子页面。</summary>
        protected virtual void OnDisplayEnvironmentChanged() { }

        /// <summary>取得无尺寸记忆时的默认外框，派生宿主可按工作区高度调整。</summary>
        protected virtual Size GetDefaultWindowSize(Rectangle area)
        {
            return new Size(ScaleLogical(this, _logicalDefaultSize.Width), ScaleLogical(this, _logicalDefaultSize.Height));
        }

        /// <summary>合并系统通知，在隐藏缓存和释放阶段不发布无效布局。</summary>
        protected void QueueDisplayLayout()
        {
            if (!_displayInitialized || !Visible || IsDisplayPreparation || !IsHandleCreated || IsDisposed || Disposing || _displayUpdatePending || _updatingDisplay) return;
            _displayUpdatePending = true;
            BeginInvoke(new Action(() =>
            {
                _displayUpdatePending = false;
                if (!IsDisposed && !Disposing && Visible && !IsDisplayPreparation) UpdateDisplayEnvironment(false);
            }));
        }

        /// <summary>先降低有效最小值再约束普通外框，最大化和最小化保留系统还原语义。</summary>
        private void UpdateDisplayEnvironment(bool first)
        {
            if (_updatingDisplay || IsDisposed || Disposing) return;
            _updatingDisplay = true;
            try
            {
                Rectangle area = DisplayWorkingArea;
                Size minimum = new Size(ScaleLogical(this, _logicalMinimumSize.Width), ScaleLogical(this, _logicalMinimumSize.Height));
                if (!_restoredSize.IsEmpty)
                    minimum = new Size(Math.Min(minimum.Width, _restoredSize.Width), Math.Min(minimum.Height, _restoredSize.Height));
                minimum = new Size(Math.Min(minimum.Width, Math.Max(1, area.Width - 16)), Math.Min(minimum.Height, Math.Max(1, area.Height - 16)));
                if (MinimumSize != minimum) MinimumSize = minimum;
                if (first && _hasWindowDesign && _restoredSize.IsEmpty && WindowState == FormWindowState.Normal)
                    Size = GetDefaultWindowSize(area);
                OnDisplayEnvironmentChanged();
                if (_openingWorkingArea.HasValue) ClampOpeningBounds();
                else if (!IsDisplayPreparation) ClampToWorkingArea(area, null);
                _displayInitialized = true;
            }
            finally { _updatingDisplay = false; }
        }

        /// <summary>先降低有效最小值，再定位普通外框；已显示的最大化或最小化窗交给系统。</summary>
        private void ClampToWorkingArea(Rectangle area, Rectangle? alignment)
        {
            const int margin = 8;
            Size minimum = new Size(Math.Min(MinimumSize.Width, Math.Max(1, area.Width - margin * 2)),
                Math.Min(MinimumSize.Height, Math.Max(1, area.Height - margin * 2)));
            if (MinimumSize != minimum) MinimumSize = minimum;
            if (WindowState != FormWindowState.Normal) return;
            Rectangle bounds = FitWindowBounds(Bounds, area, alignment, margin);
            if (Bounds != bounds) Bounds = bounds;
        }

        /// <summary>计算工作区内的普通外框，支持主屏左侧或上方的负坐标。</summary>
        internal static Rectangle FitWindowBounds(Rectangle bounds, Rectangle area, Rectangle? alignment, int margin = 8)
        {
            int width = Math.Min(bounds.Width, Math.Max(0, area.Width - margin * 2));
            int height = Math.Min(bounds.Height, Math.Max(0, area.Height - margin * 2));
            if (width <= 0 || height <= 0) return bounds;
            int left = alignment.HasValue ? alignment.Value.Left + (alignment.Value.Width - width) / 2 : bounds.Left;
            int top = alignment.HasValue ? alignment.Value.Top + (alignment.Value.Height - height) / 2 : bounds.Top;
            return new Rectangle(Math.Max(area.Left + margin, Math.Min(left, area.Right - margin - width)),
                Math.Max(area.Top + margin, Math.Min(top, area.Bottom - margin - height)), width, height);
        }

        /// <summary>宿主实际发送显示通知时重新测量，不改变进程或线程 DPI awareness。</summary>
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x02E0 || m.Msg == 0x007E || m.Msg == 0x001A) QueueDisplayLayout();
        }

        /// <summary>跨屏移动后合并边界与测量更新。</summary>
        protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); QueueDisplayLayout(); }

        /// <summary>还原及尺寸变化后收敛布局，程序内部更新不递归排队。</summary>
        protected override void OnResize(EventArgs e) { base.OnResize(e); QueueDisplayLayout(); }

        /// <summary>最终字体变化只触发内容测量，不手工缩放控件树。</summary>
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); QueueDisplayLayout(); }

        /// <summary>缓存窗体重新显示后重新核对工作区。</summary>
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); QueueDisplayLayout(); }

        /// <summary>按标题、初始尺寸、最小尺寸和居中方式摆好窗体骨架。</summary>
        /// <param name="title">窗口标题。</param>
        /// <param name="width">首次显示的宽度。</param>
        /// <param name="height">首次显示的高度。</param>
        /// <param name="minimumSize">用户可缩到的最小尺寸。</param>
        /// <param name="startPosition">居中方式。需要记住尺寸时改用带存储参数的重载。</param>
        /// <remarks>必须在创建句柄之前调用。只设置窗体属性，不创建控件。</remarks>
        protected void InitializeWindow(
            string title, int width, int height, Size minimumSize, FormStartPosition startPosition)
        {
            Text = title;
            Width = width;
            Height = height;
            MinimumSize = minimumSize;
            _logicalDefaultSize = new Size(width, height);
            _logicalMinimumSize = minimumSize;
            _hasWindowDesign = true;
            StartPosition = startPosition;
        }

        /// <summary>摆好会记住宽高的功能窗骨架，并在句柄创建前恢复上次尺寸。</summary>
        /// <param name="title">窗口标题。</param>
        /// <param name="width">没有历史尺寸时的宽度。</param>
        /// <param name="height">没有历史尺寸时的高度。</param>
        /// <param name="minimumSize">用户可缩到的最小尺寸。</param>
        /// <param name="store">会话设置存储。</param>
        /// <param name="sizeKey">该窗体在 <c>session.formBounds</c> 里的稳定键。</param>
        /// <remarks>
        /// 仅恢复宽高和最大化状态；开窗位置由本次动作决定。
        /// 必须在创建句柄之前、添加控件之前调用。
        /// </remarks>
        protected void InitializeWindow(
            string title, int width, int height, Size minimumSize, ISettingsStore store, string sizeKey)
        {
            InitializeWindow(title, width, height, minimumSize, FormStartPosition.Manual);
            if (FormSizeMemory.Attach(this, store, sizeKey, out _restoreMaximized))
                _restoredSize = Size;
        }

        /// <summary>建立统一内边距的单列根表格，并按顺序加入行样式。</summary>
        /// <param name="rows">各行的高。省略时只留一行铺满。</param>
        /// <returns>可直接加入窗体的根表格。调用方继续添加行样式和控件。</returns>
        /// <remarks>自动加一列铺满可用宽度，窗口缩小时内容跟着收窄。</remarks>
        protected internal static TableLayoutPanel CreateRootTable(params RowStyle[] rows)
        {
            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(12),
                ColumnCount = 1,
                RowCount = rows == null || rows.Length == 0 ? 1 : rows.Length
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            if (rows == null || rows.Length == 0)
            {
                root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
                return root;
            }

            foreach (RowStyle row in rows)
                root.RowStyles.Add(row);
            return root;
        }

        /// <summary>建立统一留白的底部按钮栏，按钮按传入顺序从右往左排列。</summary>
        /// <param name="buttons">按钮或夹在按钮之间的说明控件。第一个显示在最右端。</param>
        /// <returns>可直接放进根表格最后一行的按钮栏。</returns>
        /// <remarks>栏高随按钮自适应；上方留 8 像素，与内容分开。</remarks>
        protected internal static FlowLayoutPanel CreateActionBar(params Control[] buttons)
        {
            FlowLayoutPanel actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0),
                Padding = new Padding(0, 8, 0, 0)
            };
            if (buttons != null)
                actions.Controls.AddRange(buttons);
            return actions;
        }

        /// <summary>在窗体隐藏预热阶段预先建立顶层与核心子控件句柄，不改变首次显示状态或焦点。</summary>
        internal void WarmHandles()
        {
            if (IsDisposed || Disposing || Visible) return;
            CreateControlHierarchyHandles(this);
        }

        private static void CreateControlHierarchyHandles(Control control)
        {
            if (control == null || control.IsDisposed || control.Disposing) return;
            if (!control.IsHandleCreated)
            {
                IntPtr unused = control.Handle;
            }

            foreach (Control child in control.Controls)
                CreateControlHierarchyHandles(child);
        }

        /// <summary>结束首次显示的透明阶段，把窗口画出来。</summary>
        /// <param name="beforeRevealedNotices">
        /// 在窗口完成首帧重画之后、<see cref="OnFirstShowRevealed"/> 弹出延后提示之前执行的清理回调，通常用于关闭打开横幅。
        /// </param>
        /// <remarks>
        /// 必须在界面线程调用。会立刻重画，先执行 <paramref name="beforeRevealedNotices"/>，再调用 <see cref="OnFirstShowRevealed"/>。
        /// 透明度留在 1，分层窗口样式会去掉，避免编辑器和浏览器花屏。
        /// </remarks>
        internal void RevealFirstShow(Action beforeRevealedNotices = null)
        {
            if (IsDisposed) return;
            if (Opacity < 1)
                Opacity = 1;
            Refresh();
            beforeRevealedNotices?.Invoke();
            OnFirstShowRevealed();
        }

        /// <summary>
        /// 首次显示前先创建句柄并完成布局，再调用 <see cref="PrepareFirstShow"/>。
        /// 推迟显示的窗体这次保持完全透明，调用方再调用 <see cref="RevealFirstShow"/>。
        /// </summary>
        /// <param name="value">为 true 时显示窗体。</param>
        /// <remarks>
        /// 推迟显示时要先进入可见状态，最大化后的客户区才会确定。透明期间完成分栏和填表，用户看不到半成品。
        /// </remarks>
        protected override void SetVisibleCore(bool value)
        {
            if (!value || Visible || !TopLevel || IsDisposed || Disposing)
            {
                base.SetVisibleCore(value);
                return;
            }

            try
            {
                SelectOpening();
                bool first = !_preparedFirstShow;
                _preparedFirstShow = true;
                // 普通外框已在目标屏，先取实际 DPI，再完成首帧的位置和尺寸。
                if (!IsHandleCreated) CreateHandle();
                UpdateDisplayEnvironment(first);
                if (first && DeferFirstShow)
                {
                    Opacity = 0;
                    OnFirstShowOpening();
                    ApplyOpeningWindowState();
                    base.SetVisibleCore(true);
                    PerformLayout();
                    PrepareFirstShow();
                    ClampOpeningBounds();
                    return;
                }

                if (first)
                {
                    PerformLayout();
                    PrepareFirstShow();
                    ClampOpeningBounds();
                }
                ApplyOpeningWindowState();
                base.SetVisibleCore(true);
            }
            finally { ClearOpening(); }
        }

        /// <summary>外框定位后再恢复最大化；透明准备不改变设置窗最终的普通还原外框。</summary>
        private void ApplyOpeningWindowState()
        {
            if (!_restoreMaximized || IsDisplayPreparation) return;
            _restoreMaximized = false;
            WindowState = FormWindowState.Maximized;
        }

        /// <summary>记下一段参数值在说明中的位置，并把它追加到文字末尾。</summary>
        /// <param name="text">正在拼的说明。</param>
        /// <param name="links">已记下的链接。每项是起点、长度和设置键。</param>
        /// <param name="value">要变成链接的参数值。空白时不追加。</param>
        /// <param name="key">该值对应的设置键。</param>
        protected static void AppendSettingValue(StringBuilder text, IList<Tuple<int, int, string>> links, string value, string key)
        {
            if (string.IsNullOrEmpty(value)) return;
            links.Add(Tuple.Create(text.Length, value.Length, key));
            text.Append(value);
        }

        /// <summary>写入说明文字，再只把记下的参数值设为链接。</summary>
        /// <param name="label">说明标签。</param>
        /// <param name="text">完整说明。</param>
        /// <param name="links">参数值的起点、长度和设置键。</param>
        /// <remarks>必须先赋值再登记链接。给 <see cref="LinkLabel.Text"/> 赋值会清掉已有链接，并默认把整句变成一个链接。</remarks>
        protected static void ApplySettingLinks(LinkLabel label, string text, IList<Tuple<int, int, string>> links)
        {
            label.Text = text;
            label.Links.Clear();
            foreach (Tuple<int, int, string> link in links)
            {
                if (link.Item2 <= 0) continue;
                label.Links.Add(link.Item1, link.Item2, link.Item3);
            }
        }

        private static Icon LoadApplicationIcon()
        {
            using (Stream stream = typeof(AppForm).Assembly.GetManifestResourceStream(AppPresentation.IconResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("找不到嵌入的窗体图标资源：" + AppPresentation.IconResourceName);

                using (Icon icon = new Icon(stream))
                {
                    return (Icon)icon.Clone();
                }
            }
        }
    }
}
