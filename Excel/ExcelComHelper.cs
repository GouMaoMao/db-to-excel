using System;
using System.Runtime.InteropServices;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet.Excel
{
    /// <summary>Excel COM 共享辅助方法：安全归还本组件取得的引用、按名查找工作表与规整二维值数组。</summary>
    /// <remarks>仅使用 <see cref="Marshal.ReleaseComObject"/> 释放本组件取得的引用，不调用 FinalReleaseComObject 分离共享 RCW。</remarks>
    internal static class ExcelComHelper
    {
        /// <summary>按名称查找工作表（忽略大小写）并将引用移交调用方；未命中项与集合在此释放。</summary>
        /// <param name="workbook">目标工作簿。</param>
        /// <param name="name">工作表名称。</param>
        /// <param name="throwIfChart">为 true 时，若同名对象为图表工作表则抛出异常。</param>
        /// <returns>命中的工作表，未找到返回 null。</returns>
        public static ExcelInterop.Worksheet FindWorksheet(ExcelInterop.Workbook workbook, string name, bool throwIfChart = false)
        {
            if (workbook == null) return null;
            ExcelInterop.Sheets sheets = workbook.Worksheets;
            try
            {
                int count = sheets.Count;
                for (int index = 1; index <= count; index++)
                {
                    object item = sheets[index];
                    bool matched = false;
                    try
                    {
                        ExcelInterop.Worksheet sheet = item as ExcelInterop.Worksheet;
                        if (sheet != null && string.Equals(sheet.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = true;
                            return sheet;
                        }

                        if (throwIfChart && item is ExcelInterop.Chart chart
                            && string.Equals(chart.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(name + " 已被图表工作表占用。");
                        }
                    }
                    finally
                    {
                        if (!matched) ReleaseCom(item);
                    }
                }

                return null;
            }
            finally
            {
                ReleaseCom(sheets);
            }
        }

        /// <summary>将 Range.Value2 或 Range.Formula 返回值规整为二维数组（支持单单元格标量）。</summary>
        /// <param name="raw">Excel 返回的原始对象。</param>
        /// <param name="rows">预期行数。</param>
        /// <param name="columns">预期列数。</param>
        /// <returns>二维数组。</returns>
        public static object[,] ToGrid(object raw, int rows, int columns)
        {
            object[,] grid = raw as object[,];
            if (grid != null) return grid;
            object[,] single = new object[rows, columns];
            if (rows == 1 && columns == 1) single[0, 0] = raw;
            return single;
        }

        /// <summary>归还本组件取得的一份 COM 引用；忽略清理阶段的竞态异常。</summary>
        /// <param name="comObject">待释放对象，可为空或非 COM 对象。</param>
        public static void ReleaseCom(object comObject)
        {
            if (comObject == null) return;
            try
            {
                if (Marshal.IsComObject(comObject))
                    Marshal.ReleaseComObject(comObject);
            }
            catch (Exception)
            {
                // 清理 COM 引用时忽略竞态异常，避免覆盖主流程结果。
            }
        }

        /// <summary>释放引用并将变量置空。</summary>
        /// <typeparam name="T">COM 对象类型。</typeparam>
        /// <param name="value">待释放的引用变量。</param>
        public static void ReleaseCom<T>(ref T value) where T : class
        {
            ReleaseCom(value);
            value = null;
        }
    }
}
