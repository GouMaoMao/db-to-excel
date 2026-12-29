using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DB2Sheet.Models;

namespace DB2Sheet.Contracts
{
    /// <summary>定义关系型数据库提供程序的数据库目录浏览能力。</summary>
    /// <remarks>
    /// 实现负责创建、打开并释放元数据查询所需的连接、命令和读取器。一次调用只打开一次连接，读完即关。
    /// 打开和读取的阶段通过 <see cref="IProgress{T}"/> 报告；没有接收器时不报告，也不弹出界面。
    /// 方法可在后台线程完成。调用方必须使用取消令牌停止不再需要的加载，并将返回结果切换到 UI 线程后再绑定控件。
    /// </remarks>
    public interface IDatabaseMetadataProvider
    {
        /// <summary>异步列举当前账号可见的数据库。</summary>
        /// <param name="profile">作为服务器地址和身份凭据来源的连接快照。</param>
        /// <param name="progress">这次打开的进度。为空时不报告。不写地址、密码或 SQL。</param>
        /// <param name="cancellationToken">用于取消连接和目录查询的令牌。</param>
        /// <returns>按名称排序的数据库元数据只读列表。</returns>
        /// <exception cref="System.OperationCanceledException">操作被取消。</exception>
        /// <exception cref="System.Data.Common.DbException">连接失败或账号无权读取数据库目录。</exception>
        Task<IReadOnlyList<DatabaseMetadata>> GetDatabasesAsync(
            ConnectionProfileSnapshot profile,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <summary>异步列举指定数据库内当前账号可见的架构。</summary>
        /// <param name="profile">作为服务器地址和身份凭据来源的连接快照。</param>
        /// <param name="databaseName">要读取的数据库名称。</param>
        /// <param name="progress">这次打开的进度。为空时不报告。不写地址、密码或 SQL。</param>
        /// <param name="cancellationToken">用于取消连接和目录查询的令牌。</param>
        /// <returns>按名称排序的架构名称只读列表。数据源无独立架构层时可返回数据库自身或默认架构。</returns>
        /// <remarks>实现负责创建并释放目录连接。MySQL/SQLite 等无独立架构层的数据源可在校验参数后直接返回而不连库。</remarks>
        /// <exception cref="System.OperationCanceledException">操作被取消。</exception>
        /// <exception cref="System.Data.Common.DbException">数据库不可访问或目录查询失败。</exception>
        Task<IReadOnlyList<string>> GetSchemasAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <summary>异步列举指定数据库内当前账号可见的表和视图。</summary>
        /// <param name="profile">作为服务器地址和身份凭据来源的连接快照。</param>
        /// <param name="databaseName">要读取的数据库名称。</param>
        /// <param name="progress">这次打开的进度。为空时不报告。不写地址、密码或 SQL。</param>
        /// <param name="cancellationToken">用于取消连接和目录查询的令牌。</param>
        /// <returns>按架构、类型和名称排序的数据库对象只读列表。</returns>
        /// <exception cref="System.OperationCanceledException">操作被取消。</exception>
        /// <exception cref="System.Data.Common.DbException">数据库不可访问或目录查询失败。</exception>
        Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <summary>异步列举指定数据库和架构下特定种类（表或视图）的可见对象。</summary>
        /// <param name="profile">作为服务器地址和身份凭据来源的连接快照。</param>
        /// <param name="databaseName">要读取的数据库名称。</param>
        /// <param name="schemaName">要读取的架构名称；为空或为 default 时匹配默认架构或空架构。</param>
        /// <param name="kind">对象种类（表或视图）。</param>
        /// <param name="progress">这次打开的进度。为空时不报告。不写地址、密码或 SQL。</param>
        /// <param name="cancellationToken">用于取消连接和目录查询的令牌。</param>
        /// <returns>按名称排序的数据库对象只读列表。</returns>
        /// <remarks>实现负责创建并释放目录连接。只返回请求架构与种类的对象，减小大库浏览开销。</remarks>
        /// <exception cref="System.OperationCanceledException">操作被取消。</exception>
        /// <exception cref="System.Data.Common.DbException">数据库不可访问或目录查询失败。</exception>
        Task<IReadOnlyList<DatabaseObjectMetadata>> GetDatabaseObjectsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            string schemaName,
            DatabaseObjectKind kind,
            IProgress<OperationProgress> progress,
            CancellationToken cancellationToken);

        /// <summary>异步读取指定表的列。表列表为空时不查询，返回空列表。</summary>
        /// <param name="profile">作为服务器地址和身份凭据来源的连接快照。</param>
        /// <param name="databaseName">要读取的数据库名称。</param>
        /// <param name="tables">要读取列的表。为空或没有项时不连库。</param>
        /// <param name="cancellationToken">用于取消连接和目录查询的令牌。</param>
        /// <returns>这些表中的列。注释读不到时列名仍然返回，注释为空字符串。</returns>
        /// <remarks>
        /// 只查列出的表，不预先扫整库。实现打开连接、读完即关。可在后台线程完成。
        /// 失败时由调用方保留已有缓存，不把目录缺口弹给用户。
        /// </remarks>
        /// <exception cref="System.OperationCanceledException">操作被取消。</exception>
        /// <exception cref="System.Data.Common.DbException">数据库不可访问或目录查询失败。</exception>
        Task<IReadOnlyList<DatabaseColumnMetadata>> GetColumnsAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            IReadOnlyList<DatabaseObjectMetadata> tables,
            CancellationToken cancellationToken);

        /// <summary>读取一个对象的列与尽力取得的约束属性，不查询数据行。</summary>
        /// <param name="profile">用于读取目录的连接快照。</param>
        /// <param name="databaseName">所选对象实际所属数据库。</param>
        /// <param name="databaseObject">所选表或视图，包含其真实架构和对象类型。</param>
        /// <param name="cancellationToken">取消连接和目录读取；取消不返回部分结果。</param>
        /// <returns>按字段顺序排列的结构及需明确呈现的附加目录诊断。</returns>
        /// <remarks>由实现拥有并释放目录连接；可后台调用、可取消。基础列失败抛出，附加目录失败返回诊断及未知属性。</remarks>
        Task<DatabaseTableStructure> GetTableStructureAsync(
            ConnectionProfileSnapshot profile,
            string databaseName,
            DatabaseObjectMetadata databaseObject,
            CancellationToken cancellationToken);

        /// <summary>从持久化连接派生使用指定数据库的临时快照。</summary>
        /// <param name="profile">原始连接快照。</param>
        /// <param name="databaseName">查询执行应使用的数据库名称。</param>
        /// <returns>参数已复制且数据库已替换的临时快照；不会修改仓储中的方案。</returns>
        ConnectionProfileSnapshot CreateDatabaseSnapshot(
            ConnectionProfileSnapshot profile,
            string databaseName);
    }
}
