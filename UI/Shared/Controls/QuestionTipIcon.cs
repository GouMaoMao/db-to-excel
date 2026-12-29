using System;
using System.Drawing;
using System.Windows.Forms;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Shared.Controls
{
    /// <summary>展示问号图标并提供悬浮说明的轻量提示控件，可在任意窗体复用。</summary>
    /// <remarks>
    /// 仅在 UI 线程创建与访问。控件自行按当前 DPI 加载并刷新 <c>icon_question.png</c> 副本，释放时销毁自有图像。
    /// 可传入宿主共享的 <see cref="ToolTip"/> 以避免重复创建提示句柄；未传入时由控件自建并在释放时销毁。
    /// </remarks>
    internal sealed class QuestionTipIcon : PictureBox
    {
        private readonly ToolTip _ownedToolTip;
        private Image _iconImage;
        private int _iconSize;

        /// <summary>创建带悬浮说明的问号图标，默认靠左对齐并保留左侧间距。</summary>
        /// <param name="tipText">悬浮时展示的完整说明文本。</param>
        /// <param name="sharedToolTip">可选的外部共享提示组件；传入后不由本控件释放。</param>
        public QuestionTipIcon(string tipText, ToolTip sharedToolTip = null)
        {
            TipText = tipText ?? string.Empty;
            SizeMode = PictureBoxSizeMode.Zoom;
            Cursor = Cursors.Help;
            Anchor = AnchorStyles.Left;
            Margin = new Padding(AppForm.ScaleLogical(this, 6), 0, 0, 0);
            Tag = "SettingsQuestionIcon";

            ToolTip toolTip = sharedToolTip;
            if (toolTip == null)
            {
                _ownedToolTip = new ToolTip
                {
                    InitialDelay = 150,
                    ReshowDelay = 80,
                    AutoPopDelay = 15000,
                    ShowAlways = true
                };
                toolTip = _ownedToolTip;
            }
            toolTip.SetToolTip(this, TipText);
            RefreshIcon();
        }

        /// <summary>当前绑定的悬浮说明文本。</summary>
        public string TipText { get; }

        /// <summary>句柄建立后按宿主实际 DPI 同步图标像素尺寸。</summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RefreshIcon();
        }

        /// <summary>父容器 DPI 变更后重新加载清晰图标副本。</summary>
        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            RefreshIcon();
        }

        /// <summary>先解除图像引用再销毁自有图像与自有提示组件，不释放外部共享 ToolTip。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _ownedToolTip?.Dispose();
                Image = null;
            }
            base.Dispose(disposing);
            if (disposing && _iconImage != null)
            {
                _iconImage.Dispose();
                _iconImage = null;
            }
        }

        /// <summary>按当前 DPI 重建问号位图；先替换控件图像引用再释放旧图。</summary>
        private void RefreshIcon()
        {
            if (IsDisposed || Disposing) return;
            int size = Math.Max(12, AppForm.ScaleLogical(this, AppPresentation.SettingsQuestionIconSize));
            if (_iconImage != null && _iconSize == size) return;
            Image replacement = DatabaseTreeImageCatalog.LoadActionIcon("icon_question.png", size);
            Image previous = _iconImage;
            _iconImage = replacement;
            _iconSize = size;
            Image = replacement;
            Size = new Size(size, size);
            previous?.Dispose();
        }
    }
}
