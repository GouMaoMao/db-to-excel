using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DB2Sheet.UI.Shared.Presentation;
using ExcelInterop = Microsoft.Office.Interop.Excel;
using OfficeCore = Microsoft.Office.Core;

namespace DB2Sheet.Excel
{
    /// <summary>协调 Excel（Ribbon XML 右键）与 WPS（CommandBars 临时菜单）的双轨工作表右键菜单。</summary>
    /// <remarks>
    /// 必须在 Excel/WPS UI 线程调用 <see cref="Attach"/> 与 <see cref="Dispose"/>。
    /// 在 WPS 宿主下，本类持有临时 <see cref="OfficeCore.CommandBarButton"/> 的强引用以防止 RCW 被 GC 回收后丢失点击事件，
    /// 并在卸载时按固定 Tag 移除所有临时控件。
    /// </remarks>
    public sealed class WorksheetContextMenuHost : IDisposable
    {
        private const string MenuTag = "DB2Sheet.ContextMenu";
        private static readonly string[] WpsContextBarNames = { "Cell", "Row" };

        private ExcelInterop.Application _application;
        private Func<bool> _canDrillDown;
        private Action _onDrillDown;
        private Action _onBeforeRightClickForRibbon;
        private Action<Exception> _reportError;
        private readonly List<OfficeCore.CommandBarButton> _wpsButtons = new List<OfficeCore.CommandBarButton>();
        private bool _attached;
        private bool _disposed;

        /// <summary>检测当前宿主进程是否为 WPS 表格（<c>et</c> 或名称包含 <c>wps</c>）。</summary>
        /// <returns>WPS 宿主返回 true；Microsoft Excel 返回 false。</returns>
        public static bool IsWpsHost()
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

        /// <summary>挂载工作表右键事件监听；WPS 宿主下同步维护临时右键子菜单。</summary>
        /// <param name="application">宿主 Excel/WPS Application 引用（借用，不释放）。</param>
        /// <param name="canDrillDown">判断当前活动工作表是否可钻取的轻量探针。</param>
        /// <param name="onDrillDown">用户点击「钻取明细(生成查询SQL)」时的回调。</param>
        /// <param name="onBeforeRightClickForRibbon">Excel 宿主下刷新 Ribbon 右键菜单启用态的回调。</param>
        /// <param name="reportError">UI 线程异常报告回调。</param>
        public void Attach(
            ExcelInterop.Application application,
            Func<bool> canDrillDown,
            Action onDrillDown,
            Action onBeforeRightClickForRibbon,
            Action<Exception> reportError)
        {
            if (_disposed || _attached || application == null) return;
            _application = application;
            _canDrillDown = canDrillDown;
            _onDrillDown = onDrillDown;
            _onBeforeRightClickForRibbon = onBeforeRightClickForRibbon;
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

        /// <summary>退订事件、移除 WPS 临时右键控件并释放自取的按钮 RCW。</summary>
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

            if (IsWpsHost())
                RemoveWpsMenus();
            ClearWpsButtonRefs();
            _application = null;
        }

        private void OnSheetBeforeRightClick(object sheet, ExcelInterop.Range target, ref bool cancel)
        {
            if (_disposed) return;
            try
            {
                if (IsWpsHost())
                    SyncWpsMenus(_canDrillDown != null && _canDrillDown());
                else
                    _onBeforeRightClickForRibbon?.Invoke();
            }
            catch (Exception exception)
            {
                _reportError?.Invoke(exception);
            }
        }

        private void SyncWpsMenus(bool enabled)
        {
            if (_application == null) return;
            OfficeCore.CommandBars bars = null;
            try
            {
                bars = _application.CommandBars;
                if (bars == null) return;

                foreach (string barName in WpsContextBarNames)
                    SyncSingleWpsBar(bars, barName, enabled);
            }
            catch (COMException)
            {
                // 部分精简宿主环境可能未暴露对应 CommandBars，忽略以免阻断用户右键弹出。
            }
            finally
            {
                ReleaseCom(bars);
            }
        }

