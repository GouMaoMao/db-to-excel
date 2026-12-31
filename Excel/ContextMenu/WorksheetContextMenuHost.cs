using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using DB2Sheet.UI.Shared.Presentation;
using ExcelInterop = Microsoft.Office.Interop.Excel;
using OfficeCore = Microsoft.Office.Core;

namespace DB2Sheet.Excel
{
    /// <summary>用 CommandBars 临时控件为 Excel 与 WPS 维护同一套工作表右键菜单。</summary>
    /// <remarks>
    /// 本类只负责菜单的显示与事件转发，不包含具体业务；菜单内容由 <see cref="WorksheetContextMenuItem"/> 列表决定。
    /// 必须在 Excel/WPS UI 线程调用 <see cref="Attach"/> 与 <see cref="Dispose"/>。
    /// 菜单在每次右键弹出前按需补齐：Excel 的不同工作簿窗口、不同视图各有命令栏实例，加载时一次性创建无法覆盖。
    /// 本类持有按钮的强引用以防止 RCW 被 GC 回收后丢失点击事件，并在卸载时按固定 Tag 移除临时控件。
    /// </remarks>
    public sealed class WorksheetContextMenuHost : IDisposable
    {
        private const string MenuTag = "DB2Sheet.ContextMenu"; // 父菜单 Tag；子按钮 Tag 为「MenuTag.命令栏序号.菜单项 Key」

        // 命令栏内置名称（不随界面语言变化）：单元格、整行、表格（ListObject）区域
        private static readonly string[] ContextBarNames = { "Cell", "Row", "List Range Popup" };

        private ExcelInterop.Application _application; // 借用宿主引用，不负责释放
        private IReadOnlyList<WorksheetContextMenuItem> _items = new WorksheetContextMenuItem[0];
        private Action<Exception> _reportError;
        private readonly Dictionary<string, ButtonBinding> _buttons =
            new Dictionary<string, ButtonBinding>(StringComparer.Ordinal); // 按钮 Tag → 当前订阅，每个 Tag 只订阅一次
        private bool _staleMenusRemoved;
        private bool _attached;
        private bool _disposed;

