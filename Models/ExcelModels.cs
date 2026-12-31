using System;
using System.Collections.Generic;

namespace DB2Sheet.Models
{
    /// <summary>表示已从数据结果流完整读取到内存、可供 Excel 写入的查询结果。</summary>
    /// <remarks>数据按多个二维数组保存以避免构造单个超大数组，但整体仍占用内存。</remarks>
    public sealed class BufferedQueryResult
    {
        /// <summary>创建缓冲查询结果。</summary>
        /// <param name="columns">结果列定义。</param>
        /// <param name="blocks">按读取顺序排列的二维数据块。</param>
        /// <param name="rowCount">全部数据块的总行数。</param>
        /// <param name="isTruncated">是否因行数限制被截断。</param>
        /// <param name="elapsed">查询执行与结果读取的总耗时；非查询构造时为空。</param>
        public BufferedQueryResult(
            IReadOnlyList<ResultColumn> columns,
            IReadOnlyList<object[,]> blocks,
            long rowCount,
            bool isTruncated,
            TimeSpan? elapsed = null)
        {
            Columns = columns ?? throw new ArgumentNullException(nameof(columns));
            Blocks = blocks ?? throw new ArgumentNullException(nameof(blocks));
            RowCount = rowCount;
            IsTruncated = isTruncated;
            Elapsed = elapsed;
        }

        /// <summary>获取结果列定义。</summary>
        public IReadOnlyList<ResultColumn> Columns { get; }
        /// <summary>获取按顺序排列的数据块。</summary>
        public IReadOnlyList<object[,]> Blocks { get; }
        /// <summary>获取总数据行数。</summary>
        public long RowCount { get; }
        /// <summary>获取结果是否被截断。</summary>
        public bool IsTruncated { get; }
        /// <summary>获取查询执行与结果读取的总耗时；非查询构造时为空。</summary>
        public TimeSpan? Elapsed { get; }
    }

    /// <summary>表示单个批量刷新任务的最终执行结果。</summary>
    public sealed class RefreshTaskResult
    {
        /// <summary>创建任务结果。</summary>
        /// <param name="task">对应的任务定义。</param>
        /// <param name="succeeded">任务是否成功。</param>
        /// <param name="skipped">任务是否因批次策略而跳过。</param>
        /// <param name="rowsWritten">写入 Excel 的数据行数。</param>
        /// <param name="isTruncated">查询结果是否被截断。</param>
        /// <param name="message">状态或错误消息。</param>
        public RefreshTaskResult(
            RefreshTaskDefinition task,
            bool succeeded,
            bool skipped,
            long rowsWritten,
            bool isTruncated,
            string message)
        {
            Task = task ?? throw new ArgumentNullException(nameof(task));
            Succeeded = succeeded;
            Skipped = skipped;
            RowsWritten = rowsWritten;
            IsTruncated = isTruncated;
            Message = message ?? string.Empty;
        }

        /// <summary>获取对应的任务定义。</summary>
        public RefreshTaskDefinition Task { get; }
        /// <summary>获取任务是否成功。</summary>
        public bool Succeeded { get; }
        /// <summary>获取任务是否被跳过。</summary>
        public bool Skipped { get; }
        /// <summary>获取写入的数据行数。</summary>
        public long RowsWritten { get; }
        /// <summary>获取查询结果是否被截断。</summary>
        public bool IsTruncated { get; }
        /// <summary>获取状态或错误消息。</summary>
        public string Message { get; }
    }

    /// <summary>汇总一次批量刷新中所有任务的结果。</summary>
    public sealed class BatchRefreshResult
    {
        /// <summary>创建批量刷新结果。</summary>
        /// <param name="tasks">各任务执行结果。</param>
        public BatchRefreshResult(IReadOnlyList<RefreshTaskResult> tasks)
        {
            Tasks = tasks ?? throw new ArgumentNullException(nameof(tasks));
        }

        /// <summary>获取各任务执行结果。</summary>
        public IReadOnlyList<RefreshTaskResult> Tasks { get; }
    }

