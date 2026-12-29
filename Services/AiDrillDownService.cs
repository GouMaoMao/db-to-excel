using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>钻取明细的纯逻辑服务：选区判定、数据格式化、命名与 SQL 代码块提取。</summary>
    /// <remarks>不依赖 WinForms、WebView2 或 Excel COM，可独立进行单元测试。</remarks>
    public static class AiDrillDownService
    {
        /// <summary>单次钻取最多附带的完整数据行数。</summary>
        public const int MaxRows = 20;

        /// <summary>单次钻取选中数据文本的最大字符预算。</summary>
        public const int MaxDataChars = 16 * 1024;

        private const int MaxConversationNameChars = 24;
        private const string NullToken = "(NULL)";

        private static readonly Regex ThinkBlock = new Regex(
            "<think>.*?</think>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex SqlFence = new Regex(
            @"```sql[ \t]*\r?\n(.*?)\r?\n?```",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        private static readonly Regex PlainFence = new Regex(
            @"```[ \t]*\r?\n(.*?)\r?\n?```",
            RegexOptions.Singleline);

        private static readonly Regex SqlStart = new Regex(
            @"^\s*(?:--|\/\*|select\b|with\b)",
            RegexOptions.IgnoreCase);

        /// <summary>根据列总数、选中单元格数及去重选中列数判定钻取选区模式。</summary>
        /// <param name="totalColumnCount">结果表总列数。</param>
        /// <param name="selectedCellCount">实际选中的单元格总数。</param>
        /// <param name="distinctSelectedColumnCount">选区覆盖的去重列数。</param>
        /// <returns>单格或覆盖全部列返回 <see cref="DrillDownSelectionMode.FullRow"/>，否则返回 <see cref="DrillDownSelectionMode.PartialColumns"/>。</returns>
        public static DrillDownSelectionMode DetermineSelectionMode(
            int totalColumnCount,
            int selectedCellCount,
            int distinctSelectedColumnCount)
        {
            if (selectedCellCount <= 1) return DrillDownSelectionMode.FullRow;
            if (totalColumnCount > 0 && distinctSelectedColumnCount >= totalColumnCount)
                return DrillDownSelectionMode.FullRow;
            return DrillDownSelectionMode.PartialColumns;
        }

        /// <summary>生成钻取独立对话的标题，形如「钻取明细：来源名」。</summary>
        /// <param name="sourceName">来源查询页签名或工作表名。</param>
        /// <returns>清理换行并限长后的对话标题。</returns>
        public static string BuildConversationTitle(string sourceName)
        {
            string baseName = StripSqlExtension(NormalizeSingleLine(sourceName));
            if (baseName.Length == 0) baseName = "未命名";
            if (baseName.Length > MaxConversationNameChars)
                baseName = AiNameSuggestionService.Truncate(baseName, MaxConversationNameChars) + "…";
            return "钻取明细：" + baseName;
        }

        /// <summary>生成新建明细查询页签名称，遇重名时依次追加数字后缀。</summary>
        /// <param name="sourceName">来源查询页签名或工作表名。</param>
        /// <param name="existingTabNames">当前已打开页签名称集合。</param>
        /// <returns>不与已有页签重名的查询页签名称。</returns>
        public static string BuildTabName(string sourceName, IEnumerable<string> existingTabNames)
        {
            string baseName = StripSqlExtension(NormalizeSingleLine(sourceName));
            if (baseName.Length == 0) baseName = "查询";
            string candidate = "钻取明细_" + baseName;

            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingTabNames != null)
            {
                foreach (string name in existingTabNames)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                        used.Add(name.Trim());
                }
            }

            if (!used.Contains(candidate)) return candidate;
            int index = 2;
            while (used.Contains(candidate + index))
                index++;
            return candidate + index;
        }

        /// <summary>生成展示在 AI 对话框中的简明中文用户提问文本。</summary>
        /// <param name="context">钻取上下文。</param>
        /// <returns>可读的用户消息正文。</returns>
        public static string BuildUserQuestion(DrillDownContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            string source = string.IsNullOrWhiteSpace(context.SourceName) ? "当前结果" : context.SourceName.Trim();
            int rowCount = context.TotalSelectedRowCount > 0
                ? context.TotalSelectedRowCount
                : (context.Rows == null ? 0 : context.Rows.Count);
            StringBuilder builder = new StringBuilder();
            builder.Append("请根据「").Append(source).Append("」的原始 SQL 和当前选中的 ")
                .Append(rowCount).Append(" 行数据，生成对应的明细查询 SQL。");

            if (context.SelectionMode == DrillDownSelectionMode.PartialColumns)
            {
                List<string> cols = DistinctSelectedColumnNames(context.SelectedCells);
                if (cols.Count > 0)
                    builder.Append("选区重点列：").Append(string.Join("、", cols)).Append("。");
            }
            else if (context.FocusedCell != null && !string.IsNullOrWhiteSpace(context.FocusedCell.ColumnName))
            {
                builder.Append("当前聚焦列：").Append(context.FocusedCell.ColumnName)
                    .Append(" = ").Append(FormatCellValue(context.FocusedCell.Value)).Append("。");
            }

            return builder.ToString();
        }

        /// <summary>格式化选中数据行、标题行（含可用注释）及选区标注，供 AI 引用。</summary>
        /// <param name="context">钻取上下文。</param>
        /// <returns>受行数与字符预算限制的结构化文本。</returns>
        public static string FormatSelectedData(DrillDownContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            StringBuilder builder = new StringBuilder();

            builder.Append("选区模式：");
            builder.AppendLine(context.SelectionMode == DrillDownSelectionMode.PartialColumns
                ? "PartialColumns（用户刻意框选了部分列，优先按框选维度列过滤；若框选列均为纯指标列，则结合同行分组维度与指标条件）"
                : "FullRow（单格或整行选择，按选中行的分组维度过滤；若聚焦列是条件聚合指标列，请一并带入该指标的筛选条件）");

            if (context.FocusedCell != null && !string.IsNullOrWhiteSpace(context.FocusedCell.ColumnName))
            {
                builder.Append("当前聚焦单元格：")
                    .Append(context.FocusedCell.ColumnName)
                    .Append(" = ")
                    .AppendLine(FormatCellValue(context.FocusedCell.Value));
            }

            if (context.SelectedCells != null && context.SelectedCells.Count > 0)
            {
                List<string> selectedCols = DistinctSelectedColumnNames(context.SelectedCells);
                if (selectedCols.Count > 0)
                {
                    builder.Append("实际框选列：");
                    builder.AppendLine(string.Join("、", selectedCols));
                }
            }

            builder.AppendLine();
            IReadOnlyList<DrillDownColumn> columns = context.Columns ?? new DrillDownColumn[0];
            IReadOnlyList<DrillDownRow> rows = context.Rows ?? new DrillDownRow[0];

            if (columns.Count > 0)
            {
                builder.Append("行号");
                for (int i = 0; i < columns.Count; i++)
                {
                    builder.Append('\t');
                    builder.Append(FormatHeaderCell(columns[i]));
                }
                builder.AppendLine();
            }

            int totalSelected = context.TotalSelectedRowCount > 0 ? context.TotalSelectedRowCount : rows.Count;
            int rowsToEmit = Math.Min(rows.Count, MaxRows);
            int emitted = 0;
            bool truncatedByChars = false;

            for (int r = 0; r < rowsToEmit; r++)
            {
                DrillDownRow row = rows[r];
                if (row == null) continue;
                StringBuilder line = new StringBuilder();
                line.Append(string.IsNullOrWhiteSpace(row.RowLabel) ? (r + 1).ToString() : NormalizeCellText(row.RowLabel));
                int valueCount = row.Values == null ? 0 : row.Values.Count;
                for (int c = 0; c < valueCount; c++)
                {
                    line.Append('\t');
                    line.Append(FormatCellValue(row.Values[c]));
                }
                string rowText = line.ToString();
                if (builder.Length + rowText.Length + 2 > MaxDataChars)
                {
                    truncatedByChars = true;
                    break;
                }
                builder.AppendLine(rowText);
                emitted++;
            }

            if (truncatedByChars || emitted < totalSelected)
            {
                builder.Append("（选中数据已截断，共选中 ").Append(totalSelected)
                    .Append(" 行，以上仅展示前 ").Append(emitted).Append(" 行。）");
            }

            return builder.ToString().TrimEnd();
        }

        /// <summary>组合基础系统提示词与钻取明细专用规则。</summary>
        /// <param name="modelDisplayName">模型配置显示名。</param>
        /// <param name="modelId">子型号。</param>
        /// <param name="thinkingDisplay">思考强度展示名。</param>
        /// <returns>完整系统提示词。</returns>
        public static string ComposeSystemText(string modelDisplayName, string modelId, string thinkingDisplay)
        {
            string baseSystem = AiPrompt.SystemText(modelDisplayName, modelId, thinkingDisplay);
            string rules = AiPrompt.DrillDownRules();
            if (string.IsNullOrWhiteSpace(rules)) return baseSystem;
            return baseSystem + "\r\n\r\n" + rules;
        }

        /// <summary>从模型回复中提取首个可执行的 SQL 代码块。</summary>
        /// <param name="assistantReply">模型原始回复正文。</param>
        /// <param name="sql">成功时返回去首尾空白并统一为 CRLF 的 SQL；失败为空串。</param>
        /// <returns>提取到有效 SQL 块返回 true，否则返回 false。</returns>
        public static bool TryExtractSqlBlock(string assistantReply, out string sql)
        {
            sql = string.Empty;
            if (string.IsNullOrWhiteSpace(assistantReply)) return false;
            string cleaned = ThinkBlock.Replace(assistantReply, string.Empty);

            Match sqlMatch = SqlFence.Match(cleaned);
            if (sqlMatch.Success)
            {
                string body = NormalizeSql(sqlMatch.Groups[1].Value);
                if (body.Length > 0)
                {
                    sql = body;
                    return true;
                }
            }

            MatchCollection plainMatches = PlainFence.Matches(cleaned);
            if (plainMatches.Count == 1)
            {
                string body = NormalizeSql(plainMatches[0].Groups[1].Value);
                if (body.Length > 0 && SqlStart.IsMatch(body))
                {
                    sql = body;
                    return true;
                }
            }

            return false;
        }

        private static string FormatHeaderCell(DrillDownColumn column)
        {
            if (column == null) return string.Empty;
            string name = NormalizeCellText(column.Name);
            string comment = NormalizeCellText(column.Comment);
            if (comment.Length == 0) return name;
            return name + "(" + comment + ")";
        }

        private static string FormatCellValue(string value)
        {
            if (value == null) return NullToken;
            string text = NormalizeCellText(value);
            return text.Length == 0 ? NullToken : text;
        }

        private static string NormalizeCellText(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        }

        private static string NormalizeSingleLine(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static string StripSqlExtension(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            if (name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - 4).Trim();
            return name;
        }

        private static List<string> DistinctSelectedColumnNames(IReadOnlyList<DrillDownSelectedCell> cells)
        {
            List<string> result = new List<string>();
            if (cells == null) return result;
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DrillDownSelectedCell cell in cells.OrderBy(item => item == null ? int.MaxValue : item.ColumnIndex))
            {
                if (cell == null || string.IsNullOrWhiteSpace(cell.ColumnName)) continue;
                string name = cell.ColumnName.Trim();
                if (seen.Add(name)) result.Add(name);
            }
            return result;
        }

        private static string NormalizeSql(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            return raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim().Replace("\n", "\r\n");
        }
    }
}
