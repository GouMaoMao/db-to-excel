using System.Collections.Generic;

namespace DB2Sheet.Models
{
    /// <summary>钻取明细时的选区解释模式。</summary>
    public enum DrillDownSelectionMode
    {
        /// <summary>单格或覆盖全部列：按选中行的分组维度（及聚焦指标条件）钻取。</summary>
        FullRow,

        /// <summary>框选部分列：优先按框选列作为钻取条件。</summary>
        PartialColumns
    }

    /// <summary>钻取上下文中的单列元信息。</summary>
    public sealed class DrillDownColumn
    {
        /// <summary>字段编码或表头名称。</summary>
        public string Name { get; set; }

        /// <summary>可用字段注释；无注释或未知时为空。</summary>
        public string Comment { get; set; }

        /// <summary>字段类型短名；未知时为空。</summary>
        public string DataType { get; set; }
    }

    /// <summary>钻取上下文中的一行完整数据。</summary>
    public sealed class DrillDownRow
    {
        /// <summary>用于提示词展示的行号标签（如预览行号或 Excel 行号）。</summary>
        public string RowLabel { get; set; }

        /// <summary>按显示列顺序排列的整行单元格文本。</summary>
        public IReadOnlyList<string> Values { get; set; }
    }

    /// <summary>用户实际点选或框选的一个单元格。</summary>
    public sealed class DrillDownSelectedCell
    {
        /// <summary>在 <see cref="DrillDownContext.Rows"/> 中的 0 基行索引。</summary>
        public int RowIndex { get; set; }

        /// <summary>在 <see cref="DrillDownContext.Columns"/> 中的 0 基列索引。</summary>
        public int ColumnIndex { get; set; }

        /// <summary>对应列名称。</summary>
        public string ColumnName { get; set; }

        /// <summary>该单元格的原始文本值。</summary>
        public string Value { get; set; }
    }

    /// <summary>一次「钻取明细(生成查询SQL)」请求所需的完整数据快照。</summary>
    /// <remarks>该模型不依赖 WinForms 或 Excel COM，便于单元测试与跨入口复用。</remarks>
    public sealed class DrillDownContext
    {
        /// <summary>来源名称（查询页签名或工作表名）。</summary>
        public string SourceName { get; set; }

        /// <summary>生成当前结果所用的原始 SQL 快照。</summary>
        public string SourceSql { get; set; }

        /// <summary>当前数据库连接的数据源提供程序标识；未知时为空。</summary>
        public string ProviderId { get; set; }

        /// <summary>全部结果列定义（按显示顺序）。</summary>
        public IReadOnlyList<DrillDownColumn> Columns { get; set; }

        /// <summary>已采集的完整数据行（受最大行数限制）。</summary>
        public IReadOnlyList<DrillDownRow> Rows { get; set; }

        /// <summary>用户实际选中的总数据行数（用于判断是否发生了截断）。</summary>
        public int TotalSelectedRowCount { get; set; }

        /// <summary>根据选区形态判定的钻取模式。</summary>
        public DrillDownSelectionMode SelectionMode { get; set; }

        /// <summary>用户实际点选或框选的单元格列表。</summary>
        public IReadOnlyList<DrillDownSelectedCell> SelectedCells { get; set; }

        /// <summary>当前聚焦单元格；未知时为空。</summary>
        public DrillDownSelectedCell FocusedCell { get; set; }
    }
}

