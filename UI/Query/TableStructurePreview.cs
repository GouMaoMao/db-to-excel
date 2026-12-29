using System;
using System.Collections.Generic;
using DB2Sheet.Models;
using DB2Sheet.UI.Shared.Presentation;

namespace DB2Sheet.UI.Query
{
    /// <summary>将列目录转换为既有预览表可复制、筛选和导出的内存结果。</summary>
    /// <remarks>不访问数据库、文件或 Excel；保持列目录顺序与未知属性，不套数据行预览上限。</remarks>
    internal static class TableStructurePreview
    {
        /// <summary>创建以列名、数据类型和注释开头的七列结构结果，复制与导出沿用同一列序。</summary>
        public static BufferedQueryResult Create(IReadOnlyList<DatabaseColumnMetadata> fields)
        {
            if (fields == null) throw new ArgumentNullException(nameof(fields));
            string[] names =
            {
                AppPresentation.TableStructureNameHeader, AppPresentation.TableStructureTypeHeader,
                AppPresentation.TableStructureCommentHeader, AppPresentation.TableStructureNullableHeader,
                AppPresentation.TableStructurePrimaryHeader, AppPresentation.TableStructureForeignHeader,
                AppPresentation.TableStructureDefaultHeader
            };
            List<ResultColumn> columns = new List<ResultColumn>();
            foreach (string name in names) columns.Add(new ResultColumn(name, typeof(string)));
            object[,] rows = new object[fields.Count, names.Length];
            for (int i = 0; i < fields.Count; i++)
            {
                DatabaseColumnMetadata field = fields[i];
                rows[i, 0] = field.Name;
                rows[i, 1] = field.DataType;
                rows[i, 2] = field.Comment;
                rows[i, 3] = Flag(field.IsNullable);
                rows[i, 4] = Flag(field.IsPrimaryKey);
                rows[i, 5] = Flag(field.IsForeignKey);
                rows[i, 6] = field.DefaultValueKnown && field.DefaultExpression != null
                    ? field.DefaultExpression
                    : string.Empty;
            }
            return new BufferedQueryResult(columns.AsReadOnly(), new[] { rows }, fields.Count, false);
        }

        /// <summary>仅突出已确认属性，未设置或未知时留空以降低结构噪声。</summary>
        private static string Flag(bool? value)
        {
            return value == true ? AppPresentation.TableStructureYes : string.Empty;
        }
    }
}
