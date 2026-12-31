using System;
using System.Collections.Generic;
using DB2Sheet.Contracts;

namespace DB2Sheet.Services
{
    /// <summary>为查询编辑器提供纯托管、零外部依赖的多方言 SQL 排版服务。</summary>
    /// <remarks>
    /// 服务不连接数据库，也不修改编辑器。内部通过 <see cref="SqlFormatTokenizer"/> 做无损词法切分，
    /// 再由 <see cref="SqlFormatLayout"/> 执行上下文感知的排版：仅调整空白与 SQL 关键字大小写，
    /// 绝不增删或改写字符串、注释、引号标识符、模板变量及多字符运算符。
    /// 两种模式均使用大写 SQL 关键字、两空格一级缩进和行尾逗号；默认展开模式在 <c>SELECT</c>（含可选 <c>DISTINCT</c>/<c>ALL</c>/<c>TOP</c>/Hint）、
    /// <c>GROUP BY</c>、<c>ORDER BY</c> 后让首字段另起一行并缩进两空格，对多条件/多分支/嵌套/超长 <c>CASE WHEN</c> 结构化展开且对齐 <c>END</c>；
    /// 紧凑模式尽量将字段与 <c>CASE</c> 留在单行。
    /// </remarks>
    public sealed class SqlFormattingService : ISqlFormattingService
    {
        /// <summary>按默认展开风格格式化 SQL（<c>SELECT</c> / <c>GROUP BY</c> / <c>ORDER BY</c> 首字段换行，一行一字段，行尾逗号）。</summary>
        /// <param name="sql">待格式化 SQL。空值和空白文本返回空字符串。</param>
        /// <returns>排版后的 SQL，沿用输入换行符（无换行输入默认使用 <c>\r\n</c>）。</returns>
        public string Format(string sql)
        {
            return Format(sql, false);
        }

        /// <summary>按所选松紧格式化 SQL，共用大写关键字、行尾逗号和两空格一级缩进。</summary>
        /// <param name="sql">待格式化 SQL。空值和空白文本返回空字符串。</param>
        /// <param name="compact">为 true 时字段及 <c>CASE</c> 尽量保持单行；为 false 时展开且在主要子句与复杂 <c>CASE</c> 上结构化换行。</param>
        /// <returns>排版后的 SQL，沿用输入换行符（无换行输入默认使用 <c>\r\n</c>）。</returns>
        public string Format(string sql, bool compact)
        {
            if (string.IsNullOrWhiteSpace(sql))
                return string.Empty;

            string lineBreak = (sql.IndexOf("\r\n", StringComparison.Ordinal) >= 0 || sql.IndexOf('\n') < 0)
                ? "\r\n"
                : "\n";
            List<SqlFormatToken> tokens = SqlFormatTokenizer.Tokenize(sql);
            return SqlFormatLayout.Format(tokens, compact, lineBreak);
        }
    }
}
