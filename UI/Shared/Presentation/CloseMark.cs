using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>在文字末尾留出空位，并按宿主字体行高比例绘制可交互的抗锯齿矢量「×」。</summary>
    /// <remarks>
    /// 页签标题和输入区引用都用这一处测量、绘制和命中判断，避免各写一个关闭按钮。
    /// 仅在 UI 线程使用。页签外观仍由系统绘制；关闭标记在系统画完后补上，借用宿主字体且不负责释放。
    /// </remarks>
    internal static class CloseMark
    {
        /// <summary>画在空位上的关闭标记。</summary>
        public const string Mark = "×";

        /// <summary>按最终字体、原生页签矩形及标题/动作测量顶栏；仅在 UI 线程读取，不改变控件尺寸。</summary>
        /// <param name="tabs">查询或对话页签，空页时仍使用同一文字下限。</param>
        /// <param name="companions">同栏标题及动作，包含其首选高度和外距。</param>
        /// <returns>供标题宿主及外框共同使用的最终像素高度。</returns>
        public static int MeasureTabBarHeight(TabControl tabs, params Control[] companions)
        {
            int height = Math.Max(AppForm.ScaleLogical(tabs, 28),
                LineHeight(tabs.Font) + AppForm.ScaleLogical(tabs, 8));
            if (tabs.IsHandleCreated)
                for (int index = 0; index < tabs.TabCount; index++)
                    height = Math.Max(height, tabs.GetTabRect(index).Bottom + AppForm.ScaleLogical(tabs, 2));
            if (companions != null)
                foreach (Control control in companions)
                    if (control != null)
                        height = Math.Max(height, control.GetPreferredSize(Size.Empty).Height + control.Margin.Vertical);
            return height;
        }

        private const int MinMarkWidth = 26;
        private const int MinRightMargin = 2;
        private const int MinBadgeSize = 18;
        private const int WmPaint = 0x000F;

        /// <summary>创建会在系统画完页签后补上关闭标记的页签控件。</summary>
        /// <returns>尚未设置停靠和尺寸的页签控件。</returns>
        public static TabControl CreateTabs()
        {
            return new MarkedTabs();
        }

        /// <summary>在 UI 线程按原生页签矩形查找命中项，不改变当前选择。</summary>
        /// <param name="tabs">查询或对话的页签控件。</param>
        /// <param name="location">相对页签控件的客户区坐标。</param>
        /// <returns>首个命中的页签序号；未命中时为 -1。</returns>
        public static int TabIndexAt(TabControl tabs, Point location)
        {
            for (int index = 0; index < tabs.TabCount; index++)
            {
                if (tabs.GetTabRect(index).Contains(location)) return index;
            }

            return -1;
        }

        /// <summary>创建会在文字右侧画出关闭标记的平按钮。</summary>
        /// <returns>尚未设置文字的按钮。文字用 <see cref="Caption"/>。</returns>
        public static Button CreateChip()
        {
            return new MarkedButton();
        }

        /// <summary>把表意文字空格接到文字末尾，供系统按这段文字撑开宽度。</summary>
        /// <param name="text">标记前面的文字。为空时只返回空位。</param>
        /// <param name="hostFont">宿主绘制正文的字体。用来把空位撑到能放下标记，并留出一个字的空隙。</param>
        /// <returns>末尾留有空位的文字。标记本身由 <see cref="Draw"/> 画在空位右侧，不盖住标题。</returns>
        /// <remarks>普通空格和不换行空格会被页签丢掉，标题后面就没有位置。表意文字空格会占宽度。</remarks>
        public static string Caption(string text, Font hostFont)
        {
            return (text ?? string.Empty) + Spacer(hostFont);
        }

        /// <summary>在 UI 线程按宿主字体行高比例绘制居中矢量「×」，悬停时绘制柔和红底圆角背景。</summary>
        /// <param name="graphics">目标画面。为空时不画；调用前后自动保存并恢复画布状态与裁切区。</param>
        /// <param name="hostFont">宿主绘制正文的字体，用于按行高比例缩放标记尺寸，不由此方法释放。</param>
        /// <param name="host">原生页签或按钮的客户区矩形。</param>
        /// <param name="color">平时的标记颜色，跟宿主文字一致。悬停时改用关闭标记悬停色。</param>
        /// <param name="hover">鼠标停在标记上时为 true，绘制圆角底色并高亮叉号。</param>
        public static void Draw(Graphics graphics, Font hostFont, Rectangle host, Color color, bool hover)
        {
            if (graphics == null || host.Width <= 0 || host.Height <= 0) return;
            Rectangle slot = GlyphBounds(host, hostFont);
            if (slot.Width <= 0 || slot.Height <= 0) return;
            Rectangle badge = BadgeBounds(slot, hostFont);
            if (badge.Width <= 0 || badge.Height <= 0) return;

            int line = LineHeight(hostFont);
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(slot, CombineMode.Intersect);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

                if (hover)
                {
                    RectangleF pill = new RectangleF(badge.Left + 0.5f, badge.Top + 0.5f, badge.Width - 1f, badge.Height - 1f);
                    float radius = Math.Max(3f, badge.Width * 0.2f);
                    float diameter = radius * 2f;
                    using (SolidBrush backBrush = new SolidBrush(AppPresentation.CloseMarkHoverBackColor))
                    {
                        if (pill.Width >= 1f && pill.Height >= 1f && pill.Width > diameter && pill.Height > diameter)
                        {
                            using (GraphicsPath path = RoundedShape.Create(pill, radius))
                            {
                                graphics.FillPath(backBrush, path);
                            }
                        }
                        else
                        {
                            graphics.FillRectangle(backBrush, badge);
                        }
                    }
                }

                Color strokeColor = hover
                    ? AppPresentation.CloseMarkHoverForeColor
                    : (SystemInformation.HighContrast ? color : Color.FromArgb(204, color));
                float stroke = hover ? Math.Max(1.6f, line / 9.5f) : Math.Max(1.5f, line / 10f);
                float cross = Math.Min(Math.Max(8f, line * 0.625f), Math.Max(1f, badge.Width - Math.Max(4f, stroke * 3f)));
                float half = cross / 2f;
                float cx = badge.Left + badge.Width / 2f;
                float cy = badge.Top + badge.Height / 2f;
                using (Pen pen = new Pen(strokeColor, stroke))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    graphics.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
                    graphics.DrawLine(pen, cx + half, cy - half, cx - half, cy + half);
                }
            }
            finally
            {
                graphics.Restore(state);
            }
        }

        /// <summary>在命中区域内居中计算正方形视觉按钮区域，随字体行高同步缩放并受宿主边界约束。</summary>
        private static Rectangle BadgeBounds(Rectangle slot, Font hostFont)
        {
            if (slot.Width <= 0 || slot.Height <= 0) return Rectangle.Empty;
            int line = LineHeight(hostFont);
            int target = Math.Max(MinBadgeSize, (int)Math.Round(line * 1.375));
            int maxSide = Math.Min(slot.Width, slot.Height);
            if (maxSide >= 8) maxSide -= 2;
            int side = Math.Max(1, Math.Min(target, maxSide));
            int x = slot.Left + (slot.Width - side) / 2;
            int y = slot.Top + (slot.Height - side) / 2;
            return new Rectangle(x, y, side, side);
        }

        /// <summary>计算宿主右侧的标记区域；宽度与右侧外距均按字体行高比例计算并保持最低点击宽度，窄宿主内裁切。</summary>
        /// <param name="host">文字所在的客户区矩形。</param>
        /// <param name="hostFont">宿主字体，用于保证标记随字体和 DPI 同步放大。</param>
        /// <returns>标记的点击区域。</returns>
        public static Rectangle GlyphBounds(Rectangle host, Font hostFont)
        {
            if (host.Width <= 0 || host.Height <= 0) return Rectangle.Empty;
            int width = MarkWidth(hostFont);
            int rightMargin = RightMarginFor(hostFont);
            int left = host.Right - rightMargin - width;
            if (left < host.Left) left = host.Left;
            int fit = Math.Max(1, host.Right - left);
            return new Rectangle(left, host.Top, Math.Min(width, fit), host.Height);
        }

        /// <summary>判断点击是否落在标记上。</summary>
        /// <param name="host">文字所在的客户区矩形。</param>
        /// <param name="location">相对宿主的点击位置。</param>
        /// <param name="hostFont">与绘制标记相同的宿主字体。</param>
        /// <returns>落在标记上时为 true。</returns>
        public static bool Hit(Rectangle host, Point location, Font hostFont)
        {
            return GlyphBounds(host, hostFont).Contains(location);
        }

        /// <summary>按宿主字体行高比例预留命中宽度，保留最低点击宽度。</summary>
        private static int MarkWidth(Font font)
        {
            int line = LineHeight(font);
            return Math.Max(MinMarkWidth, (int)Math.Round(line * 1.75));
        }

        /// <summary>按宿主字体行高比例计算右侧安全外距，避免紧贴边框或误命中页签最右缘。</summary>
        private static int RightMarginFor(Font font)
        {
            int line = LineHeight(font);
            return Math.Max(MinRightMargin, (int)Math.Round(line * 0.2));
        }

        /// <summary>用表意文字空格撑出标记和大约一个字的空隙。页签计算宽度时会保留它。</summary>
        private static string Spacer(Font hostFont)
        {
            Font font = hostFont ?? Control.DefaultFont;
            int unit = Measure("\u3000", font);
            if (unit < 1) unit = 4;
            int needed = unit + MarkWidth(font) + RightMarginFor(font);
            int count = Math.Max(2, (needed + unit - 1) / unit);
            return new string('\u3000', count);
        }

        private static int Measure(string text, Font font)
        {
            return MeasureSize(text, font).Width;
        }

        /// <summary>量出宿主文字行高，供命中区、矢量标记和页签高度计算使用。</summary>
        private static int LineHeight(Font font)
        {
            return MeasureSize("国", font).Height;
        }

        private static Size MeasureSize(string text, Font font)
        {
            return TextRenderer.MeasureText(
                text ?? string.Empty,
                font ?? Control.DefaultFont,
                new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        /// <summary>在系统画完的页签上补标记，跳过滚出客户区范围的页签；绘制失败不弹窗。</summary>
        private static void PaintTabs(TabControl tabs)
        {
            if (tabs == null || tabs.IsDisposed || !tabs.IsHandleCreated) return;
            try
            {
                using (Graphics graphics = Graphics.FromHwnd(tabs.Handle))
                {
                    MarkedTabs marked = tabs as MarkedTabs;
                    int hover = marked == null ? -1 : marked.HoverTab;
                    Rectangle clip = tabs.ClientRectangle;
                    for (int index = 0; index < tabs.TabCount; index++)
                    {
                        Rectangle tabRect = tabs.GetTabRect(index);
                        if (tabRect.Right <= clip.Left || tabRect.Left >= clip.Right) continue;
                        Draw(graphics, tabs.Font, tabRect, tabs.ForeColor, index == hover);
                    }
                }
            }
            catch (Exception)
            {
                // 句柄正在销毁时取画面可能失败。这不是用户操作，不能在绘制里弹错误窗。
            }
        }

        /// <summary>系统页签。画完后只补关闭标记，不改页签底和边。</summary>
        private sealed class MarkedTabs : TabControl
        {
            private bool _painting;
            private int _hoverTab = -1;

            /// <summary>最终字体改变后让原生页签同时容纳正文和关闭标记，不缩放原生文字。</summary>
            protected override void OnFontChanged(EventArgs e)
            {
                base.OnFontChanged(e);
                MeasureItems();
            }

            /// <summary>句柄确定实际 DPI 后重新设置原生页签的最低文字高度。</summary>
            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                MeasureItems();
            }

            /// <summary>父窗口收到 DPI 变化后更新页签的逻辑留白，不给字体重复乘缩放。</summary>
            protected override void OnDpiChangedAfterParent(EventArgs e)
            {
                base.OnDpiChangedAfterParent(e);
                MeasureItems();
            }

            /// <summary>只改变原生页签高度，宽度仍交给系统按标题测量。</summary>
            private void MeasureItems()
            {
                int height = Math.Max(AppForm.ScaleLogical(this, 26), LineHeight(Font) + AppForm.ScaleLogical(this, 8));
                if (ItemSize.Height != height) ItemSize = new Size(ItemSize.Width, height);
            }

            /// <summary>鼠标正停在其关闭标记上的页签。没有时为 -1。</summary>
            public int HoverTab
            {
                get { return _hoverTab; }
            }

            /// <summary>指针进入或离开某个关闭标记时重画。</summary>
            /// <param name="e">当前指针位置。</param>
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                UpdateHover(FindHoverTab(e.Location));
            }

            /// <summary>指针离开页签条时收起悬停。</summary>
            /// <param name="e">离开事件。</param>
            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                UpdateHover(-1);
            }

            /// <summary>页签移除后按当前鼠标位置重算悬停，避免残留过期高亮或手形指针。</summary>
            /// <param name="e">移除事件。</param>
            protected override void OnControlRemoved(ControlEventArgs e)
            {
                base.OnControlRemoved(e);
                if (IsDisposed || !IsHandleCreated)
                {
                    if (_hoverTab >= 0)
                    {
                        _hoverTab = -1;
                        Cursor = Cursors.Default;
                    }
                    return;
                }

                Point local = PointToClient(Cursor.Position);
                UpdateHover(ClientRectangle.Contains(local) ? FindHoverTab(local) : -1);
            }

            private int FindHoverTab(Point location)
            {
                for (int index = 0; index < TabCount; index++)
                {
                    if (Hit(GetTabRect(index), location, Font)) return index;
                }

                return -1;
            }

            private void UpdateHover(int hover)
            {
                if (hover == _hoverTab) return;
                _hoverTab = hover;
                Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg != WmPaint || _painting) return;
                _painting = true;
                try
                {
                    PaintTabs(this);
                }
                finally
                {
                    _painting = false;
                }
            }
        }

        /// <summary>引用芯片。文字由系统画出，标记画在右侧空位上。</summary>
        private sealed class MarkedButton : Button
        {
            private bool _hover;

            /// <summary>指针进入或离开关闭标记时重画。</summary>
            /// <param name="e">当前指针位置。</param>
            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                bool hover = Hit(ClientRectangle, e.Location, Font);
                if (hover == _hover) return;
                _hover = hover;
                Cursor = hover ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }

            /// <summary>指针离开芯片时收起悬停。</summary>
            /// <param name="e">离开事件。</param>
            protected override void OnMouseLeave(EventArgs e)
            {
                base.OnMouseLeave(e);
                if (!_hover) return;
                _hover = false;
                Cursor = Cursors.Default;
                Invalidate();
            }

            /// <summary>系统画完文字后，把标记画在右侧空位上。</summary>
            /// <param name="e">按钮的绘制参数。</param>
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                Draw(e.Graphics, Font, ClientRectangle, ForeColor, _hover);
            }
        }
    }

}
