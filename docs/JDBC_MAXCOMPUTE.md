# 阿里云 MaxCompute JDBC 连接配置

## 1. 前置准备

- 向管理员申请 AccessKey ID、AccessKey Secret 及对应 MaxCompute 项目权限，优先使用最小权限的 RAM 用户，不使用阿里云登录密码。
- 账号需为项目成员，具有目标表的 `Select` 权限；需要查询超过 10000 行时，还需所有源表的 `Download` 权限。
- 本机准备 JDK，在插件「设置 → JDBC 环境」检测或指定 `java.exe`。插件只提供下载页入口，不自动安装 JDK，也不附带厂商驱动。

## 2. 新建连接

1. 打开 Excel 或 WPS，进入「db-to-excel → 设置 → 数据库连接 → 新建」。
2. 数据源类型选择：通用连接（JDBC）。

如果连接编辑页提示缺少环境，点「配置 JDBC 环境」前先记下所需参数；跳转会关闭编辑并放弃未保存修改。配置后重新新建或编辑连接。

3. 填写连接参数：

- **JDBC URL**。示例：`jdbc:odps:http://service.<地域>.maxcompute.aliyun.com/api?project=<你的项目名>&interactiveMode=true&enableLimit=false`（Endpoint 地址和项目名可找管理员获取）


| 参数                 | 是否必填 | 说明                                                                 |
| ------------------ | ---- | ------------------------------------------------------------------ |
| Endpoint           | 必填 | MaxCompute 对应地域及网络的服务地址 |
| project            | 必填 | MaxCompute 项目名称 |
| interactiveMode    | 可选 | `true` 开启 MaxQA/MCQA 1.0，需项目及资源支持 |
| useProjectTimeZone | 可选 | `true` 使用项目时区 |
| enableLimit        | 可选 | `false` 放开默认 10000 行限制并检查 Download 权限；默认 `true` 时不检查该权限 |
| autoSelectLimit    | 可选 | MaxQA/MCQA 1.0 的自动查询上限；公有云弹性环境默认约 100 万行。仅 `enableLimit=false` 时生效，驱动 v3.2.29 后设置它会自动关闭 enableLimit |

驱动的 10000 行限制无法由插件「最大导出数据行数」放大；驱动正常结束结果集时，插件仍可能显示成功。需更多行时，在「设置 → 数据库连接」编辑已保存连接的 URL，设置 `enableLimit=false` 后重新查询，并确保 SQL 涉及的所有源表都有 Download 权限。

`instanceTunnelMaxRecord` 也仅在 `enableLimit=false` 时生效，用于限制结果集记录数；其他驱动或服务端限制仍可能存在。项目数据保护还可能以 `READ_TABLE_MAX_ROW` 限制结果；公网 Endpoint 下载可能产生流量费。上述参数随驱动版本和运行模式变化，以文末官方文档为准。


- **驱动 jar**。从[官方使用说明](https://help.aliyun.com/zh/maxcompute/user-guide/usage-notes-2)或[驱动 Releases](https://github.com/aliyun/aliyun-odps-jdbc/releases)下载包含完整依赖的 `jar-with-dependencies.jar`，点「添加…」选择文件。
- **驱动类**。点击「检测驱动类」读取，预期为 `com.aliyun.odps.jdbc.OdpsDriver`；无法读取时按厂商说明填写。
- **用户名**。AccessKey ID
- **密码**。AccessKey Secret，与用户名中的 AccessKey ID 配对，不是阿里云登录邮箱或账号密码。
- **显示名称**。自定义备注（例：`MaxCompute-杭州数仓-张三账号`）
- **测试连接**，连通成功后，保存并关闭窗口。接下来，可正常使用 SQL 编辑或批量刷新功能。

![新建连接](images/新建连接_maxcompute.png)

## 3. 预览行数与耗时说明

- **预览自动限行**：使用官方驱动 `com.aliyun.odps.jdbc.OdpsDriver` 时，点「执行」预览会自动给普通 `SELECT` / `WITH` 查询加上与「预览最大行数」对应的 `LIMIT`，不会改动你的原始 SQL；如果是复杂集合查询（如 `UNION`）或 `SHOW` / `DESC`，则保留原语句执行并在进度日志提示。
- **导出与批量刷新不加预览限制**：「执行并导入Excel」和「批量刷新」按设置中的「导入Excel最大行数」和上文 `enableLimit` / `autoSelectLimit` 参数控制。
- **耗时提示**：即使只预览 10 行，涉及大表排序、聚合、多表关联或 MaxCompute 作业启动本身仍可能需要较长时间，建议尽量带分区过滤条件。

## 4. 阿里云官方文档参考

[通过数据库管理工具连接MaxCompute](https://help.aliyun.com/zh/maxcompute/compatibility-overview?spm=a2c4g.11186623.0.i1)

[JDBC 的常见问题：超过 1 万行](https://help.aliyun.com/zh/maxcompute/user-guide/faq-about-jdbc)

[JDBC 参数说明](https://help.aliyun.com/zh/maxcompute/user-guide/usage-notes-2)
