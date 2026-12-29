# 通过 DuckDB 查询本地 Excel / Parquet 文件

不用装数据库，也不用先把大文件导进表格，直接用 SQL 查询电脑里的 `.xlsx`、`.parquet`、`.csv` 文件，把汇总结果写回 Excel / WPS。

> **使用前提**：仅支持 **64 位** Excel / WPS，插件已自带引擎，无需单独安装 DuckDB。

## 1. 新建连接

1. 打开 Excel 或 WPS，进入「**db-to-excel → 设置 → 数据库连接 → 新建**」。
2. **数据源类型**选 `DuckDB`。
3. **显示名称**填个好认的名字（如 `本地文件查询`）。
4. **数据库文件**直接**留空**即可（自动以内存模式运行，可直接查询本地 Excel / Parquet / CSV）。
   > 如果你已有 `.duckdb` 数据库文件、想查询里面的表，也可以点「浏览…」选择；插件会以只读方式打开，不会修改原文件。
5. 点「**测试连接**」，通过后点「**保存**」。

连接保存后，在「SQL 编辑」或「批量刷新」左侧右键将该连接「**设为当前连接**」即可开始查询。

## 2. 常用 SQL 示例（直接套用）

> Windows 路径建议用正斜杠 `/`，例如 `'D:/data/销售明细.xlsx'`。

### 2.1 查询本地 Excel（`.xlsx`）

读取默认第一个工作表：

```sql
SELECT *
FROM read_xlsx('D:/data/2025销售明细.xlsx');
```

指定工作表、读取区域，并按文本读取（防止长单号/身份证变成科学计数法或丢前导零）：

```sql
SELECT *
FROM read_xlsx(
    'D:/data/2025销售明细.xlsx',
    sheet = '一季度',
    range = 'A1:H5000',
    all_varchar = true
);
```

合并多个结构相同的 Excel 文件：

```sql
SELECT '1月' AS 月份, * FROM read_xlsx('D:/data/sales_202501.xlsx', sheet = '明细')
UNION ALL BY NAME
SELECT '2月' AS 月份, * FROM read_xlsx('D:/data/sales_202502.xlsx', sheet = '明细');
```

> - 仅支持 `.xlsx`（旧版 `.xls` 请先另存为 `.xlsx`）。
> - 首次查 `.xlsx` 需要联网自动加载扩展，之后可离线使用；无需手写 `INSTALL` 或 `LOAD`。

### 2.2 查询本地 Parquet / CSV

查询单个 Parquet（CSV 同理，换成 `read_csv` 即可）：

```sql
SELECT *
FROM read_parquet('D:/data/orders.parquet')
LIMIT 100;
```

一次合并整个文件夹里的多个 Parquet：

```sql
SELECT *
FROM read_parquet('D:/data/orders/*.parquet', union_by_name = true, filename = true)
WHERE order_date >= DATE '2025-01-01';
```

### 2.3 跨文件关联汇总（Parquet + Excel 维表）

适合把几百万行 Parquet 明细和手工维护的 Excel 映射表直接关联汇总，只把结果写进报表：

```sql
WITH orders AS (
    SELECT dept_code, amount
    FROM read_parquet('D:/data/orders.parquet')
    WHERE order_date >= DATE '2025-01-01'
),
dept_map AS (
    SELECT dept_code, dept_name
    FROM read_xlsx('D:/data/部门映射表.xlsx', sheet = '映射')
)
SELECT
    d.dept_name AS 部门,
    COUNT(*) AS 订单数,
    SUM(o.amount) AS 总金额
FROM orders o
LEFT JOIN dept_map d ON o.dept_code = d.dept_code
GROUP BY d.dept_name
ORDER BY 总金额 DESC;
```

把多段这样的汇总 SQL 放进工作簿的 `SQL` 工作表，也能直接用「**批量刷新**」一键更新多张报表。

### 2.4 查询阿里云 OSS / S3 上的 Parquet

可以直接在查询前用临时 `CREATE OR REPLACE SECRET` 配置 OSS 凭据，再执行 `SELECT`（**注意需选中整段 SQL 一起执行**）：

```sql
CREATE OR REPLACE SECRET oss_secret (
  TYPE s3,
  PROVIDER config,
  KEY_ID '你的AK',
  SECRET '你的SK',
  REGION 'cn-beijing',
  ENDPOINT 'oss-cn-beijing.aliyuncs.com',
  URL_STYLE 'vhost',
  USE_SSL true
);
SELECT * FROM read_parquet('s3://bucket-name/path/file.parquet');
```

> 密钥仅在当次查询的内存会话中生效，不写入磁盘；首次查询 `s3://` 会自动下载加载 `httpfs` 扩展。

## 3. 常见问题

| 问题 | 解决办法 |
| --- | --- |
| 提示「当前 Excel 不是 64 位进程」 | 改用 64 位 Excel 或 WPS（可在「设置 → 关于」查看本机信息） |
| 提示 `.xlsx` 无法打开或被占用 | 该 Excel 文件正在被打开编辑，先关闭源文件或复制一份再查 |
| 首次查 `.xlsx` 提示扩展下载失败 | 首次读 Excel 需联网自动下载扩展；Parquet 和 CSV 完全离线可用 |
| 提示不允许 `LOAD` / `COPY` / `CREATE` | 插件仅支持只读查询，直接写 `SELECT ...` 即可 |

## 4. 官方参考

[DuckDB Parquet 文档](https://duckdb.org/docs/stable/data/parquet/overview.html) · [DuckDB Excel 文档](https://duckdb.org/docs/stable/core_extensions/excel.html) · [DuckDB CSV 文档](https://duckdb.org/docs/stable/data/csv/overview.html)
