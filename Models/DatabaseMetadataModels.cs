using System;
using System.Collections.Generic;

namespace DB2Sheet.Models
{
    /// <summary>区分数据库目录中的表和视图对象。</summary>
    public enum DatabaseObjectKind
    {
        /// <summary>可直接查询的持久表。</summary>
        Table,
        /// <summary>由查询定义的数据库视图。</summary>
        View
    }

    /// <summary>描述当前账号可见的一个数据库。</summary>
    public sealed class DatabaseMetadata
    {
        /// <summary>创建数据库元数据。</summary>
        /// <param name="name">数据库名称。</param>
        /// <param name="isConnectionDefault">是否为连接打开后所在的库。JDBC 按驱动报告的活动目录标出；不知道时为 false。</param>
        public DatabaseMetadata(string name, bool isConnectionDefault = false)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("数据库名称不能为空。", nameof(name));
            Name = name;
            IsConnectionDefault = isConnectionDefault;
        }

        /// <summary>获取数据库名称。</summary>
        public string Name { get; }

        /// <summary>获取是否为连接打开后所在的库。方案没写库名、列表又有多个库时，用它确定当前库。</summary>
        public bool IsConnectionDefault { get; }
    }

    /// <summary>描述数据库内一个带架构归属的表或视图。</summary>
    public sealed class DatabaseObjectMetadata
    {
        /// <summary>创建数据库对象元数据。</summary>
        /// <param name="schemaName">对象所属架构；数据库不支持架构时使用空字符串。</param>
        /// <param name="name">对象名称。</param>
        /// <param name="kind">对象类型。</param>
        /// <param name="comment">数据库中的对象注释。没有注释时使用空字符串。</param>
        /// <param name="sqlName">JDBC 驱动根据其目录规则生成的 SQL 限定名称；内置数据源不需要提供。</param>
        /// <param name="sqlNameError">JDBC 命名规则读取失败的诊断；不影响浏览目录和结构。</param>
        public DatabaseObjectMetadata(string schemaName, string name, DatabaseObjectKind kind, string comment = null,
            string sqlName = null, string sqlNameError = null)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("数据库对象名称不能为空。", nameof(name));
            SchemaName = schemaName ?? string.Empty;
            Name = name;
            Kind = kind;
            Comment = comment ?? string.Empty;
            SqlName = sqlName ?? string.Empty;
            SqlNameError = sqlNameError ?? string.Empty;
        }

        /// <summary>获取对象所属架构。</summary>
        public string SchemaName { get; }
        /// <summary>获取对象名称。</summary>
        public string Name { get; }
        /// <summary>获取对象类型。</summary>
        public DatabaseObjectKind Kind { get; }
        /// <summary>获取数据库对象注释。没有注释时为空字符串。</summary>
        public string Comment { get; }
        /// <summary>获取驱动生成的 SQL 限定名称，不通过 URL 猜测 JDBC 方言。</summary>
        public string SqlName { get; }
        /// <summary>获取驱动无法提供限定名称时的诊断，由对象操作明确呈现。</summary>
        public string SqlNameError { get; }
    }

    /// <summary>描述表或视图的列，供 SQL 补全与结构查看共用。</summary>
    /// <remarks>原生类型和注释来自数据库目录；驱动没有提供时为空字符串，不影响按列名补全。</remarks>
    public sealed class DatabaseColumnMetadata
    {
        /// <summary>创建列元数据。</summary>
        /// <param name="schemaName">列所属架构。数据库不使用架构时为空字符串。</param>
        /// <param name="tableName">列所属的表或视图名称。</param>
        /// <param name="name">列名。</param>
        /// <param name="comment">列注释。没有时为空字符串。</param>
        /// <param name="dataType">数据库原生列类型。目录未提供时为空字符串。</param>
        /// <param name="isNullable">是否允许 SQL NULL；目录不能确定时为 null。</param>
        /// <param name="isPrimaryKey">是否为主键成员；目录不可用时为 null。</param>
        /// <param name="isForeignKey">是否为引用其他列的外键成员；目录不可用时为 null。</param>
        /// <param name="defaultValueKnown">是否能确定默认值；不能区分没有默认值与目录缺失时为 false。</param>
        /// <param name="defaultExpression">默认表达式原文；已知但为 null 时表示没有默认值。</param>
        /// <param name="commentMetadataAvailable">目录已成功确认注释值（可为空）时为 true；读取失败或数据源不提供注释信息时为 false。</param>
        public DatabaseColumnMetadata(string schemaName, string tableName, string name, string comment = null, string dataType = null,
            bool? isNullable = null, bool? isPrimaryKey = null, bool? isForeignKey = null,
            bool defaultValueKnown = false, string defaultExpression = null, bool commentMetadataAvailable = false)
        {
            if (string.IsNullOrWhiteSpace(tableName)) throw new ArgumentException("表名不能为空。", nameof(tableName));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("列名不能为空。", nameof(name));
            SchemaName = schemaName ?? string.Empty;
            TableName = tableName;
            Name = name;
            Comment = comment ?? string.Empty;
            DataType = dataType ?? string.Empty;
            CommentMetadataAvailable = commentMetadataAvailable;
            IsNullable = isNullable;
            IsPrimaryKey = isPrimaryKey;
            IsForeignKey = isForeignKey;
            DefaultValueKnown = defaultValueKnown;
            DefaultExpression = defaultExpression;
        }

        /// <summary>获取列所属架构。</summary>
        public string SchemaName { get; }

        /// <summary>获取列所属的表或视图名称。</summary>
        public string TableName { get; }

        /// <summary>获取列名。</summary>
        public string Name { get; }

        /// <summary>获取列注释。没有注释时为空字符串。</summary>
        public string Comment { get; }

        /// <summary>获取目录是否成功确认注释值；true 且注释为空表示确认没有注释。</summary>
        public bool CommentMetadataAvailable { get; }

        /// <summary>获取数据库目录报告的原生列类型；不以查询结果的 CLR 类型代替。</summary>
        public string DataType { get; }

        /// <summary>获取是否允许 SQL NULL；未知不等于允许。</summary>
        public bool? IsNullable { get; }
        /// <summary>获取本列是否参与主键；目录不可用时为 null。</summary>
        public bool? IsPrimaryKey { get; }
        /// <summary>获取本列是否通过外键引用其他列；目录不可用时为 null。</summary>
        public bool? IsForeignKey { get; }
        /// <summary>获取默认值目录是否已读取；为 true 且表达式为 null 表示没有默认值。</summary>
        public bool DefaultValueKnown { get; }
        /// <summary>获取数据库默认表达式原文；与 SQL NULL 字面量和空字符串字面量区分。</summary>
        public string DefaultExpression { get; }
    }

    /// <summary>保存一次结构读取的列清单及非致命属性目录错误。</summary>
    /// <remarks>只有基础列目录成功才返回；附加目录失败保留已读属性，由调用方呈现错误详情。</remarks>
    public sealed class DatabaseTableStructure
    {
        /// <summary>创建结构快照；调用方读取后不再修改集合。</summary>
        /// <param name="columns">按目录字段顺序排列的只读列清单。</param>
        /// <param name="warnings">附加属性读取的异常，由界面显式呈现。</param>
        public DatabaseTableStructure(IReadOnlyList<DatabaseColumnMetadata> columns, IReadOnlyList<Exception> warnings)
        {
            Columns = columns ?? throw new ArgumentNullException(nameof(columns));
            Warnings = warnings ?? throw new ArgumentNullException(nameof(warnings));
        }

        /// <summary>获取按数据库字段顺序排列的列。</summary>
        public IReadOnlyList<DatabaseColumnMetadata> Columns { get; }
        /// <summary>获取附加属性的读取异常；不能静默视为属性不存在。</summary>
        public IReadOnlyList<Exception> Warnings { get; }
    }
}
