using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DB2Sheet.UI.Shared.Presentation
{
    /// <summary>集中定义所有用户可见品牌名称、版本展示和公共 UI 字体。</summary>
    /// <remarks>
    /// 更换插件展示名称时修改 <see cref="DisplayName"/> 即可。程序集名、持久化目录和 Ribbon 控件 ID 是独立的技术标识。
    /// 连接编辑窗的类型标题、类型介绍、框下说明、悬停和空框提示，以及参数设置窗的框下说明，也放在此处。
    /// </remarks>
    internal static class AppPresentation
    {
        public const string DisplayName = "db-to-excel";
        /// <summary>SQL 编辑窗体及 Ribbon 入口的用户可见标题；技术标识和窗口记忆键独立保持不变。</summary>
        public const string SqlEditorTitle = "SQL 编辑";
        public const string IconResourceName = "DB2Sheet.Resources.rocket.ico";
        /// <summary>功能窗体首次打开期间展示的横幅嵌入资源名。</summary>
        public const string OpeningBannerResourceName = "DB2Sheet.Resources.banner_opening.png";
        public const string DefaultFontName = "Microsoft YaHei UI";
        public const float DefaultFontSize = 9F;

        /// <summary>查询和批量刷新命令按钮的共享字号，不影响原生下拉菜单和编辑器。</summary>
        public const float CommandButtonFontSize = 10F;

        /// <summary>设置中心的导航、操作和草稿确认文案；技术分类标识不用于展示。</summary>
        public const string SettingsButtonText = "设置";
        public const string SettingsButtonTip = "打开设置\r\n管理数据库连接、查询、AI 和本地数据。";
        public const string SettingsSaveText = "保存";
        public const string SettingsDiscardText = "放弃修改";
        public const string SettingsDefaultsText = "恢复默认值";
        public const string SettingsInvalidValueFormat = "“{0}”的值无效或不符合约束。";
        public const string SettingsSaveFailedText = "保存失败。";
        public const string SettingsSavedText = "已保存。";
        public const string SettingsDefaultsConfirmation = "恢复本页默认值？点击保存后才会生效，不影响其他页面。";
        public const string SettingsDefaultsAppliedText = "已恢复默认值，请点击“保存”应用。";
        public const string SettingsParametersTitle = "参数设置";
        public const string SettingsReturnText = "返回编辑";
        public const string SettingsUnsavedFormat = "以下页面有未保存的修改：{0}。\r\n放弃后，已生效的管理操作不会撤销。";
        public const string SettingsBusyText = "当前操作尚未结束，请完成或取消操作后再关闭设置。";
        public const string AiModelDiscardDraftConfirmation = "当前模型有未保存的输入，是否放弃修改并切换配置？";
        public const string SettingsLocalDataTitle = "本地保存路径";
        public const string SettingsConnectionProfilesCardTitle = "连接方案";

        /// <summary>返回连接方案行内操作链接的悬浮说明。第一行是操作名，换行后写影响范围。</summary>
        /// <param name="action">0 编辑，1 复制，2 删除。</param>
        /// <returns>该链接的悬浮说明；未知序号返回空字符串。</returns>
        public static string ConnectionOperationTip(int action)
        {
            switch (action)
            {
                case 0:
                    return "编辑\r\n修改连接信息。测试成功后可保存，保存后立即生效。";
                case 1:
                    return "复制\r\n立即创建连接副本。";
                case 2:
                    return "删除\r\n确认后立即删除。";
                default:
                    return string.Empty;
            }
        }

        public const string SettingsAiModelListCardTitle = "配置列表";
        public const string SettingsAiModelDetailsCardTitle = "配置详情";
        public const string SettingsAiModelParametersCardTitle = "连接参数";
        public const string SettingsAiModelModelsCardTitle = "模型型号";
        public const string SettingsAiSkillListCardTitle = "Skill 列表";
        public const string SettingsAiSkillBodyCardTitle = "只读正文";
        public const string SettingsJavaPathCardTitle = "Java 环境";
        /// <summary>JDBC 环境卡片的操作、候选状态与配置指引文案。</summary>
        public const string JdbcBrowseText = "浏览…";
        public const string JdbcDetectText = "检测 Java";
        public const string JdbcDownloadText = "打开 JDK 下载页";
        public const string JdbcPathLabelText = "java.exe";
        public const string JdbcPathUnverifiedText = "当前路径尚未检测；选择或检测后需点击保存。";
        public const string JdbcEmptyPathText = "尚未指定 Java，可检测本机或选择 java.exe。";
        /// <summary>首次显示后自动快速检查时显示的中性状态。</summary>
        public const string JdbcAutoCheckingText = "正在快速检查本机 Java…";
        /// <summary>自动检查成功但尚未保存时的标题。路径框保持原样，只在状态里写出实际路径。</summary>
        public const string JdbcEnvironmentReadyText = "Java 环境可用，无需重复配置。";
        /// <summary>已找到候选但本机没有可用 Java 时的说明。</summary>
        public const string JdbcNoJavaText = "未检测到可用的 Java。请安装 JDK 8 或更高版本，或浏览指定 java.exe。";
        /// <summary>已定位文件但无法运行或读不到版本时的说明。{0} 是文件路径。</summary>
        public const string JdbcUnusableFormat = "已找到 {0}，但无法运行或读取版本。请确认它是可用的 java.exe。";
        /// <summary>路径框为空时，状态里说明实际会使用的路径。</summary>
        public const string JdbcWillUsePathFormat = "将使用：{0}";
        /// <summary>路径框已有值时，状态里说明实际解析到的路径。</summary>
        public const string JdbcActualPathFormat = "实际路径：{0}";
        /// <summary>手动检测得到不同候选、尚未保存时追加在状态后的说明。</summary>
        public const string JdbcCandidateNotSavedText = "尚未保存，点击保存后才生效。";
        /// <summary>保存了尚未验证的路径时显示的中性状态，不能冒充检测成功。</summary>
        public const string JdbcSavedUnverifiedText = "已保存，尚未验证。";
        /// <summary>成功状态中说明 JDBC 驱动仍属于连接方案，环境检查不测试数据库。</summary>
        public const string JdbcDriverReminderText = "这里只检查 Java，数据库驱动请在连接中配置。";
        public const string JdbcGuideWhyTitle = "为什么需要 Java";
        public const string JdbcGuideWhyText = "通用连接（JDBC）需要 Java（JDK 8 或更高版本）；其他连接不需要。";
        public const string JdbcGuidePrepareTitle = "如何准备";
        public const string JdbcGuidePrepareText = "先检测 Java；未找到时，可选择 java.exe 或打开下载页自行安装。";
        public const string JdbcGuideSaveTitle = "配置与保存";
        public const string JdbcGuideSaveText = "确认路径后点击保存，检测本身不会保存。驱动和连接地址请在连接中填写。";
        /// <summary>Java 环境标题问号图标的悬浮提示，合并原配置指引内容。</summary>
        public static string JdbcGuideTip =>
            JdbcGuideWhyTitle + "\r\n" + JdbcGuideWhyText + "\r\n\r\n"
            + JdbcGuidePrepareTitle + "\r\n" + JdbcGuidePrepareText + "\r\n\r\n"
            + JdbcGuideSaveTitle + "\r\n" + JdbcGuideSaveText;
        public const string JdbcGuideTipAccessibleName = "Java 环境配置指引";
        public const string LocalDataCopyText = "复制路径";
        public const string LocalDataOpenText = "打开位置";
        public const string LocalDataListTitle = "路径清单";
        /// <summary>设置卡片内外留白及同级区块间距，由页面自身执行字体缩放。</summary>
        public const int SettingsCardPadding = 16;
        public const int SettingsCardGap = 14;
        /// <summary>设置宿主内容区的水平外边距。</summary>
        public const int SettingsContentPadding = 24;
        /// <summary>设置页头顶部、说明底部及卡片标题和操作栏的逻辑留白。</summary>
        public const int SettingsHeadingTop = 20;
        public const int SettingsDescriptionGap = 16;
        public const int SettingsCardHeadingGap = 10;
        public const int SettingsPageActionsGap = 12;
        /// <summary>设置导航的逻辑基准尺寸；宿主按最终文字与图标测量实际行高。</summary>
        public const int SettingsNavigationWidth = 196;
        public const int SettingsNavigationHeight = 36;
        public const int SettingsNavigationIconSize = 18;
        public const int SettingsNavigationIconLeft = 24;
        public const int SettingsNavigationTextLeft = 52;
        /// <summary>导航文字右侧的逻辑留白，宿主缩放后供列宽测量和按钮绘制共用。</summary>
        public const int SettingsNavigationTextRightPadding = 14;
        /// <summary>导航胶囊左右内缩、圆角半径与相邻项纵向间距（逻辑像素）。</summary>
        public const int SettingsNavigationPillInsetX = 10;
        public const int SettingsNavigationPillRadius = 6;
        public const int SettingsNavigationItemGap = 3;
        /// <summary>导航分组行、分隔线纵向间距和图文安全留白，不借用水平留白。</summary>
        public const int SettingsNavigationGroupHeight = 17;
        public const int SettingsNavigationSeparatorGap = 8;
        public const int SettingsNavigationVerticalPadding = 6;
        /// <summary>当前导航项竖标的逻辑宽度，绘制前由宿主缩放一次。</summary>
        public const int SettingsNavigationIndicatorWidth = 3;
        public const float SettingsNavigationFontSize = 9.5F;
        public const float SettingsHeadingFontSize = 14F;
        public const float SettingsCardHeadingFontSize = 9.5F;
        /// <summary>参数设置页字段标题列、紧凑输入宽度及问号图标尺寸（逻辑像素）。</summary>
        public const int SettingsParameterLabelWidth = 210;
        public const int SettingsParameterInputWidth = 220;
        public const int SettingsQuestionIconSize = 15;
        /// <summary>页头说明继承窗体正文字体；高对比度下使用正文色。</summary>
        public static Color SettingsPageDescriptionColor => SystemInformation.HighContrast ? SystemColors.ControlText : SystemColors.GrayText;
        /// <summary>设置左侧导航选中/悬停胶囊与前景强调色；高对比度下回退系统高亮色。</summary>
        public static Color SettingsNavigationSelectedBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : SelectionBackColor;
        public static Color SettingsNavigationHoverBackColor => SystemInformation.HighContrast
            ? SystemColors.ControlLight
            : WorkspaceAccentColor;
        public static Color SettingsNavigationSelectedForeColor => SystemInformation.HighContrast
            ? SystemColors.HighlightText
            : PrimaryBackColor;
        public static Color SettingsNavigationIndicatorColor => SystemInformation.HighContrast
            ? SystemColors.HighlightText
            : PrimaryBackColor;
        public const string ConnectionDiscardForJdbcSettingsConfirmation = "跳转到 JDBC 环境将关闭连接编辑并放弃未保存的修改，是否继续？";

        /// <summary>按稳定页面标识返回用户指定的导航名称。</summary>
        public static string SettingsPageTitle(string page)
        {
            switch (page)
            {
                case "Connections": return "数据库连接";
                case "JdbcEnvironment": return "JDBC环境";
                case "SqlQuery": return SettingsParametersTitle;
                case "AiModels": return "AI 模型";
                case "AiSkills": return "AI Skill";
                case "LocalData": return SettingsLocalDataTitle;
                case "About": return "关于";
                default: return SettingsButtonText;
            }
        }

        /// <summary>将原注册表分类映射到同一参数页中的区域标题。</summary>
        public static string SettingsSectionTitle(string category)
        {
            switch (category)
            {
                case "查询": return "查询执行与预览";
                case "Excel": return "Excel 结果写入";
                case "批量": return "SQL Sheet 批量执行";
                case "常规": return "常规与更新";
                default: return category;
            }
        }

        /// <summary>按页面标识返回标题下方的简短功能说明。</summary>
        /// <param name="page">设置页的稳定标识。</param>
        /// <returns>已知页面的功能说明；未知标识返回空字符串。</returns>
        public static string SettingsPageDescription(string page)
        {
            switch (page)
            {
                case "Connections": return "新建、编辑、复制或删除数据库连接方案。";
                case "JdbcEnvironment": return "配置并检测 JDBC 所需的本机 Java 环境；数据库驱动在连接方案中配置。";
                case "SqlQuery": return "设置查询执行、结果预览、导出与写入，以及 SQL Sheet 批量刷新。";
                case "AiModels": return "配置模型服务，检测并启用供 AI SQL 助手使用的模型。";
                case "AiSkills": return "导入和管理供 AI SQL 助手参考的业务说明、库表说明和 SQL 编写规则。";
                case "LocalData": return "查看、复制或打开插件数据和日志的本机保存位置。";
                case "About": return "查看插件版本、更新状态、本机环境和开源仓库。";
                default: return string.Empty;
            }
        }

        /// <summary>返回标题及左侧导航的悬停提示，保留操作细节与注意事项。</summary>
        public static string SettingsPageTip(string page)
        {
            switch (page)
            {
                case "Connections": return "数据库连接\r\n管理连接；新建、编辑、复制和删除成功后立即生效。";
                case "JdbcEnvironment": return "JDBC环境\r\n配置本机 Java。检测或选择路径后需保存；数据库驱动在连接中配置。";
                case "SqlQuery": return SettingsParametersTitle + "\r\n设置查询、结果写入和批量刷新。";
                case "AiModels": return SettingsPageTitle(page) + "\r\n配置并检测模型，勾选后保存。检测会实际调用模型，可能产生费用；通过仅表示本次基础聊天成功，不保证今后可用或支持手动思考强度。\r\n" + AiProtocolHelp;
                case "AiSkills": return SettingsPageTitle(page) + "\r\n导入写好的说明供模型阅读，能大幅提高生成SQL代码的准确性。";
                case "LocalData": return SettingsLocalDataTitle + "\r\n查看、复制或打开本地保存位置。";
                case "About": return "关于\r\n查看版本、本机环境和开源仓库。更新需自行下载安装。";
                default: return SettingsButtonTip;
            }
        }

        /// <summary>补全窗底部的一行读取状态；目录就绪时不显示。</summary>
        public const string CompletionNoConnection = "未选择连接，仅提示关键字";
        public const string CompletionNoDatabase = "未选择数据库，仅提示关键字";
        public const string CompletionNoProvider = "当前数据源不支持表和字段提示，仅提示关键字";
        public const string CompletionScopeFailed = "无法读取当前数据库，仅提示关键字";
        public const string CompletionLoadingObjects = "正在读取表和视图…";
        public const string CompletionLoadingColumns = "正在读取字段…";
        public const string CompletionObjectsFailed = "表和视图读取失败，可在左侧连接树刷新后重试";
        public const string CompletionColumnsFailed = "字段读取失败，可在左侧连接树刷新后重试";

        /// <summary>通用扁平圆角按钮的逻辑最小宽高，以及工具栏和行内紧凑按钮的最小高度。</summary>
        public const int ActionButtonWidth = 88;
        public const int ActionButtonHeight = 32;
        public const int CompactButtonHeight = 28;

        /// <summary>全部窗体共用的主色（rgb(18, 150, 219)）及交互衍生色；高对比度下回退系统高亮色。</summary>
        public static Color PrimaryBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : Color.FromArgb(18, 150, 219);
        public static Color PrimaryHoverBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : Color.FromArgb(14, 134, 198);
        public static Color PrimaryPressedBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : Color.FromArgb(10, 114, 170);
        public static Color PrimaryForeColor => SystemInformation.HighContrast
            ? SystemColors.HighlightText
            : Color.White;

        /// <summary>扁平次要按钮的底色、交互态与文字色；高对比度下回退系统按钮色。</summary>
        public static Color SecondaryButtonBackColor => SystemInformation.HighContrast
            ? SystemColors.ButtonFace
            : Color.FromArgb(248, 249, 251);
        public static Color SecondaryButtonHoverBackColor => SystemInformation.HighContrast
            ? SystemColors.ControlLight
            : Color.FromArgb(236, 239, 244);
        public static Color SecondaryButtonPressedBackColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : Color.FromArgb(224, 228, 235);
        public static Color SecondaryButtonForeColor => SystemInformation.HighContrast
            ? SystemColors.ControlText
            : Color.FromArgb(31, 35, 40);

        /// <summary>区域、卡片与弹窗分组共用的柔和边框色；高对比度下回退系统边框色。</summary>
        public static Color SoftBorderColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : MixControlWithDark(3);

        /// <summary>表格行线与卡片内部分区线的极淡分隔色；高对比度下回退系统边框色。</summary>
        public static Color SubtleDividerColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : MixControlWithDark(5);

        /// <summary>输入外框的常态与聚焦色；高对比度下回退系统语义色。</summary>
        public static Color InputBorderColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : Color.FromArgb(198, 204, 212);
        public static Color InputFocusBorderColor => PrimaryBackColor;

        /// <summary>表格、列表和树的柔和浅蓝选中底色及其文字色；高对比度下回退系统高亮色。</summary>
        public static Color SelectionBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : Color.FromArgb(224, 241, 250);
        public static Color SelectionForeColor => SystemInformation.HighContrast
            ? SystemColors.HighlightText
            : SystemColors.WindowText;

        /// <summary>可点击文字的链接色；高对比度下使用系统链接色。</summary>
        public static Color LinkColor => SystemInformation.HighContrast ? SystemColors.HotTrack : PrimaryBackColor;

        /// <summary>危险操作文字或悬停色；高对比度下回退系统正文色。</summary>
        public static Color DangerForeColor => SystemInformation.HighContrast
            ? SystemColors.ControlText
            : Color.FromArgb(207, 34, 46);

        /// <summary>按 weight 比 1 混合系统浅灰与深灰，随系统主题读取。</summary>
        private static Color MixControlWithDark(int weight)
        {
            Color basis = SystemColors.Control;
            Color dark = SystemColors.ControlDark;
            return Color.FromArgb(
                (basis.R * weight + dark.R) / (weight + 1),
                (basis.G * weight + dark.G) / (weight + 1),
                (basis.B * weight + dark.B) / (weight + 1));
        }
        /// <summary>查询工作区的浅灰底色；随系统主题读取，不影响白色输入区和语义颜色。</summary>
        public static Color WorkspaceBackColor => SystemColors.Control;

        /// <summary>查询标题、芯片及交互背景共用的深灰；高对比度下保留系统控件底色以保障文字可读。</summary>
        public static Color WorkspaceAccentColor => SystemInformation.HighContrast
            ? SystemColors.Control
            : MixControlWithDark(7);

        /// <summary>页签与引用芯片关闭标记悬停时的柔和红底；高对比度下回退系统高亮色。</summary>
        public static Color CloseMarkHoverBackColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : Color.FromArgb(244, 208, 210);

        /// <summary>页签与引用芯片关闭标记悬停时的叉号颜色；高对比度下回退系统高亮文字色。</summary>
        public static Color CloseMarkHoverForeColor => SystemInformation.HighContrast
            ? SystemColors.HighlightText
            : Color.FromArgb(196, 43, 28);

        /// <summary>新建查询或对话提示条左侧竖标的强调色；高对比度下回退系统高亮色。</summary>
        public static Color CreationNoticeAccentColor => SystemInformation.HighContrast
            ? SystemColors.Highlight
            : PrimaryBackColor;

        /// <summary>新建查询或对话提示条的背景色；高对比度下回退系统提示底色。</summary>
        public static Color CreationNoticeBackColor => SystemInformation.HighContrast
            ? SystemColors.Info
            : Color.FromArgb(235, 246, 252);

        /// <summary>新建查询或对话提示条的边框色；高对比度下回退系统窗口框色。</summary>
        public static Color CreationNoticeBorderColor => SystemInformation.HighContrast
            ? SystemColors.WindowFrame
            : Color.FromArgb(160, 212, 238);

        /// <summary>新建查询或对话提示条的文字色；高对比度下回退系统提示文字色。</summary>
        public static Color CreationNoticeForeColor => SystemInformation.HighContrast
            ? SystemColors.InfoText
            : Color.FromArgb(24, 34, 48);

        /// <summary>生成普通新建查询页签的提示文案。</summary>
        /// <param name="tabName">新建页签名称。</param>
        /// <returns>供顶部非阻塞提示条展示的单行文案。</returns>
        public static string QueryTabCreatedNotice(string tabName)
        {
            string name = string.IsNullOrWhiteSpace(tabName) ? "新建查询" : tabName.Trim();
            return "已新建查询页签：" + name;
        }

        /// <summary>生成行数统计新建查询页签的提示文案，强调未改动原查询。</summary>
        /// <param name="tabName">新建行数统计页签名称。</param>
        /// <returns>供顶部非阻塞提示条展示的单行文案。</returns>
        public static string RowCountTabCreatedNotice(string tabName)
        {
            string name = string.IsNullOrWhiteSpace(tabName) ? "行数统计" : tabName.Trim();
            return "已新建行数统计页签：" + name + "（原查询未改动）";
        }

        /// <summary>生成 AI 钻取明细自动新建查询页签的提示文案。</summary>
        /// <param name="tabName">新建明细查询页签名称。</param>
        /// <returns>供顶部非阻塞提示条展示的单行文案。</returns>
        public static string DrillDownTabCreatedNotice(string tabName)
        {
            string name = string.IsNullOrWhiteSpace(tabName) ? "钻取明细" : tabName.Trim();
            return "已新建明细查询页签：" + name;
        }

        /// <summary>生成新建 AI 对话的提示文案；默认空白对话在多页签时附带当前打开总数。</summary>
        /// <param name="title">新建对话标题。</param>
        /// <param name="openCount">当前已打开的对话页签总数。</param>
        /// <returns>供 AI 对话区顶部非阻塞提示条展示的单行文案。</returns>
        public static string AiConversationCreatedNotice(string title, int openCount)
        {
            string trimmed = title == null ? string.Empty : title.Trim();
            if (trimmed.Length > 0 && !string.Equals(trimmed, "新对话", StringComparison.Ordinal))
                return "已新建 AI 对话：" + trimmed;
            if (openCount > 1)
                return string.Format("已新建 AI 对话（当前共 {0} 个对话）", openCount);
            return "已新建 AI 对话";
        }

        /// <summary>生成切换 AI Skill 勾选状态的非阻塞提示文案。</summary>
        /// <param name="skillName">刚切换的 Skill 名称。</param>
        /// <param name="enabled">为 true 表示已启用，false 表示已取消。</param>
        /// <param name="selectedCount">切换后的已启用 Skill 总数。</param>
        /// <returns>简短单行提示文案。</returns>
        public static string AiSkillToggledNotice(string skillName, bool enabled, int selectedCount)
        {
            string name = string.IsNullOrWhiteSpace(skillName) ? "Skill" : skillName.Trim();
            if (enabled)
                return string.Format("已启用 Skill：{0}（共 {1} 项）", name, selectedCount);
            if (selectedCount > 0)
                return string.Format("已取消 Skill：{0}（剩余 {1} 项）", name, selectedCount);
            return "已取消 Skill：" + name;
        }

        /// <summary>表和视图列目录的入口及结构结果列名称。</summary>
        public const string TableStructureAction = "查看表结构";
        public const string TableStructureNameHeader = "列名";
        public const string TableStructureTypeHeader = "数据类型";
        public const string TableStructureCommentHeader = "注释";
        public const string TableStructureNullableHeader = "是否允许为空";
        public const string TableStructurePrimaryHeader = "是否主键";
        public const string TableStructureForeignHeader = "是否外键";
        public const string TableStructureDefaultHeader = "默认值";
        /// <summary>已确认目录中没有字段注释时的显示文字。</summary>
        public const string NoColumnCommentText = "（无注释）";

        /// <summary>控制结果写入是否附带字段 comment 行的选项文字。</summary>
        public const string IncludeColumnCommentsOption = "附带字段注释";

        /// <summary>控制结果写入是否附带 CLR 类型行的选项文字。</summary>
        public const string IncludeColumnDataTypesOption = "附带字段数据类型";

        /// <summary>导入 Excel 弹窗中附加写入选项区域的分组标题。</summary>
        public const string ExcelWriteOptionsSectionTitle = "写入选项";

        /// <summary>通用文本输入弹窗存在附加勾选项但未指定分组名时的默认分组标题。</summary>
        public const string PromptDefaultOptionsSectionTitle = "选项";

        /// <summary>统一提示窗全宽底部按钮栏的逻辑高度，按宿主 DPI 缩放一次。</summary>
        public const int MessageActionBarHeight = 44;

        /// <summary>统一提示窗底部按钮文字字号，与命令按钮保持一致。</summary>
        public const float MessageActionFontSize = 10F;

        /// <summary>统一提示窗多行正文首行主提示字号，配合粗体建立视觉层次。</summary>
        public const float MessageLeadFontSize = 10.5F;

        /// <summary>统一提示窗单行正文字号，比界面默认字号略大以提升可读性。</summary>
        public const float MessageBodyFontSize = 10F;

        /// <summary>统一提示窗复制明细按钮的常态与成功反馈文案。</summary>
        public const string MessageCopyDetailText = "复制详情";
        public const string MessageCopiedText = "已复制";

        /// <summary>操作进度窗失败态追加分区标题与复制按钮文案。</summary>
        public const string ProgressSectionServerErrorTitle = "【服务端返回报错信息】";
        public const string ProgressSectionStackTraceTitle = "【C#调用堆栈信息】";
        public const string ProgressCopyText = "复制";

        /// <summary>提示窗次要操作按钮底色（方案 A 浅色融合版）；高对比度下回退系统按钮底色。</summary>
        public static Color MessageSecondaryBackColor => SystemInformation.HighContrast
            ? SystemColors.ButtonFace
            : Color.FromArgb(232, 234, 238);

        /// <summary>提示窗次要操作按钮悬停底色；高对比度下回退系统浅底色。</summary>
        public static Color MessageSecondaryHoverBackColor => SystemInformation.HighContrast
            ? SystemColors.ControlLight
            : Color.FromArgb(216, 220, 226);

        /// <summary>提示窗次要操作按钮按下底色；高对比度下回退系统深边框色。</summary>
        public static Color MessageSecondaryPressedBackColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : Color.FromArgb(200, 205, 214);

        /// <summary>提示窗底部按钮之间的 1 像素分隔色；高对比度下回退系统边框色。</summary>
        public static Color MessageActionDividerColor => SystemInformation.HighContrast
            ? SystemColors.ControlDark
            : Color.FromArgb(210, 214, 220);
        public const string TableStructureYes = "是";
        public const string TableStructureRenameTitle = "重命名结构页签";
        public const string TableStructureRenamePrompt = "请输入页签名称";
        public const string TableStructureRenamed = "结构页签已重命名。";

        /// <summary>结构预览前三列的初始宽度，为列名、类型细节及注释预留阅读空间。</summary>
        public const int TableStructureNameWidth = 200;
        public const int TableStructureTypeWidth = 160;
        public const int TableStructureCommentWidth = 280;

        /// <summary>只读取对象列目录，不执行 SQL 查询。</summary>
        public const string TableStructureMenuTip = "查看表结构\r\n查看列信息，可复制或导入新工作簿；不会读取数据行。";

        /// <summary>查询窗对象菜单及仅生成查询时的操作说明。</summary>
        public const string TableDataAction = "查看数据";
        public const string ObjectCopyNameAction = "复制名称";
        public const string ObjectCopyPathAction = "复制完整路径";
        public const string TableDataMenuTip = "查看数据\r\n生成最多查询 100 行的 SQL，不会自动执行；可先添加筛选条件。";
        public const string ObjectCopyNameTip = "复制名称\r\n只复制表或视图名称，不包含注释、库名和架构。";
        public const string ObjectCopyPathTip = "复制完整路径\r\n复制可用于 SQL 的完整对象名称，不含连接名称。";
        public const string ObjectQueryCreated = "查询已生成，尚未执行；可先补充筛选条件，再执行预览。";
        public const string ObjectQueryCreatedJdbcFallback = "查询已生成（JDBC 未提供限定名称，已按目录原名拼接 FROM，可按需调整）。";
        public const string ObjectActionFailed = "对象操作失败。";
        public const string ObjectCopyFailed = "复制失败。";

        public const string LogFontName = "Consolas";
        public const float LogFontSize = 9F;

        /// <summary>SQL 工作表单元格和 SQL 编辑器使用的等宽字体族。</summary>
        public const string SqlSheetFontName = "Cascadia Code Light";

        /// <summary>SQL 工作表单元格的字号。与编辑器相同，避免美化后的 SQL 页显得偏大。</summary>
        public const float SqlSheetFontSize = 9F;

        /// <summary>刷新日志工作表专用等宽字体，不改变 SQL 编辑器和结果表。</summary>
        public const string RefreshLogFontName = "Cascadia Mono Light";

        /// <summary>刷新日志的默认字号。</summary>
        public const float RefreshLogFontSize = 10F;

        /// <summary>标题下独立一行的日志入口前缀；仅其后的 SQL_LOG 可点击。</summary>
        public const string RefreshLogHintPrefix = "历史刷新日志：";

        /// <summary>日志链接的悬浮提示，说明显示和下次自动隐藏的行为。</summary>
        public const string RefreshLogTip = "查看历史刷新日志\n打开 SQL_LOG 并关闭此窗口；下次刷新或美化时自动隐藏日志。";

        /// <summary>刷新窗工具行按钮的悬浮说明。</summary>
        public const string RefreshTasksTip = "批量刷新已勾选任务\r\n使用当前连接执行 SQL 并写入目标工作表；筛选隐藏的勾选仍参与刷新。";
        /// <summary>只美化勾选任务的 SQL 列，不执行查询。</summary>
        public const string RefreshFormatTip = "美化已勾选任务的 SQL 列\r\n只调整 SQL 页格式，不执行查询；筛选隐藏的勾选仍参与美化。";
        /// <summary>批量设置已勾选任务参数的按钮文字与悬浮说明。</summary>
        public const string RefreshBatchOptionsText = "批量设置";
        public const string RefreshBatchOptionsTip = "批量设置已勾选任务的参数\r\n可一次修改附带注释、附带数据类型、起始单元格或清空多余列；筛选隐藏的已勾选任务也会一并更新。";
        public const string RefreshBatchOptionsDialogTitle = "批量设置参数";
        public const string RefreshBatchOptionsUnchanged = "不修改";
        public const string RefreshBatchOptionsStartCellCue = "不修改（如 A1、B2）";
        public const string RefreshBatchOptionsFillDefaults = "填入默认值";
        public const string RefreshUndoOptionMenu = "撤销上次参数修改";
        public const string RefreshCopyResultMenu = "复制结果信息";

        /// <summary>批量刷新任务表的固定悬浮说明；参数标题由调用方提供。</summary>
        public const string RefreshSelectAllTip = "全选或取消全选\r\n切换当前可见任务的勾选状态。";
        public const string RefreshStartCellTip = "从指定单元格开始写入，包括标题；默认 A1。";
        public const string RefreshClearColumnsTip = "是否清除结果右侧未覆盖的旧列；默认清除。";
        public const string RefreshIncludeCommentsTip = "是否在字段名下写入注释；默认不写入。";
        public const string RefreshIncludeTypesTip = "是否写入数据类型；默认不写入。";
        public const string RefreshOtherOptionTip = "此选项会保留并写回，但本次刷新不使用。";
        public const string RefreshTargetTip = "转到目标表";
        public const string RefreshSqlTip = "转到 SQL 命令";

        /// <summary>没有日志表时的查看提示，不因查看创建空表。</summary>
        public const string RefreshLogEmpty = "暂无历史刷新日志。";

        /// <summary>SQL 编辑器的字号。与 SQL 页相同。</summary>
        public const float SqlEditorFontSize = 9F;

        /// <summary>对话栏灰色说明、Skill、引用和模型芯片的字号。比正文小一档。</summary>
        public const float AiComposerFontSize = 8.25F;
        /// <summary>AI 芯片下拉列表独立于紧凑芯片，使用可读的界面字号。</summary>
        public const float AiChoiceFontSize = 9F;

        /// <summary>连接编辑窗下拉的固定顺序。新建默认取第一项 SQL Server。</summary>
        public static readonly string[] ConnectionProviderOrder =
        {
            "sqlserver",
            "mysql",
            "postgresql",
            "sqlite",
            "duckdb",
            "jdbc"
        };

        /// <summary>新建连接时下拉的第一项。它不是数据源，选中时不展开参数。</summary>
        public const string ConnectionProviderPlaceholder = "请选择";

        /// <summary>普通数据源的步骤标题，从选择类型到保存。</summary>
        public static readonly string[] ConnectionStepTitles =
        {
            "选择数据源",
            "填写参数",
            "测试连接",
            "保存"
        };

        /// <summary>JDBC 的步骤标题。填写参数前要先配好本机 Java。</summary>
        public static readonly string[] JdbcConnectionStepTitles =
        {
            "选择数据源",
            "配置 JDBC 环境",
            "填写参数",
            "测试连接",
            "保存"
        };

        /// <summary>显示名称空框提示。</summary>
        public const string ConnectionNameCue = "例如：生产环境、测试环境";

        /// <summary>服务器地址空框提示。</summary>
        public const string ConnectionHostCue = "主机名或 IP";

        /// <summary>DuckDB 数据库文件空框提示，说明留空即可按内存模式直查本地文件。</summary>
        public const string DuckDbFilePathCue = "留空以内存模式直查本地 Excel / Parquet / CSV，或浏览选择 .duckdb 文件";

        /// <summary>JDBC URL 空框里的示例，不带说明前缀。</summary>
        public const string JdbcUrlCue = "jdbc:oracle:thin:@主机:1521:库名";

        /// <summary>驱动类空框里的示例。</summary>
        public const string DriverClassCue = "oracle.jdbc.OracleDriver";

        /// <summary>JDBC URL 悬停说明的详述。</summary>
        public const string JdbcUrlNote =
            "填写完整连接地址，可向管理员索取。";

        /// <summary>驱动 jar 悬停说明的详述。</summary>
        public const string DriverJarNote =
            "添加数据库厂商提供的驱动文件；有多个时请全部添加。";

        /// <summary>驱动类悬停说明的详述。</summary>
        public const string DriverClassNote =
            "点击「检测驱动类」读取；无法读取时参考厂商文档填写。";

        /// <summary>JDBC 用户名悬停说明的详述。</summary>
        public const string JdbcUserNameNote = "数据库登录账号；若已写在连接地址中，可留空。";

        /// <summary>jar 中读不到驱动类时写在底部的红字。</summary>
        public const string DriverClassMissingMessage = "jar 未声明驱动类，请按厂商文档填写。";

        /// <summary>还没添加驱动 jar 就检测驱动类时写在底部的红字。</summary>
        public const string DriverJarRequiredMessage = "请先添加驱动 jar。";

        /// <summary>连接编辑里还没测试成功就保存时写在底部的红字。</summary>
        public const string ConnectionTestBeforeSave = "请先测试连接成功后再保存。";

        /// <summary>JDBC 行上尚未找到 Java 时的深红状态。</summary>
        public const string JdbcJavaMissing = "尚未检测到 Java（需要 JDK 8 或更高）";

        /// <summary>JDBC 行上已找到 Java 时的深绿状态。</summary>
        public const string JdbcJavaFound = "已检测到 Java";

        /// <summary>测试 JDBC 时还没有 Java，写在底部的红字。环境按钮就在参数上方。</summary>
        public const string JdbcJavaTestBlocked = "请先点击「配置 JDBC 环境」。";

        /// <summary>本地数据窗「复制路径」的悬浮提示。</summary>
        public const string LocalDataCopyTip =
            "复制路径\r\n"
            + "复制所选完整路径，即使文件或文件夹尚未生成也可复制。";

        /// <summary>本地数据窗「打开位置」的悬浮提示。</summary>
        public const string LocalDataOpenTip =
            "打开位置\r\n"
            + "在资源管理器中定位文件或打开文件夹；尚未生成时不会新建。";

        /// <summary>数据目录一行的悬浮提示。</summary>
        public const string LocalDataRootTip =
            "数据目录\r\n"
            + "当前 Windows 用户的本地数据根目录。下面各项都在这里。";

        /// <summary>连接方案一行的悬浮提示。</summary>
        public const string LocalDataConnectionsTip =
            "连接方案\r\n"
            + "全部连接方案写在这个文件里，含地址和登录信息。";

        /// <summary>SQL 文件一行的悬浮提示。</summary>
        public const string LocalDataQueriesTip =
            "SQL 文件\r\n"
            + "已加入的 SQL 文件夹。每个文件夹里可以有子文件夹和 .sql 文件。";

        /// <summary>提示未保存查询的本地存储范围。</summary>
        public const string LocalDataDraftsTip = "最近关闭的未保存查询，最多 10 页，包含 SQL 原文。";

        /// <summary>参数设置一行的悬浮提示。会话状态也在同一文件，不单列。</summary>
        public const string LocalDataSettingsTip =
            "参数设置\r\n"
            + "保存参数设置和会话偏好，不包含未保存查询的 SQL 正文。";

        /// <summary>连接树缓存一行的悬浮提示。</summary>
        public const string LocalDataTreeCacheTip =
            "连接树缓存\r\n"
            + "保存数据库连接树的库和架构缓存，重启后展开节点可复用；不包含表数据或密码。";

        /// <summary>JDBC 环境一行的悬浮提示。</summary>
        public const string LocalDataJdbcTip =
            "JDBC 环境\r\n"
            + "本机 java.exe 的路径。厂商驱动 jar 写在连接方案里，不在这个文件。";

        /// <summary>模型配置一行的悬浮提示。</summary>
        public const string LocalDataModelsTip =
            "模型配置\r\n"
            + "保存模型连接信息；密钥由 Windows 加密保护。";

        /// <summary>AI 思考强度映射配置一行的悬浮说明。</summary>
        public const string LocalDataThinkingMappingsTip =
            "AI 思考强度映射\r\n"
            + "把自动、低、中、高映射到 API 参数。可编辑 JSON 为自定义接口增加规则；下次发送时读取。";

        /// <summary>Skill 目录一行的悬浮提示。</summary>
        public const string LocalDataSkillsTip =
            "Skill\r\n"
            + "一份 Skill 一个文件，只作为发给模型的文字。";

        /// <summary>对话目录一行的悬浮提示。</summary>
        public const string LocalDataConversationsTip =
            "对话\r\n"
            + "一条对话一个文件，含问答和查看请求详情用的原文。";

        /// <summary>日志目录一行的悬浮提示，说明审计记录的保留范围。</summary>
        public const string LocalDataLogsTip =
            "日志\r\n"
            + "按日保存运行和审计记录；删除对话不会删除审计日志。";

        /// <summary>对话页缓存一行的悬浮提示。</summary>
        public const string LocalDataWebViewTip =
            "对话页缓存\r\n"
            + "对话正文所用 WebView2 的浏览器数据，不在安装目录。";

        /// <summary>JDBC 转接程序一行的悬浮提示。首次使用 JDBC 才释放。</summary>
        public const string LocalDataBridgeTip =
            "JDBC 转接程序\r\n"
            + "嵌在插件里的转接 jar。第一次使用 JDBC 时才释放到数据目录。这不是连接方案中的驱动 jar。";

        /// <summary>模型设置新增按钮的悬浮提示。</summary>
        public const string AiModelAddTip =
            "新增模型\r\n"
            + "填写配置，检测并保存可用型号。";

        /// <summary>模型配置父项的悬浮说明。</summary>
        public const string AiModelGroupTip =
            "模型配置\r\n"
            + "点击查看和编辑配置。";

        /// <summary>模型设置列表右键「删除」的悬浮提示。</summary>
        public const string AiModelDeleteTip =
            "删除\r\n"
            + "删除模型配置及其保存的密钥。";

        /// <summary>模型设置里显示名下方的说明。</summary>
        public const string AiModelNameNote = "建议注明服务商，例如「DeepSeek 官方」。";

        /// <summary>模型设置里协议下方的说明。</summary>
        public const string AiModelProtocolNote = "多数选 OpenAI 兼容。";

        /// <summary>模型设置里接口地址下方的说明。</summary>
        public const string AiModelEndpointNote = "服务商提供。";

        /// <summary>模型设置里密钥下方的说明。</summary>
        public const string AiModelKeyNote = "在服务商的 API 平台生成。";

        /// <summary>模型设置里「检测模型」按钮的悬浮提示。</summary>
        public const string AiModelTestTip =
            "检测模型\r\n"
            + "受限并发实际测试全部型号（优先按 off 规则关闭思考），可能产生费用，可随时取消。取消后保留已完成结果，但不会自动保存。" + AiModelCheckBoundary;

        /// <summary>模型配置页的步骤、字段、状态和操作文案。</summary>
        public static readonly string[] AiModelStepTitles = { "配置连接参数", "检测模型", "勾选模型型号", "保存" };
        public const string AiModelNameCue = "我的模型提供商";
        public const string AiModelEndpointCue = "服务商提供的 API 地址";
        public const string AiModelKeyCue = "服务商平台生成的 API 密钥";
        public const string AiModelNameLabel = "显示名";
        public const string AiModelProtocolLabel = "协议";
        public const string AiModelEndpointLabel = "接口地址";
        public const string AiModelKeyLabel = "密钥";
        public const string AiModelAddText = "新增模型";
        public const string AiModelDeleteText = "删除";
        public const string AiModelTestText = "检测模型";
        public const string AiModelSettingsTitle = "模型设置";
        public const string AiModelDetailsText = "查看失败详情";
        public const string AiModelIdHeader = "型号";
        public const string AiModelStepArrow = "→";
        public const string AiModelStatusHeader = "检测状态";
        public const string AiModelEnabledHeader = "启用";
        public const string AiModelAllFailedHint = "没有检测通过的型号，请点击失败数量查看原因后重新检测。";
        public const string AiModelRetestHint = "请点击检测模型";
        public const string AiModelInvalidatedHint = "连接参数已变更，需要重新检测。";
        public const string AiModelNewHint = "新建配置。填写连接参数后检测模型。";
        public const string AiModelChooseHint = "至少勾选一个本轮检测通过的型号才能保存。";
        public const string AiModelCheckBoundary = "通过仅表示本次基础聊天成功，不保证今后可用或支持手动思考强度。";
        public const string AiModelCountFormat = "已勾选 {0:N0} / 可用 {1:N0}";
        public const string AiModelFailureCountPrefix = "检测失败型号数：";
        public const string AiModelProbeStartingFormat = "接口发现 {0:N0} 个型号，开始并发检测（最多 {1:N0} 并发）。";
        public const string AiModelDeleteConfirmationFormat = "删除模型「{0}」？";
        public const string AiModelReadingText = "正在读取完整型号列表…";
        public const string AiModelCancelledText = "检测已取消，保留本轮已完成结果。";
        public const string AiModelFailedText = "检测未完成，请查看错误详情。";
        public const string AiModelNameRequired = "请填写显示名。";
        public const string AiModelKeyRequired = "请填写密钥。";
        public const string AiModelNoIds = "接口没有返回型号，无法检测或保存；本轮不提供手填型号入口。";
        public const string AiModelHeaderCheckTip = "切换全部勾选\r\n只选择检测通过的型号；也可按 Ctrl+Space。";
        public const string AiModelDetailsTip = "查看失败详情\r\n本次可查看完整详情；重新打开后只保留简要原因。";
        public const string AiModelGridTip = "选择聊天型号\r\n只能勾选检测通过的型号，按空格切换单项，Ctrl+Space 切换全部；悬停查看完整型号和原因。";
        public const string AiModelSaveTip = "保存\r\n保存连接信息、检测结果和已选型号。";
        public const string AiModelSavedDetailsHint = "以下为已保存的脱敏短原因，完整异常仅保留在检测当轮内存。";

        /// <summary>把稳定检测状态转换为用户可见文字。</summary>
        public static string AiModelCheckStatus(string status)
        {
            switch (status)
            {
                case "passed": return "通过";
                case "failed": return "失败";
                default: return "未检测";
            }
        }

        /// <summary>命名弹窗里「AI命名」条的按钮、提示与状态文案。</summary>
        public const string AiNamingSuggestAction = "AI命名";
        public const string AiNamingRefreshAction = "换一批";
        public const string AiNamingRetryAction = "重试";
        public const string AiNamingCancelText = "取消";
        public const string AiNamingLoadingText = "正在生成命名…";
        public const string AiNamingReadyFormat = "已生成 {0} 个候选";
        public const string AiNamingCancelledText = "已取消。";
        public const string AiNamingTimeoutText = "生成超时，可重试或直接输入。";
        public const string AiNamingFailedText = "生成失败，可重试或直接输入。";
        public const string AiNamingCandidatesTip = "展开候选名称\r\n查看或重新选择 AI 生成的命名候选。";
        public const string AiNamingSuggestTip = "AI命名\r\n用当前 SQL 生成 3 个名称，需要时才联网；不影响直接输入。发送内容已脱敏，不含数据行。";
        public const string AiNamingModelTip = "切换命名用的模型\r\n只影响 AI命名，不改变对话栏的选择。";

        /// <summary>聊天未选择或没有已提交可用型号时的提示。</summary>
        public const string AiModelSelectionRequired = "请选择模型";
        public const string AiModelConfigurationRequired = "需要配置模型";
        public const string AiModelSelectBeforeSend = "请先从模型菜单中手动选择一个型号。";
        public const string AiModelConfigureBeforeSend = "没有已检测并启用的型号。请前往「设置 → AI 模型」重新检测、勾选并保存。";

        /// <summary>Skill 设置「导入」的悬浮提示。</summary>
        public const string AiSkillImportTip =
            "导入\r\n"
            + "选择写好的文本或 Markdown 文件，可多选；同名时会询问是否覆盖。文件名为 SKILL.md 时使用文件夹名。";

        /// <summary>Skill 设置「删除」的悬浮提示。按钮和右键共用。</summary>
        public const string AiSkillDeleteTip =
            "删除\r\n"
            + "删除所选 Skill，并从对话选择中移除。";

        /// <summary>Skill 设置列表的悬浮提示。</summary>
        public const string AiSkillListTip =
            "已导入的 Skill\r\n"
            + "点一条，右侧显示将发给模型的原文。右键可以删除。";

        /// <summary>还没有 Skill 时，右侧只读区里的说明。</summary>
        public const string AiSkillEmpty =
            "还没有 Skill。点击「导入」添加。";

        /// <summary>Skill 正文卡片切换到安全 Markdown 预览。</summary>
        public const string AiSkillPreview = "预览";

        /// <summary>Skill 正文卡片从预览切回完整原文。</summary>
        public const string AiSkillShowSource = "查看原文";

        /// <summary>Skill 正文卡片预览切换按钮的说明。</summary>
        public const string AiSkillPreviewTip =
            "切换安全 Markdown 预览和完整原文";

        /// <summary>Skill 预览初始化失败后回到原文时的说明。</summary>
        public const string AiSkillPreviewFailed = "Markdown 预览初始化失败，已切回原文。";

        /// <summary>模型设置窗顶部的协议说明。不做成可选模板。</summary>
        public const string AiProtocolHelp =
            "OpenAI 兼容：OpenAI、DeepSeek、MiniMax、Kimi、通义千问、智谱、豆包，以及大多数兼容网关。\r\n"
            + "Claude：Anthropic 官方接口上的 Claude。\r\n"
            + "Gemini：Google 官方 generateContent 接口上的 Gemini。\r\n"
            + "Claude 或 Gemini 若通过 OpenAI 兼容网关接入，协议仍选 OpenAI 兼容。";

        /// <summary>发送按钮的悬浮提示。第一行是概述，换行后写会带上什么、不会带上什么，以及输入框按键。</summary>
        public const string AiSendHint =
            "发送\r\n"
            + "没有当前对话时自动新建。将发送问题、所选 Skill、当前查询页签全文、用 @ 添加的内容及数据库类型；移除页签引用后不发送该页 SQL。不会自动发送查询结果、连接地址或密码。\r\n"
            + "Enter 发送，Shift+Enter 换行；输入 @ 添加引用。";

        /// <summary>模型菜单末项。点开后弹出模型设置。</summary>
        public const string AiAddModelMenu = "新增其他模型";

        /// <summary>Skill 菜单末项。点开后弹出 Skill 设置，用来导入和管理。</summary>
        public const string AiAddSkillMenu = "新增skill";

        /// <summary>模型芯片的悬浮提示。第一行说明可以点开选择。</summary>
        public const string AiModelTip =
            "选择模型\r\n"
            + "选择本次提问使用的型号；可通过菜单中的「新增其他模型」进入设置。";

        /// <summary>思考强度按钮的悬浮提示。</summary>
        public const string AiThinkingTip =
            "思考强度\r\n"
            + "选择自动、低、中或高。自动不指定强度；手动档位是否可用取决于模型和本机映射。可在「设置 → 本地保存路径」查看映射文件。";

        /// <summary>Skill 芯片的悬浮提示。第一行说明可以点开选择。</summary>
        public const string AiSkillTip =
            "选择 Skill\r\n"
            + "勾选要随问题发送的业务或库表说明，可多选；未选择时不会附带。";

        /// <summary>查询页签引用的悬浮提示。</summary>
        public const string AiSqlRefTip =
            "当前查询\r\n"
            + "发送该页完整 SQL；点击 × 可在本次移除。";

        /// <summary>用 @ 附上的预览芯片的悬浮提示。</summary>
        public const string AiPreviewChipTip =
            "预览引用\r\n"
            + "发送当前预览；点击 × 可在本次移除。";

        /// <summary>用户气泡下「查看请求详情」的文字。</summary>
        public const string AiSentLink = "查看请求详情";

        /// <summary>用户气泡下「查看请求详情」的悬浮提示。</summary>
        public const string AiSentLinkTip =
            "查看请求详情\r\n"
            + "查看实际发送的请求头和请求体；敏感值已掩码。";

        /// <summary>助手气泡下查看原始响应的链接。</summary>
        public const string AiResponseLink = "查看响应详情";

        /// <summary>响应详情链接的悬浮提示。</summary>
        public const string AiResponseLinkTip =
            "查看响应详情\r\n"
            + "查看这次返回的状态、响应头和完整脱敏正文。";

        /// <summary>请求与响应详情使用的等宽字体。</summary>
        public const string AiDetailFontName = "Cascadia Mono Light";

        /// <summary>请求与响应详情的等宽字号。</summary>
        public const float AiDetailFontSize = 9F;

        /// <summary>请求或响应详情的复制按钮文字。</summary>
        public const string AiDetailCopy = "复制脱敏原文";

        /// <summary>详情复制按钮的悬浮提示。</summary>
        public const string AiDetailCopyTip =
            "复制脱敏原文\r\n"
            + "复制内容与当前页面一致；API Key 等敏感值已在落盘前掩码。";

        /// <summary>旧记录没有原始 HTTP 请求快照时的说明。</summary>
        public const string AiSentMissingRaw = "这次没有记录原始请求快照。";

        /// <summary>没有响应快照时的说明。</summary>
        public const string AiResponseMissing = "这次没有记录原始响应快照。";

        /// <summary>请求详情中可展开 JSON 原文的标题。</summary>
        public const string AiSentRaw = "原始请求 JSON";

        /// <summary>响应详情中完整响应正文的标题。</summary>
        public const string AiResponseRaw = "原始响应";

        /// <summary>请求详情里没有正文的分类显示的文字。</summary>
        public const string AiSentEmpty = "空";

        /// <summary>有输入 token 时，条形图下面的说明。{0} 是本次输入总数。</summary>
        public const string AiSentShareNote = "本次输入 {0} tokens；各部分用量为估算。";

        /// <summary>还没有输入 token 时，条形图下面的说明。</summary>
        public const string AiSentEstimateNote = "输入用量尚未返回；各部分用量为估算。";

        /// <summary>请求详情「你的问题」标题。</summary>
        public const string AiSentQuestion = "你的问题";

        /// <summary>请求详情「默认说明」标题。</summary>
        public const string AiSentSystem = "默认说明";

        /// <summary>请求详情 Skill 分组标题。</summary>
        public const string AiSentSkill = "Skill";

        /// <summary>请求详情「数据库类型」标题。</summary>
        public const string AiSentDialect = "数据库类型";

        /// <summary>请求详情「当前查询页签」标题。</summary>
        public const string AiSentTab = "当前查询页签";

        /// <summary>请求详情「引用」分组标题。</summary>
        public const string AiSentCitation = "引用";

        /// <summary>钻取明细请求详情中选中数据行引用标题。</summary>
        public const string DrillDownSentDataTitle = "选中数据行";

        /// <summary>AI 正忙时发起新钻取请求的提示。</summary>
        public const string AiBusyPrompt = "AI 正在回复上一条请求，请等待完成后再发起钻取明细。";

        /// <summary>请求详情「此前问答」标题。</summary>
        public const string AiSentHistory = "此前问答";

        /// <summary>请求详情中 Token 占比和估算的区块标题。</summary>
        public const string AiSentTokenUsage = "Token 用量";

        /// <summary>Token 占比条下方的分类图例标题。</summary>
        public const string AiSentBreakdown = "各部分占比";

        /// <summary>请求地址那一行。{0} 是实际 POST 的地址。</summary>
        public const string AiSentPostUrl = "POST {0}";

        /// <summary>还没有 HTTP 状态时，响应那一行的文字。</summary>
        public const string AiSentPendingResponse = "尚未返回";

        /// <summary>请求或响应详情窗关闭按钮的悬浮提示。</summary>
        public const string AiSentCloseTip =
            "关闭\r\n"
            + "关掉当前详情窗口。";

        /// <summary>代码块复制成功后，显示在复制图标旁。</summary>
        public const string AiCodeCopied = "已复制";

        /// <summary>代码块未能写入剪贴板时，显示在复制图标旁。</summary>
        public const string AiCodeCopyFailed = "复制失败";

        /// <summary>AI 代码块右上角「对比」图标的悬浮提示。</summary>
        public const string AiCodeCompareTip = "与当前查询对比";

        /// <summary>AI SQL 差异对比窗标题、左右列头与顶栏开关文案。</summary>
        public const string AiSqlDiffTitle = "对比 SQL 差异";
        public const string AiSqlDiffCurrentHeader = "当前编辑区（{0}）";
        public const string AiSqlDiffCurrentEmptyHeader = "当前编辑区（无可用 SQL 页签）";
        public const string AiSqlDiffCurrentStructureHeader = "当前编辑区（{0} · 只读结构页）";
        public const string AiSqlDiffSuggestedHeader = "AI 建议 SQL";
        public const string AiSqlDiffIgnoreWhitespaceAndCase = "忽略空白与大小写差异";
        public const string AiSqlDiffIgnoreWhitespaceAndCaseTip =
            "忽略空白与大小写差异\r\n忽略 SQL 字符串字面量之外的大小写、缩进空格与空行差异；取消勾选可查看严格逐字差异。";

        /// <summary>AI SQL 差异对比窗底栏两按钮文案。</summary>
        public const string AiSqlDiffReplaceButton = "替换当前页签";
        public const string AiSqlDiffCancelButton = "取消";

        /// <summary>AI SQL 差异对比窗状态提示文案。</summary>
        public const string AiSqlDiffIdenticalNotice = "无差异";
        public const string AiSqlDiffFormatOnlyNotice = "无逻辑差异（忽略格式/大小写差异）";
        public const string AiSqlDiffNoTabNotice = "无打开的 SQL 页签（仅查看，无法替换）";
        public const string AiSqlDiffStructureTabNotice = "当前为只读表结构页（仅查看，无法替换）";

        /// <summary>AI SQL 差异对比窗顶栏新增行统计文字色；高对比度下回退系统正文色。</summary>
        public static Color AiSqlDiffAddedForeColor => SystemInformation.HighContrast
            ? SystemColors.ControlText
            : Color.FromArgb(26, 127, 55);

        /// <summary>AI SQL 差异对比窗顶栏删除行统计文字色；高对比度下回退系统正文色。</summary>
        public static Color AiSqlDiffRemovedForeColor => SystemInformation.HighContrast
            ? SystemColors.ControlText
            : Color.FromArgb(207, 34, 46);

        /// <summary>从 AI 对比窗采纳 SQL 后写入查询窗状态栏的反馈文案。</summary>
        public const string AiSqlReplacedStatus = "已替换为 AI 建议的 SQL（可按 Ctrl+Z 撤销），尚未执行。";

        /// <summary>用 @ 附上的方案或文件芯片的悬浮提示。</summary>
        public const string AiAttachmentChipTip =
            "引用\r\n"
            + "这次会发给模型的内容。点末尾「×」后去掉。";

        /// <summary>未勾选 Skill 时替换输入框下方说明的提醒，不阻止发送。</summary>
        public const string AiNoSkillHint =
            "未选择 Skill。AI 可能不了解你的库表；可在「设置 → AI Skill」导入业务说明，并在发送前选择。";

        /// <summary>输入框下方可用的灰色说明。多行文本框不能显示空框提示，所以单独放一行。</summary>
        /// <remarks>每次创建对话栏抽一条，勾选 Skill 时显示；未勾选时由风险提醒替代。有多条时不连续抽到同一条。</remarks>
        public static readonly string[] AiComposerHints =
        {
            "输入 @ 可附加查询方案、文件或当前预览。",
            "执行 AI 生成的 SQL 前，请先检查并理解其内容。",
            "不同模型的回答质量、速度和费用可能不同。",
            "Skill 可向 AI 补充业务和库表说明。",
            "发送的内容越多，可能产生的费用越高；请避免附加过大的文件。",
            "更换查询任务或对话过长时，可新建对话，减少历史内容干扰和费用。",
            "结果不理想时，可调整思考强度或更换模型。",
            "关闭 SQL 编辑窗时，当前对话会归档；开始新任务可新建对话。",
            "按 Shift+Enter 换行。"
        };

        private static readonly Random HintRandom = new Random();
        private static int _lastAiComposerHint = -1;

        /// <summary>抽一条与上次不同的输入框说明。</summary>
        /// <remarks>只在创建对话栏的界面线程上调用。返回值在本窗口内保留，勾选 Skill 后恢复显示，不重新抽取。</remarks>
        /// <returns>这次对话栏在勾选 Skill 时显示的说明。</returns>
        public static string PickAiComposerHint()
        {
            int count = AiComposerHints.Length;
            if (count <= 0) return string.Empty;
            if (count == 1 || _lastAiComposerHint < 0)
            {
                int first = count == 1 ? 0 : HintRandom.Next(count);
                _lastAiComposerHint = first;
                return AiComposerHints[first];
            }

            int index = HintRandom.Next(count - 1);
            if (index >= _lastAiComposerHint)
                index++;
            _lastAiComposerHint = index;
            return AiComposerHints[index];
        }

        /// <summary>SQL 编辑和批量刷新参数说明的悬浮提示。</summary>
        public const string SettingValueLinkTip =
            "修改参数\r\n"
            + "点击带下划线的值进入对应设置。";

        /// <summary>查询工具行执行按钮的悬浮提示。</summary>
        public const string PreviewQueryTip =
            "执行（Ctrl+Enter）\r\n"
            + "执行光标所在语句；有选区时只执行选中内容。结果显示在下方，受预览行数上限限制。";

        /// <summary>查询工具行及右键菜单的默认格式化动作名称。</summary>
        public const string FormatSqlAction = "格式化 SQL";

        /// <summary>查询工具行格式化按钮的悬浮提示。</summary>
        public const string FormatSqlTip =
            FormatSqlAction + "（Ctrl+Shift+F）\r\n"
            + "格式化整篇 SQL，每行排列一个字段。有选区时改为按逗号展开为多行；旁边的箭头可切换紧凑格式或折叠为1行。";

        /// <summary>查询工具行下拉的紧凑格式化动作名称。</summary>
        public const string FormatSqlCompactAction = "格式化SQL（紧凑型）";

        /// <summary>顶部查询菜单及右键菜单的紧凑格式化动作名称。</summary>
        public const string FormatSqlCompactMenuAction = "格式化 SQL (紧凑)";

        /// <summary>紧凑格式化的悬浮提示。</summary>
        public const string FormatSqlCompactTip =
            FormatSqlCompactAction + "\r\n"
            + "尽量将整篇 SQL 的字段排在一行。有选区时改为折叠为1行。";

        /// <summary>有选区时主格式化入口切换后的动作名称。</summary>
        public const string ExpandByCommaAction = "按逗号展开为多行";

        /// <summary>有选区时紧凑格式化入口切换后的动作名称。</summary>
        public const string FoldToSingleLineAction = "折叠为1行";

        /// <summary>按逗号展开为多行的悬浮提示。</summary>
        public const string ExpandByCommaTip =
            ExpandByCommaAction + "（Ctrl+Shift+F）\r\n"
            + "按选区内的顶层逗号展开为多行，保持原大小写与缩进。";

        /// <summary>折叠为1行的悬浮提示。</summary>
        public const string FoldToSingleLineTip =
            FoldToSingleLineAction + "\r\n"
            + "将选区内容折叠为单行，含 -- 单行注释的行保持原样。";

        /// <summary>选区折叠时部分行包含单行注释被跳过后的底栏提示。</summary>
        public const string FoldSqlSkippedCommentsNotice = "已折叠非注释行，含 -- 单行注释的行保持原样。";

        /// <summary>选区折叠时全部内容均包含单行注释未改动时的底栏提示。</summary>
        public const string FoldSqlAllCommentsNotice = "选区包含 -- 单行注释，未执行折叠。";

        /// <summary>查询工具行最右侧「更多」下拉按钮文字与悬浮说明。</summary>
        public const string MoreActionsButtonText = "更多";
        public const string MoreActionsButtonTip =
            "更多操作\r\n"
            + "包含查找、替换、注释/取消注释与行数统计。";

        /// <summary>行数统计（生成查询SQL）动作名称、悬浮提示与状态栏完成文案。</summary>
        public const string RowCountSqlAction = "行数统计（生成查询SQL）";
        public const string RowCountSqlTip =
            RowCountSqlAction + "\r\n"
            + "针对选区或光标所在语句生成 SELECT COUNT(*) 到新页签，不自动执行。";
        public const string RowCountSqlCreated = "已生成行数统计 SQL，请核对后执行。";
        public const string RowCountSqlCreatedOrderByStripped = "已生成行数统计 SQL（已移除最外层 ORDER BY），请核对后执行。";

        /// <summary>「更多」下拉内查找、替换、注释项的动作名称与悬浮提示。</summary>
        public const string SqlFindTip =
            "查找\r\n"
            + "在当前 SQL 中查找文本（Ctrl+F）。";
        public const string SqlReplaceTip =
            "替换\r\n"
            + "在当前 SQL 中查找并替换文本（Ctrl+H）。";
        public const string SqlCommentAction = "注释/取消注释";
        public const string SqlCommentTip =
            "注释/取消注释\r\n"
            + "切换当前行或所选行的 -- 行注释（Ctrl+/）。";

        /// <summary>SQL 编辑器查找替换的按钮和状态文字。</summary>
        public const string SqlFindAction = "查找";
        public const string SqlReplaceAction = "替换";
        public const string SqlFindPreviousAction = "上一处";
        public const string SqlFindNextAction = "下一处";
        public const string SqlFindMatchCaseAction = "区分大小写";
        public const string SqlFindWholeWordAction = "全字匹配";
        public const string SqlFindCloseAction = "关闭";
        public const string SqlReplaceAllAction = "全部替换";
        public const string SqlFindNone = "没有找到";
        public const string SqlFindWrappedFromStart = "已从开头继续";
        public const string SqlFindWrappedFromEnd = "已从末尾继续";
        public const string SqlFindCount = "{0} 处";
        public const string SqlFindPosition = "{0}/{1}";
        public const string SqlFindPositionNote = "{0}/{1}，{2}";
        public const string SqlFindReplaced = "已替换 {0} 处";

        /// <summary>查找框左侧折角收起时的悬浮说明。展开后改用 <see cref="SqlFindCollapseReplaceTip"/>。</summary>
        public const string SqlFindExpandReplaceTip =
            "展开替换\r\n"
            + "展开替换行。已经输入的查找文字保持不变。";

        /// <summary>查找框左侧折角展开时的悬浮说明。</summary>
        public const string SqlFindCollapseReplaceTip =
            "收起替换\r\n"
            + "收起替换行。查找文字和替换文字都留着。";

        /// <summary>查找框的悬浮说明。</summary>
        public const string SqlFindPatternTip =
            "查找\r\n"
            + "在当前 SQL 里查找这段文字。默认不区分大小写，不使用正则。";

        /// <summary>替换框的悬浮说明。</summary>
        public const string SqlReplacePatternTip =
            "替换为\r\n"
            + "用这段文字替换命中。美元符号按字面写入，不当成正则。";

        /// <summary>上一处按钮的悬浮说明。</summary>
        public const string SqlFindPreviousTip =
            "上一处\r\n"
            + "跳到上一处命中。到头后从末尾继续。";

        /// <summary>下一处按钮的悬浮说明。</summary>
        public const string SqlFindNextTip =
            "下一处\r\n"
            + "跳到下一处命中。到尾后从开头继续。";

        /// <summary>区分大小写的悬浮说明。</summary>
        public const string SqlFindMatchCaseTip =
            "区分大小写\r\n"
            + "勾选后，大小写不同不算命中。";

        /// <summary>全字匹配的悬浮说明。</summary>
        public const string SqlFindWholeWordTip =
            "全字匹配\r\n"
            + "只命中整段标识符，不命中更长名字里的一段。";

        /// <summary>关闭查找栏的悬浮说明。</summary>
        public const string SqlFindCloseTip =
            "关闭\r\n"
            + "关掉查找栏并回到代码。已输入的查找文字留到下次。";

        /// <summary>替换当前命中的悬浮说明。</summary>
        public const string SqlReplaceOneTip =
            "替换\r\n"
            + "替换当前命中并跳到下一处。当前选区不是命中时，只跳到下一处，不改文字。";

        /// <summary>全部替换的悬浮说明。</summary>
        public const string SqlReplaceAllTip =
            "全部替换\r\n"
            + "替换全部命中。一次撤销可整次回退。";

        /// <summary>查询工具行保存 SQL 的动作名称。</summary>
        public const string SaveQueryAction = "保存SQL";

        /// <summary>查询工具行保存按钮的悬浮提示。</summary>
        public const string SaveQueryTip =
            "保存（Ctrl+S）\r\n"
            + "将当前查询保存到 SQL 文件。";

        /// <summary>预览标题按钮和右键菜单共用的名称及说明；导入缓存而不重新查询。</summary>
        public const string PreviewImportAction = "导入Excel";
        /// <summary>执行下拉的直接导入动作名称。</summary>
        public const string ExecuteImportAction = "执行并导入Excel";
        /// <summary>直接导入的范围、确认顺序与结果上限说明。</summary>
        public const string ExecuteImportTip =
            ExecuteImportAction + "\r\n"
            + "先确认导入选项，再执行选区或光标所在语句，按导入Excel最大行数写入新工作簿，不更新预览。";
        public const string PreviewImportTip =
            PreviewImportAction + "\r\n"
            + "按当前可见行及排序，将预览缓存导入新建、打开且未保存的工作簿，不重新查询。可选择附带列信息；普通查询还可保存生成预览的 SQL 快照。";

        /// <summary>预览表右键「复制」的悬浮提示。</summary>
        public const string PreviewCopyTip =
            "复制\r\n"
            + "复制选中单元格；未选择时复制可见数据，不含行号和标题。";

        /// <summary>预览表右键「复制带标题」的悬浮提示。</summary>
        public const string PreviewCopyHeadersTip =
            "复制带标题\r\n"
            + "同时复制字段名、注释和类型；有选区时只复制选中部分。";

        /// <summary>预览列标题右键「复制标题」的悬浮提示。</summary>
        public const string PreviewCopyTitleTip =
            "复制标题\r\n"
            + "复制该列的名称、注释和类型。";

        /// <summary>结果预览和 Excel/WPS 工作表右键共用的钻取明细菜单名称。</summary>
        public const string DrillDownAction = "钻取明细(生成查询SQL)";

        /// <summary>结果预览右键「钻取明细(生成查询SQL)」的悬浮提示。</summary>
        public const string DrillDownPreviewTip =
            DrillDownAction + "\r\n"
            + "将当前预览 SQL、标题行与选中数据行（最多 20 行）发送给 AI 生成明细查询 SQL，并在新建查询页打开（不自动执行）。";

        /// <summary>Excel/WPS 工作表右键钻取按钮的简短提示。</summary>
        public const string DrillDownExcelScreenTip = DrillDownAction;

        /// <summary>Excel/WPS 工作表右键钻取按钮的详细提示。</summary>
        public const string DrillDownExcelSuperTip =
            "将当前工作表在 SQL 页中对应的原始 SQL、表头与选中数据行（最多 20 行）发送给 AI 生成明细查询 SQL，并在新建查询页打开（不自动执行）。仅对存在对应 SQL 任务的工作表数据行可用。";

        /// <summary>查询标题栏 AI 按钮的悬浮提示。</summary>
        public const string ToggleAiTip =
            "AI\r\n"
            + "展开或收起右侧对话栏。";

        /// <summary>左栏展开时，页签条最左端按钮的悬浮提示。</summary>
        public const string CollapseSidebarTip =
            "收起左栏（Ctrl+B）\r\n"
            + "隐藏「数据库连接」和「SQL 文件」，把空间让给编辑区。下次打开保持收起。";

        /// <summary>左栏收起时，页签条最左端按钮的悬浮提示。{0} 为 <see cref="SidebarCurrentConnection"/> 的结果。</summary>
        public const string ExpandSidebarTip =
            "展开左栏（Ctrl+B）\r\n"
            + "显示「数据库连接」和「SQL 文件」。\r\n"
            + "当前连接：{0}";

        /// <summary>左栏收起时窗体标题栏中的当前连接文字；参数为连接名和可选库名。</summary>
        public const string SidebarConnectionLabel = "当前连接：{0}";

        /// <summary>组合左栏收起时的 SQL 编辑窗体标题，将当前连接展示在标题栏而不挤占顶栏页签。</summary>
        /// <param name="connection">由 <see cref="SidebarCurrentConnection"/> 生成的连接描述。</param>
        /// <returns>用于 <c>Form.Text</c> 的完整标题文本。</returns>
        public static string SqlEditorCollapsedTitle(string connection)
        {
            return SqlEditorTitle + " - " + string.Format(SidebarConnectionLabel, connection);
        }

        /// <summary>把连接名和库名合成左栏收起时提示的一行，看不到连接树时仍能核对执行目标。</summary>
        /// <param name="connectionName">当前连接名。为空表示未设置。</param>
        /// <param name="databaseName">正在使用的库。为空时只显示连接名。</param>
        /// <returns>可直接放进提示的单行文字。</returns>
        public static string SidebarCurrentConnection(string connectionName, string databaseName)
        {
            if (string.IsNullOrWhiteSpace(connectionName)) return "未设置";
            return string.IsNullOrWhiteSpace(databaseName) ? connectionName : connectionName + " / " + databaseName;
        }

        /// <summary>对话页签条上新建按钮的悬浮提示。</summary>
        public const string AiNewConversationTip =
            "新建对话\r\n"
            + "开始一条空白对话，与右键「新建」相同。";

        /// <summary>对话正文下沿拖动手柄的悬浮提示。</summary>
        public const string AiInputResizeTip =
            "调整输入框高度\r\n"
            + "拖动对话正文下沿，改变输入框高度。松开后记住，下次打开仍用这个高度。";

        /// <summary>对话栏右上角关闭按钮的悬浮提示。</summary>
        public const string AiCloseChatTip =
            "收起\r\n"
            + "收起右侧对话栏，与再点一次「AI」相同。";

        /// <summary>AI 对话页签与历史条目右键菜单「查看本地日志」名称。</summary>
        public const string AiTabMenuOpenLocalLog = "查看本地日志";

        /// <summary>AI 右键菜单「新建」悬浮说明。</summary>
        public const string AiTabMenuNewTip =
            "新建对话\r\n"
            + "开始一条空白对话，不影响已有对话记录。";

        /// <summary>AI 右键菜单「重命名」悬浮说明。</summary>
        public const string AiTabMenuRenameTip =
            "重命名\r\n"
            + "修改并锁定对话标题，后续提问不再自动改名。";

        /// <summary>AI 右键菜单在「其他」只读记录上禁用「重命名」时的悬浮说明。</summary>
        public const string AiTabMenuRenameOtherDisabledTip =
            "重命名\r\n"
            + "历史交互记录仅支持查看，不能重命名。";

        /// <summary>AI 右键菜单「查看本地日志」悬浮说明。</summary>
        public const string AiTabMenuOpenLocalLogTip =
            "查看本地日志\r\n"
            + "在资源管理器中显示该对话的本地完整记录文件（含问答与脱敏后的请求/响应快照），方便核查与留存。";

        /// <summary>AI 右键菜单「归档」悬浮说明。</summary>
        public const string AiTabMenuArchiveTip =
            "归档\r\n"
            + "关闭当前页签并移入历史列表，随时可重新打开继续对话。";

        /// <summary>AI 右键菜单在已归档历史条目上禁用「归档」时的悬浮说明。</summary>
        public const string AiTabMenuArchiveAlreadyTip =
            "归档\r\n"
            + "该记录已归档，位于历史列表中。";

        /// <summary>AI 右键菜单「删除」悬浮说明。</summary>
        public const string AiTabMenuDeleteTip =
            "删除\r\n"
            + "删除该对话的本地记录文件（有内容时会先确认）；已写入的审计日志仍保留。";

        /// <summary>待定位的单对话本地记录文件已不存在时的提示文案。</summary>
        public const string AiConversationFileMissing =
            "该对话的本地记录文件不存在，可能已被移动或删除。";

        /// <summary>历史首页的空列表说明。</summary>
        public const string EmptyConversationHistory = "无";

        /// <summary>SQL 最近记录为空时的说明。</summary>
        public const string EmptyQueryHistory = "无";

        /// <summary>两处历史首页共用的分区标题。</summary>
        public const string RecentHistoryTitle = "最近";

        /// <summary>AI 首页「最近对话」标签标题。</summary>
        public const string AiRecentChatTitle = "最近对话";

        /// <summary>AI 首页「其他」交互记录标签标题。</summary>
        public const string AiRecentOtherTitle = "其他";

        /// <summary>AI 首页「其他」交互记录为空时的说明。</summary>
        public const string AiOtherEmptyHistory = "无";

        /// <summary>AI 首页「其他」记录的打开悬浮提示。</summary>
        public const string AiOtherHistoryOpenTip = "查看记录\r\n打开只读历史交互记录，可查看请求与响应详情。";

        /// <summary>AI 首页「其他」记录的删除悬浮提示。</summary>
        public const string AiOtherHistoryDeleteTip = "删除记录\r\n立即删除这条历史交互记录，不再确认；审计日志仍保留。";

        /// <summary>只读「其他」交互页签底栏提示。</summary>
        public const string AiOtherReadOnlyHint = "历史交互记录仅支持查看，不可继续对话。";

        /// <summary>阻止对只读「其他」交互记录重命名时的提示。</summary>
        public const string AiOtherRenameBlocked = "历史交互记录仅支持查看，不能重命名。";

        /// <summary>没有当前对话时的区域标题。</summary>
        public const string AiHomeTitle = "AI助手";

        /// <summary>没有查询页签时的区域标题。</summary>
        public const string SqlHomeTitle = "SQL编辑器（仅限只读查询）";

        /// <summary>查询文件的打开进度标题。</summary>
        public const string OpenRecentQueryTitle = "打开查询方案";

        /// <summary>打开查询文件时报告实际读取阶段。</summary>
        public const string OpenRecentQueryReading = "正在读取查询方案…";

        /// <summary>文件读取完成后的界面创建阶段。</summary>
        public const string OpenRecentQueryPublishing = "正在创建查询页签…";

        /// <summary>对象操作读取基础列目录时的进度说明。</summary>
        public const string ObjectStructureReading = "正在读取列目录…";

        /// <summary>对象查询在界面线程生成并发布页签时的进度说明。</summary>
        public const string ObjectQueryPublishing = "正在生成并显示查询…";

        /// <summary>表结构在界面线程转换并发布预览时的进度说明。</summary>
        public const string ObjectStructurePublishing = "正在准备并显示表结构…";

        /// <summary>AI 历史记录的打开说明。</summary>
        public const string AiHistoryOpenTip = "打开对话\r\n恢复到对话页签，可继续聊天。";

        /// <summary>AI 首页动作直接删除对话，与现有菜单确认区分。</summary>
        public const string AiHistoryDeleteTip = "删除对话\r\n立即删除这条对话，不再确认；审计日志仍保留。";

        /// <summary>关闭时区分写入文件和保留本地草稿。</summary>
        public const string CloseQueryPrompt = "文件“{0}”尚未保存，是否保存？\r\n选择“否”不写入文件，非空草稿会保留在最近查询中（最多 10 页）。";

        /// <summary>SQL 历史记录的打开说明。</summary>
        public const string QueryHistoryOpenTip = "恢复未保存的查询\r\n恢复关闭时的 SQL，不自动执行。";

        /// <summary>SQL 首页移除不删除源文件。</summary>
        public const string QueryHistoryRemoveTip = "移除快照\r\n移除后无法找回这份草稿，不删除原 SQL 文件。";

        /// <summary>文件操作成功但最近记录保存失败时，明确区别两种结果。</summary>
        public const string QueryHistoryWriteFailed = "SQL 文件已保存，但旧快照移除失败。";

        /// <summary>只有实际缺少 WebView2 运行库时才显示此说明。</summary>
        public const string AiBrowserRuntimeMissing = "缺少 WebView2 运行库，对话无法显示排版。";

        /// <summary>浏览器 COM 或其他初始化错误不误报为缺少运行库。</summary>
        public const string AiBrowserInitializationFailed = "对话显示组件初始化失败，请查看错误详情。";

        /// <summary>查询工具行新建按钮的悬浮提示。</summary>
        public const string NewQueryTip =
            "新建查询（Ctrl+N）\r\n"
            + "打开空白查询；保存后才生成 SQL 文件。";

        /// <summary>SQL 文件区没有根文件夹时，「新建文件夹」按钮的文字。</summary>
        public const string EmptySchemeNewCaption = "新建文件夹";

        /// <summary>SQL 文件区没有根文件夹时，「新建文件夹」的悬浮提示。</summary>
        public const string EmptySchemeNewTip =
            "新建文件夹\r\n"
            + "选择位置并输入名称，创建后加入列表。";

        /// <summary>SQL 文件区没有根文件夹时，「导入SQL查询目录（文件夹）」按钮的文字。</summary>
        public const string EmptySchemeImportCaption = "导入SQL查询目录（文件夹）";

        /// <summary>SQL 文件区没有根文件夹时，导入按钮的悬浮提示。</summary>
        public const string EmptySchemeImportTip =
            "导入SQL查询目录（文件夹）\r\n"
            + "可导入已有数据库工具的 SQL 目录，也可自行选择文件夹。导入不会复制或移动原文件。";

        /// <summary>SQL 文件树筛选框的空框占位符提示。</summary>
        public const string SchemeFilterCue = "输入文件名后按 Enter";

        /// <summary>SQL 文件树筛选框和放大镜的悬浮说明。</summary>
        public const string SchemeFilterTip =
            "筛选名称\r\n"
            + "输入文件夹或 SQL 文件名，点击放大镜或按 Enter 应用；清空后再次应用可恢复全部。";

        /// <summary>批量刷新任务表筛选框的空框占位符提示。</summary>
        public const string TaskFilterCue = "输入表名或摘要后按 Enter";

        /// <summary>批量刷新任务表筛选框和放大镜的悬浮说明。</summary>
        public const string TaskFilterTip =
            "筛选任务\r\n"
            + "按目标表名或 SQL 摘要筛选，点击放大镜或按 Enter 应用。隐藏的已勾选任务仍会参与刷新和美化。";

        /// <summary>预览表筛选框的空框占位符提示。</summary>
        public const string PreviewFilterCue = "输入内容后按 Enter";

        /// <summary>预览表筛选框和放大镜的悬浮说明。</summary>
        public const string PreviewFilterTip =
            "筛选预览\r\n"
            + "输入单元格内容，点击放大镜或按 Enter 应用；清空后再次应用可恢复全部。点击列标题可排序。";

        /// <summary>一个连接方案都没有时的说明。用于阻止打开查询或批量刷新，以及执行时列表已经为空。</summary>
        public const string NoConnectionPrompt =
            "还没有数据库连接。请先点击功能区「设置」，在「数据库连接」页点击「新建」。";

        /// <summary>已有连接但未设为当前连接时，预览、写入或批量刷新前的说明。</summary>
        public const string SetCurrentConnectionPrompt =
            "请在左侧「数据库连接」列表中选中一个连接，右键选择「设置为当前连接」。";

        /// <summary>关于窗上块标题，只放本机安装和版本。</summary>
        public const string AboutLocalHeading = "本机环境";

        /// <summary>关于页顶部版本卡片及更新操作尺寸与间距。</summary>
        public const string AboutVersionHeading = "版本与更新";
        public const int AboutUpdateButtonWidth = 120;
        public const int AboutUpdateButtonHeight = 36;
        public const int AboutUpdateSpacing = 8;

        /// <summary>关于窗下块标题，只放远端开源仓库。</summary>
        public const string AboutSourceHeading = "开源仓库";

        /// <summary>本机环境四行的小标题。</summary>
        public const string AboutProductCaption = "db-to-excel";
        public const string AboutOsCaption = "操作系统";
        public const string AboutOfficeCaption = "Microsoft Office";
        public const string AboutWpsCaption = "WPS";

        /// <summary>开源仓库两行的小标题和可打开的仓库页。</summary>
        public const string AboutGitHubCaption = "GitHub";
        public const string AboutGiteeCaption = "Gitee";
        public const string AboutGitHubUrl = "https://github.com/GouMaoMao/db-to-excel";
        public const string AboutGiteeUrl = "https://gitee.com/GouMaoMao/db-to-excel";

        /// <summary>本机没有安装对应办公软件时的正文。</summary>
        public const string AboutNotInstalled = "未安装";

        /// <summary>操作系统和 Office 位数。</summary>
        public const string About64Bit = "64 位";
        public const string About32Bit = "32 位";

        /// <summary>关于窗里版本检查的四种状态。发现新版本时用 <see cref="AboutUpdateFound"/>。</summary>
        public const string AboutChecking = "正在检查更新…";
        public const string AboutUpToDate = "已是最新版本";
        public const string AboutCheckFailed = "暂时无法检查更新";

        /// <summary>关于窗底部按钮。</summary>
        public const string AboutDownload = "浏览器下载";
        public const string AboutNoInstaller = "暂未提供安装包";

        /// <summary>发现新版本时显示浏览器下载提示。没有新版本时不占位置。</summary>
        public const string AboutRestartHint = "下载安装完成后，请重启 Excel/WPS 后才能生效。\r\n如果浏览器提示安装包不受信任，请依次选择“保留”→“仍然保留”→“仍要运行”。本软件由个人发布且未购买数字证书，代码已开源；您可以使用 AI 检查代码安全性，请放心使用。";

        /// <summary>功能区版本按钮的悬浮标题和说明。</summary>
        public const string AboutScreenTipTitle = "版本";
        public const string AboutScreenTipBody = "查看本机环境、开源仓库，以及是否有新版本。";

        /// <summary>开源仓库和底部按钮的悬浮说明。第一行是概述。</summary>
        public const string AboutGitHubTip = "GitHub\r\n在浏览器中打开 GitHub 上的开源仓库。";
        public const string AboutGiteeTip = "Gitee\r\n在浏览器中打开 Gitee 上的开源仓库。";
        public const string AboutDownloadTip = "浏览器下载\r\n打开所选版本的官方安装包地址。插件不下载、不执行安装包，也不关闭 Excel/WPS。";

        private const int EmSetCueBanner = 0x1501;

        /// <summary>读取当前程序集的产品版本，供 Ribbon 等界面展示。</summary>
        /// <remarks>优先使用三段的 AssemblyFileVersion，不读取程序集文件路径，避免 VSTO 缓存路径读不到版本。特性缺失时回退程序集版本号。</remarks>
        public static string FileVersion
        {
            get
            {
                Assembly assembly = typeof(AppPresentation).Assembly;
                AssemblyFileVersionAttribute attribute = Attribute.GetCustomAttribute(
                    assembly,
                    typeof(AssemblyFileVersionAttribute)) as AssemblyFileVersionAttribute;
                if (attribute != null && !string.IsNullOrWhiteSpace(attribute.Version))
                    return attribute.Version;

                return assembly.GetName().Version.ToString();
            }
        }

        /// <summary>功能区版本按钮的文字。有新版时在版本号后加括号。</summary>
        /// <param name="updateAvailable">远端 Release 高于本机产品版本时为 true。</param>
        /// <returns>形如「版本 2.1.2」或「版本 2.1.2（有新版）」。</returns>
        public static string AboutVersionLabel(bool updateAvailable)
        {
            string label = "版本 " + FileVersion;
            if (!updateAvailable)
                return label;
            return label + "（有新版）";
        }

        /// <summary>关于窗发现新版本时，跟在产品版本下面的状态。</summary>
        /// <param name="version">远端三段版本，不含前缀 v。</param>
        /// <returns>形如「发现新版本 2.1.3」。</returns>
        public static string AboutUpdateFound(string version)
        {
            return "发现新版本 " + (version ?? string.Empty);
        }

        /// <summary>退出 Excel/WPS 时主动弹出新版本提醒弹窗的标题、按钮及说明文案。</summary>
        public const string UpdatePromptTitle = "发现新版本";
        public const string UpdatePromptDownloadButton = "前往下载";
        public const string UpdatePromptSkipButton = "跳过此版本";
        public const string UpdatePromptLaterButton = "稍后提醒";
        public const string UpdatePromptEmptyNotes = "暂无更新说明，可前往发布页查看详情。";
        public const string UpdatePromptDownloadSubtext =
            "可在关闭 Excel / WPS 后下载并安装新版本。若浏览器提示安装包不受信任，请选择“保留”→“仍然保留”→“仍要运行”。";
        public const string UpdatePromptNoInstallerSubtext =
            "本次发布暂未附带安装包，下次启动后可在「设置 → 关于」打开开源仓库查看。";

        /// <summary>组装退出更新提醒弹窗的主次双层正文（首行主提示 + 换行灰色补充说明）。</summary>
        /// <param name="latestVersion">远端新版本号（不含前缀 v）。</param>
        /// <param name="currentVersion">当前插件产品版本号。</param>
        /// <param name="hasInstaller">是否附带经校验的官方安装包地址。</param>
        /// <returns>供 <c>MessageDialog</c> 展示的双层正文。</returns>
        public static string UpdatePromptBody(string latestVersion, string currentVersion, bool hasInstaller)
        {
            string lead = "发现新版本 v" + (latestVersion ?? string.Empty)
                + "（当前版本 v" + (currentVersion ?? string.Empty) + "）";
            string sub = hasInstaller ? UpdatePromptDownloadSubtext : UpdatePromptNoInstallerSubtext;
            return lead + "\r\n" + sub;
        }

        /// <summary>创建界面字体；本机缺失或不支持目标样式时回退系统默认字体。</summary>
        public static Font CreateUiFont(float size = DefaultFontSize, FontStyle style = FontStyle.Regular)
            => CreateFont(size, style, DefaultFontName);

        /// <summary>创建日志等宽字体；优先 Consolas，缺失或不支持目标样式时回退。</summary>
        public static Font CreateLogFont(float size = LogFontSize, FontStyle style = FontStyle.Regular)
            => CreateFont(size, style, LogFontName, DefaultFontName);

        /// <summary>为 SQL 编辑器创建等宽字体；优先 Cascadia Code Light，缺失或不支持 Regular 时回退。</summary>
        public static Font CreateCodeFont()
            => CreateFont(SqlEditorFontSize, FontStyle.Regular, SqlSheetFontName, "Cascadia Code", LogFontName, DefaultFontName);

        /// <summary>解析刷新日志字体；缺失或不支持 Regular 时回退，不下载字体。</summary>
        public static Font CreateRefreshLogFont()
            => CreateFont(RefreshLogFontSize, FontStyle.Regular, RefreshLogFontName, "Cascadia Mono", LogFontName, DefaultFontName);

        /// <summary>为 AI 详情与 SQL 差异回退区创建等宽字体；缺失或不支持 Regular 时回退。</summary>
        public static Font CreateAiDetailFont()
            => CreateFont(AiDetailFontSize, FontStyle.Regular, AiDetailFontName, "Cascadia Mono", LogFontName, DefaultFontName);

        /// <summary>按候选顺序创建精确匹配的磅制字体；全部失败时回退系统默认字体，不因字体问题阻断功能。</summary>
        /// <param name="size">目标字号（磅）。</param>
        /// <param name="style">目标样式。</param>
        /// <param name="candidates">按优先级排列的候选字体族名。</param>
        /// <returns>调用方负责释放的有效字体实例。</returns>
        internal static Font CreateFont(float size, FontStyle style, params string[] candidates)
        {
            if (candidates != null)
            {
                foreach (string name in candidates)
                {
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    try
                    {
                        Font font = new Font(name, size, style, GraphicsUnit.Point);
                        if (string.Equals(font.FontFamily.Name, name, StringComparison.OrdinalIgnoreCase))
                            return font;
                        font.Dispose();
                    }
                    catch (ArgumentException)
                    {
                        // 本机字体不支持目标样式（如部分环境下 Cascadia Code Light 不支持 Regular）时跳过并回退。
                    }
                }
            }

            try { return new Font(SystemFonts.DefaultFont.FontFamily, size, style, GraphicsUnit.Point); }
            catch (ArgumentException) { /* 系统默认字体不支持目标样式时继续回退 Regular。 */ }

            try { return new Font(SystemFonts.DefaultFont.FontFamily, size, FontStyle.Regular, GraphicsUnit.Point); }
            catch (ArgumentException) { return (Font)SystemFonts.DefaultFont.Clone(); }
        }

        /// <summary>基于已有字体派生新样式或字号；不支持目标样式时保持原样式，确保不抛出 ArgumentException。</summary>
        /// <param name="prototype">参考字体，为 null 时回退 <see cref="CreateUiFont"/>。</param>
        /// <param name="style">目标样式。</param>
        /// <param name="size">目标字号；为空时沿用 <paramref name="prototype"/> 字号。</param>
        /// <returns>调用方负责释放的有效字体实例。</returns>
        public static Font DeriveFont(Font prototype, FontStyle style, float? size = null)
        {
            if (prototype == null) return CreateUiFont(size ?? DefaultFontSize, style);
            float targetSize = size ?? prototype.Size;
            try { return new Font(prototype.FontFamily, targetSize, style, prototype.Unit); }
            catch (ArgumentException) { /* 目标样式不可用时回退原样式。 */ }

            try { return new Font(prototype.FontFamily, targetSize, prototype.Style, prototype.Unit); }
            catch (ArgumentException) { return (Font)prototype.Clone(); }
        }

        /// <summary>连接类型在界面上的标题。JDBC 显示为「通用连接（JDBC）」。</summary>
        /// <param name="providerId">Provider 标识。</param>
        /// <returns>用户可见标题；未知标识时回退原值。</returns>
        public static string ConnectionProviderTitle(string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId)) return string.Empty;
            switch (providerId.Trim().ToLowerInvariant())
            {
                case "sqlserver": return "SQL Server";
                case "mysql": return "MySQL";
                case "postgresql": return "PostgreSQL";
                case "sqlite": return "SQLite";
                case "duckdb": return "DuckDB";
                case "jdbc": return "通用连接（JDBC）";
                default: return providerId;
            }
        }

        /// <summary>连接编辑字段的悬停说明。第一行是概述，换行后是详述。</summary>
        /// <param name="providerId">当前数据源类型，用于区分 JDBC 用户名、DuckDB 数据库文件与其他库的说明。</param>
        /// <param name="fieldKey">字段键，如 host、jdbcUrl，或 name、provider、test、save、jdbcEnvironment。</param>
        /// <returns>悬停说明；未知键为空。</returns>
        public static string ConnectionFieldTip(string providerId, string fieldKey)
        {
            if (string.IsNullOrWhiteSpace(fieldKey)) return string.Empty;
            bool jdbc = string.Equals(providerId, "jdbc", StringComparison.OrdinalIgnoreCase);
            bool duckdb = string.Equals(providerId, "duckdb", StringComparison.OrdinalIgnoreCase);
            switch (fieldKey.Trim())
            {
                case "name":
                    return "显示名称\r\n在连接列表里显示的名字，方便认出环境。";
                case "provider":
                    return "数据源类型\r\n要连接的数据库种类。常见库选上面几项，没有再选通用连接（JDBC）。";
                case "host":
                    return "服务器\r\n数据库所在机器的主机名或 IP。";
                case "port":
                    return "端口\r\n一般用默认即可，除非管理员另有要求。";
                case "database":
                    return "数据库\r\n要查询的库名。";
                case "userName":
                    return jdbc
                        ? "用户名\r\n" + JdbcUserNameNote
                        : "用户名\r\n登录该库的账号；勾选 Windows 集成认证时可留空。";
                case "password":
                    return "密码\r\n登录该库的密码；勾选 Windows 集成认证时可留空。";
                case "filePath":
                    return duckdb
                        ? "数据库文件（可选）\r\n留空将以内存模式运行，可直接查询本地 Excel / Parquet / CSV；如需查询已有 .duckdb 文件，可点浏览选择（只读打开）。"
                        : "文件\r\n本机数据库文件路径，可点浏览选择。";
                case "jdbcUrl":
                    return "JDBC URL\r\n" + JdbcUrlNote + "\r\n示例：" + JdbcUrlCue;
                case "driverJars":
                    return "驱动 jar\r\n" + DriverJarNote;
                case "driverClass":
                    return "驱动类\r\n" + DriverClassNote;
                case "integratedSecurity":
                    return "Windows 集成认证\r\n勾选后用当前 Windows 账号登录，用户名和密码可留空。";
                case "encrypt":
                    return "加密连接\r\n传输是否加密。没有管理员要求时保持默认。";
                case "trustServerCertificate":
                    return "信任服务器证书\r\n内网或自签证书连不上时再勾选。";
                case "jdbcEnvironment":
                    return "配置 JDBC 环境\r\n检测或指定本机 Java。选了通用连接后，测试前需要可用的 java.exe。";
                case "test":
                    return "测试连接\r\n检查填写的信息；连接成功后才能保存。";
                case "save":
                    return "保存\r\n测试通过后才能保存。保存后可在查询里使用。";
                default:
                    return string.Empty;
            }
        }

        /// <summary>参数设置窗里某一项下方的灰色说明。会话状态不出现在设置窗，这里也不写。</summary>
        /// <param name="key">设置键，与 <c>CoreSettings</c> 中的持久化键相同。</param>
        /// <returns>一句定义；未知键为空，窗体不另占一行。</returns>
        public static string SettingNote(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return string.Empty;
            switch (key.Trim())
            {
                case "query.maxPreviewRows":
                    return "预览最多读取并显示的行数。";
                case "query.autoCountTruncatedPreview":
                    return "预览结果被上限截断后，自动在后台查询总行数并显示在状态栏；默认关闭，避免云数仓或远程文件产生额外扫描开销。";
                case "excel.maxExportRows":
                    return "批量刷新查询的数据行上限，不含标题；预览导入仅使用已有缓存，不另套此上限。";
                case "batch.mode":
                    return "Serial 为串行，逐项执行；Parallel 为并行，同时执行多项。";
                case "batch.maxParallelism":
                    return "并行时同时执行的任务数；串行时不生效。";
                case "query.timeoutSeconds":
                    return "单条查询的最长运行时间；超时后失败。";
                case "query.resultBlockSize":
                    return "每次读取的结果行数，不改变最终结果数量。";
                case "update.promptOnExit":
                    return "关闭 Excel 或 WPS 时，如检测到新版本则弹窗提醒并展示更新内容；已跳过的版本不再重复提醒。";
                default:
                    return string.Empty;
            }
        }

        /// <summary>给文本框设置灰色空框提示。句柄尚未创建时等创建后再设。</summary>
        /// <param name="textBox">目标文本框。</param>
        /// <param name="cue">提示文字。</param>
        public static void SetCueBanner(TextBox textBox, string cue)
        {
            if (textBox == null || string.IsNullOrEmpty(cue)) return;
            if (textBox.IsHandleCreated)
            {
                SendMessage(textBox.Handle, EmSetCueBanner, (IntPtr)1, cue);
                return;
            }

            EventHandler onCreated = null;
            onCreated = (sender, args) =>
            {
                textBox.HandleCreated -= onCreated;
                if (!textBox.IsDisposed && textBox.IsHandleCreated)
                {
                    SendMessage(textBox.Handle, EmSetCueBanner, (IntPtr)1, cue);
                }
            };
            textBox.HandleCreated += onCreated;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
    }
}
