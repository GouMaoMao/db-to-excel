using System;
using System.Collections.Generic;
using DB2Sheet.Contracts;
using DB2Sheet.Excel;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Forms;
using DB2Sheet.UI.Shared.Presentation;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet
{
    /// <summary>加载项的工作表右键菜单部分：挂载与释放、菜单项注册及各菜单项的业务操作。</summary>
    /// <remarks>新增右键功能只需修改本文件。全部成员在 Excel/WPS UI 线程调用。</remarks>
    public partial class ThisAddIn
    {
        private WorksheetContextMenuHost _contextMenuHost;

        /// <summary>订阅工作表右键事件。</summary>
        private void AttachContextMenu()
        {
            _contextMenuHost = new WorksheetContextMenuHost();
            _contextMenuHost.Attach(Application, CreateContextMenuItems(), ReportUiError);
        }

        /// <summary>退订事件并移除右键菜单临时控件。</summary>
        private void DisposeContextMenu()
        {
            _contextMenuHost?.Dispose();
            _contextMenuHost = null;
        }

        /// <summary>集中注册工作表右键菜单项；新增右键功能时在此列表追加一项即可。</summary>
        /// <returns>按菜单显示顺序排列的菜单项，Key 不可重复。</returns>
        /// <remarks>
        /// 此时服务可能尚未初始化，这里只登记回调，不访问服务或工作簿。
        /// 点击操作应通过 <see cref="ExecuteUiAction"/> 执行，以便按需初始化服务并统一报告异常。
        /// </remarks>
        private IReadOnlyList<WorksheetContextMenuItem> CreateContextMenuItems()
        {
            return new[]
            {
                // 新增示例：先在上一项末尾加逗号，再追加以下内容：
                // new WorksheetContextMenuItem(
                //     key: "Settings",
                //     caption: AppPresentation.SettingsButtonText,
                //     execute: OpenSettings)
                // 未指定 canExecute 时始终可点击；全新功能需另写对应的点击方法。
                new WorksheetContextMenuItem(
                    key: "DrillDown", // 技术标识，不随显示文字修改
                    caption: AppPresentation.DrillDownAction,
                    execute: DrillDownFromActiveSheet, // 点击时执行
                    canExecute: CanDrillDownActiveSheet, // 右键弹出时判断是否可点；省略则始终可用
                    superTip: AppPresentation.DrillDownExcelSuperTip,
                    iconFileName: "icon_drill.png") // Resources 目录下的嵌入图标
            };
        }

        /// <summary>轻量检测当前活动工作表是否在 SQL 工作表中存在对应非空任务，供右键菜单动态禁用/启用。</summary>
        /// <returns>存在可用任务时返回 true；异常时记诊断日志并返回 false，避免打断右键弹出。</returns>
        private bool CanDrillDownActiveSheet()
        {
            try
            {
                ExcelInterop.Workbook workbook = Application.ActiveWorkbook;
                if (workbook == null) return false;
                ExcelInterop.Worksheet sheet = workbook.ActiveSheet as ExcelInterop.Worksheet;
                if (sheet == null) return false;
                return ExcelDrillDownReader.HasMatchingSqlTask(workbook, sheet);
            }
            catch (Exception exception)
            {
                _logger?.Write(LogSeverity.Warning, "检测工作表钻取可用状态失败。", exception: exception);
                return false;
            }
        }

        /// <summary>从 Excel/WPS 活动工作表右键菜单发起「钻取明细(生成查询SQL)」。</summary>
        private void DrillDownFromActiveSheet()
        {
            ExecuteUiAction(() =>
            {
                ExcelInterop.Workbook workbook = RequireActiveWorkbook();
                ExcelInterop.Worksheet sheet = workbook.ActiveSheet as ExcelInterop.Worksheet;
                ExcelInterop.Range selection = Application.Selection as ExcelInterop.Range;
                DrillDownContext context;
                string errorMessage;
                if (!ExcelDrillDownReader.TryBuildContext(workbook, sheet, selection, out context, out errorMessage))
                {
                    MessageDialog.Warn(null, errorMessage ?? "无法读取当前工作表钻取数据。", AppPresentation.DrillDownAction);
                    return;
                }

                if (!EnsureConnectionProfile(AppPresentation.DrillDownAction)) return;
                OpenQueryEditor();
                if (_queryEditorForm == null || _queryEditorForm.IsDisposed) return;
                _queryEditorForm.StartDrillDown(context);
            });
        }
    }
}
