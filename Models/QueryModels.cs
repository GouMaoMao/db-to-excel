using System;

namespace DB2Sheet.Models
{
    /// <summary>描述查询执行的业务目的，以便提供程序应用不同限制。</summary>
    public enum ExecutionPurpose
    {
        Preview,
        Export,
        ConnectionTest
    }

    /// <summary>封装一次数据源查询所需的连接、SQL 和执行限制。</summary>
    public sealed class DataSourceRequest
    {
        /// <summary>创建数据源请求。</summary>
        /// <param name="connection">不可变连接快照。</param>
        /// <param name="queryText">只读 SQL 文本。</param>
        /// <param name="purpose">执行目的。</param>
        /// <param name="rowLimit">允许返回的最大行数。</param>
        /// <param name="blockSize">每次读取的行数。</param>
        /// <param name="timeoutSeconds">数据库命令超时秒数。</param>
        public DataSourceRequest(
            ConnectionProfileSnapshot connection,
            string queryText,
            ExecutionPurpose purpose,
            int rowLimit,
            int blockSize,
            int timeoutSeconds = 300)
        {
            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            QueryText = queryText ?? string.Empty;
            Purpose = purpose;
            RowLimit = rowLimit;
            BlockSize = blockSize;
            TimeoutSeconds = timeoutSeconds;
        }

        /// <summary>获取连接快照。</summary>
        public ConnectionProfileSnapshot Connection { get; }
        /// <summary>获取 SQL 文本。</summary>
        public string QueryText { get; }
        /// <summary>获取执行目的。</summary>
        public ExecutionPurpose Purpose { get; }
        /// <summary>获取最大结果行数。</summary>
        public int RowLimit { get; }
        /// <summary>获取结果读取块大小。</summary>
        public int BlockSize { get; }
        /// <summary>获取数据库命令超时秒数。</summary>
        public int TimeoutSeconds { get; }
    }

    /// <summary>表示磁盘上的一个 SQL 文件。标识是完整路径，名称是文件名。</summary>
    /// <remarks>创建人、时间和连接不另存字段，需要时从 SQL 开头的说明注释里读。</remarks>
    public sealed class QueryProfile
    {
        /// <summary>创建空的 SQL 文件描述。调用方写入路径和正文。</summary>
        public QueryProfile()
        {
            Id = string.Empty;
            Name = string.Empty;
            QueryText = string.Empty;
        }

        /// <summary>获取或设置文件的完整路径。</summary>
        public string Id { get; set; }

        /// <summary>获取或设置文件名，含 <c>.sql</c>。</summary>
        public string Name { get; set; }

        /// <summary>获取或设置 SQL 文本。</summary>
        public string QueryText { get; set; }
    }

    /// <summary>表示 SQL 文件树中的一层条目，可以是文件夹或 <c>.sql</c> 文件。</summary>
    public sealed class QuerySchemeNode
    {
        /// <summary>创建一层条目。</summary>
        /// <param name="fullPath">完整路径。</param>
        /// <param name="name">显示名。文件夹是目录名，文件含 <c>.sql</c>。</param>
        /// <param name="isDirectory">为 true 时是文件夹。</param>
        public QuerySchemeNode(string fullPath, string name, bool isDirectory)
        {
            FullPath = fullPath ?? string.Empty;
            Name = name ?? string.Empty;
            IsDirectory = isDirectory;
        }

        /// <summary>获取完整路径。</summary>
        public string FullPath { get; }

        /// <summary>获取显示名。</summary>
        public string Name { get; }

        /// <summary>获取是否为文件夹。</summary>
        public bool IsDirectory { get; }
    }

    /// <summary>表示从 SQL Sheet 单元格解析出的一个批量刷新任务。</summary>
    public sealed class RefreshTaskDefinition
    {
        /// <summary>创建使用默认写入选项的刷新任务定义。</summary>
        /// <param name="id">任务标识；为空时自动生成。</param>
        /// <param name="targetSheetName">目标工作表名称。</param>
        /// <param name="queryText">要执行的 SQL。</param>
        /// <param name="sourceColumn">任务在 SQL Sheet 中的源列号。</param>
        public RefreshTaskDefinition(string id, string targetSheetName, string queryText, int sourceColumn)
            : this(id, targetSheetName, queryText, sourceColumn, string.Empty, "A1", 1, 1, true, null, string.Empty, false, 0, false, false)
        {
        }

