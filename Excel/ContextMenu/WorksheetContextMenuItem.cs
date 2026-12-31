using System;
using System.Text.RegularExpressions;

namespace DB2Sheet.Excel
{
    /// <summary>描述一个工作表右键菜单项，Excel 与 WPS 共用。</summary>
    /// <remarks>
    /// 新增右键功能时，只需在 <c>ThisAddIn.CreateContextMenuItems</c> 的列表中追加一个实例，菜单按列表顺序显示。
    /// 本类不可变且不持有 COM 引用；两个回调均由宿主在 UI 线程调用。
    /// </remarks>
    public sealed class WorksheetContextMenuItem
    {
        private readonly Func<bool> _canExecute;
        private readonly Action _execute;

        /// <summary>创建菜单项描述。</summary>
        /// <param name="key">唯一技术标识，用于拼接菜单控件 Tag；以字母开头，仅含字母和数字，发布后不随文案修改。</param>
        /// <param name="caption">菜单显示文字。</param>
        /// <param name="execute">点击后执行的操作。</param>
        /// <param name="canExecute">每次弹出右键菜单时判断是否可点击；须轻量且自行处理预期异常。为空表示始终可用。</param>
        /// <param name="superTip">详细悬浮提示，可为空。</param>
        /// <param name="iconFileName">Resources 目录下的嵌入图标文件名，可为空；宿主不支持时只显示文字。</param>
        /// <exception cref="ArgumentException">标识格式无效，或显示文字为空。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="execute"/> 为空。</exception>
        public WorksheetContextMenuItem(
            string key,
            string caption,
            Action execute,
            Func<bool> canExecute = null,
            string superTip = null,
            string iconFileName = null)
        {
            // Tag 以「.」分段拼接，限定字符可避免不同菜单项拼出相同 Tag。
            if (key == null || !Regex.IsMatch(key, @"\A[A-Za-z][A-Za-z0-9]*\z"))
                throw new ArgumentException("右键菜单标识须以字母开头，且只含字母和数字。", nameof(key));
            if (string.IsNullOrWhiteSpace(caption))
                throw new ArgumentException("右键菜单显示文字不能为空。", nameof(caption));

            Key = key;
            Caption = caption;
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
            SuperTip = superTip ?? string.Empty;
            IconFileName = iconFileName;
        }

        /// <summary>唯一技术标识，例如 <c>DrillDown</c>。</summary>
        public string Key { get; }

        /// <summary>菜单显示文字。</summary>
        public string Caption { get; }

        /// <summary>详细悬浮提示；未提供时为空字符串。</summary>
        public string SuperTip { get; }

        /// <summary>嵌入图标文件名；没有图标时为 null。</summary>
        public string IconFileName { get; }

        /// <summary>判断菜单项当前是否可点击。</summary>
        /// <returns>未提供判断回调时始终为 true。</returns>
        public bool CanExecute()
        {
            return _canExecute == null || _canExecute();
        }

        /// <summary>执行菜单操作；异常原样上抛，由调用的菜单宿主统一报告。</summary>
        public void Execute()
        {
            _execute();
        }
    }
}
