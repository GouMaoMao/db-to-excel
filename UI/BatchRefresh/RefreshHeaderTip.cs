using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using DB2Sheet.Excel;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.BatchRefresh
{
    /// <summary>在刷新参数表头停留时展示文字和截图，仅在已知表头暂时停用原生提示，不更改选择或焦点。</summary>
    /// <remarks>必须在宿主 UI 线程创建和释放；拥有定时器、浮层和克隆图片，不拥有传入控件。</remarks>
    internal sealed class RefreshHeaderTip : IDisposable
    {
        private readonly DataGridView _grid;
        private readonly Form _owner;
        private readonly Func<string, string> _description;
        private readonly Action<Exception> _showError;
        private readonly Timer _timer;
        private readonly ImageHintPopup _popup;
        private readonly bool _nativeToolTips;
        private readonly Dictionary<string, Image> _images = new Dictionary<string, Image>(StringComparer.Ordinal);
        private DataGridViewColumn _hovered;
        private bool _attempted;
        private bool _disposed;

        /// <summary>订阅悬停与失效事件；图片延迟到首次实际展示时加载。</summary>
        /// <param name="grid">参数表格；已知表头原生文字提示由调用方清空，正文及未知表头保持原样。</param>
        /// <param name="owner">浮层所属窗体，失焦、移动、缩放或关闭时取消提示。</param>
        /// <param name="description">按已知参数标题返回现有文字说明，在 UI 线程调用。</param>
        /// <param name="showError">接收资源或展示失败的完整异常，在 UI 线程调用。</param>
        /// <exception cref="ArgumentNullException">任一参数为空。</exception>
        public RefreshHeaderTip(DataGridView grid, Form owner, Func<string, string> description, Action<Exception> showError)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _description = description ?? throw new ArgumentNullException(nameof(description));
            _showError = showError ?? throw new ArgumentNullException(nameof(showError));
            _nativeToolTips = grid.ShowCellToolTips;
            _popup = new ImageHintPopup();
            _timer = new Timer { Interval = 500 };
            _timer.Tick += OnTick;
            _grid.MouseMove += OnMouseMove;
            _grid.MouseLeave += OnInvalidated;
            _grid.MouseDown += OnMouseDown;
            _grid.Scroll += OnScroll;
            _grid.ColumnWidthChanged += OnColumnWidthChanged;
            _grid.ColumnDisplayIndexChanged += OnColumnWidthChanged;
            _grid.Layout += OnLayout;
            _grid.FontChanged += OnInvalidated;
            _grid.VisibleChanged += OnInvalidated;
            _grid.HandleDestroyed += OnInvalidated;
            _grid.CellBeginEdit += OnCellBeginEdit;
            _grid.Disposed += OnDisposed;
            _owner.Move += OnInvalidated;
            _owner.Resize += OnInvalidated;
            _owner.Deactivate += OnInvalidated;
            _owner.VisibleChanged += OnInvalidated;
            _owner.FormClosed += OnFormClosed;
            _owner.Disposed += OnDisposed;
        }

        /// <summary>仅对四个已知标题返回固定嵌入资源名，不查找工作目录。</summary>
        private static string ResourceName(string title)
        {
            switch (title)
            {
                case SqlSheetHeader.IncludeCommentsKey: return "DB2Sheet.Resources.Snipaste_table_with_comments.png";
                case SqlSheetHeader.IncludeDataTypesKey: return "DB2Sheet.Resources.Snipaste_table_with_type.png";
                case SqlSheetHeader.StartCellKey: return "DB2Sheet.Resources.Snipaste_table_with_start.png";
                case SqlSheetHeader.ClearExtraColumnsKey: return "DB2Sheet.Resources.Snipaste_table_clear_columns.png";
                default: return null;
            }
        }

        /// <summary>用实时屏幕坐标命中可见表头，防止滚动或延迟回调使用旧列索引。</summary>
        private DataGridViewColumn HitHeader()
        {
            if (_disposed || _grid.IsDisposed || !_grid.IsHandleCreated || !_grid.Visible ||
                _owner.IsDisposed || !_owner.Visible || !_owner.ContainsFocus || Control.MouseButtons != MouseButtons.None)
                return null;
            Point point = _grid.PointToClient(Cursor.Position);
            if (!_grid.ClientRectangle.Contains(point)) return null;
            DataGridView.HitTestInfo hit = _grid.HitTest(point.X, point.Y);
            if (hit.Type != DataGridViewHitTestType.ColumnHeader || hit.ColumnIndex < 0) return null;
            DataGridViewColumn column = _grid.Columns[hit.ColumnIndex];
            return ResourceName(column.HeaderText) == null ? null : column;
        }

        /// <summary>同一表头内移动保留原倒计时；切换列才重新等待。</summary>
        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_disposed) return;
            DataGridViewColumn column = HitHeader();
            // 空 ToolTipText 仍可能触发表头截断文字的自动提示，只在已知表头命中期间停用原生分派。
            if (ReferenceEquals(column, _hovered))
            {
                _grid.ShowCellToolTips = column == null && _nativeToolTips;
                return;
            }
            Hide();
            _grid.ShowCellToolTips = column == null && _nativeToolTips;
            _hovered = column;
            if (column != null) _timer.Start();
        }

        /// <summary>延迟到期重新命中；展示后继续检查位置，覆盖鼠标离开窗口但没有移动通知的情况。</summary>
        private void OnTick(object sender, EventArgs e)
        {
            if (_disposed) return;
            if (_hovered == null || !ReferenceEquals(HitHeader(), _hovered))
            {
                Hide();
                return;
            }
            if (_attempted) return;
            _attempted = true;
            try
            {
                string title = _hovered.HeaderText;
                Image image;
                if (!_images.TryGetValue(title, out image))
                {
                    string resource = ResourceName(title);
                    using (Stream stream = typeof(RefreshHeaderTip).Assembly.GetManifestResourceStream(resource))
                    {
                        if (stream == null) throw new InvalidOperationException("找不到表头提示嵌入资源：" + resource);
                        image = HintImageDecoder.DecodeBitmap(stream);
                    }
                    _images.Add(title, image);
                }
                string text = _description(title) ?? string.Empty;
                if (_disposed || !ReferenceEquals(HitHeader(), _hovered)) return;
                Rectangle header = _grid.RectangleToScreen(_grid.GetCellDisplayRectangle(_hovered.Index, -1, true));
                _popup.Prepare(title, text, image, _grid.Font, _grid.DeviceDpi, header);
                _popup.Show(_owner);
            }
            catch (Exception exception)
            {
                if (_disposed) return;
                // 保留本次命中状态，错误对话框关闭后同一标题不会反复弹错。
                _timer.Stop();
                _popup.Hide();
                _popup.ClearContent();
                _showError(exception);
            }
        }

        /// <summary>取消待显示操作并解除浮层对图片的引用；缓存保留至组件释放。</summary>
        private void Hide()
        {
            _timer.Stop();
            _hovered = null;
            _attempted = false;
            _popup.Hide();
            _popup.ClearContent();
            if (!_grid.IsDisposed) _grid.ShowCellToolTips = _nativeToolTips;
        }

        /// <summary>布局或宿主状态变化使当前提示失效，等待下次鼠标移动重新命中。</summary>
        private void OnInvalidated(object sender, EventArgs e) { if (!_disposed) Hide(); }
        /// <summary>鼠标按下时关闭提示，不参与表格点击处理。</summary>
        private void OnMouseDown(object sender, MouseEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>滚动后取消旧命中。</summary>
        private void OnScroll(object sender, ScrollEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>列宽或顺序变化后取消旧命中。</summary>
        private void OnColumnWidthChanged(object sender, DataGridViewColumnEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>布局变化后取消旧命中。</summary>
        private void OnLayout(object sender, LayoutEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>开始编辑前关闭提示，不更改单元格编辑行为。</summary>
        private void OnCellBeginEdit(object sender, DataGridViewCellCancelEventArgs e) { OnInvalidated(sender, e); }
        /// <summary>宿主关闭后停止所有回调并释放资源。</summary>
        private void OnFormClosed(object sender, FormClosedEventArgs e) { Dispose(); }
        /// <summary>任一借用控件释放时同步终止组件。</summary>
        private void OnDisposed(object sender, EventArgs e) { Dispose(); }

        /// <summary>在 UI 线程幂等释放：停止计时、退订事件、释放浮层，最后释放自有图片。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            _grid.MouseMove -= OnMouseMove;
            _grid.MouseLeave -= OnInvalidated;
            _grid.MouseDown -= OnMouseDown;
            _grid.Scroll -= OnScroll;
            _grid.ColumnWidthChanged -= OnColumnWidthChanged;
            _grid.ColumnDisplayIndexChanged -= OnColumnWidthChanged;
            _grid.Layout -= OnLayout;
            _grid.FontChanged -= OnInvalidated;
            _grid.VisibleChanged -= OnInvalidated;
            _grid.HandleDestroyed -= OnInvalidated;
            _grid.CellBeginEdit -= OnCellBeginEdit;
            _grid.Disposed -= OnDisposed;
            _owner.Move -= OnInvalidated;
            _owner.Resize -= OnInvalidated;
            _owner.Deactivate -= OnInvalidated;
            _owner.VisibleChanged -= OnInvalidated;
            _owner.FormClosed -= OnFormClosed;
            _owner.Disposed -= OnDisposed;
            _timer.Dispose();
            if (!_grid.IsDisposed) _grid.ShowCellToolTips = _nativeToolTips;
            _popup.ClearContent();
            _popup.Dispose();
            foreach (Image image in _images.Values) image.Dispose();
            _images.Clear();
            _hovered = null;
        }
    }
}
