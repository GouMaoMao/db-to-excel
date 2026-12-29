using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using DB2Sheet.Contracts;
using DB2Sheet.Infrastructure;

namespace DB2Sheet.Storage
{
    /// <summary>把 JDBC 环境设置保存到 jdbc-environment.json。</summary>
    /// <remarks>
    /// 读写通过锁串行化。读取失败保留源文件并上抛，仅文件或父目录明确不存在时使用空路径。
    /// 保存使用临时文件替换。旧字段如 JavaMode、DriverDirectory 会被忽略。
    /// </remarks>
    public sealed class JdbcEnvironmentStore : IJdbcEnvironmentStore
    {
        private readonly object _syncRoot = new object();
        private readonly ApplicationPaths _paths;
        private readonly JavaScriptSerializer _serializer = new JavaScriptSerializer();

        /// <summary>创建存储。</summary>
        /// <param name="paths">应用数据目录。</param>
        public JdbcEnvironmentStore(ApplicationPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        }

        /// <inheritdoc/>
        /// <remarks>JavaExecutable 为可选字段，缺失仍返回空路径；空根或读取错误不视为新配置。</remarks>
        public string LoadJavaPath()
        {
            lock (_syncRoot)
            {
                string file = _paths.JdbcEnvironmentFile;
                string json;
                try
                {
                    json = File.ReadAllText(file, Encoding.UTF8);
                }
                catch (FileNotFoundException)
                {
                    return string.Empty;
                }
                catch (DirectoryNotFoundException)
                {
                    return string.Empty;
                }

                JdbcEnvironmentDocument document = _serializer.Deserialize<JdbcEnvironmentDocument>(json);
                if (document == null)
                    throw new InvalidDataException("jdbc-environment.json 必须包含配置对象。");
                return document.JavaExecutable ?? string.Empty;
            }
        }

        /// <inheritdoc/>
        public void SaveJavaPath(string path)
        {
            lock (_syncRoot)
            {
                var document = new JdbcEnvironmentDocument { Version = 3, JavaExecutable = path ?? string.Empty };
                _paths.EnsureDirectories();
                AtomicFile.Write(_paths.JdbcEnvironmentFile, _serializer.Serialize(document), deleteExistingBackup: false);
            }
        }

        /// <summary>定义 JDBC 环境 JSON 的版本和 Java 路径字段。</summary>
        private sealed class JdbcEnvironmentDocument
        {
            public int Version { get; set; }
            public string JavaExecutable { get; set; }
        }
    }
}
