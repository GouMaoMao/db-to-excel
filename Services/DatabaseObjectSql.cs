using System;
using System.Collections.Generic;
using System.Text;
using DB2Sheet.Models;

namespace DB2Sheet.Services
{
    /// <summary>为对象查询和完整名称复制生成 SQL 限定名称，并拼出查看数据的 SELECT，不连接数据库或执行语句。</summary>
    internal static class DatabaseObjectSql
    {
        /// <summary>查看数据固定带上的行数。写进生成文本，不读取预览或导出设置。</summary>
        private const int ViewDataRowLimit = 100;

        /// <summary>按内置方言或 JDBC 目录已提供的规则引用名称，避免空格、关键字和点号改变对象归属。</summary>
        /// <param name="providerId">数据源标识。</param>
        /// <param name="database">对象实际所属数据库。</param>
        /// <param name="item">目录中的表或视图。</param>
        /// <returns>可放在 FROM 后的限定名称，不含连接名、树分组或注释。</returns>
        /// <exception cref="NotSupportedException">驱动没有提供可用的对象命名规则。</exception>
        public static string QualifiedName(string providerId, string database, DatabaseObjectMetadata item)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            if (providerId == "jdbc")
            {
                if (!string.IsNullOrWhiteSpace(item.SqlName)) return item.SqlName;
                throw new NotSupportedException("JDBC 驱动未提供可用的对象限定名称。请刷新连接树后重试。\r\n" + item.SqlNameError);
            }

            string open;
            string close;
            List<string> parts = new List<string>();
            ResolveQuotes(providerId, out open, out close);
            AppendScopeParts(providerId, database, item.SchemaName, parts);
            parts.Add(item.Name);
            parts.RemoveAll(string.IsNullOrEmpty);
            return string.Join(".", parts.ConvertAll(part => Quote(part, open, close)));
        }

        /// <summary>生成“查看数据”查询的 FROM 目标。JDBC 未返回限定名时退回目录原名，便于用户继续编辑。</summary>
        /// <param name="providerId">数据源标识。</param>
        /// <param name="database">对象实际所属数据库。</param>
        /// <param name="item">目录中的表或视图。</param>
        /// <param name="usedJdbcFallback">为 true 时表示 JDBC 限定名缺失，返回值来自目录原名拼接。</param>
        public static string QualifiedNameForQuery(string providerId, string database, DatabaseObjectMetadata item, out bool usedJdbcFallback)
        {
            usedJdbcFallback = false;
            if (providerId != "jdbc") return QualifiedName(providerId, database, item);
            if (!string.IsNullOrWhiteSpace(item?.SqlName)) return item.SqlName;
            usedJdbcFallback = true;
            return JdbcFallbackName(item);
        }

        /// <summary>按数据源规则生成列名表达式。JDBC 没有通用规则时保留原列名，避免猜测方言。</summary>
        public static string QualifiedColumnName(string providerId, string columnName)
        {
            if (string.IsNullOrWhiteSpace(columnName)) throw new ArgumentException("列名不能为空。", nameof(columnName));
            if (providerId == "jdbc") return columnName;
            string open;
            string close;
            ResolveQuotes(providerId, out open, out close);
            return Quote(columnName, open, close);
        }

        /// <summary>生成查看数据的 SELECT：一列一行，有注释写在行尾，并按方言限制 100 行。</summary>
        /// <param name="providerId">数据源标识。SQL Server 使用 top，其余使用 limit。</param>
        /// <param name="fromName">已按方言引用的 FROM 目标。</param>
        /// <param name="columns">目录返回的列，按原顺序输出；空名列跳过。</param>
        /// <returns>可编辑的 SELECT，以分号结束。不执行，也不追加分区条件。</returns>
        /// <remarks>
        /// 行尾注释只在目录给出非空白内容时写入。换行和制表符压成空格，避免注释吞掉下一列。
        /// JDBC 不判断驱动是否支持 limit，列名也不另加引号。
        /// </remarks>
        /// <exception cref="InvalidOperationException">没有可用列名。</exception>
        public static string SelectColumns(string providerId, string fromName, IReadOnlyList<DatabaseColumnMetadata> columns)
        {
            if (columns == null) throw new ArgumentNullException(nameof(columns));
            if (string.IsNullOrWhiteSpace(fromName)) throw new ArgumentException("FROM 目标不能为空。", nameof(fromName));

            List<string> names = new List<string>();
            List<string> comments = new List<string>();
            for (int i = 0; i < columns.Count; i++)
            {
                DatabaseColumnMetadata column = columns[i];
                if (column == null || string.IsNullOrWhiteSpace(column.Name)) continue;
                names.Add(QualifiedColumnName(providerId, column.Name));
                comments.Add(FlattenComment(column.Comment));
            }
            if (names.Count == 0)
                throw new InvalidOperationException("数据库目录未返回可用列，无法生成查询。");

            bool useTop = providerId == "sqlserver";
            StringBuilder sql = new StringBuilder();
            sql.Append(useTop ? "select top " + ViewDataRowLimit.ToString() : "select");
            for (int i = 0; i < names.Count; i++)
            {
                sql.Append(Environment.NewLine);
                sql.Append("  ");
                sql.Append(names[i]);
                if (i < names.Count - 1) sql.Append(',');
                if (comments[i].Length > 0)
                {
                    sql.Append(" -- ");
                    sql.Append(comments[i]);
                }
            }
            sql.Append(Environment.NewLine);
            sql.Append("from ");
            sql.Append(fromName);
            if (!useTop)
            {
                sql.Append(Environment.NewLine);
                sql.Append("limit ");
                sql.Append(ViewDataRowLimit.ToString());
            }
            sql.Append(';');
            return sql.ToString();
        }

        private static void AppendScopeParts(string providerId, string database, string schema, List<string> parts)
        {
            switch (providerId)
            {
                case "mysql":
                    parts.Add(string.IsNullOrEmpty(schema) ? database : schema);
                    break;
                case "sqlserver":
                    parts.Add(database);
                    parts.Add(schema);
                    break;
                case "postgresql":
                case "sqlite":
                case "duckdb":
                    parts.Add(schema);
                    break;
                default:
                    throw new NotSupportedException("当前数据源未提供对象命名规则：" + providerId);
            }
        }

        private static void ResolveQuotes(string providerId, out string open, out string close)
        {
            open = "\"";
            close = "\"";
            switch (providerId)
            {
                case "mysql":
                    open = "`";
                    close = "`";
                    break;
                case "sqlserver":
                    open = "[";
                    close = "]";
                    break;
                case "postgresql":
                case "sqlite":
                case "duckdb":
                    break;
                default:
                    throw new NotSupportedException("当前数据源未提供对象命名规则：" + providerId);
            }
        }

        private static string Quote(string identifier, string open, string close)
        {
            return open + identifier.Replace(close, close + close) + close;
        }

        /// <summary>把列注释收成单行。没有可见文字时返回空字符串，调用方就不写行尾注释。</summary>
        private static string FlattenComment(string comment)
        {
            if (string.IsNullOrWhiteSpace(comment)) return string.Empty;
            return comment.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        }

        private static string JdbcFallbackName(DatabaseObjectMetadata item)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            string name = (item.Name ?? string.Empty).Trim();
            if (name.Length == 0) throw new InvalidOperationException("JDBC 目录未返回对象名称，无法生成查询。");
            string schema = (item.SchemaName ?? string.Empty).Trim();
            return schema.Length == 0 ? name : schema + "." + name;
        }
    }
}