        /// <summary>创建带首行特殊参数的刷新任务定义。</summary>
        /// <param name="id">任务标识；为空时自动生成。</param>
        /// <param name="targetSheetName">目标工作表名称，不含 <c>//</c> 后的参数。</param>
        /// <param name="queryText">要执行的 SQL，包含前置注释。</param>
        /// <param name="sourceColumn">任务在 SQL Sheet 中的源列号。</param>
        /// <param name="optionsText"><c>//</c> 后面的特殊参数原文。没有参数时为空。</param>
        /// <param name="startCell">结果表左上角单元格，例如 A1。</param>
        /// <param name="startRow">起始单元格的行号，从 1 开始。</param>
        /// <param name="startColumn">起始单元格的列号，从 1 开始。</param>
        /// <param name="clearExtraColumns">是否清空结果没有覆盖到的原数据列。</param>
        /// <param name="optionsError">已知参数无法解析时的说明。没有错误时为空。</param>
        /// <param name="summary">SQL 命令前的注释摘要。没有注释时为空。</param>
        /// <param name="optionsNormalized">特殊参数在解析时被规范成可写回的文本时为 true。</param>
        /// <param name="sqlCommandRow">SQL 命令在 SQL 页中的起始行号，从 1 开始。整段都是注释时为第一处正文行。</param>
        /// <param name="includeComments">是否在结果字段名后写入 comment 行；默认不写入。</param>
        /// <param name="includeDataTypes">是否写入 CLR 类型行；默认不写入。</param>
        public RefreshTaskDefinition(
            string id,
            string targetSheetName,
            string queryText,
            int sourceColumn,
            string optionsText,
            string startCell,
            int startRow,
            int startColumn,
            bool clearExtraColumns,
            string optionsError,
            string summary,
            bool optionsNormalized,
            int sqlCommandRow = 0,
            bool includeComments = false,
            bool includeDataTypes = false)
        {
            Id = id ?? Guid.NewGuid().ToString("N");
            TargetSheetName = targetSheetName ?? string.Empty;
            QueryText = queryText ?? string.Empty;
            SourceColumn = sourceColumn;
            OptionsText = optionsText ?? string.Empty;
            StartCell = string.IsNullOrWhiteSpace(startCell) ? "A1" : startCell;
            StartRow = startRow < 1 ? 1 : startRow;
            StartColumnIndex = startColumn < 1 ? 1 : startColumn;
            IncludeComments = includeComments;
            IncludeDataTypes = includeDataTypes;
            ClearExtraColumns = clearExtraColumns;
            OptionsError = optionsError ?? string.Empty;
            Summary = summary ?? string.Empty;
            OptionsNormalized = optionsNormalized;
            SqlCommandRow = sqlCommandRow < 1 ? 0 : sqlCommandRow;
        }

        /// <summary>获取任务标识。</summary>
        public string Id { get; }
        /// <summary>获取目标工作表名称。</summary>
        public string TargetSheetName { get; }
        /// <summary>获取 SQL 文本。</summary>
        public string QueryText { get; }
        /// <summary>获取任务所在的源列号。</summary>
        public int SourceColumn { get; }
        /// <summary>获取首行 <c>//</c> 后面的特殊参数文本。没有参数时为空。</summary>
        public string OptionsText { get; }
        /// <summary>获取结果表左上角单元格。</summary>
        public string StartCell { get; }
        /// <summary>获取起始单元格行号，从 1 开始。</summary>
        public int StartRow { get; }
        /// <summary>获取起始单元格列号，从 1 开始。</summary>
        public int StartColumnIndex { get; }
        /// <summary>获取写入结果时是否附带注释行。</summary>
        public bool IncludeComments { get; }
        /// <summary>获取写入结果时是否附带 CLR 类型行。</summary>
        public bool IncludeDataTypes { get; }
        /// <summary>获取是否清空结果没有覆盖到的原数据列。</summary>
        public bool ClearExtraColumns { get; }
        /// <summary>获取已知特殊参数的解析错误。没有错误时为空。</summary>
        public string OptionsError { get; }
        /// <summary>获取 SQL 命令前的注释摘要。</summary>
        public string Summary { get; }
        /// <summary>获取特殊参数是否在解析时被规范，需要写回 SQL 页。</summary>
        public bool OptionsNormalized { get; }
        /// <summary>获取 SQL 命令在 SQL 页中的起始行号。从 1 开始；没有正文时为 0。</summary>
        public int SqlCommandRow { get; }
    }
}
