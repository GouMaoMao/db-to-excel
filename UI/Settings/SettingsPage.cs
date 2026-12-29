using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Controls;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Settings
{
    /// <summary>设置中心的内容组件，统一页面状态和布局，不拥有独立窗口生命周期。</summary>
    /// <remarks>只在宿主 UI 线程创建和访问；宿主拥有页面，关闭时负责释放页面及其子控件。</remarks>
    public abstract class SettingsPage : UserControl
    {
        private readonly Font _pageFont;

        /// <summary>创建铺满宿主内容区的页面，不读取或写入窗口尺寸。</summary>
        protected SettingsPage()
        {
            Dock = DockStyle.Fill;
            AutoScaleMode = AutoScaleMode.Font;
            _pageFont = AppPresentation.CreateUiFont();
            Font = _pageFont;
            BackColor = AppPresentation.WorkspaceBackColor;
            Margin = new Padding(0);
        }

        /// <summary>是否包含尚未成功持久化的输入；即时生效的管理操作不计入。</summary>
        public virtual bool HasChanges => false;

        /// <summary>是否有不可在切页或关闭时中断的操作。</summary>
        public virtual bool IsBusy => false;

        /// <summary>当前页明确的保存按钮；只读和管理页为空，不隐式测试或删除。</summary>
        public virtual Button DefaultButton => null;

        /// <summary>页面操作完成时触发，供设置宿主展示非阻塞顶部轻提示。</summary>
        internal event EventHandler<string> ActionNoticeRequested;

        /// <summary>向设置宿主上报简短单行操作完成提示。</summary>
        /// <param name="message">提示文案。</param>
        protected void NotifyAction(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            ActionNoticeRequested?.Invoke(this, message);
        }

        /// <summary>将目标字段或区域滚入视区；找不到时保持当前页面。</summary>
        public virtual void FocusSetting(string key) { }

        /// <summary>复用窗口的单列布局实现，避免页面各自复制骨架。</summary>
        protected static TableLayoutPanel CreateRootTable(params RowStyle[] rows)
        {
            TableLayoutPanel root = AppForm.CreateRootTable(rows);
            root.Padding = new Padding(0);
            root.Margin = new Padding(0);
            return root;
        }

        /// <summary>创建统一柔和圆角边框的模块卡片；标题行可选紧跟问号提示及右侧动作。</summary>
        /// <param name="title">模块标题；为空时仅显示内容，不渲染标题行。</param>
        /// <param name="content">由卡片拥有的内容，不再另包区域边框。</param>
        /// <param name="autoSize">长表单按内容增高；列表模块铺满剩余空间。</param>
        /// <param name="action">标题行最右侧动作；为空时省略。</param>
        /// <param name="titleHint">紧跟在标题右侧的提示控件；为空时省略。</param>
        protected static TableLayoutPanel CreateCard(
            string title,
            Control content,
            bool autoSize = false,
            Control action = null,
            Control titleHint = null)
        {
            TableLayoutPanel card = new SettingsCard
            {
                Dock = autoSize ? DockStyle.Top : DockStyle.Fill,
                AutoSize = autoSize, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, Margin = new Padding(0),
                Padding = new Padding(AppPresentation.SettingsCardPadding),
                BackColor = AppPresentation.WorkspaceBackColor
            };
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            if (!string.IsNullOrEmpty(title))
            {
                Font font = AppPresentation.CreateUiFont(AppPresentation.SettingsCardHeadingFontSize, FontStyle.Bold);
                Label label = new Label { Text = title, Font = font, AutoSize = true, Margin = Padding.Empty };
                label.Disposed += (sender, args) => font.Dispose();
                Control heading;
                if (action == null && titleHint == null)
                {
                    label.Dock = DockStyle.Fill;
                    label.Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardHeadingGap);
                    heading = label;
                }
                else
                {
                    TableLayoutPanel row = new TableLayoutPanel
                    {
                        AutoSize = true,
                        AutoSizeMode = AutoSizeMode.GrowAndShrink,
                        ColumnCount = titleHint != null ? 3 : 2,
                        RowCount = 1,
                        Dock = DockStyle.Fill,
                        Margin = new Padding(0, 0, 0, AppPresentation.SettingsCardHeadingGap)
                    };
                    row.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                    label.Anchor = AnchorStyles.Left;
                    row.Controls.Add(label, 0, 0);
                    int actionColumn = 1;
                    if (titleHint != null)
                    {
                        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                        row.Controls.Add(titleHint, 1, 0);
                        actionColumn = 2;
                    }
                    row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    if (action != null)
                    {
                        action.Margin = Padding.Empty;
                        action.Anchor = AnchorStyles.Right;
                        row.Controls.Add(action, actionColumn, 0);
                    }
                    heading = row;
                }
                card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                card.Controls.Add(heading, 0, card.RowCount++);
            }
            card.RowStyles.Add(new RowStyle(autoSize ? SizeType.AutoSize : SizeType.Percent, 100));
            content.Margin = new Padding(0);
            content.Dock = autoSize ? DockStyle.Top : DockStyle.Fill;
            card.Controls.Add(content, 0, card.RowCount++);
            return card;
        }

        /// <summary>创建扁平圆角主操作按钮，保留原生 Button 键盘、焦点及 AcceptButton 语义。</summary>
        protected static Button CreatePrimaryButton(string text)
        {
            return new ActionButton(text, true);
        }

        /// <summary>创建扁平圆角次要操作按钮，保留原生 Button 键盘与焦点语义。</summary>
        protected static Button CreateSecondaryButton(string text)
        {
            return new ActionButton(text, false);
        }

        /// <summary>创建明确从左至右排列的工具栏，按钮不依赖反向布局猜测顺序。</summary>
        protected static FlowLayoutPanel CreateToolbar(params Control[] controls)
        {
            FlowLayoutPanel toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true, Margin = new Padding(0), Padding = new Padding(0) };
            foreach (Control control in controls)
            {
                if (control is Button button)
                {
                    button.MinimumSize = new Size(AppPresentation.ActionButtonWidth, AppPresentation.ActionButtonHeight);
                    button.AutoSize = true;
                    if (!(button is ActionButton))
                        button.UseVisualStyleBackColor = true;
                }
                control.Margin = new Padding(0, 0, 8, 0);
                toolbar.Controls.Add(control);
            }
            return toolbar;
        }

        /// <summary>创建按设置令牌留白的固定页底操作栏，低频动作靠左，右侧按传入顺序排列，保存放最后。</summary>
        protected static TableLayoutPanel CreatePageActions(Control left, params Control[] right)
        {
            TableLayoutPanel actions = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                ColumnCount = 3, RowCount = 1, Margin = new Padding(0), Padding = new Padding(0, AppPresentation.SettingsPageActionsGap, 0, 0) };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            if (left != null) actions.Controls.Add(CreateToolbar(left), 0, 0);
            FlowLayoutPanel group = CreateToolbar(right);
            group.WrapContents = false;
            if (group.Controls.Count > 0) group.Controls[group.Controls.Count - 1].Margin = new Padding(0);
            actions.Controls.Add(group, 2, 0);
            return actions;
        }

        /// <summary>只绘制柔和圆角单线的同底色卡片容器，不改变原生输入与按钮绘制。</summary>
        private sealed class SettingsCard : TableLayoutPanel
        {
            /// <summary>开启尺寸变更重绘，避免缩放时残留旧边框像素。</summary>
            public SettingsCard()
            {
                SetStyle(ControlStyles.ResizeRedraw, true);
            }

            /// <summary>内容布局完成后绘制柔和圆角外框。</summary>
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Width <= 1 || Height <= 1) return;
                Rectangle border = new Rectangle(0, 0, Width - 1, Height - 1);
                if (SystemInformation.HighContrast)
                {
                    using (Pen pen = new Pen(AppPresentation.SoftBorderColor))
                        e.Graphics.DrawRectangle(pen, border);
                    return;
                }
                SmoothingMode previous = e.Graphics.SmoothingMode;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                try
                {
                    int radius = AppForm.ScaleLogical(this, 4);
                    using (GraphicsPath path = RoundedShape.Create(border, radius))
                    using (Pen pen = new Pen(AppPresentation.SoftBorderColor))
                        e.Graphics.DrawPath(pen, path);
                }
                finally
                {
                    e.Graphics.SmoothingMode = previous;
                }
            }
        }

        /// <summary>复用窗口的右对齐操作栏，控件所有权交给页面。</summary>
        protected static FlowLayoutPanel CreateActionBar(params Control[] buttons) => AppForm.CreateActionBar(buttons);

        /// <summary>在字段加入布局之前建立输入外框，原生编辑器仍负责输入、焦点和提示。</summary>
        /// <remarks>仅在 UI 线程创建，返回的宿主拥有编辑器；单行高度随最终继承字体计算，不在 Load 时拆树。</remarks>
        protected static Control CreateInput(TextBox text)
        {
            return new InputFrame(text);
        }

        /// <summary>随页面释放自有字体，不负责销毁宿主窗口。</summary>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _pageFont.Dispose();
            }
        }
    }
}
