using System;
using System.Collections.Generic;
using DB2Sheet.Excel;
using DB2Sheet.Models;

namespace DB2Sheet.UI.BatchRefresh
{
    /// <summary>任务行用于批量规划的参数快照。</summary>
    internal sealed class OptionRowSnapshot
    {
        /// <summary>创建任务参数快照。</summary>
        /// <param name="rowIndex">表格零基行索引。</param>
        /// <param name="task">当前任务定义。</param>
        /// <param name="currentValues">按参数列顺序排列的当前显示值数组。</param>
        public OptionRowSnapshot(int rowIndex, RefreshTaskDefinition task, string[] currentValues)
        {
            RowIndex = rowIndex;
            Task = task ?? throw new ArgumentNullException(nameof(task));
            CurrentValues = currentValues ?? throw new ArgumentNullException(nameof(currentValues));
        }

        /// <summary>获取表格零基行索引。</summary>
        public int RowIndex { get; }

        /// <summary>获取当前任务定义。</summary>
        public RefreshTaskDefinition Task { get; }

        /// <summary>获取按参数列顺序排列的当前显示值数组。</summary>
        public string[] CurrentValues { get; }
    }

    /// <summary>单个任务首行参数的待写回变更。</summary>
    internal sealed class OptionRowChange
    {
        /// <summary>创建单行变更记录。</summary>
        public OptionRowChange(
            int rowIndex,
            int sourceColumn,
            string targetSheetName,
            string previousHeaderText,
            string newHeaderText,
            SqlSheetHeader newHeader)
        {
            RowIndex = rowIndex;
            SourceColumn = sourceColumn;
            TargetSheetName = targetSheetName ?? string.Empty;
            PreviousHeaderText = previousHeaderText ?? string.Empty;
            NewHeaderText = newHeaderText ?? string.Empty;
            NewHeader = newHeader ?? throw new ArgumentNullException(nameof(newHeader));
        }

        /// <summary>获取表格零基行索引。</summary>
        public int RowIndex { get; }

        /// <summary>获取 SQL 页中的 1 基源列号。</summary>
        public int SourceColumn { get; }

        /// <summary>获取目标表名。</summary>
        public string TargetSheetName { get; }

        /// <summary>获取变更前的首行完整文本。</summary>
        public string PreviousHeaderText { get; }

        /// <summary>获取变更后的首行完整文本。</summary>
        public string NewHeaderText { get; }

        /// <summary>获取变更后的首行解析结果。</summary>
        public SqlSheetHeader NewHeader { get; }
    }

    /// <summary>批量参数变更的预校验与规划结果。</summary>
    internal sealed class OptionPlanResult
    {
        private OptionPlanResult(bool succeeded, string errorMessage, IReadOnlyList<OptionRowChange> changes)
        {
            Succeeded = succeeded;
            ErrorMessage = errorMessage ?? string.Empty;
            Changes = changes;
        }

        /// <summary>获取预校验是否全部通过。</summary>
        public bool Succeeded { get; }

        /// <summary>获取预校验失败说明；成功时为空。</summary>
        public string ErrorMessage { get; }

        /// <summary>获取实际需要写回的变更列表（已跳过无变化行）。</summary>
        public IReadOnlyList<OptionRowChange> Changes { get; }

        /// <summary>创建成功结果。</summary>
        public static OptionPlanResult Success(IReadOnlyList<OptionRowChange> changes)
        {
            return new OptionPlanResult(true, string.Empty, changes ?? Array.Empty<OptionRowChange>());
        }

        /// <summary>创建失败结果。</summary>
        public static OptionPlanResult Failure(string errorMessage)
        {
            return new OptionPlanResult(false, errorMessage ?? string.Empty, Array.Empty<OptionRowChange>());
        }
    }

    /// <summary>单个任务的撤销快照项。</summary>
    internal sealed class OptionUndoItem
    {
        /// <summary>创建撤销快照项。</summary>
        public OptionUndoItem(int sourceColumn, string targetSheetName, string previousHeaderText)
        {
            SourceColumn = sourceColumn;
            TargetSheetName = targetSheetName ?? string.Empty;
            PreviousHeaderText = previousHeaderText ?? string.Empty;
        }

        /// <summary>获取 SQL 页 1 基源列号。</summary>
        public int SourceColumn { get; }

        /// <summary>获取目标表名。</summary>
        public string TargetSheetName { get; }

