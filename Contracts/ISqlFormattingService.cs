namespace DB2Sheet.Contracts
{
    /// <summary>为 SQL 编辑器提供无数据库副作用的文本格式化。</summary>
    public interface ISqlFormattingService
    {
        /// <summary>按默认展开风格排版：主要子句首项换行、一行一字段、行尾逗号，复杂 <c>CASE WHEN</c> 结构化展开且对齐 <c>END</c>。</summary>
        /// <param name="sql">待格式化 SQL。字符串、注释、引号标识符、变量与运算符内容保持不变。</param>
        /// <returns>格式化后的 SQL。</returns>
        string Format(string sql);

        /// <summary>按所选松紧排版。关键字大写（保护成员名、别名、函数名与常见列名），两空格一级缩进，逗号在行尾。</summary>
        /// <param name="sql">待格式化 SQL。字符串、注释、引号标识符、变量与运算符内容保持不变。</param>
        /// <param name="compact">为 true 时字段及 <c>CASE</c> 尽量放在一行；为 false 时按结构展开。</param>
        /// <returns>格式化后的 SQL。</returns>
        string Format(string sql, bool compact);
    }
}
