using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DB2Sheet.Contracts;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>注册并按键名查找应用支持的设置定义。</summary>
    /// <remarks>
    /// 注册通常只发生在启动阶段；该类型本身不提供并发注册保护。
    /// <see cref="GetAll"/> 先按分类，再按 <see cref="SettingDefinition.SortOrder"/>，序号相同再按显示名。
    /// </remarks>
    public sealed class SettingsRegistry : ISettingsRegistry
    {
        private readonly Dictionary<string, SettingDefinition> _definitions =
            new Dictionary<string, SettingDefinition>(StringComparer.OrdinalIgnoreCase);

        /// <inheritdoc/>
        public IReadOnlyList<SettingDefinition> GetAll()
        {
            return _definitions.Values
                .OrderBy(definition => definition.Category)
                .ThenBy(definition => definition.SortOrder)
                .ThenBy(definition => definition.DisplayName)
                .ToList()
                .AsReadOnly();
        }

        /// <inheritdoc/>
        public SettingDefinition GetByKey(string key)
        {
            _definitions.TryGetValue(key ?? string.Empty, out SettingDefinition definition);
            return definition;
        }

        /// <inheritdoc/>
        public void Register(SettingDefinition definition)
        {
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }

            if (_definitions.ContainsKey(definition.Key))
            {
                throw new InvalidOperationException("设置项已注册：" + definition.Key);
            }

            _definitions.Add(definition.Key, definition);
        }

        /// <summary>创建并注册插件当前支持的全部默认设置。</summary>
        /// <returns>可直接传给设置存储和设置窗体的注册表。</returns>
        public static SettingsRegistry CreateDefault()
        {
            SettingsRegistry registry = new SettingsRegistry();
            registry.Register(CoreSettings.MaxPreviewRows);
            registry.Register(CoreSettings.AutoCountTruncatedPreview);
            registry.Register(CoreSettings.MaxExportRows);
            registry.Register(CoreSettings.BatchMode);
            registry.Register(CoreSettings.MaxParallelism);
            registry.Register(CoreSettings.QueryTimeoutSeconds);
            registry.Register(CoreSettings.ResultBlockSize);
            registry.Register(CoreSettings.ActiveConnectionId);
            registry.Register(CoreSettings.QuerySchemeFolders);
            registry.Register(CoreSettings.QuerySchemeExpanded);
            registry.Register(CoreSettings.QueryConnectionTreeExpanded);
            registry.Register(CoreSettings.RefreshConnectionTreeExpanded);
            registry.Register(CoreSettings.WorkspaceSplitRatio);
            registry.Register(CoreSettings.QuerySidebarVisible);
            registry.Register(CoreSettings.QueryResultSplitRatio);
            registry.Register(CoreSettings.RefreshSplitRatio);
            registry.Register(CoreSettings.FormBounds);
            registry.Register(CoreSettings.ExcelIncludeComments);
            registry.Register(CoreSettings.ExcelIncludeDataTypes);
            registry.Register(CoreSettings.ExcelSaveSql);
            registry.Register(CoreSettings.AiChatSplitRatio);
            registry.Register(CoreSettings.AiComposerInputHeight);
            registry.Register(CoreSettings.AiChatVisible);
            registry.Register(CoreSettings.AiModelChoice);
            registry.Register(CoreSettings.AiThinkingChoice);
            registry.Register(CoreSettings.AiSkillChoice);
            registry.Register(CoreSettings.AiNamingModelChoice);
            registry.Register(CoreSettings.CompletionIncludeComments);
            registry.Register(CoreSettings.PromptUpdateOnExit);
            registry.Register(CoreSettings.SkippedUpdateVersion);
            return registry;
        }
    }

    /// <summary>集中定义核心功能使用的强类型设置项和约束。</summary>
    /// <remarks>键名会持久化到设置文件，修改时需要考虑旧版本兼容性。</remarks>
    public static class CoreSettings
    {
        private const int ExcelMaximumDataRows = 1048575;

        public static readonly SettingDefinition<int> MaxPreviewRows = Integer(
            "query.maxPreviewRows", "预览最大行数", "查询", 100, 1, 100000);

        /// <summary>预览结果达到上限被截断时，是否在后台自动统计完整查询的总行数。</summary>
        public static readonly SettingDefinition<bool> AutoCountTruncatedPreview = Flag(
            "query.autoCountTruncatedPreview", "截断时自动统计总行数", false, 0, "查询");

        public static readonly SettingDefinition<int> MaxExportRows = Integer(
            "excel.maxExportRows", "导入Excel最大行数", "Excel", 100000, 1, ExcelMaximumDataRows);

        public static readonly SettingDefinition<BatchExecutionMode> BatchMode =
            new SettingDefinition<BatchExecutionMode>(
                "batch.mode", "批量执行模式", "批量",
                BatchExecutionMode.Parallel,
                value => Tuple.Create(Enum.TryParse(value, true, out BatchExecutionMode parsed), parsed));

        public static readonly SettingDefinition<int> MaxParallelism = Integer(
            "batch.maxParallelism", "最大并发数", "批量", 5, 1, 32);

        public static readonly SettingDefinition<int> QueryTimeoutSeconds = Integer(
            "query.timeoutSeconds", "查询超时（秒）", "查询", 30, 1, 86400);

        public static readonly SettingDefinition<int> ResultBlockSize = Integer(
            "query.resultBlockSize", "结果分块行数", "查询", 10000, 100, 20000);

        public static readonly SettingDefinition<string> ActiveConnectionId =
            new SettingDefinition<string>(
                "session.activeConnectionId", "当前连接", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>SQL 文件树的根文件夹。多项用换行分隔。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> QuerySchemeFolders =
            new SettingDefinition<string>(
                "session.querySchemeFolders", "SQL 文件文件夹", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>SQL 文件树已展开的文件夹。多项用换行分隔。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> QuerySchemeExpanded =
            new SettingDefinition<string>(
                "session.querySchemeExpanded", "SQL 文件树展开", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>SQL 查询窗连接树已展开的节点。多项用换行分隔。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> QueryConnectionTreeExpanded =
            new SettingDefinition<string>(
                "session.queryConnectionTreeExpanded", "查询连接树展开", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>批量刷新窗连接树已展开的节点。多项用换行分隔。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> RefreshConnectionTreeExpanded =
            new SettingDefinition<string>(
                "session.refreshConnectionTreeExpanded", "批量刷新连接树展开", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        public static readonly SettingDefinition<int> WorkspaceSplitRatio = Integer(
            "session.workspaceSplitRatio", "左右分栏比例", "会话", 0, 0, 999);

        /// <summary>SQL 查询窗左栏（数据库连接与 SQL 文件）是否展开。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> QuerySidebarVisible = Flag(
            "session.querySidebarVisible", "查询左栏展开", true, 0, "会话");

        /// <summary>查询窗编辑区与结果预览的高度千分比。0 表示还没拖过，展开时用 1:1。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<int> QueryResultSplitRatio = Integer(
            "session.queryResultSplitRatio", "查询预览高度比例", "会话", 0, 0, 999);

        public static readonly SettingDefinition<int> RefreshSplitRatio = Integer(
            "session.refreshSplitRatio", "批量刷新分栏比例", "会话", 0, 0, 999);

        public static readonly SettingDefinition<string> FormBounds =
            new SettingDefinition<string>(
                "session.formBounds", "窗体尺寸", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>交互写入与预览导出共用的注释行选项。确认时保存，不影响批量刷新，不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> ExcelIncludeComments = Flag(
            "session.excelIncludeComments", "附带注释", false, 0, "会话");

        /// <summary>交互写入与预览导出共用的类型行选项。确认时保存，不影响批量刷新，不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> ExcelIncludeDataTypes = Flag(
            "session.excelIncludeDataTypes", "附带数据类型", false, 0, "会话");

        /// <summary>交互写入时是否同时保存 SQL。确认时保存，预览导出不改变此项，不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> ExcelSaveSql = Flag(
            "session.excelSaveSql", "同时保存 SQL", false, 0, "会话");

        /// <summary>SQL 查询窗右侧 AI 栏宽度占该栏所在区域的千分比。0 表示用户还没拖过，展开时对话栏为当时 SQL 列的 2/3。</summary>
        public static readonly SettingDefinition<int> AiChatSplitRatio = Integer(
            "session.aiChatSplitRatio", "AI 对话栏宽度比例", "会话", 0, 0, 999);

        /// <summary>AI 对话输入框高度，单位是像素。用户拖过才偏离默认。不出现在参数设置里。上限只拒绝明显无效的数字，界面上能拖到当前对话栏放得下为止。</summary>
        public static readonly SettingDefinition<int> AiComposerInputHeight = Integer(
            "session.aiComposerInputHeight", "AI 输入框高度", "会话", 72, 48, 16384);

        /// <summary>对话里上次选中的账号和子型号，形如「账号标识|型号」。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> AiModelChoice =
            new SettingDefinition<string>(
                "session.aiModelChoice", "AI 型号选择", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>AI 对话里上次选中的思考强度，不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> AiThinkingChoice =
            new SettingDefinition<string>(
                "session.aiThinkingLevel", "AI 思考强度", "会话", AiThinkingLevels.Automatic,
                value =>
                {
                    string normalized = AiThinkingLevels.Normalize(value);
                    bool valid = string.IsNullOrWhiteSpace(value)
                        || string.Equals(value, AiThinkingLevels.Automatic, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, AiThinkingLevels.Low, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, AiThinkingLevels.Medium, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(value, AiThinkingLevels.High, StringComparison.OrdinalIgnoreCase);
                    return Tuple.Create(valid, normalized);
                });

        /// <summary>对话里上次勾选的 Skill。多项用竖线分隔，一条都没勾时为空。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> AiSkillChoice =
            new SettingDefinition<string>(
                "session.aiSkillChoice", "AI Skill 勾选", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>命名建议上次选用的「配置ID|型号」，与对话栏型号选择相互独立。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> AiNamingModelChoice =
            new SettingDefinition<string>(
                "session.aiNamingModelChoice", "AI 命名建议型号", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>SQL 查询窗右侧 AI 栏是否展开。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> AiChatVisible =
            new SettingDefinition<bool>(
                "session.aiChatVisible", "AI 对话展开", "会话", false,
                value =>
                {
                    bool succeeded = bool.TryParse(value, out bool parsed);
                    return Tuple.Create(succeeded, parsed);
                });

        /// <summary>SQL 补全插入字段时是否附带行尾注释。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<bool> CompletionIncludeComments = Flag(
            "session.completionIncludeComments", "补全附带字段注释", true, 0, "会话");

        /// <summary>关闭退出 Excel 或 WPS 时，若已检测到新版本是否弹窗提醒。</summary>
        public static readonly SettingDefinition<bool> PromptUpdateOnExit = Flag(
            "update.promptOnExit", "退出时提醒新版本", true, 0, "常规");

        /// <summary>用户在退出更新提醒中选择跳过的版本号（不含前缀 v）。不出现在参数设置里。</summary>
        public static readonly SettingDefinition<string> SkippedUpdateVersion =
            new SettingDefinition<string>(
                "session.skippedUpdateVersion", "已跳过提醒的版本", "会话", string.Empty,
                value => Tuple.Create(true, value ?? string.Empty));

        /// <summary>创建布尔设置，允许会话偏好复用相同的解析规则而不加入参数页。</summary>
        private static SettingDefinition<bool> Flag(
            string key, string displayName, bool defaultValue, int sortOrder, string category)
        {
            return new SettingDefinition<bool>(
                key,
                displayName,
                category,
                defaultValue,
                value =>
                {
                    if (!bool.TryParse(value, out bool parsed))
                        return Tuple.Create(false, defaultValue);
                    return Tuple.Create(true, parsed);
                },
                sortOrder: sortOrder);
        }

        private static SettingDefinition<int> Integer(
            string key, string displayName, string category, int defaultValue, int minimum, int maximum)
        {
            return new SettingDefinition<int>(
                key,
                displayName,
                category,
                defaultValue,
                value =>
                {
                    bool succeeded = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed);
                    return Tuple.Create(succeeded, parsed);
                },
                value => value >= minimum && value <= maximum);
        }
    }
}