        private void SyncSingleWpsBar(OfficeCore.CommandBars bars, string barName, bool enabled)
        {
            OfficeCore.CommandBar bar = null;
            OfficeCore.CommandBarControls barControls = null;
            OfficeCore.CommandBarPopup popup = null;
            OfficeCore.CommandBar popupBar = null;
            OfficeCore.CommandBarControls popupControls = null;
            OfficeCore.CommandBarButton button = null;
            try
            {
                bar = bars[barName];
                if (bar == null) return;

                popup = bar.FindControl(Tag: MenuTag) as OfficeCore.CommandBarPopup;
                if (popup == null)
                {
                    barControls = bar.Controls;
                    popup = barControls.Add(
                        OfficeCore.MsoControlType.msoControlPopup,
                        Temporary: true) as OfficeCore.CommandBarPopup;
                    if (popup == null) return;
                    popup.Caption = AppPresentation.DisplayName;
                    popup.Tag = MenuTag;
                    popup.BeginGroup = true;
                }

                popupBar = popup.CommandBar;
                button = popupBar.FindControl(Tag: MenuTag + ".DrillDown") as OfficeCore.CommandBarButton;
                if (button == null)
                {
                    popupControls = popup.Controls;
                    button = popupControls.Add(
                        OfficeCore.MsoControlType.msoControlButton,
                        Temporary: true) as OfficeCore.CommandBarButton;
                    if (button == null) return;
                    button.Caption = AppPresentation.DrillDownAction;
                    button.TooltipText = AppPresentation.DrillDownExcelSuperTip;
                    button.Style = OfficeCore.MsoButtonStyle.msoButtonIconAndCaption;
                    button.Tag = MenuTag + ".DrillDown";
                    button.Enabled = enabled;
                    button.Click += OnWpsDrillDownClick;
                    _wpsButtons.Add(button);
                    button = null; // 交由 _wpsButtons 强引用持有，直至 Dispose。
                    return;
                }

                button.Enabled = enabled;
            }
            catch (COMException)
            {
                // 单个右键菜单缺失或受保护时继续处理其余菜单，不打断用户右键操作。
            }
            finally
            {
                ReleaseCom(button);
                ReleaseCom(popupControls);
                ReleaseCom(popupBar);
                ReleaseCom(popup);
                ReleaseCom(barControls);
                ReleaseCom(bar);
            }
        }

        private void OnWpsDrillDownClick(OfficeCore.CommandBarButton control, ref bool cancelDefault)
        {
            if (_disposed) return;
            try
            {
                _onDrillDown?.Invoke();
            }
            catch (Exception exception)
            {
                _reportError?.Invoke(exception);
            }
        }

        private void RemoveWpsMenus()
        {
            if (_application == null) return;
            OfficeCore.CommandBars bars = null;
            try
            {
                bars = _application.CommandBars;
                if (bars == null) return;
                foreach (string barName in WpsContextBarNames)
                {
                    OfficeCore.CommandBar bar = null;
                    OfficeCore.CommandBarControl existing = null;
                    try
                    {
                        bar = bars[barName];
                        if (bar == null) continue;
                        while ((existing = bar.FindControl(Tag: MenuTag)) != null)
                        {
                            existing.Delete(false);
                            ReleaseCom(existing);
                            existing = null;
                        }
                    }
                    catch (COMException)
                    {
                        // 宿主退出期间忽略临时菜单删除失败。
                    }
                    finally
                    {
                        ReleaseCom(existing);
                        ReleaseCom(bar);
                    }
                }
            }
            catch (COMException)
            {
                // 宿主退出期间忽略 CommandBars 访问失败。
            }
            finally
            {
                ReleaseCom(bars);
            }
        }

        private void ClearWpsButtonRefs()
        {
            foreach (OfficeCore.CommandBarButton button in _wpsButtons)
            {
                try
                {
                    button.Click -= OnWpsDrillDownClick;
                }
                catch (Exception)
                {
                    // 清理时忽略退订异常。
                }
                ReleaseCom(button);
            }
            _wpsButtons.Clear();
        }

        /// <summary>仅归还本组件本次取得的一份 COM 引用，不强制分离宿主或按钮缓存共享的 RCW。</summary>
        private static void ReleaseCom(object comObject)
        {
            if (comObject == null) return;
            try
            {
                if (Marshal.IsComObject(comObject))
                    Marshal.ReleaseComObject(comObject);
            }
            catch (Exception)
            {
                // 清理 COM 引用时忽略竞态异常。
            }
        }
    }
}

