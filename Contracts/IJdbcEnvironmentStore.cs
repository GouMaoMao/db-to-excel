namespace DB2Sheet.Contracts
{
    /// <summary>读取和保存本机 Java 路径。</summary>
    public interface IJdbcEnvironmentStore
    {
        /// <summary>读取环境设置。文件不存在时返回空路径。</summary>
        /// <returns>已保存的 Java 可执行文件路径。</returns>
        string LoadJavaPath();

        /// <summary>将 Java 可执行文件路径保存到本机。</summary>
        /// <param name="path">待保存的路径；空值表示未指定。</param>
        void SaveJavaPath(string path);
    }
}