        /// <summary>获取写回前的完整首行文本。</summary>
        public string PreviousHeaderText { get; }
    }

    /// <summary>单步可撤销参数修改记录。</summary>
    internal sealed class OptionUndoEntry
    {
        /// <summary>创建撤销步骤。</summary>
        public OptionUndoEntry(string description, IReadOnlyList<OptionUndoItem> items)
        {
            Description = description ?? string.Empty;
            Items = items ?? Array.Empty<OptionUndoItem>();
        }

        /// <summary>获取操作描述。</summary>
        public string Description { get; }

        /// <summary>获取本步修改的任务快照集合。</summary>
        public IReadOnlyList<OptionUndoItem> Items { get; }
    }

    /// <summary>有界的窗体内参数修改撤销栈；重扫 SQL 页时清空以防覆盖外部修改。</summary>
    internal sealed class OptionEditUndoStack
    {
        /// <summary>默认最大撤销步数。</summary>
        public const int DefaultCapacity = 20;

        private readonly int _capacity;
        private readonly List<OptionUndoEntry> _entries = new List<OptionUndoEntry>();

        /// <summary>创建指定容量的撤销栈。</summary>
        /// <param name="capacity">最大保留步数，至少为 1。</param>
        public OptionEditUndoStack(int capacity = DefaultCapacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
            _capacity = capacity;
        }

        /// <summary>获取当前可撤销的步数。</summary>
        public int Count => _entries.Count;

        /// <summary>压入一步修改；空批次不入栈，超出上限时丢弃最早一步。</summary>
        public void Push(OptionUndoEntry entry)
        {
            if (entry == null || entry.Items == null || entry.Items.Count == 0) return;
            if (_entries.Count >= _capacity)
                _entries.RemoveAt(0);
            _entries.Add(entry);
        }

        /// <summary>弹出最近一步修改。</summary>
        public bool TryPop(out OptionUndoEntry entry)
        {
            if (_entries.Count == 0)
            {
                entry = null;
                return false;
            }

            int last = _entries.Count - 1;
            entry = _entries[last];
            _entries.RemoveAt(last);
            return true;
        }

        /// <summary>清空全部撤销历史。</summary>
        public void Clear()
        {
            _entries.Clear();
        }
    }

    /// <summary>批量刷新参数的默认值、批量变更预校验与有界撤销栈纯逻辑。</summary>
    /// <remarks>不依赖 WinForms 或 Excel COM，便于隔离单元测试直接覆盖所有边界。</remarks>
    internal static class SheetRefreshOptionBatch
    {
        /// <summary>判断是否为三个已知布尔参数之一。</summary>
        public static bool IsBooleanOption(string key)
        {
            return key == SqlSheetHeader.IncludeCommentsKey
                || key == SqlSheetHeader.IncludeDataTypesKey
                || key == SqlSheetHeader.ClearExtraColumnsKey;
        }

        /// <summary>返回参数的默认显示文本。</summary>
        public static string DefaultOptionDisplay(string key)
        {
            if (key == SqlSheetHeader.StartCellKey) return "A1";
            if (key == SqlSheetHeader.ClearExtraColumnsKey) return "是";
            if (key == SqlSheetHeader.IncludeCommentsKey) return "否";
            if (key == SqlSheetHeader.IncludeDataTypesKey) return "否";
            return string.Empty;
        }

        /// <summary>从任务定义读取指定参数键的界面显示值。</summary>
        public static string OptionDisplay(RefreshTaskDefinition task, string key)
        {
            if (task != null)
            {
                foreach (SqlSheetOption option in SqlSheetHeader.SplitOptions(task.OptionsText))
                {
                    if (!string.Equals(option.Key, key, StringComparison.Ordinal)) continue;
                    return option.Value ?? string.Empty;
                }
            }

            return DefaultOptionDisplay(key);
        }

