using System;
using System.Collections.Generic;
using DB2Sheet.Models;

namespace DB2Sheet.Contracts
{
    /// <summary>管理可持久化的数据库连接方案。</summary>
    public interface IConnectionProfileRepository
    {
        /// <summary>连接方案保存或删除后触发。</summary>
        event EventHandler<ConnectionProfilesChangedEventArgs> Changed;
        /// <summary>获取全部连接方案的不可变快照。</summary>
        IReadOnlyList<ConnectionProfileSnapshot> GetAll();
        /// <summary>按标识获取连接方案快照，不存在时返回 <see langword="null"/>。</summary>
        /// <param name="id">连接方案标识。</param>
        ConnectionProfileSnapshot GetById(string id);
        /// <summary>新增或更新连接方案。</summary>
        /// <param name="profile">要持久化的可变连接模型。</param>
        void Save(ConnectionProfile profile);
        /// <summary>删除指定连接方案。</summary>
        /// <param name="id">连接方案标识。</param>
        void Delete(string id);
    }

    /// <summary>管理用户加入的 SQL 文件夹，以及其中的 <c>.sql</c> 文件。</summary>
    /// <remarks>
    /// 根文件夹路径记在设置里。列出某一层时不递归。读取全部文件会走完每个根，供引用已保存的 SQL。
    /// </remarks>
    public interface IQueryProfileRepository
    {
        /// <summary>获取已加入的根文件夹。顺序与用户加入时一致。</summary>
        IReadOnlyList<string> GetRoots();

        /// <summary>把文件夹加为根。与已有根相同、位于某个根下或包住某个根时拒绝。</summary>
        /// <param name="path">要加入的文件夹。</param>
        /// <param name="error">拒绝时的说明。成功时为空。</param>
        /// <returns>已经写入根列表时为 true。</returns>
        bool TryAddRoot(string path, out string error);

        /// <summary>从根列表拿掉文件夹。不删除磁盘上的文件。</summary>
        /// <param name="path">根文件夹的完整路径。</param>
        void RemoveRoot(string path);

        /// <summary>列出文件夹的下一层。文件夹在前，然后是 <c>.sql</c>，各类按名称排序。</summary>
        /// <param name="directory">要列出的文件夹。</param>
        /// <returns>这一层的条目。文件夹不存在时为空列表。</returns>
        IReadOnlyList<QuerySchemeNode> List(string directory);

        /// <summary>读取全部根下面的 <c>.sql</c> 文件。会遍历子文件夹。</summary>
        IReadOnlyList<QueryProfile> GetAll();

        /// <summary>按完整路径读取 SQL 文件。不存在时返回 <see langword="null"/>。</summary>
        /// <param name="id">文件完整路径。</param>
        QueryProfile GetById(string id);

        /// <summary>把 SQL 正文写入指定路径。采用临时文件替换，编码为无 BOM 的 UTF-8。</summary>
        /// <param name="profile">标识是目标路径，正文是要写入的 SQL。</param>
        void Save(QueryProfile profile);

        /// <summary>只移动文件，不改写内容。目标已存在时由调用方先处理。</summary>
        /// <param name="sourcePath">现有文件的完整路径。</param>
        /// <param name="destinationPath">新的完整路径。</param>
        void Move(string sourcePath, string destinationPath);

        /// <summary>删除指定 SQL 文件。</summary>
        /// <param name="id">文件完整路径。</param>
        void Delete(string id);
    }
}
