using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DB2Sheet.Contracts;
using DB2Sheet.Models;
using Xl = Microsoft.Office.Interop.Excel;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.Excel
{
    /// <summary>在当前工作簿追加刷新日志；所有 COM 操作同步回创建时的 Excel UI 线程。</summary>
    /// <remarks>不拥有工作簿，只释放自己取得的工作表和表格引用。日志随用户保存工作簿落盘，不自动保存。</remarks>
    internal sealed class BatchRefreshAudit : IDisposable
    {
        internal const string SheetName = "SQL_LOG";
        private const string TableName = "DB2SheetRefreshLog";
        private static readonly string[] Headers =
        {
            "目标Sheet", "刷新开始时间", "耗时（秒）", "状态", "查询行数", "写入行数（程序计数）",
            "结果说明", "执行阶段", "起始单元格", "标题行数", "SQL快照", "快照记录ID",
            "SQL快照已截断", "SQL原始长度", "SQL SHA-256", "记录ID", "批次ID"
        };
        private readonly SynchronizationContext _context;
        private readonly Xl.Workbook _workbook;
        private readonly string _batchId;
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private readonly Dictionary<string, PreviousSql> _previous =
            new Dictionary<string, PreviousSql>(StringComparer.OrdinalIgnoreCase);
        private Xl.Worksheet _sheet;
        private Xl.ListObject _table;
        private int _lastRow;

        /// <summary>检查日志结构并初始化追加位置。必须在 Excel UI 线程创建；失败时释放已获取的 COM 引用。</summary>
        internal BatchRefreshAudit(Xl.Workbook workbook, string batchId, int taskCount)
        {
            _context = SynchronizationContext.Current ??
                throw new InvalidOperationException("日志必须从 Excel UI 线程创建。");
            _workbook = workbook;
            _batchId = batchId;
            try
            {
                _sheet = FindSheet(workbook, SheetName);
                bool created = _sheet == null;
                if (workbook.ProtectStructure)
                    throw new InvalidOperationException("工作簿结构受保护，无法维护 SQL_LOG。");
                if (created)
                {
                    Xl.Sheets sheets = null;
                    object active = null;
                    try
                    {
                        active = workbook.ActiveSheet;
                        sheets = workbook.Worksheets;
                        Xl.Worksheet last = (Xl.Worksheet)sheets[sheets.Count];
                        try { _sheet = (Xl.Worksheet)sheets.Add(After: last); }
                        finally { Release(last); }
                        _sheet.Name = SheetName;
                        if (active is Xl.Worksheet previous) previous.Activate();
                        else if (active is Xl.Chart chart) chart.Activate();
                    }
                    finally
                    {
                        Release(active);
                        Release(sheets);
                    }
                }
                if (_sheet.ProtectContents)
                    throw new InvalidOperationException("SQL_LOG 受保护，无法记录刷新日志。");
                if (created) CreateTable();
                else ValidateTable();
                _lastRow = LastContentRow(_sheet);
                if ((long)_lastRow + taskCount > 1048576)
                    throw new InvalidOperationException("SQL_LOG 剩余行数不足，批量刷新已停止。");
                LoadPrevious();
                Hide(workbook);
            }
            catch (Exception exception)
            {
                Release(_table);
                Release(_sheet);
                throw new BatchRefreshAuditException("无法准备刷新日志 SQL_LOG。", exception);
            }
        }

        /// <summary>在查询开始前先记录 SQL 和开始时间。写入失败会阻止该查询发出。</summary>
        internal void Begin(RefreshTaskDefinition task, CancellationToken cancellationToken)
        {
            OnUi(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string hash = SqlHash(task.QueryText);
                string id = Guid.NewGuid().ToString("N");
                bool same = _previous.TryGetValue(task.TargetSheetName, out PreviousSql previous) &&
                    previous.Hash == hash && previous.Length == task.QueryText.Length;
                Entry entry = new Entry(++_lastRow);
                object[,] values = new object[1, Headers.Length];
                values[0, 0] = task.TargetSheetName;
                values[0, 1] = entry.Started.ToOADate();
                values[0, 7] = "查询中";
                values[0, 8] = task.StartCell;
                values[0, 9] = 1 + (task.IncludeComments ? 1 : 0) + (task.IncludeDataTypes ? 1 : 0);
                values[0, 10] = same ? "与上次相同" : SqlSnapshot(task.QueryText);
                values[0, 11] = same ? previous.SnapshotId : id;
                values[0, 12] = task.QueryText.Length > 32767 ? "是" : "否";
                values[0, 13] = task.QueryText.Length;
                values[0, 14] = hash;
                values[0, 15] = id;
                values[0, 16] = _batchId;
                WithRange(_sheet, 1, 1, _lastRow, Headers.Length, range => _table.Resize(range));
                FormatRows(entry.Row, entry.Row);
                WithRange(_sheet, entry.Row, 1, entry.Row, Headers.Length, range => range.Value2 = values);
                _entries.Add(task.Id, entry);
                _previous[task.TargetSheetName] = new PreviousSql(
                    hash, task.QueryText.Length, same ? previous.SnapshotId : id, entry.Started.ToOADate());
            });
        }

        /// <summary>保留正常完成查询的行数，并报告当前阶段；未知写入行数保持空白。</summary>
        internal void Buffered(RefreshTaskDefinition task, long rows)
        {
            OnUi(() =>
            {
                Entry entry = _entries[task.Id];
                SetCell(entry.Row, 5, rows);
                SetCell(entry.Row, 8, "待写入");
            });
        }

        /// <summary>在写入前更新阶段，不把中间状态冒充最终成功。</summary>
        internal void Writing(RefreshTaskDefinition task)
        {
            OnUi(() => SetCell(_entries[task.Id].Row, 8, "写入中"));
        }

        /// <summary>终结一个已启动任务，更新本次新增行；写入器未正常返回时行数为空。</summary>
        internal void Finish(RefreshTaskDefinition task, bool succeeded, bool truncated, long? rows, string message)
        {
            OnUi(() => FinishEntry(_entries[task.Id], succeeded, truncated, rows, message));
        }

        /// <summary>批次取消或异常后终结所有已开始但未结束的任务，不受已取消令牌影响。</summary>
        internal void FailPending(string message)
        {
            OnUi(() =>
            {
                foreach (Entry entry in _entries.Values)
                    if (!entry.Finished) FinishEntry(entry, false, false, null, message);
            });
        }

        /// <summary>写入终态及耗时；只有所有单元格与格式写完后才把内存记录标为完成。</summary>
        private void FinishEntry(Entry entry, bool succeeded, bool truncated, long? rows, string message)
        {
            if (message.Length > 32767)
                throw new InvalidOperationException("日志结果说明超过 Excel 单格限制，无法完整保存。");
            SetCell(entry.Row, 3, entry.Watch.Elapsed.TotalSeconds);
            SetCell(entry.Row, 6, rows.HasValue ? (object)rows.Value : null);
            SetCell(entry.Row, 7, message);
            SetCell(entry.Row, 8, "已结束");
            string status = succeeded ? (truncated ? "截断" : "成功") : "失败";
            WithRange(_sheet, entry.Row, 4, entry.Row, 4, range =>
            {
                Xl.Font font = null;
                try
                {
                    font = range.Font;
                    font.Color = ColorTranslator.ToOle(
                        !succeeded ? ExcelResultWriter.ErrorColor :
                        truncated ? ExcelResultWriter.TruncatedColor : ExcelResultWriter.SuccessColor);
                    range.Value2 = status;
                }
                finally { Release(font); }
            });
            entry.Finished = true;
        }

        /// <summary>创建有筛选的日志表并设置初始列宽，不在后续追加时重置用户列宽。</summary>
        private void CreateTable()
        {
            object[,] headers = new object[1, Headers.Length];
            for (int index = 0; index < Headers.Length; index++) headers[0, index] = Headers[index];
            Xl.ListObjects tables = null;
            try
            {
                tables = _sheet.ListObjects;
                WithRange(_sheet, 1, 1, 1, Headers.Length, range =>
                {
                    range.NumberFormat = "@";
                    range.Value2 = headers;
                    _table = tables.Add(Xl.XlListObjectSourceType.xlSrcRange, range, Type.Missing,
                        Xl.XlYesNoGuess.xlYes);
                });
                _table.Name = TableName;
                _table.TableStyle = string.Empty;
                _table.ShowAutoFilter = true;
                FormatRows(1, 1);
                WithRange(_sheet, 1, 1, 1, Headers.Length, range =>
                {
                    Xl.Font font = null;
                    Xl.Interior fill = null;
                    try
                    {
                        font = range.Font;
                        font.Bold = true;
                        fill = range.Interior;
                        fill.Color = ColorTranslator.ToOle(Color.FromArgb(230, 230, 230));
                        range.RowHeight = 28;
                    }
                    finally { Release(fill); Release(font); }
                });
                double[] widths = { 24, 23, 14, 12, 16, 25, 55, 16, 16, 14, 75, 36, 22, 18, 68, 36, 36 };
                for (int column = 1; column <= Headers.Length; column++)
                {
                    int index = column - 1;
                    WithRange(_sheet, 1, column, 1, column, range => range.ColumnWidth = widths[index]);
                }
            }
            finally { Release(tables); }
        }

        /// <summary>拒绝接管用户同名工作表或不兼容表结构，避免破坏历史。</summary>
        private void ValidateTable()
        {
            Xl.ListObjects tables = null;
            try
            {
                WithRange(_sheet, 1, 1, 1, Headers.Length, range =>
                {
                    object[,] values = range.Value2 as object[,];
                    for (int column = 0; column < Headers.Length; column++)
                        if (values == null || !Equals(values[1, column + 1], Headers[column]))
                            throw new InvalidOperationException("已有 SQL_LOG 不是兼容的刷新日志表，未作覆盖。");
                });
                tables = _sheet.ListObjects;
                if (tables.Count != 1)
                    throw new InvalidOperationException("SQL_LOG 日志表结构不兼容。");
                _table = tables[1];
                if (_table.Name != TableName || _table.ShowTotals)
                    throw new InvalidOperationException("SQL_LOG 日志表标识或汇总行不兼容。");
                Xl.Range tableRange = null;
                Xl.Range columns = null;
                try
                {
                    tableRange = _table.Range;
                    columns = tableRange.Columns;
                    if (tableRange.Row != 1 || tableRange.Column != 1 || columns.Count != Headers.Length)
                        throw new InvalidOperationException("SQL_LOG 日志表范围不兼容。");
                }
                finally { Release(columns); Release(tableRange); }
            }
            finally { Release(tables); }
        }

        /// <summary>分块读取历史引用，依据开始时间取最后一次 SQL，避免用户排序影响去重。</summary>
        private void LoadPrevious()
        {
            Dictionary<string, PreviousSql> snapshots = new Dictionary<string, PreviousSql>();
            Dictionary<string, PreviousSql> latest = new Dictionary<string, PreviousSql>(StringComparer.OrdinalIgnoreCase);
            for (int first = 2; first <= _lastRow; first += 512)
            {
                WithRange(_sheet, first, 1, Math.Min(_lastRow, first + 511), Headers.Length, range =>
                {
                    object[,] values = (object[,])range.Value2;
                    for (int row = 1; row <= values.GetLength(0); row++)
                    {
                        string name = Convert.ToString(values[row, 1], CultureInfo.InvariantCulture);
                        string id = Convert.ToString(values[row, 16], CultureInfo.InvariantCulture);
                        string reference = Convert.ToString(values[row, 12], CultureInfo.InvariantCulture);
                        string hash = Convert.ToString(values[row, 15], CultureInfo.InvariantCulture);
                        double started = values[row, 2] is double time ? time : 0;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id)) continue;
                        long length = values[row, 14] is double number ? (long)number : -1;
                        PreviousSql item = new PreviousSql(hash, length, reference, started);
                        if (id == reference && values[row, 11] is string sql &&
                            (length > 32767
                                ? (sql.Length == 32767 || sql.Length == 32766) && Equals(values[row, 13], "是")
                                : length == sql.Length && SqlHash(sql) == hash))
                            snapshots[id] = item;
                        if (!latest.TryGetValue(name, out PreviousSql old) || started >= old.Started)
                            latest[name] = item;
                    }
                });
            }
            foreach (KeyValuePair<string, PreviousSql> pair in latest)
                if (snapshots.TryGetValue(pair.Value.SnapshotId, out PreviousSql snapshot) &&
                    snapshot.Hash == pair.Value.Hash && snapshot.Length == pair.Value.Length)
                    _previous[pair.Key] = pair.Value;
        }

        /// <summary>只格式化新建或本次更新的行；文本先设为文本，数字列再显式恢复数值格式。</summary>
        private void FormatRows(int first, int last)
        {
            WithRange(_sheet, first, 1, last, Headers.Length, range =>
            {
                Xl.Font font = null;
                Xl.Borders borders = null;
                try
                {
                    font = range.Font;
                    using (Font resolved = AppPresentation.CreateRefreshLogFont()) font.Name = resolved.Name;
                    font.Size = AppPresentation.RefreshLogFontSize;
                    font.Bold = false;
                    font.Color = ColorTranslator.ToOle(Color.Black);
                    borders = range.Borders;
                    borders.LineStyle = Xl.XlLineStyle.xlContinuous;
                    borders.Weight = Xl.XlBorderWeight.xlThin;
                    borders.Color = ColorTranslator.ToOle(Color.FromArgb(128, 128, 128));
                    range.NumberFormat = "@";
                    range.HorizontalAlignment = Xl.XlHAlign.xlHAlignLeft;
                    range.VerticalAlignment = Xl.XlVAlign.xlVAlignTop;
                    range.WrapText = false;
                    range.RowHeight = 22;
                }
                finally { Release(borders); Release(font); }
            });
            if (first == 1) return;
            int[] numeric = { 2, 3, 5, 6, 10, 14 };
            foreach (int column in numeric)
                WithRange(_sheet, first, column, last, column, range =>
                {
                    range.NumberFormat = column == 2 ? "yyyy-mm-dd hh:mm:ss" : column == 3 ? "0.00" : "#,##0";
                    range.HorizontalAlignment = Xl.XlHAlign.xlHAlignRight;
                });
        }

        /// <summary>隐藏已有日志表。美化使用此入口，不创建日志表；调用方负责报告失败。</summary>
        internal static void Hide(Xl.Workbook workbook)
        {
            Xl.Worksheet sheet = FindSheet(workbook, SheetName);
            try
            {
                if (sheet == null || sheet.Visible == Xl.XlSheetVisibility.xlSheetHidden) return;
                object active = workbook.ActiveSheet;
                try
                {
                    if (active is Xl.Worksheet current &&
                        string.Equals(current.Name, SheetName, StringComparison.OrdinalIgnoreCase))
                    {
                        Xl.Worksheet sql = FindSheet(workbook, "SQL");
                        try
                        {
                            if (sql == null) throw new InvalidOperationException("无法切换到 SQL 页以隐藏日志。");
                            sql.Activate();
                        }
                        finally { Release(sql); }
                    }
                    sheet.Visible = Xl.XlSheetVisibility.xlSheetHidden;
                }
                finally { Release(active); }
            }
            finally { Release(sheet); }
        }

        /// <summary>在 Excel UI 线程检查日志页是否存在，不创建或改变可见性；临时工作表引用在此释放。</summary>
        internal static bool Exists(Xl.Workbook workbook)
        {
            Xl.Worksheet sheet = FindSheet(workbook, SheetName);
            try { return sheet != null; }
            finally { Release(sheet); }
        }

        /// <summary>显示并激活日志页，冻结首行并关闭该页网格线；不存在时返回 false，不创建。</summary>
        internal static bool Show(Xl.Workbook workbook)
        {
            Xl.Worksheet sheet = FindSheet(workbook, SheetName);
            Xl.Window window = null;
            Xl.Application application = null;
            try
            {
                if (sheet == null) return false;
                if (sheet.Visible != Xl.XlSheetVisibility.xlSheetVisible)
                    sheet.Visible = Xl.XlSheetVisibility.xlSheetVisible;
                workbook.Activate();
                sheet.Activate();
                application = workbook.Application;
                window = application.ActiveWindow;
                if (window == null) throw new InvalidOperationException("日志工作簿没有可用窗口。");
                window.FreezePanes = false;
                window.SplitColumn = 0;
                window.SplitRow = 1;
                window.FreezePanes = true;
                window.DisplayGridlines = false;
                return true;
            }
            finally { Release(window); Release(application); Release(sheet); }
        }

        /// <summary>生成单格 SQL 前缀，避免在 UTF-16 代理对中间截断；不改变执行文本。</summary>
        internal static string SqlSnapshot(string sql)
        {
            int count = Math.Min(sql.Length, 32767);
            if (count < sql.Length && count > 0 && char.IsHighSurrogate(sql[count - 1]) &&
                char.IsLowSurrogate(sql[count])) count--;
            return sql.Substring(0, count);
        }

        /// <summary>对完整原文生成稳定指纹，防止截断前缀相同却尾部不同的 SQL 被误去重。</summary>
        internal static string SqlHash(string sql)
        {
            using (SHA256 algorithm = SHA256.Create())
                return BitConverter.ToString(algorithm.ComputeHash(Encoding.Unicode.GetBytes(sql))).Replace("-", string.Empty);
        }

        /// <summary>回到 UI 上下文执行日志操作，并把失败包装为不能被任务隔离逻辑吞掉的批次级错误。</summary>
        private void OnUi(Action action)
        {
            Exception error = null;
            _context.Send(_ =>
            {
                try { action(); }
                catch (Exception exception) { error = exception; }
            }, null);
            if (error is OperationCanceledException)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            if (error != null) throw new BatchRefreshAuditException("SQL_LOG 日志记录失败，批量刷新已停止。", error);
        }

        /// <summary>释放日志持有的 COM 引用；必须在所有并行查询已退出后调用。</summary>
        public void Dispose()
        {
            _context.Send(_ => { Release(_table); Release(_sheet); _table = null; _sheet = null; }, null);
        }

        /// <summary>写入单格，保留其此前设置的文本或数字格式。</summary>
        private void SetCell(int row, int column, object value)
        {
            WithRange(_sheet, row, column, row, column, range => range.Value2 = value);
        }

        /// <summary>查找工作表并移交其引用给调用方；其他枚举引用在此释放。</summary>
        private static Xl.Worksheet FindSheet(Xl.Workbook workbook, string name)
        {
            Xl.Sheets sheets = workbook.Sheets;
            try
            {
                for (int index = 1; index <= sheets.Count; index++)
                {
                    object item = sheets[index];
                    Xl.Worksheet sheet = item as Xl.Worksheet;
                    if (sheet != null && string.Equals(sheet.Name, name, StringComparison.OrdinalIgnoreCase)) return sheet;
                    try
                    {
                        if (item is Xl.Chart chart && string.Equals(chart.Name, name, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException(name + " 已被图表工作表占用。");
                    }
                    finally { Release(item); }
                }
                return null;
            }
            finally { Release(sheets); }
        }

        /// <summary>按真实单元格内容寻找最后一行，不受筛选和仅有格式的空白行影响。</summary>
        private static int LastContentRow(Xl.Worksheet sheet)
        {
            Xl.Range cells = null;
            Xl.Range last = null;
            try
            {
                cells = sheet.Cells;
                last = cells.Find("*", LookIn: Xl.XlFindLookIn.xlFormulas,
                    LookAt: Xl.XlLookAt.xlPart, SearchOrder: Xl.XlSearchOrder.xlByRows,
                    SearchDirection: Xl.XlSearchDirection.xlPrevious, MatchCase: false, SearchFormat: false);
                return last == null ? 1 : last.Row;
            }
            finally { Release(last); Release(cells); }
        }

        /// <summary>限定范围操作并成对释放所有 Range 引用。</summary>
        private static void WithRange(Xl.Worksheet sheet, int top, int left, int bottom, int right, Action<Xl.Range> action)
        {
            Xl.Range cells = null;
            Xl.Range start = null;
            Xl.Range end = null;
            Xl.Range range = null;
            try
            {
                cells = sheet.Cells;
                start = (Xl.Range)cells[top, left];
                end = (Xl.Range)cells[bottom, right];
                range = sheet.Range[start, end];
                action(range);
            }
            finally { Release(range); Release(end); Release(start); Release(cells); }
        }

        /// <summary>释放本组件取得的一个 COM 引用，避免分离调用方仍持有的工作簿 RCW。</summary>
        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        /// <summary>保存本次新建记录的位置和完成状态；仅在 UI 线程访问。</summary>
        private sealed class Entry
        {
            internal Entry(int row) { Row = row; Started = DateTime.Now; Watch = Stopwatch.StartNew(); }
            internal readonly int Row;
            internal readonly DateTime Started;
            internal readonly Stopwatch Watch;
            internal bool Finished;
        }

        /// <summary>保存去重所需的原文指纹和直接快照引用，不保留超长 SQL 全文。</summary>
        private sealed class PreviousSql
        {
            internal PreviousSql(string hash, long length, string snapshotId, double started)
            { Hash = hash; Length = length; SnapshotId = snapshotId; Started = started; }
            internal readonly string Hash;
            internal readonly long Length;
            internal readonly string SnapshotId;
            internal readonly double Started;
        }
    }

    /// <summary>标识日志不可用的批次级错误，不能作为普通任务失败后继续刷新。</summary>
    internal sealed class BatchRefreshAuditException : Exception
    {
        internal BatchRefreshAuditException(string message, Exception inner) : base(message, inner) { }
    }
}
