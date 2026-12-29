using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace DB2Sheet.UI.Shared.Forms
{
    /// <summary>提示的性质，决定窗体左上角的图标。</summary>
    internal enum MessageKind
    {
        /// <summary>操作成功，图标 <c>icon_success.png</c>。</summary>
        Success,

        /// <summary>一般信息，图标 <c>icon_info.png</c>。</summary>
        Info,

        /// <summary>需要用户确认或选择，图标 <c>icon_question.png</c>。</summary>
        Question,

        /// <summary>警告，图标 <c>icon_alert.png</c>。</summary>
        Warning,

        /// <summary>错误，图标 <c>icon_error.png</c>。</summary>
        Error
    }

    /// <summary>提示窗底部按钮的视觉角色；设为 <see cref="Auto"/> 时由默认按钮自动取得主色。</summary>
    internal enum MessageButtonRole
    {
        /// <summary>按是否为默认按钮自动选择主色或次要色。</summary>
        Auto,

        /// <summary>显式为主操作按钮，使用主色高亮。</summary>
        Primary,

        /// <summary>显式为次要操作按钮，使用中性灰底。</summary>
        Secondary
    }

    /// <summary>提示窗底部的一个按钮。</summary>
    internal sealed class MessageButton
    {
        /// <summary>创建按钮，视觉角色由是否为默认按钮自动决定。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="result">点击后窗体返回的结果。</param>
        public MessageButton(string text, DialogResult result)
            : this(text, result, MessageButtonRole.Auto)
        {
        }

        /// <summary>创建指定视觉角色的按钮。</summary>
        /// <param name="text">按钮文字。</param>
        /// <param name="result">点击后窗体返回的结果。</param>
        /// <param name="role">按钮的视觉层级角色。</param>
        public MessageButton(string text, DialogResult result, MessageButtonRole role)
        {
            Text = text;
            Result = result;
            Role = role;
        }

        /// <summary>按钮文字。</summary>
        public string Text { get; }

        /// <summary>点击后窗体返回的结果。</summary>
        public DialogResult Result { get; }

        /// <summary>按钮的视觉层级角色。</summary>
        public MessageButtonRole Role { get; }

        /// <summary>只有「确定」。</summary>
        public static MessageButton[] Ok()
        {
            return new[] { new MessageButton("确定", DialogResult.OK) };
        }

        /// <summary>「是」和「否」。</summary>
        public static MessageButton[] YesNo()
        {
            return new[] { new MessageButton("是", DialogResult.Yes), new MessageButton("否", DialogResult.No) };
        }

        /// <summary>「是」「否」和「取消」。</summary>
        public static MessageButton[] YesNoCancel()
        {
            return new[]
            {
                new MessageButton("是", DialogResult.Yes),
                new MessageButton("否", DialogResult.No),
                new MessageButton("取消", DialogResult.Cancel)
            };
        }
    }

    /// <summary>明细表格的一行。</summary>
    internal sealed class MessageTableRow
    {
        /// <summary>创建一行。</summary>
        /// <param name="foreColor">首列（状态列）的文字颜色；为 <see cref="Color.Empty"/> 时用默认色。</param>
        /// <param name="cells">各列文字，个数应与列数相同。</param>
        public MessageTableRow(Color foreColor, params string[] cells)
        {
            ForeColor = foreColor;
            Cells = cells ?? new string[0];
        }

        /// <summary>首列文字颜色，用来标出状态；其余列保持默认色。</summary>
        public Color ForeColor { get; }

        /// <summary>各列文字。</summary>
        public string[] Cells { get; }
    }

    /// <summary>明细表格的数据：列标题、列宽权重和各行。</summary>
    internal sealed class MessageTable
    {
        /// <summary>列标题。</summary>
        public string[] Columns { get; set; }

        /// <summary>各列宽度权重，与列一一对应；省略时各列等宽。</summary>
        public float[] Weights { get; set; }

        /// <summary>各行。</summary>
        public List<MessageTableRow> Rows { get; } = new List<MessageTableRow>();
    }

    /// <summary>描述一次提示：图标、标题、正文、明细（文本、表格、勾选列表三选一）和按钮。</summary>
    internal sealed class MessageOptions
    {
        /// <summary>提示性质，决定图标。</summary>
        public MessageKind Kind { get; set; } = MessageKind.Info;

        /// <summary>窗口标题。不含品牌前缀时自动加上；为空时按 <see cref="Kind"/> 取默认标题。</summary>
        public string Title { get; set; }

        /// <summary>正文，显示在图标右侧，随窗口宽度折行。</summary>
        public string Body { get; set; }

        /// <summary>明细文本，只读、可复制。与 <see cref="Table"/>、<see cref="CheckItems"/> 互斥。</summary>
        public string DetailText { get; set; }

        /// <summary>为 true 时明细文本用等宽字体且不折行，适合堆栈和日志。</summary>
        public bool DetailMonospace { get; set; }

        /// <summary>有 <see cref="DetailText"/> 时是否在底部自动追加「复制」按钮；默认开启。</summary>
        public bool ShowCopyButton { get; set; } = true;

        /// <summary>为 true 时窗体置顶并显示在任务栏，适用于宿主主窗正在退出或不可见的独立提示。</summary>
        public bool TopMost { get; set; }

        /// <summary>结构化明细，在提示窗中按字段显示为可自由选取的只读文本。</summary>
        public MessageTable Table { get; set; }

        /// <summary>勾选列表的候选项，按 <c>ToString()</c> 显示，默认全部勾上。</summary>
        public IList<object> CheckItems { get; set; }

        /// <summary>不为空时，用户点「确定」或「是」前必须至少勾选一项，否则弹出这句警告并留在窗内。</summary>
        public string RequireCheckMessage { get; set; }

        /// <summary>底部按钮，第一个显示在最左。为空时只有「确定」。</summary>
        public IList<MessageButton> Buttons { get; set; }

        /// <summary>默认按钮的序号，回车触发它。</summary>
        public int DefaultButton { get; set; }
    }
}