        /// <summary>挂载工作表右键事件监听，菜单在右键弹出前创建。</summary>
        /// <param name="application">宿主 Excel/WPS Application 引用（借用，不释放）。</param>
        /// <param name="items">要显示的右键菜单项，按列表顺序排列。</param>
        /// <param name="reportError">UI 线程异常报告回调。</param>
        /// <exception cref="ArgumentNullException"><paramref name="items"/> 为空。</exception>
        /// <exception cref="ArgumentException">菜单项的 Key 重复。</exception>
        public void Attach(
            ExcelInterop.Application application,
            IReadOnlyList<WorksheetContextMenuItem> items,
            Action<Exception> reportError)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));
            if (items.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != items.Count)
                throw new ArgumentException("右键菜单项的标识不能重复。", nameof(items));
            if (_disposed || _attached || application == null) return;
            _application = application;
            _items = items;
            _reportError = reportError;

            try
            {
                _application.SheetBeforeRightClick += OnSheetBeforeRightClick;
                _attached = true;
            }
            catch (Exception exception)
            {
                _reportError?.Invoke(exception);
            }
        }

        /// <summary>退订事件、移除临时右键控件并释放自取的按钮 RCW。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_attached && _application != null)
            {
                try
                {
                    _application.SheetBeforeRightClick -= OnSheetBeforeRightClick;
                }
                catch (Exception)
                {
                    // 卸载期间退订事件忽略宿主关闭竞态异常。
                }
                _attached = false;
            }

            foreach (string tag in _buttons.Keys.ToArray())
                Unbind(tag);
            RemoveMenus();
            _application = null;
        }

        /// <summary>右键菜单弹出前同步菜单；不修改 <paramref name="cancel"/>，保留宿主原有菜单。</summary>
        private void OnSheetBeforeRightClick(object sheet, ExcelInterop.Range target, ref bool cancel)
        {
            if (_disposed) return;
            try
            {
                SyncMenus();
            }
            catch (Exception exception)
            {
                _reportError?.Invoke(exception);
            }
        }

        /// <summary>在全部目标右键菜单中补齐菜单项，并刷新各项启用态。</summary>
        private void SyncMenus()
        {
            if (_items.Count == 0) return;
            if (!_staleMenusRemoved)
            {
                RemoveMenus(); // 清掉上次异常退出或重新加载前遗留的控件
                _staleMenusRemoved = true;
            }

            bool[] enabledStates = _items.Select(item => item.CanExecute()).ToArray(); // 每次右键只判断一次，供各菜单共用
            ForEachContextBar(bar => SyncBar(bar, enabledStates));
        }

        /// <summary>遍历名称匹配的右键命令栏；单个命令栏访问失败时继续处理其余命令栏。</summary>
        /// <param name="action">处理借用的命令栏，不得释放或保存该引用。</param>
        /// <remarks>Excel 存在多个同名命令栏（如普通视图与分页预览的 Cell），按名称索引只能取到第一个。</remarks>
        private void ForEachContextBar(Action<OfficeCore.CommandBar> action)
        {
            if (_application == null) return;
            OfficeCore.CommandBars bars = null;
            try
            {
                bars = _application.CommandBars;
                if (bars == null) return;

                int count = bars.Count;
                for (int index = 1; index <= count; index++)
                {
                    OfficeCore.CommandBar bar = null;
                    try
                    {
                        bar = bars[index];
                        if (bar != null && ContextBarNames.Contains(bar.Name, StringComparer.OrdinalIgnoreCase))
                            action(bar);
                    }
                    catch (COMException)
                    {
                        // 右键菜单受保护或宿主正在退出时跳过该菜单，不打断用户操作。
                    }
                    finally
                    {
                        ReleaseCom(bar);
                    }
                }
            }
            catch (COMException)
            {
                // 精简宿主可能未暴露 CommandBars，忽略以免阻断用户右键弹出。
            }
            finally
            {
                ReleaseCom(bars);
            }
        }

        /// <summary>在一个右键菜单中查找或创建插件父菜单，再逐项同步子按钮。</summary>
        /// <param name="bar">借用的右键命令栏。</param>
        /// <param name="enabledStates">与 <see cref="_items"/> 下标对应的启用态。</param>
        private void SyncBar(OfficeCore.CommandBar bar, bool[] enabledStates)
        {
            OfficeCore.CommandBarControls barControls = null;
            OfficeCore.CommandBarPopup popup = null;
            OfficeCore.CommandBar popupBar = null;
            try
            {
                popup = bar.FindControl(Tag: MenuTag) as OfficeCore.CommandBarPopup;
                if (popup == null)
                {
                    bool isWps = IsWpsHost();
                    barControls = bar.Controls;
                    popup = barControls.Add(
                        OfficeCore.MsoControlType.msoControlPopup,
                        Before: isWps ? Type.Missing : (object)1, // Excel 置顶，WPS 追加到末尾
                        Temporary: true) as OfficeCore.CommandBarPopup; // 临时控件，宿主退出后不保留
                    if (popup == null) return;
                    popup.Caption = AppPresentation.DisplayName;
                    popup.Tag = MenuTag;
                    if (isWps) popup.BeginGroup = true; // 末尾位置需要分隔线与内置项区分
                }

                popupBar = popup.CommandBar;
                for (int index = 0; index < _items.Count; index++)
                {
                    // Tag 相同的自定义按钮会一起触发 Click，因此带上命令栏序号避免点一次执行多次。
                    string tag = MenuTag + "." + bar.Index + "." + _items[index].Key;
                    SyncButton(popup, popupBar, tag, _items[index], enabledStates[index]);
                }
            }
            finally
            {
                ReleaseCom(popupBar);
                ReleaseCom(popup);
                ReleaseCom(barControls);
            }
        }

        /// <summary>查找或创建一个子按钮，更新启用态，并把点击订阅绑定到当前按钮。</summary>
        /// <param name="popup">借用的插件父菜单，由调用方释放。</param>
        /// <param name="popupBar">借用的父菜单命令栏，由调用方释放。</param>
        /// <param name="tag">按钮的唯一 Tag。</param>
        /// <param name="item">按钮对应的菜单项。</param>
        /// <param name="enabled">按钮当前是否可点击。</param>
        /// <remarks>按钮的 COM 引用转交 <see cref="_buttons"/> 持有，直至下次重新绑定或 <see cref="Dispose"/>。</remarks>
        private void SyncButton(
            OfficeCore.CommandBarPopup popup,
            OfficeCore.CommandBar popupBar,
            string tag,
            WorksheetContextMenuItem item,
            bool enabled)
        {
            OfficeCore.CommandBarControls controls = null;
            OfficeCore.CommandBarButton button = null;
            try
            {
                button = popupBar.FindControl(Tag: tag) as OfficeCore.CommandBarButton;
                if (button == null)
                {
                    controls = popup.Controls;
                    button = controls.Add(
                        OfficeCore.MsoControlType.msoControlButton,
                        Temporary: true) as OfficeCore.CommandBarButton;
                    if (button == null) return;
                    button.Caption = item.Caption; // 菜单文字
                    button.TooltipText = item.SuperTip; // 悬浮提示
                    button.Style = OfficeCore.MsoButtonStyle.msoButtonIconAndCaption; // 图标 + 文字
                    button.Tag = tag;
                    ApplyIcon(button, item.IconFileName);
                }
                button.Enabled = enabled;

                // 每次都重新绑定到即将显示的按钮：原按钮可能随所属窗口关闭而失效。
                Unbind(tag);
                OfficeCore._CommandBarButtonEvents_ClickEventHandler handler =
                    (OfficeCore.CommandBarButton control, ref bool cancelDefault) => ExecuteItem(item);
                button.Click += handler;
                _buttons[tag] = new ButtonBinding(button, handler);
                button = null; // 所有权已转交 _buttons，避免 finally 提前释放
            }
            finally
            {
                ReleaseCom(button);
                ReleaseCom(controls);
            }
        }

        /// <summary>给按钮设置图标和透明遮罩；图标只是装饰，任何失败都不影响菜单使用。</summary>
        private static void ApplyIcon(OfficeCore.CommandBarButton button, string iconFileName)
        {
            if (string.IsNullOrEmpty(iconFileName)) return;
            try
            {
                using (Bitmap icon = (Bitmap)DatabaseTreeImageCatalog.LoadActionIcon(iconFileName, 16))
                using (Bitmap picture = OfficePicture.FlattenOnWhite(icon))
                using (Bitmap mask = OfficePicture.CreateMask(icon))
                {
                    button.Picture = OfficePicture.FromBitmap(picture);
                    button.Mask = OfficePicture.FromBitmap(mask);
                }
            }
            catch (Exception)
            {
                // 部分宿主不支持 Picture/Mask，保留纯文字按钮。
            }
        }

        /// <summary>执行被点击的菜单项，并把未处理异常交给加载项统一报告。</summary>
        private void ExecuteItem(WorksheetContextMenuItem item)
        {
            if (_disposed) return;
            try
            {
                item.Execute();
            }
            catch (Exception exception)
            {
                _reportError?.Invoke(exception);
            }
        }

        /// <summary>按固定 Tag 删除全部目标菜单中的插件父菜单，其子按钮随之移除。</summary>
        private void RemoveMenus()
        {
            ForEachContextBar(bar =>
            {
                OfficeCore.CommandBarControl existing = null;
                try
                {
                    while ((existing = bar.FindControl(Tag: MenuTag)) != null)
                    {
                        existing.Delete(false);
                        ReleaseCom(existing);
                        existing = null;
                    }
                }
                finally
                {
                    ReleaseCom(existing);
                }
            });
        }

        /// <summary>退订指定 Tag 的点击事件并归还按钮的 COM 引用；未订阅时无操作。</summary>
        private void Unbind(string tag)
        {
            ButtonBinding binding;
            if (!_buttons.TryGetValue(tag, out binding)) return;
            _buttons.Remove(tag);
            try
            {
                binding.Button.Click -= binding.Handler;
            }
            catch (Exception)
            {
                // 按钮可能已随窗口或宿主关闭而失效，忽略退订异常。
            }
            ReleaseCom(binding.Button);
        }

        /// <summary>检测当前宿主进程是否为 WPS 表格（<c>et</c> 或名称包含 <c>wps</c>），仅用于决定菜单位置。</summary>
        private static bool IsWpsHost()
        {
            try
            {
                string name = Process.GetCurrentProcess().ProcessName ?? string.Empty;
                return string.Equals(name, "et", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("wps", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>仅归还本组件本次取得的一份 COM 引用，不强制分离宿主或按钮缓存共享的 RCW。</summary>
        private static void ReleaseCom(object comObject)
        {
            ExcelComHelper.ReleaseCom(comObject);
        }

        /// <summary>成对保存按钮与点击委托，供退订和释放。</summary>
        private sealed class ButtonBinding
        {
            /// <summary>保存按钮及其已订阅的委托。</summary>
            public ButtonBinding(
                OfficeCore.CommandBarButton button,
                OfficeCore._CommandBarButtonEvents_ClickEventHandler handler)
            {
                Button = button;
                Handler = handler;
            }

            /// <summary>由菜单宿主持有并负责释放的按钮引用。</summary>
            public OfficeCore.CommandBarButton Button { get; }

            /// <summary>订阅时使用的同一个委托实例。</summary>
            public OfficeCore._CommandBarButtonEvents_ClickEventHandler Handler { get; }
        }
    }
}

