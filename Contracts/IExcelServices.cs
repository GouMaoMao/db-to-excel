using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Models;
using ExcelInterop = Microsoft.Office.Interop.Excel;

namespace DB2Sheet.Contracts
{
    /// <summary>从当前 Excel 工作簿的 SQL Sheet 中读取批量刷新任务。</summary>
    public interface ISqlSheetTaskReader
    {
        /// <summary>扫描工作簿并生成可执行的刷新任务。</summary>
        /// <param name="workbook">要扫描的 Excel 工作簿 COM 对象。</param>
        /// <returns>按源列顺序生成的任务列表。</returns>
        /// <remarks>调用方必须保证在 Excel UI 线程访问传入的 COM 对象。</remarks>
        IReadOnlyList<RefreshTaskDefinition> ReadTasks(ExcelInterop.Workbook workbook);

        /// <summary>判断工作簿是否有名为 SQL 的工作表。</summary>
        /// <param name="workbook">要检查的工作簿。</param>
        /// <returns>存在该表时为 true。名称比较忽略大小写。</returns>
        /// <remarks>应在 Excel UI 线程调用。找到的工作表引用会在方法内释放。</remarks>
        bool Exists(ExcelInterop.Workbook workbook);

        /// <summary>把某一列的首行写成目标表名和特殊参数。</summary>
        /// <param name="workbook">包含 SQL 页的工作簿。</param>
        /// <param name="sourceColumn">任务所在列号，从 1 开始。</param>
        /// <param name="headerText">完整首行文本。没有参数时只有表名。</param>
        /// <remarks>会修改 SQL 页第 1 行，不改 SQL 正文。写完后只重套该格的表名色，不改工作表标签。应在 Excel UI 线程调用，并释放用到的 COM 引用。</remarks>
        void WriteColumnHeader(ExcelInterop.Workbook workbook, int sourceColumn, string headerText);

        /// <summary>激活 SQL 页并选中某一列的命令单元格。</summary>
        /// <param name="workbook">包含 SQL 页的工作簿。</param>
        /// <param name="sourceColumn">任务所在列号，从 1 开始。</param>
        /// <param name="row">要选中的行号，从 1 开始。</param>
        /// <remarks>应在 Excel UI 线程调用。只切换活动单元格，不修改内容，并释放用到的 COM 引用。</remarks>
        void ActivateSqlCell(ExcelInterop.Workbook workbook, int sourceColumn, int row);

        /// <summary>激活已有的目标工作表。</summary>
        /// <param name="workbook">当前工作簿。</param>
        /// <param name="sheetName">目标表名。比较时忽略大小写。</param>
        /// <returns>找到并激活时为 true。表不存在时为 false，不创建工作表。</returns>
        /// <remarks>应在 Excel UI 线程调用，并释放用到的 COM 引用。</remarks>
        bool TryActivateWorksheet(ExcelInterop.Workbook workbook, string sheetName);

        /// <summary>在 SQL 页写入或更新一列任务，供批量刷新读取。</summary>
        /// <param name="workbook">当前工作簿。</param>
        /// <param name="targetSheetName">第 1 行的目标表名。调用方已确认它可以作为结果工作表名。</param>
        /// <param name="queryText">要保存的 SQL。按换行拆到第 3 行起，每个单元格一行。</param>
        /// <returns>实际写入的列号，从 1 开始，供调用方只美化本次任务列。</returns>
        /// <remarks>
        /// 没有名为 SQL 的工作表时创建，已有则使用那一张。第 1 行只写目标表名，第 2 行留空。
        /// 同一目标表更新原列并清掉该列旧内容；没有同名列时追加到已用区域右侧。
        /// 以 <c>--</c> 开头的行前面加一个空格，避免 Excel 把减号当成公式。
        /// 写入本身不给这一列上色，美化由调用方按返回列号另走进度窗。
        /// 应在 Excel UI 线程调用，并释放用到的 COM 引用。
        /// </remarks>
        int WriteTaskColumn(ExcelInterop.Workbook workbook, string targetSheetName, string queryText);

        /// <summary>统计 SQL 页里第 1 行有表名、可以美化的列数。</summary>
        /// <param name="workbook">包含 SQL 页的工作簿。</param>
        /// <param name="columns">只统计这些列号。为空时统计全部有表名的列。</param>
        /// <returns>列数。没有表名时为 0。</returns>
        /// <remarks>应在 Excel UI 线程调用。没有 SQL 工作表时抛出 <see cref="InvalidOperationException"/>。</remarks>
        int CountStyleColumns(ExcelInterop.Workbook workbook, ICollection<int> columns);

