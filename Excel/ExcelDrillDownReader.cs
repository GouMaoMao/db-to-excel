using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DB2Sheet.Models;
using DB2Sheet.Services;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet.Excel
{
    /// <summary>描述结果工作表表头与数据区域的实际行号布局。</summary>
    public sealed class ExcelDrillDownHeaderLayout
    {
        /// <summary>字段编码标题行号（1 基）。</summary>
        public int HeaderRow { get; set; }

        /// <summary>字段注释行号（1 基）；未启用时为 0。</summary>
        public int CommentRow { get; set; }

        /// <summary>字段数据类型行号（1 基）；未启用时为 0。</summary>
        public int TypeRow { get; set; }

        /// <summary>数据区第一行行号（1 基）。</summary>
        public int DataFirstRow { get; set; }
    }

    /// <summary>在 Excel/WPS UI 线程上对 SQL 页执行轻量探针，并提取选中行的钻取明细上下文。</summary>
    /// <remarks>
    /// 本类只释放自身新取得的 COM 引用，不释放调用方传入的 <see cref="ExcelInterop.Workbook"/>、
    /// <see cref="ExcelInterop.Worksheet"/> 或 <see cref="ExcelInterop.Range"/>。
    /// 所有表头与数据读取尽量采用单次区域 <c>Value2</c> 数组，避免逐格 COM 往返。
    /// </remarks>
    public static class ExcelDrillDownReader
    {
        private const string LogSheetName = "SQL_LOG";

        /// <summary>根据 SQL 页参数计算结果表的字段名、注释、类型与数据起始行号。</summary>
        /// <param name="startRow">起始行号（1 基）。</param>
        /// <param name="startColumn">起始列号（1 基）。</param>
        /// <param name="includeComments">是否附带注释行。</param>
        /// <param name="includeDataTypes">是否附带类型行。</param>
        /// <returns>计算后的表头布局。</returns>
        public static ExcelDrillDownHeaderLayout ComputeHeaderLayout(
            int startRow,
            int startColumn,
            bool includeComments,
            bool includeDataTypes)
        {
            int anchorRow = startRow < 1 ? 1 : startRow;
            int nextRow = anchorRow + 1;
            int commentRow = 0;
            int typeRow = 0;
            if (includeComments)
            {
                commentRow = nextRow;
                nextRow++;
            }
            if (includeDataTypes)
            {
                typeRow = nextRow;
                nextRow++;
            }
            return new ExcelDrillDownHeaderLayout
            {
                HeaderRow = anchorRow,
                CommentRow = commentRow,
                TypeRow = typeRow,
                DataFirstRow = nextRow
            };
        }

        /// <summary>在 SQL 页首行数组中查找与目标工作表名（忽略大小写）匹配的列号。</summary>
        /// <param name="firstRowValues">按单行数组读取的 SQL 页首行值。</param>
        /// <param name="firstColumn">数组第一列对应的 Excel 实际列号（1 基）。</param>
        /// <param name="targetSheetName">当前活动工作表名。</param>
        /// <param name="matchedColumn">首个匹配列号（1 基）；未命中为 0。</param>
        /// <param name="hasDuplicate">是否存在多个同名任务列。</param>
        /// <returns>是否至少命中一列。</returns>
        public static bool FindMatchingHeaderColumn(
            object[,] firstRowValues,
            int firstColumn,
            string targetSheetName,
            out int matchedColumn,
            out bool hasDuplicate)
        {
            matchedColumn = 0;
            hasDuplicate = false;
            if (firstRowValues == null || string.IsNullOrWhiteSpace(targetSheetName))
                return false;

            int rowIndex = firstRowValues.GetLowerBound(0);
            int firstColIndex = firstRowValues.GetLowerBound(1);
            int lastColIndex = firstRowValues.GetUpperBound(1);
            string target = targetSheetName.Trim();

            for (int colIndex = firstColIndex; colIndex <= lastColIndex; colIndex++)
            {
                string raw = Convert.ToString(firstRowValues[rowIndex, colIndex]) ?? string.Empty;
                SqlSheetHeader parsed = SqlSheetHeader.Parse(raw);
                if (string.IsNullOrWhiteSpace(parsed.SheetName)) continue;
                if (!string.Equals(parsed.SheetName.Trim(), target, StringComparison.OrdinalIgnoreCase)) continue;

                int excelColumn = firstColumn + (colIndex - firstColIndex);
                if (matchedColumn == 0)
                {
                    matchedColumn = excelColumn;
                }
                else
                {
                    hasDuplicate = true;
                    break;
                }
            }

            return matchedColumn > 0;
        }

        /// <summary>判断任务列正文中是否存在至少一条非空 SQL 文本。</summary>
        /// <param name="columnValues">任务列二维数组（行×1列）。</param>
        /// <param name="startRowOffset">从下界算起开始检查的行偏移（首行表头通常传 1）。</param>
        /// <returns>存在非空正文时为 true。</returns>
        public static bool HasNonEmptyBody(object[,] columnValues, int startRowOffset)
        {
            if (columnValues == null) return false;
            int firstRow = columnValues.GetLowerBound(0) + Math.Max(0, startRowOffset);
            int lastRow = columnValues.GetUpperBound(0);
            int col = columnValues.GetLowerBound(1);
            for (int row = firstRow; row <= lastRow; row++)
            {
                string text = Convert.ToString(columnValues[row, col]) ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(text)) return true;
            }
            return false;
        }

        /// <summary>由表头行、注释行与类型行构建列定义列表，并裁剪尾部全空列。</summary>
        /// <param name="names">字段名数组。</param>
        /// <param name="comments">可选注释数组，可为空。</param>
        /// <param name="types">可选类型短名数组，可为空。</param>
        /// <returns>裁剪尾部空列后的列定义列表。</returns>
        public static List<DrillDownColumn> BuildColumnsFromHeaders(
            string[] names,
            string[] comments,
            string[] types)
        {
            List<DrillDownColumn> result = new List<DrillDownColumn>();
            if (names == null || names.Length == 0) return result;

            int lastNonEmpty = -1;
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(names[i]))
                    lastNonEmpty = i;
            }
            if (lastNonEmpty < 0) return result;

            for (int i = 0; i <= lastNonEmpty; i++)
            {
                string name = (names[i] ?? string.Empty).Trim();
                string comment = comments != null && i < comments.Length ? (comments[i] ?? string.Empty).Trim() : string.Empty;
                string type = types != null && i < types.Length ? (types[i] ?? string.Empty).Trim() : string.Empty;
                result.Add(new DrillDownColumn
                {
                    Name = name,
                    Comment = comment,
                    DataType = type
                });
            }
            return result;
        }

        /// <summary>轻量探针：判断当前活动工作表是否在 <c>SQL</c> 工作表中存在对应非空任务。</summary>
        /// <param name="workbook">当前活动工作簿，借用不释放。</param>
        /// <param name="activeSheet">当前活动工作表，借用不释放。</param>
        /// <returns>命中对应非空 SQL 任务时返回 true。</returns>
        public static bool HasMatchingSqlTask(ExcelInterop.Workbook workbook, ExcelInterop.Worksheet activeSheet)
        {
            if (workbook == null || activeSheet == null) return false;
            string sheetName = activeSheet.Name ?? string.Empty;
            if (IsReservedSheet(sheetName)) return false;

            ExcelInterop.Worksheet sqlSheet = FindWorksheet(workbook, SqlSheetTaskReader.SqlSheetName);
            if (sqlSheet == null) return false;
            ExcelInterop.Range usedRange = null;
            ExcelInterop.Range usedColumns = null;
            ExcelInterop.Range usedRows = null;
            try
            {
                usedRange = sqlSheet.UsedRange;
                if (usedRange == null) return false;
                usedColumns = usedRange.Columns;
                usedRows = usedRange.Rows;
                int firstCol = usedRange.Column;
                int lastCol = firstCol + usedColumns.Count - 1;
                int lastRow = usedRange.Row + usedRows.Count - 1;

                object[,] firstRow = ReadRangeMatrix(sqlSheet, 1, firstCol, 1, lastCol);
                int matchedCol;
                bool duplicate;
                if (!FindMatchingHeaderColumn(firstRow, firstCol, sheetName, out matchedCol, out duplicate))
                    return false;
                if (duplicate || lastRow < 2) return false;

                object[,] body = ReadRangeMatrix(sqlSheet, 2, matchedCol, lastRow, matchedCol);
                return HasNonEmptyBody(body, 0);
            }
            finally
            {
                ReleaseCom(usedRows);
                ReleaseCom(usedColumns);
                ReleaseCom(usedRange);
                ReleaseCom(sqlSheet);
            }
        }

        /// <summary>从当前活动工作表与 <c>SQL</c> 工作表提取钻取明细所需的完整上下文。</summary>
        /// <param name="workbook">当前活动工作簿，借用不释放。</param>
        /// <param name="activeSheet">当前活动工作表，借用不释放。</param>
        /// <param name="selection">当前用户选区，借用不释放。</param>
        /// <param name="context">成功时返回钻取上下文。</param>
        /// <param name="errorMessage">失败时返回可直接提示用户的说明。</param>
        /// <returns>提取成功时为 true。</returns>
        public static bool TryBuildContext(
            ExcelInterop.Workbook workbook,
            ExcelInterop.Worksheet activeSheet,
            ExcelInterop.Range selection,
            out DrillDownContext context,
            out string errorMessage)
        {
            context = null;
            errorMessage = null;

            if (workbook == null || activeSheet == null)
            {
                errorMessage = "当前没有活动的工作表。";
                return false;
            }
            string sheetName = activeSheet.Name ?? string.Empty;
            if (IsReservedSheet(sheetName))
            {
                errorMessage = "请在查询结果工作表上使用「钻取明细(生成查询SQL)」。";
                return false;
            }

            SqlSheetHeader header;
            string sourceSql;
            if (!TryReadSqlTask(workbook, sheetName, out header, out sourceSql, out errorMessage))
                return false;

            ExcelDrillDownHeaderLayout layout = ComputeHeaderLayout(
                header.StartRow,
                header.StartColumn,
                header.IncludeComments,
                header.IncludeDataTypes);

            ExcelInterop.Range usedRange = null;
            ExcelInterop.Range usedColumns = null;
            ExcelInterop.Range usedRows = null;
            ExcelInterop.Areas areas = null;
            try
            {
                usedRange = activeSheet.UsedRange;
                if (usedRange == null)
                {
                    errorMessage = "当前工作表没有可钻取的数据。";
                    return false;
                }
                usedColumns = usedRange.Columns;
                usedRows = usedRange.Rows;
                int usedLastCol = usedRange.Column + usedColumns.Count - 1;
                int usedLastRow = usedRange.Row + usedRows.Count - 1;
                if (usedLastCol < header.StartColumn)
                {
                    errorMessage = "未在起始位置找到有效表头。";
                    return false;
                }

                string[] headerNames = ReadRowStrings(activeSheet, layout.HeaderRow, header.StartColumn, usedLastCol);
                string[] headerComments = layout.CommentRow > 0
                    ? ReadRowStrings(activeSheet, layout.CommentRow, header.StartColumn, usedLastCol)
                    : null;
                string[] headerTypes = layout.TypeRow > 0
                    ? ReadRowStrings(activeSheet, layout.TypeRow, header.StartColumn, usedLastCol)
                    : null;

                List<DrillDownColumn> columns = BuildColumnsFromHeaders(headerNames, headerComments, headerTypes);
                if (columns.Count == 0)
                {
                    errorMessage = "未在起始位置找到有效的字段标题行。";
                    return false;
                }
                int lastHeaderCol = header.StartColumn + columns.Count - 1;

                if (selection == null)
                {
                    errorMessage = "请先在数据行中选中单元格。";
                    return false;
                }

                SortedSet<int> selectedRows = new SortedSet<int>();
                List<Tuple<int, int>> selectedCoords = new List<Tuple<int, int>>();
                HashSet<int> distinctCols = new HashSet<int>();
                bool sawAnyRowAboveData = false;
                int totalSelectedCells = 0;

                areas = selection.Areas;
                int areaCount = areas == null ? 0 : areas.Count;
                for (int a = 1; a <= areaCount; a++)
                {
                    ExcelInterop.Range area = null;
                    ExcelInterop.Range areaRows = null;
                    ExcelInterop.Range areaColumns = null;
                    try
                    {
                        area = areas[a] as ExcelInterop.Range;
                        if (area == null) continue;
                        areaRows = area.Rows;
                        areaColumns = area.Columns;
                        int r1 = Math.Max(1, area.Row);
                        int r2 = Math.Min(usedLastRow, r1 + areaRows.Count - 1);
                        int c1 = Math.Max(header.StartColumn, area.Column);
                        int c2 = Math.Min(lastHeaderCol, area.Column + areaColumns.Count - 1);

                        if (r1 < layout.DataFirstRow) sawAnyRowAboveData = true;
                        int dataR1 = Math.Max(r1, layout.DataFirstRow);
                        if (dataR1 > r2 || c1 > c2) continue;

                        for (int excelRow = dataR1; excelRow <= r2; excelRow++)
                        {
                            if (IsRowHidden(activeSheet, excelRow)) continue;
                            selectedRows.Add(excelRow);
                            for (int excelCol = c1; excelCol <= c2; excelCol++)
                            {
                                totalSelectedCells++;
                                distinctCols.Add(excelCol - header.StartColumn);
                                if (selectedRows.Count <= AiDrillDownService.MaxRows)
                                    selectedCoords.Add(Tuple.Create(excelRow, excelCol - header.StartColumn));
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(areaColumns);
                        ReleaseCom(areaRows);
                        ReleaseCom(area);
                    }
                }

                if (selectedRows.Count == 0)
                {
                    errorMessage = sawAnyRowAboveData
                        ? "请在数据行上右键使用「钻取明细(生成查询SQL)」（当前选中区域位于表头行或表头上方）。"
                        : "当前选区不包含可钻取的可见数据行。";
                    return false;
                }

                List<DrillDownRow> rows = new List<DrillDownRow>();
                Dictionary<int, int> rowMap = new Dictionary<int, int>();
                foreach (int excelRow in selectedRows)
                {
                    if (rows.Count >= AiDrillDownService.MaxRows) break;
                    string[] values = ReadRowStrings(activeSheet, excelRow, header.StartColumn, lastHeaderCol);
                    rowMap[excelRow] = rows.Count;
                    rows.Add(new DrillDownRow
                    {
                        RowLabel = excelRow.ToString(CultureInfo.InvariantCulture),
                        Values = values
                    });
                }

                List<DrillDownSelectedCell> selectedCells = new List<DrillDownSelectedCell>();
                HashSet<long> seenCells = new HashSet<long>();
                foreach (Tuple<int, int> coord in selectedCoords)
                {
                    int mappedRow;
                    if (!rowMap.TryGetValue(coord.Item1, out mappedRow)) continue;
                    int colOrder = coord.Item2;
                    if (colOrder < 0 || colOrder >= columns.Count) continue;
                    long key = ((long)mappedRow << 32) | (uint)colOrder;
                    if (!seenCells.Add(key)) continue;
                    selectedCells.Add(new DrillDownSelectedCell
                    {
                        RowIndex = mappedRow,
                        ColumnIndex = colOrder,
                        ColumnName = columns[colOrder].Name,
                        Value = rows[mappedRow].Values[colOrder]
                    });
                }

                DrillDownSelectedCell focused = null;
                ExcelInterop.Application app = null;
                ExcelInterop.Range activeCell = null;
                try
                {
                    app = workbook.Application;
                    activeCell = app == null ? null : app.ActiveCell;
                    if (activeCell != null)
                    {
                        int activeRow = activeCell.Row;
                        int activeColOrder = activeCell.Column - header.StartColumn;
                        int mappedRow;
                        if (rowMap.TryGetValue(activeRow, out mappedRow)
                            && activeColOrder >= 0
                            && activeColOrder < columns.Count)
                        {
                            focused = new DrillDownSelectedCell
                            {
                                RowIndex = mappedRow,
                                ColumnIndex = activeColOrder,
                                ColumnName = columns[activeColOrder].Name,
                                Value = rows[mappedRow].Values[activeColOrder]
                            };
                        }
                    }
                }
                catch (COMException)
                {
                    // 读取 ActiveCell 失败时仅缺少聚焦高亮，不影响整行钻取。
                }
                finally
                {
                    ReleaseCom(activeCell);
                    ReleaseCom(app);
                }

                context = new DrillDownContext
                {
                    SourceName = sheetName,
                    SourceSql = sourceSql,
                    ProviderId = string.Empty,
                    Columns = columns,
                    Rows = rows,
                    TotalSelectedRowCount = selectedRows.Count,
                    SelectionMode = AiDrillDownService.DetermineSelectionMode(
                        columns.Count,
                        totalSelectedCells,
                        distinctCols.Count),
                    SelectedCells = selectedCells,
                    FocusedCell = focused
                };
                return true;
            }
            finally
            {
                ReleaseCom(areas);
                ReleaseCom(usedRows);
                ReleaseCom(usedColumns);
                ReleaseCom(usedRange);
            }
        }

        private static bool TryReadSqlTask(
            ExcelInterop.Workbook workbook,
            string sheetName,
            out SqlSheetHeader header,
            out string sourceSql,
            out string errorMessage)
        {
            header = null;
            sourceSql = null;
            errorMessage = null;

            ExcelInterop.Worksheet sqlSheet = FindWorksheet(workbook, SqlSheetTaskReader.SqlSheetName);
            if (sqlSheet == null)
            {
                errorMessage = "当前工作簿中不存在名为“SQL”的工作表。";
                return false;
            }

            ExcelInterop.Range usedRange = null;
            ExcelInterop.Range usedColumns = null;
            ExcelInterop.Range usedRows = null;
            try
            {
                usedRange = sqlSheet.UsedRange;
                if (usedRange == null)
                {
                    errorMessage = "工作表“SQL”中没有找到对应查询。";
                    return false;
                }
                usedColumns = usedRange.Columns;
                usedRows = usedRange.Rows;
                int firstCol = usedRange.Column;
                int lastCol = firstCol + usedColumns.Count - 1;
                int lastRow = usedRange.Row + usedRows.Count - 1;

                object[,] firstRow = ReadRangeMatrix(sqlSheet, 1, firstCol, 1, lastCol);
                int matchedCol;
                bool duplicate;
                if (!FindMatchingHeaderColumn(firstRow, firstCol, sheetName, out matchedCol, out duplicate))
                {
                    errorMessage = string.Format("未在工作表“SQL”中找到名为“{0}”的任务列。", sheetName);
                    return false;
                }
                if (duplicate)
                {
                    errorMessage = string.Format("工作表“SQL”中存在多个名为“{0}”的重复任务列，请先处理重名后再钻取。", sheetName);
                    return false;
                }

                string rawHeader = Convert.ToString(firstRow[firstRow.GetLowerBound(0), firstRow.GetLowerBound(1) + (matchedCol - firstCol)]) ?? string.Empty;
                header = SqlSheetHeader.Parse(rawHeader);
                if (!string.IsNullOrWhiteSpace(header.Error))
                {
                    errorMessage = "SQL 页参数有误：" + header.Error;
                    return false;
                }
                if (lastRow < 2)
                {
                    errorMessage = string.Format("工作表“SQL”中“{0}”任务列的 SQL 为空。", sheetName);
                    return false;
                }

                object[,] body = ReadRangeMatrix(sqlSheet, 2, matchedCol, lastRow, matchedCol);
                StringBuilder sqlBuilder = new StringBuilder();
                int bodyFirstRow = body.GetLowerBound(0);
                int bodyLastRow = body.GetUpperBound(0);
                int bodyCol = body.GetLowerBound(1);
                for (int r = bodyFirstRow; r <= bodyLastRow; r++)
                {
                    string fragment = Convert.ToString(body[r, bodyCol]) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(fragment)) continue;
                    if (sqlBuilder.Length > 0) sqlBuilder.AppendLine();
                    sqlBuilder.Append(fragment);
                }

                sourceSql = sqlBuilder.ToString();
                if (string.IsNullOrWhiteSpace(sourceSql))
                {
                    errorMessage = string.Format("工作表“SQL”中“{0}”任务列的 SQL 为空。", sheetName);
                    return false;
                }
                return true;
            }
            finally
            {
                ReleaseCom(usedRows);
                ReleaseCom(usedColumns);
                ReleaseCom(usedRange);
                ReleaseCom(sqlSheet);
            }
        }

        private static bool IsReservedSheet(string sheetName)
        {
            return string.Equals(sheetName, SqlSheetTaskReader.SqlSheetName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(sheetName, LogSheetName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRowHidden(ExcelInterop.Worksheet sheet, int row)
        {
            ExcelInterop.Range rows = null;
            ExcelInterop.Range rowRange = null;
            try
            {
                rows = sheet.Rows;
                rowRange = rows[row] as ExcelInterop.Range;
                object hidden = rowRange == null ? null : rowRange.Hidden;
                return hidden is bool && (bool)hidden;
            }
            catch (COMException)
            {
                return false;
            }
            finally
            {
                ReleaseCom(rowRange);
                ReleaseCom(rows);
            }
        }

        private static string[] ReadRowStrings(ExcelInterop.Worksheet sheet, int row, int firstCol, int lastCol)
        {
            int count = Math.Max(0, lastCol - firstCol + 1);
            string[] values = new string[count];
            object[,] matrix = ReadRangeMatrix(sheet, row, firstCol, row, lastCol);
            if (matrix == null) return values;
            int r = matrix.GetLowerBound(0);
            int c0 = matrix.GetLowerBound(1);
            for (int i = 0; i < count; i++)
                values[i] = FormatValue2(matrix[r, c0 + i]);
            return values;
        }

        private static string FormatValue2(object value)
        {
            if (value == null || value is DBNull) return string.Empty;
            return Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty;
        }

        private static object[,] ReadRangeMatrix(
            ExcelInterop.Worksheet sheet,
            int r1,
            int c1,
            int r2,
            int c2)
        {
            if (r2 < r1 || c2 < c1) return null;
            ExcelInterop.Range cells = null;
            ExcelInterop.Range start = null;
            ExcelInterop.Range end = null;
            ExcelInterop.Range range = null;
            try
            {
                cells = sheet.Cells;
                start = cells[r1, c1] as ExcelInterop.Range;
                end = cells[r2, c2] as ExcelInterop.Range;
                range = sheet.Range[start, end];
                object value = range.Value2;
                if (value is object[,] matrix) return matrix;
                object[,] single = new object[1, 1];
                single[0, 0] = value;
                return single;
            }
            finally
            {
                ReleaseCom(range);
                ReleaseCom(end);
                ReleaseCom(start);
                ReleaseCom(cells);
            }
        }

        /// <summary>按名称查找工作表并移交一份引用给调用方；其余未命中项与集合在此归还。</summary>
        private static ExcelInterop.Worksheet FindWorksheet(ExcelInterop.Workbook workbook, string name)
        {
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

        /// <summary>仅归还本组件本次取得的一份 COM 引用，不强制分离调用方或宿主共享的 RCW。</summary>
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
                // 清理 COM 引用时忽略竞态异常，避免覆盖主流程结果。
            }
        }
    }
}