        /// <summary>将各参数列的界面值拼装为紧凑的首行参数文本，已知默认值省略不写。</summary>
        public static string BuildOptionsText(IReadOnlyList<string> optionKeys, Func<string, string> valueAt)
        {
            if (optionKeys == null) throw new ArgumentNullException(nameof(optionKeys));
            if (valueAt == null) throw new ArgumentNullException(nameof(valueAt));

            List<string> parts = new List<string>();
            for (int i = 0; i < optionKeys.Count; i++)
            {
                string key = optionKeys[i];
                string value = (valueAt(key) ?? string.Empty).Trim();
                if (key == SqlSheetHeader.StartCellKey)
                {
                    if (value.Length == 0 || string.Equals(value, "A1", StringComparison.OrdinalIgnoreCase)) continue;
                    parts.Add(key + "=" + value);
                    continue;
                }

                if (key == SqlSheetHeader.ClearExtraColumnsKey)
                {
                    if (value.Length == 0 || value == "是") continue;
                    parts.Add(key + "=" + value);
                    continue;
                }

                if (key == SqlSheetHeader.IncludeCommentsKey || key == SqlSheetHeader.IncludeDataTypesKey)
                {
                    if (value.Length == 0 || value == "否") continue;
                    parts.Add(key + "=" + value);
                    continue;
                }

                if (value.Length > 0) parts.Add(key + "=" + value);
            }

            return string.Join(";", parts);
        }

        /// <summary>组合目标表名与参数文本为完整首行内容。</summary>
        public static string FormatHeaderText(string targetSheetName, string optionsText)
        {
            string sheet = targetSheetName ?? string.Empty;
            return string.IsNullOrEmpty(optionsText) ? sheet : sheet + "//" + optionsText;
        }

        /// <summary>规划按勾选任务或指定行集合应用批量参数覆写。</summary>
        public static OptionPlanResult PlanBatchChange(
            IReadOnlyList<OptionRowSnapshot> targets,
            IReadOnlyList<string> optionKeys,
            IReadOnlyDictionary<string, string> overrides)
        {
            if (targets == null) throw new ArgumentNullException(nameof(targets));
            if (optionKeys == null) throw new ArgumentNullException(nameof(optionKeys));
            if (overrides == null) throw new ArgumentNullException(nameof(overrides));
            if (targets.Count == 0 || overrides.Count == 0)
                return OptionPlanResult.Success(Array.Empty<OptionRowChange>());

            Dictionary<int, string> validatedByOptionIndex = new Dictionary<int, string>();
            foreach (KeyValuePair<string, string> pair in overrides)
            {
                int optionIndex = IndexOfOptionKey(optionKeys, pair.Key);
                if (optionIndex < 0)
                    return OptionPlanResult.Failure("参数列中不存在「" + pair.Key + "」。");

                if (!SqlSheetHeader.TryValidateOptionValue(pair.Key, pair.Value, out string normalized, out string error))
                    return OptionPlanResult.Failure(error);

                validatedByOptionIndex[optionIndex] = normalized;
            }

            List<OptionRowChange> changes = new List<OptionRowChange>();
            foreach (OptionRowSnapshot snapshot in targets)
            {
                string[] updatedValues = new string[optionKeys.Count];
                Array.Copy(snapshot.CurrentValues, updatedValues, Math.Min(snapshot.CurrentValues.Length, updatedValues.Length));
                foreach (KeyValuePair<int, string> pair in validatedByOptionIndex)
                    updatedValues[pair.Key] = pair.Value;

                OptionRowChange change = BuildRowChange(snapshot, optionKeys, updatedValues);
                if (change != null) changes.Add(change);
            }

            return OptionPlanResult.Success(changes);
        }

        private static OptionRowChange BuildRowChange(
            OptionRowSnapshot snapshot,
            IReadOnlyList<string> optionKeys,
            string[] updatedValues)
        {
            string optionsText = BuildOptionsText(optionKeys, key =>
            {
                int idx = IndexOfOptionKey(optionKeys, key);
                return idx >= 0 && idx < updatedValues.Length ? updatedValues[idx] : string.Empty;
            });

            SqlSheetHeader newHeader = SqlSheetHeader.ParseOptions(snapshot.Task.TargetSheetName, optionsText);
            string previousHeader = FormatHeaderText(snapshot.Task.TargetSheetName, snapshot.Task.OptionsText);
            if (string.Equals(previousHeader, newHeader.HeaderText, StringComparison.Ordinal))
                return null;

            return new OptionRowChange(
                snapshot.RowIndex,
                snapshot.Task.SourceColumn,
                snapshot.Task.TargetSheetName,
                previousHeader,
                newHeader.HeaderText,
                newHeader);
        }

        private static int IndexOfOptionKey(IReadOnlyList<string> keys, string target)
        {
            for (int i = 0; i < keys.Count; i++)
                if (string.Equals(keys[i], target, StringComparison.Ordinal)) return i;
            return -1;
        }
    }
}
