using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using DB2Sheet.Services;
using OfficeCore = Microsoft.Office.Core;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI
{
    /// <summary>向 Excel 提供自定义 Ribbon XML，并把按钮回调转发给加载项入口。</summary>
    /// <remarks>
    /// 该类型需要对 COM 可见；Ribbon 控件 ID 是 Office 回调标识，不应随展示名称一起修改。
    /// 按钮图标在首次绘制时从嵌入资源生成，并缓存为 OLE 图片直到加载项卸载；透明像素可能显示为底色。
    /// </remarks>
    [ComVisible(true)]
    public sealed class DB2SheetRibbon : OfficeCore.IRibbonExtensibility, IDisposable
    {
        private readonly Dictionary<string, stdole.IPictureDisp> _pictures =
            new Dictionary<string, stdole.IPictureDisp>(StringComparer.Ordinal);

        private readonly Action _openQueryEditor;
        private readonly Action _openSheetRefresh;
        private readonly Action _openSettings;
        private readonly Action _openAbout;
        private readonly Action<Exception> _reportError;
        private OfficeCore.IRibbonUI _ribbon;
        private bool _subscribed; // 订阅远端版本变化
        private bool _disposed;

        /// <summary>创建 Ribbon 并注入各按钮对应的 UI 操作。</summary>
        /// <param name="openQueryEditor">打开 SQL 编辑窗体的操作。</param>
        /// <param name="openSheetRefresh">打开批量刷新窗体的操作。</param>
        /// <param name="openSettings">打开设置窗体的操作。</param>
        /// <param name="openAbout">定位设置中心关于页的操作。</param>
        /// <param name="reportError">在 UI 线程显示通知及首次刷新失败，不触发服务初始化。</param>
        public DB2SheetRibbon(
            Action openQueryEditor,
            Action openSheetRefresh,
            Action openSettings,
            Action openAbout,
            Action<Exception> reportError)
        {
            _openQueryEditor = openQueryEditor ?? throw new ArgumentNullException(nameof(openQueryEditor));
            _openSheetRefresh = openSheetRefresh ?? throw new ArgumentNullException(nameof(openSheetRefresh));
            _openSettings = openSettings ?? throw new ArgumentNullException(nameof(openSettings));
            _openAbout = openAbout ?? throw new ArgumentNullException(nameof(openAbout));
            _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        }

        /// <summary>返回 Excel 请求的自定义 Ribbon XML。</summary>
        /// <param name="ribbonId">Office 提供的 Ribbon 标识；当前实现无需区分。</param>
        /// <returns>包含查询、刷新、设置按钮的 XML。工作表右键菜单不经 Ribbon，由 <c>WorksheetContextMenuHost</c> 维护。</returns>
        /// <remarks>Office 宿主通过 <c>IRibbonExtensibility</c> 接口调用此方法；它不是由本类中的 C# 代码直接调用。</remarks>
        public string GetCustomUI(string ribbonId)
        {
            return string.Format(@"<?xml version=""1.0"" encoding=""UTF-8""?>
<customUI xmlns=""http://schemas.microsoft.com/office/2009/07/customui"" onLoad=""OnLoad"">
  <ribbon>
    <tabs>
      <tab id=""DB2SheetTab"" label=""{0}"">
        <group id=""DB2SheetQueryGroup"" label=""查询"">
          <button id=""DB2SheetQueryButton"" label=""{5}"" size=""large"" getImage=""GetImage"" onAction=""OpenQueryEditor"" screentip=""打开 {5}与结果预览"" />
          <button id=""DB2SheetRefreshButton"" label=""批量刷新"" size=""large"" getImage=""GetImage"" onAction=""OpenSheetRefresh"" screentip=""从 SQL Sheet 刷新目标工作表"" />
        </group>
        <group id=""DB2SheetManageGroup"" label=""{3}"">
          <button id=""DB2SheetSettingsButton"" label=""{3}"" size=""normal"" getImage=""GetImage"" onAction=""OpenSettings"" screentip=""{4}"" />
          <button id=""DB2SheetVersionLabel"" size=""normal"" getLabel=""GetAboutLabel"" getImage=""GetImage"" onAction=""ShowVersion"" screentip=""{1}"" supertip=""{2}"" />
        </group>
      </tab>
    </tabs>
  </ribbon>
</customUI>",
                SecurityElement.Escape(AppPresentation.DisplayName),
                SecurityElement.Escape(AppPresentation.AboutScreenTipTitle),
                SecurityElement.Escape(AppPresentation.AboutScreenTipBody),
                SecurityElement.Escape(AppPresentation.SettingsButtonText),
                SecurityElement.Escape(AppPresentation.SettingsButtonTip),
                SecurityElement.Escape(AppPresentation.SqlEditorTitle));
        }

        /// <summary>接收 Office 创建的 Ribbon UI 对象，并开始检查是否有新版本。</summary>
        /// <param name="ribbonUi">Office Ribbon UI。有新版本时用它只刷新版本按钮。</param>
        /// <remarks>由 Ribbon XML 的 <c>onLoad="OnLoad"</c> 声明触发，Office 在界面线程回调；不是由本类中的 C# 代码直接调用。检查在后台进行，不挡住功能区。</remarks>
        public void OnLoad(OfficeCore.IRibbonUI ribbonUi)
        {
            if (_disposed) return;
            _ribbon = ribbonUi;
            if (!_subscribed)
            {
                ReleaseUpdateMonitor.Changed += OnReleaseChanged;
                _subscribed = true;
            }
            try
            {
                ReleaseUpdateMonitor.Start(null);
                if (ReleaseUpdateMonitor.HasNewer) OnReleaseChanged();
            }
            catch (Exception exception)
            {
                _reportError(exception);
            }
        }

        /// <summary>在宿主 UI 线程幂等退订版本通知并清除借用的 COM 引用，不强制释放共享 RCW。</summary>
        [ComVisible(false)]
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_subscribed) ReleaseUpdateMonitor.Changed -= OnReleaseChanged;
            _subscribed = false;
            _ribbon = null;
        }

        /// <summary>处理“SQL 编辑”按钮回调。</summary>
        /// <param name="control">触发回调的 Ribbon 控件。</param>
        /// <remarks>由 Ribbon XML 的 <c>onAction="OpenQueryEditor"</c> 声明触发，Office 在按钮点击时回调；不是由本类中的 C# 代码直接调用。</remarks>
        public void OpenQueryEditor(OfficeCore.IRibbonControl control)
        {
            _openQueryEditor();
        }

        /// <summary>处理“批量刷新”按钮回调。</summary>
        /// <param name="control">触发回调的 Ribbon 控件。</param>
        /// <remarks>由 Ribbon XML 的 <c>onAction="OpenSheetRefresh"</c> 声明触发，Office 在按钮点击时回调；不是由本类中的 C# 代码直接调用。</remarks>
        public void OpenSheetRefresh(OfficeCore.IRibbonControl control)
        {
            _openSheetRefresh();
        }

        /// <summary>处理统一设置中心按钮回调。</summary>
        /// <param name="control">触发回调的 Ribbon 控件。</param>
        /// <remarks>由 Ribbon XML 的 <c>onAction="OpenSettings"</c> 声明触发，Office 在按钮点击时回调；不是由本类中的 C# 代码直接调用。</remarks>
        public void OpenSettings(OfficeCore.IRibbonControl control)
        {
            _openSettings();
        }

        /// <summary>按控件 ID 返回嵌入图标。由 Office 在绘制 Ribbon 时于 UI 线程调用。</summary>
        /// <param name="control">正在绘制的功能区按钮。未知 ID 不显示图标。</param>
        /// <returns>缓存的 OLE 图片。同一文件和尺寸只解码一次，由本对象持有到加载项卸载。</returns>
        /// <exception cref="InvalidOperationException">约定的嵌入图片缺失、无法读取，或无法交给 Office。</exception>
        /// <remarks>由 Ribbon XML 的 <c>getImage="GetImage"</c> 声明触发；不是由本类中的 C# 代码直接调用。</remarks>
        public stdole.IPictureDisp GetImage(OfficeCore.IRibbonControl control)
        {
            string fileName;
            int size = 16;
            switch (control == null ? null : control.Id)
            {
                case "DB2SheetQueryButton":
                    fileName = "icon_code.png";
                    size = 32;
                    break;
                case "DB2SheetRefreshButton":
                    fileName = "icon_piliangzhixing.png";
                    size = 32;
                    break;
                case "DB2SheetSettingsButton":
                    fileName = "icon_setting.png";
                    break;
                case "DB2SheetVersionLabel":
                    fileName = "icon_info.png";
                    break;
                default:
                    return null;
            }

            string cacheKey = fileName + "|" + size.ToString(CultureInfo.InvariantCulture);
            stdole.IPictureDisp picture;
            if (_pictures.TryGetValue(cacheKey, out picture))
                return picture;

            using (Bitmap image = (Bitmap)DatabaseTreeImageCatalog.LoadActionIcon(fileName, size))
                picture = OfficePicture.FromBitmap(image);

            _pictures.Add(cacheKey, picture);
            return picture;
        }

        /// <summary>无论版本检查状态如何，都定位设置中心关于页。</summary>
        /// <param name="control">版本按钮。</param>
        /// <remarks>由 Ribbon XML 的 <c>onAction="ShowVersion"</c> 声明触发，Office 在版本按钮点击时回调；不是由本类中的 C# 代码直接调用。</remarks>
        public void ShowVersion(OfficeCore.IRibbonControl control)
        {
            _openAbout();
        }

        /// <summary>返回设置组的版本标签。由 Office 在绘制 Ribbon 时调用。</summary>
        /// <param name="control">Office 提供的版本标签控件。</param>
        /// <returns>形如“版本 2.1.2”或“版本 2.1.2（有新版）”。</returns>
        /// <remarks>由 Ribbon XML 的 <c>getLabel="GetAboutLabel"</c> 声明触发；不是由本类中的 C# 代码直接调用。</remarks>
        public string GetAboutLabel(OfficeCore.IRibbonControl control)
        {
            return AppPresentation.AboutVersionLabel(ReleaseUpdateMonitor.HasNewer);
        }

        /// <summary>在 UI 线程重画版本按钮；卸载后不访问 COM，活跃期错误交给应用边界显示。</summary>
        private void OnReleaseChanged()
        {
            OfficeCore.IRibbonUI ribbon = _ribbon;
            if (_disposed || ribbon == null)
                return;

            try
            {
                ribbon.InvalidateControl("DB2SheetVersionLabel");
            }
            catch (Exception exception)
            {
                _reportError(exception);
            }
        }
    }
}