    /// <summary>描述查询结果写入时的锚点、元数据标题行、清空范围及界面行为。</summary>
    /// <remarks>
    /// 交互式写入只清空整表已用区域的值，并从 A1 开始，不跳表，也不改 Excel 重画。数值格式、字体、对齐和填充保留。
    /// 批量刷新按起始单元格锚定，只清结果所占列的值；是否再清右侧原数据列由任务参数决定。
    /// 所有查询结果写入入口共用 comment 和 CLR 类型标题行选项。批量刷新在写入前激活目标表并滚到锚点，写入期间关闭重画，写完恢复。
    /// </remarks>
    public sealed class SheetWriteOptions
    {
        private SheetWriteOptions(
            int anchorRow,
            int anchorColumn,
            bool clearEntireUsedRange,
            bool clearExtraColumns,
            bool revealTarget,
            bool includeComments,
            bool includeDataTypes)
        {
            AnchorRow = anchorRow;
            AnchorColumn = anchorColumn;
            ClearEntireUsedRange = clearEntireUsedRange;
            ClearExtraColumns = clearExtraColumns;
            RevealTarget = revealTarget;
            IncludeComments = includeComments;
            IncludeDataTypes = includeDataTypes;
        }

        /// <summary>创建从 A1 写入并只清空整个已用区域的值的选项。</summary>
        /// <param name="includeComments">是否在字段名下写入 comment 行；默认不写入。</param>
        /// <param name="includeDataTypes">是否写入 CLR 类型短名行；默认不写入。</param>
        /// <returns>交互式写入使用的选项。不激活目标表，也不改 Excel 重画。</returns>
        public static SheetWriteOptions EntireUsedRange(bool includeComments = false, bool includeDataTypes = false)
        {
            return new SheetWriteOptions(1, 1, true, true, false, includeComments, includeDataTypes);
        }

        /// <summary>创建按锚点写入的选项。</summary>
        /// <param name="anchorRow">结果表左上角行号，从 1 开始。</param>
        /// <param name="anchorColumn">结果表左上角列号，从 1 开始。</param>
        /// <param name="clearExtraColumns">是否清空锚点右侧、原数据区域内结果没有覆盖的列。</param>
        /// <param name="includeComments">是否在字段名下写入 comment 行；默认不写入。</param>
        /// <param name="includeDataTypes">是否写入 CLR 类型短名行；默认不写入。</param>
        /// <returns>批量刷新使用的写入选项。写入前激活目标表，写入期间关闭重画。</returns>
        public static SheetWriteOptions Anchored(
            int anchorRow,
            int anchorColumn,
            bool clearExtraColumns,
            bool includeComments = false,
            bool includeDataTypes = false)
        {
            if (anchorRow < 1) throw new ArgumentOutOfRangeException(nameof(anchorRow));
            if (anchorColumn < 1) throw new ArgumentOutOfRangeException(nameof(anchorColumn));
            return new SheetWriteOptions(
                anchorRow,
                anchorColumn,
                false,
                clearExtraColumns,
                true,
                includeComments,
                includeDataTypes);
        }

        /// <summary>获取结果表左上角行号。</summary>
        public int AnchorRow { get; }
        /// <summary>获取结果表左上角列号。</summary>
        public int AnchorColumn { get; }
        /// <summary>获取是否在写入前只清空目标表整个已用区域的值。</summary>
        public bool ClearEntireUsedRange { get; }
        /// <summary>获取是否清空结果列右侧的原数据列。整表清空时忽略此项。</summary>
        public bool ClearExtraColumns { get; }
        /// <summary>获取是否在字段名后写入列注释行。</summary>
        public bool IncludeComments { get; }
        /// <summary>获取是否写入查询结果的 CLR 类型短名行。</summary>
        public bool IncludeDataTypes { get; }
        /// <summary>获取本次写入的标题行总数。</summary>
        public int HeaderRowCount => 1 + (IncludeComments ? 1 : 0) + (IncludeDataTypes ? 1 : 0);
        /// <summary>获取是否在写入前激活目标表，并在清空和分块写入期间关闭 Excel 重画。</summary>
        public bool RevealTarget { get; }
    }
}
