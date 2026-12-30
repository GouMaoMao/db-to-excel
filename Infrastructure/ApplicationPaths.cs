using System;
using System.IO;

namespace DB2Sheet.Infrastructure
{
    /// <summary>集中计算插件配置、查询、连接和日志文件的本地路径。</summary>
    /// <remarks>默认根目录位于当前用户的 LocalApplicationData 下；可注入自定义目录用于测试或隔离环境。</remarks>
    public sealed class ApplicationPaths
    {
        /// <summary>创建应用路径集合。</summary>
        /// <param name="rootDirectory">自定义根目录；为空时使用默认用户目录。</param>
        public ApplicationPaths(string rootDirectory = null)
        {
            RootDirectory = rootDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DB2Sheet");
        }

        /// <summary>获取所有应用数据的根目录。</summary>
        public string RootDirectory { get; }
        /// <summary>获取连接方案 JSON 文件路径。</summary>
        public string ConnectionsFile => Path.Combine(RootDirectory, "connections.json");
        /// <summary>获取最近关闭的未保存查询快照文件路径。</summary>
        public string QueryDraftsFile => Path.Combine(RootDirectory, "query-drafts.json");
        /// <summary>获取用户设置 JSON 文件路径。</summary>
        public string SettingsFile => Path.Combine(RootDirectory, "settings.json");
        /// <summary>获取数据库连接树的库与架构持久化缓存文件路径。</summary>
        public string DatabaseTreeCacheFile => Path.Combine(RootDirectory, "database-tree-cache.json");
        /// <summary>获取 JDBC 环境 JSON 文件路径。</summary>
        public string JdbcEnvironmentFile => Path.Combine(RootDirectory, "jdbc-environment.json");
        /// <summary>获取日志目录路径。</summary>
        public string LogsDirectory => Path.Combine(RootDirectory, "Logs");

        /// <summary>获取模型配置文件路径。密钥在文件里是 DPAPI 密文。</summary>
        public string AiModelsFile => Path.Combine(RootDirectory, "ai-models.json");

        /// <summary>获取用户可编辑的 AI 思考强度 API 参数映射文件路径。</summary>
        public string AiThinkingMappingsFile => Path.Combine(RootDirectory, "ai-thinking-mappings.json");

        /// <summary>获取 Skill 目录。每份 Skill 是以名称命名的 Markdown 文件，只作上下文。</summary>
        public string AiSkillsDirectory => Path.Combine(RootDirectory, "ai-skills");

        /// <summary>获取 AI 对话目录。一条对话一个文件。</summary>
        public string AiConversationsDirectory => Path.Combine(RootDirectory, "ai-conversations");

        /// <summary>获取 AI 对话图片缓存目录。按内容 SHA-256 去重存放压缩后的图片，按需创建。</summary>
        public string AiConversationImagesDirectory => Path.Combine(AiConversationsDirectory, "images");

        /// <summary>获取 WebView2 用户数据目录。浏览器缓存放在这里，不放安装目录。</summary>
        public string WebView2UserDataDirectory => Path.Combine(RootDirectory, "webview2");

        /// <summary>确保根目录、AI 目录和日志目录存在。</summary>
        public void EnsureDirectories()
        {
            Directory.CreateDirectory(RootDirectory);
            Directory.CreateDirectory(AiSkillsDirectory);
            Directory.CreateDirectory(AiConversationsDirectory);
            Directory.CreateDirectory(WebView2UserDataDirectory);
            Directory.CreateDirectory(LogsDirectory);
        }
    }
}