        /// <summary>按当前颜色设置美化 SQL 页里有表名的列。</summary>
        /// <param name="workbook">包含 SQL 页的工作簿。</param>
        /// <param name="progress">单条进度。不使用读取个数和写入百分比。</param>
        /// <param name="cancellationToken">每列开始前检查。当前列做完才停。</param>
        /// <param name="columns">只美化这些列号。为空时美化全部有表名的列，并先清空整张表的格式。</param>
        /// <returns>已美化的列数。没有可美化的列时为 0，且不改工作表。</returns>
        /// <remarks>
        /// 应在 Excel UI 线程调用。期间关闭 Excel 重画，结束、取消或出错时恢复。
        /// 未指定列时先清空整张表的格式；指定列时只清这些列，其他列的格式不动。然后按列上色，冻结首行并设置标签颜色。不画边框，不改文字和列宽。
        /// 取消抛出 <see cref="OperationCanceledException"/>，已完成的列保留。冻结失败不让这次美化失败。
        /// </remarks>
        Task<int> FormatSqlSheet(
            ExcelInterop.Workbook workbook,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            ICollection<int> columns);
    }

    /// <summary>将已缓冲的查询结果写入 Excel 工作表。</summary>
    public interface IExcelResultWriter
    {
        /// <summary>创建或覆盖目标工作表，并批量写入列名和数据。</summary>
        /// <param name="workbook">目标工作簿。</param>
        /// <param name="targetSheetName">目标工作表名称。</param>
        /// <param name="result">已在内存中缓冲的查询结果。</param>
        /// <param name="progress">可选的进度接收器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="operationId">与同一次查询读取日志关联的操作标识。</param>
        /// <returns>实际写入的数据行数，不包含标题行。</returns>
        /// <remarks>从 A1 写入，并在写入前只清空目标表整个已用区域的值。原先单元格上的数值格式、字体、对齐和填充保留。应在 Excel UI 线程调用。</remarks>
        long WriteResult(
            ExcelInterop.Workbook workbook,
            string targetSheetName,
            BufferedQueryResult result,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            string operationId);

        /// <summary>按指定锚点和清空范围把查询结果写入工作表。</summary>
        /// <param name="workbook">目标工作簿。</param>
        /// <param name="targetSheetName">目标工作表名称。</param>
        /// <param name="result">已在内存中缓冲的查询结果。</param>
        /// <param name="options">锚点、清空范围，以及是否露出目标表。整表清空时从 A1 开始，且不跳表。</param>
        /// <param name="progress">可选的进度接收器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="operationId">与同一次查询读取日志关联的操作标识。</param>
        /// <returns>实际写入的数据行数，不包含标题行。</returns>
        /// <remarks>只清除选项所指区域的值，保留数值格式、字体、对齐和填充；多出来的行不继承这些格式。应在 Excel UI 线程调用。完成或失败时写入一条文件汇总，不记录单元格内容。</remarks>
        long WriteResult(
            ExcelInterop.Workbook workbook,
            string targetSheetName,
            BufferedQueryResult result,
            SheetWriteOptions options,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken,
            string operationId);
    }

    /// <summary>执行流式查询并将全部结果转换为内存块。</summary>
    public interface IQueryBufferService
    {
        /// <summary>执行请求并依次读取结果块。</summary>
        /// <param name="request">数据源查询请求。</param>
        /// <param name="operationId">日志和进度关联标识。</param>
        /// <param name="progress">可选的进度接收器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>包含列、数据块、总行数和截断状态的缓冲结果。</returns>
        Task<BufferedQueryResult> ExecuteAsync(
            DataSourceRequest request,
            string operationId,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);
    }

    /// <summary>编排多个 SQL Sheet 任务的查询、缓冲和 Excel 写入。</summary>
    public interface IBatchRefreshService
    {
        /// <summary>按指定模式刷新一组工作表任务。</summary>
        /// <param name="workbook">要写入的 Excel 工作簿。</param>
        /// <param name="connection">所有任务共享的连接快照。</param>
        /// <param name="tasks">待执行任务列表。</param>
        /// <param name="mode">串行或并行查询模式。</param>
        /// <param name="maximumParallelism">并行模式下允许同时查询的最大任务数。</param>
        /// <param name="rowLimit">每个任务允许读取的最大行数。</param>
        /// <param name="blockSize">每次从数据源读取的行数。</param>
        /// <param name="timeoutSeconds">单个数据库命令超时秒数。</param>
        /// <param name="operationId">日志和进度关联标识。</param>
        /// <param name="progress">可选的总体进度接收器。</param>
        /// <param name="cancellationToken">取消整个批次的令牌。</param>
        /// <returns>每个任务的成功、跳过、写入行数和消息汇总。</returns>
        /// <remarks>
        /// 数据库查询可并行执行，Excel 写入和 SQL_LOG 日志均同步回启动调用的 UI 上下文。
        /// 查询缓冲行数与写入器正常返回行数不一致时任务失败；不回读单元格，不代表内容完整性证明。
        /// 已启动任务取消时保留失败日志，未启动任务不记录。日志不可用会终止批次；不自动保存工作簿。
        /// </remarks>
        Task<BatchRefreshResult> RefreshAsync(
            ExcelInterop.Workbook workbook,
            ConnectionProfileSnapshot connection,
            IReadOnlyList<RefreshTaskDefinition> tasks,
            BatchExecutionMode mode,
            int maximumParallelism,
            int rowLimit,
            int blockSize,
            int timeoutSeconds,
            string operationId,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);
    }
}
