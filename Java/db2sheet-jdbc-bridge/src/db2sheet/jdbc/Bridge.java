package db2sheet.jdbc;

import java.io.BufferedReader;
import java.io.BufferedWriter;
import java.io.File;
import java.io.FileDescriptor;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.math.BigDecimal;
import java.nio.charset.StandardCharsets;
import java.sql.Connection;
import java.sql.DatabaseMetaData;
import java.sql.Driver;
import java.sql.ResultSet;
import java.sql.ResultSetMetaData;
import java.sql.SQLException;
import java.sql.SQLFeatureNotSupportedException;
import java.sql.Statement;
import java.sql.Types;
import java.util.ArrayList;
import java.util.Base64;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Properties;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * 在独立 Java 进程中加载用户提供的 JDBC 驱动，并通过标准输入输出与插件交换查询结果。
 * 进程不包含任何厂商驱动；每次请求携带 jar 路径列表。
 */
public final class Bridge {
    private static final int RowBatchSize = 200;
    private static final String[] TableTypes = new String[] { "TABLE", "VIEW" };

    private final Object outputLock = new Object();
    private final Map<String, Session> sessions = new ConcurrentHashMap<String, Session>();
    private final Map<String, Driver> drivers = new ConcurrentHashMap<String, Driver>();
    private final Map<String, ClassLoader> loadersBySignature = new ConcurrentHashMap<String, ClassLoader>();
    private final BufferedWriter output;
    private final ExecutorService workers;

    /**
     * 启动转接循环。
     *
     * @param args 忽略；驱动 jar 由每条请求提供。
     */
    public static void main(String[] args) throws Exception {
        new Bridge().run();
    }

    private Bridge() throws Exception {
        this.output = new BufferedWriter(new OutputStreamWriter(new FileOutputStream(FileDescriptor.out), StandardCharsets.UTF_8));
        this.workers = Executors.newCachedThreadPool(new java.util.concurrent.ThreadFactory() {
            @Override
            public Thread newThread(Runnable runnable) {
                Thread thread = new Thread(runnable, "db2sheet-jdbc");
                thread.setDaemon(true);
                return thread;
            }
        });
    }

    private void run() throws Exception {
        BufferedReader input = new BufferedReader(new InputStreamReader(new FileInputStream(FileDescriptor.in), StandardCharsets.UTF_8));
        String line;
        while ((line = input.readLine()) != null) {
            if (line.trim().isEmpty()) {
                continue;
            }
            final String requestLine = line;
            workers.submit(new Runnable() {
                @Override
                public void run() {
                    dispatch(requestLine);
                }
            });
        }
        System.exit(0);
    }

    private void dispatch(String line) {
        String id = "";
        try {
            Map<String, Object> request = Json.parseObject(line);
            id = Json.text(request, "id");
            String operation = Json.text(request, "op");
            if ("shutdown".equals(operation)) {
                replyOk(id);
                System.exit(0);
                return;
            }
            if ("ping".equals(operation)) {
                reply(id, "pong", message("message", "ok"));
                return;
            }
            if ("loadDriver".equals(operation)) {
                loadDriver(request, Json.text(request, "driver"));
                replyOk(id);
                return;
            }
            if ("cancel".equals(operation) || "close".equals(operation)) {
                String queryId = Json.text(request, "queryId");
                closeSession(queryId.isEmpty() ? id : queryId, true);
                replyOk(id);
                return;
            }
            if ("test".equals(operation)) {
                test(id, request);
                replyOk(id);
                return;
            }
            if ("catalogs".equals(operation)) {
                replyCatalogs(id, request);
                return;
            }
            if ("schemas".equals(operation)) {
                replySchemas(id, request);
                return;
            }
            if ("tables".equals(operation)) {
                replyTables(id, request);
                return;
            }
            if ("columns".equals(operation) || "structure".equals(operation)) {
                replyColumnCatalog(id, request);
                return;
            }
            if ("query".equals(operation)) {
                query(id, request);
                return;
            }
            replyError(id, "不支持的 JDBC 操作：" + operation);
        } catch (Exception exception) {
            replyError(id, describe(exception));
        }
    }

    private void test(String id, Map<String, Object> request) throws Exception {
        Connection connection = openConnection(id, request);
        try {
            connection.getMetaData();
        } finally {
            connection.close();
        }
    }

    /**
     * 回传库列表和连接打开后驱动所在的目录或架构。后者是 JDBC URL 指定的默认库，
     * 列表里有多个库（如 MaxCompute 另带公共项目）而方案没写库名时，宿主据此确定当前库。
     */
    private void replyCatalogs(String id, Map<String, Object> request) throws Exception {
        Connection connection = openConnection(id, request);
        try {
            progress(id, "reading", "正在读取数据库目录…");
            List<String> names = readCatalogNames(id, connection.getMetaData());
            Map<String, Object> payload = new LinkedHashMap<String, Object>();
            payload.put("names", names);
            payload.put("activeScope", readActiveScope(connection));
            reply(id, "catalogs", payload);
        } finally {
            connection.close();
        }
    }

    private void replySchemas(String id, Map<String, Object> request) throws Exception {
        Connection connection = openConnection(id, request);
        try {
            String name = Json.text(request, "catalog");
            DatabaseMetaData meta = connection.getMetaData();
            progress(id, "reading", "正在读取架构目录…");
            List<String> names = new ArrayList<String>();
            if (!isCatalog(connection, meta, name)) {
                if (name != null && !name.trim().isEmpty()) {
                    names.add(name.trim());
                }
            } else {
                names = readSchemaNames(meta, name);
            }
            Map<String, Object> payload = new LinkedHashMap<String, Object>();
            payload.put("names", names);
            reply(id, "schemas", payload);
        } finally {
            connection.close();
        }
    }

    private static List<String> readSchemaNames(DatabaseMetaData meta, String catalog) throws SQLException {
        List<String> names = new ArrayList<String>();
        ResultSet schemas = null;
        try {
            try {
                schemas = meta.getSchemas(catalog, null);
            } catch (SQLFeatureNotSupportedException | AbstractMethodError unsupported) {
                schemas = meta.getSchemas();
            }
            while (schemas.next()) {
                String rowCatalog = null;
                try {
                    rowCatalog = schemas.getString("TABLE_CATALOG");
                } catch (SQLException ignored) {
                    // 部分驱动不返回 TABLE_CATALOG 列。
                }
                if (rowCatalog != null && !rowCatalog.trim().isEmpty()
                        && catalog != null && !catalog.trim().isEmpty()
                        && !catalog.trim().equalsIgnoreCase(rowCatalog.trim())) {
                    continue;
                }
                addName(names, schemas.getString("TABLE_SCHEM"));
            }
        } finally {
            if (schemas != null) {
                schemas.close();
            }
        }
        return names;
    }

    private void replyTables(String id, Map<String, Object> request) throws Exception {
        Connection connection = openConnection(id, request);
        try {
            String name = Json.text(request, "catalog");
            String reqSchema = Json.text(request, "schema").trim();
            String reqKind = Json.text(request, "kind").trim().toLowerCase();
            boolean filterSchema = !reqSchema.isEmpty() && !"default".equalsIgnoreCase(reqSchema);
            boolean filterKind = "table".equals(reqKind) || "view".equals(reqKind);
            String[] types = "view".equals(reqKind)
                    ? new String[] { "VIEW" }
                    : ("table".equals(reqKind) ? new String[] { "TABLE" } : TableTypes);
            DatabaseMetaData meta = connection.getMetaData();
            progress(id, "reading", "正在确认「" + name + "」是目录还是架构…");
            boolean isCatalog = isCatalog(connection, meta, name);
            ObjectSqlNames sqlNames = null;
            String sqlNameError = "";
            try {
                sqlNames = new ObjectSqlNames(meta);
            } catch (SQLException exception) {
                sqlNameError = describe(exception);
            }
            progress(id, "reading", "正在读取表和视图，包含注释。备注很多时这一步会比较久…");
            ResultSet rows = isCatalog
                    ? meta.getTables(name, filterSchema ? reqSchema : null, "%", types)
                    : meta.getTables(null, name, "%", types);
            List<Map<String, Object>> objects = new ArrayList<Map<String, Object>>();
            int withComment = 0;
            String note = "";
            boolean failed = false;
            try {
                while (rows.next()) {
                    String tableName = rows.getString("TABLE_NAME");
                    if (tableName == null || tableName.trim().isEmpty()) {
                        continue;
                    }
                    String schema = rows.getString("TABLE_SCHEM");
                    String tableType = rows.getString("TABLE_TYPE");
                    String actualKind = tableType != null && tableType.toUpperCase().contains("VIEW") ? "view" : "table";
                    if (filterKind && !reqKind.equals(actualKind)) {
                        continue;
                    }
                    if (isCatalog && filterSchema) {
                        String rowSchema = schema == null ? "" : schema.trim();
                        if (!rowSchema.equalsIgnoreCase(reqSchema)) {
                            continue;
                        }
                    }
                    String comment = "";
                    try {
                        comment = normalizeComment(rows.getString("REMARKS"));
                    } catch (SQLException exception) {
                        failed = true;
                        if (note.length() == 0) {
                            note = exception.getClass().getSimpleName() + ": " + exception.getMessage();
                        }
                    }
                    if (comment.length() > 0) {
                        withComment++;
                    }
                    Map<String, Object> item = new LinkedHashMap<String, Object>();
                    item.put("schema", schema == null ? "" : schema);
                    item.put("name", tableName);
                    item.put("kind", actualKind);
                    item.put("comment", comment);
                    String sqlSchema = schema == null || schema.isEmpty() ? (isCatalog ? "" : name) : schema;
                    item.put("sqlName", sqlNames == null ? "" : sqlNames.qualify(isCatalog ? name : "", sqlSchema, tableName));
                    item.put("sqlNameError", sqlNameError);
                    objects.add(item);
                }
            } finally {
                rows.close();
            }
            if (!failed && !objects.isEmpty() && withComment == 0) {
                note = "表注释均为空。";
            }
            Map<String, Object> payload = new LinkedHashMap<String, Object>();
            payload.put("objects", objects);
            payload.put("commentNote", note);
            payload.put("commentFailed", Boolean.valueOf(failed));
            reply(id, "tables", payload);
        } finally {
            connection.close();
        }
    }

    /** 使用驱动报告的引用符、目录位置和架构能力生成名称；只读规则，不读取表内数据。 */
    private static final class ObjectSqlNames {
        private final String open;
        private final String close;
        private final boolean schemas;
        private final boolean catalogs;
        private final boolean catalogFirst;
        private final String separator;

        /** 由已打开目录连接的元数据初始化一次，不对每张表重复请求规则。 */
        ObjectSqlNames(DatabaseMetaData meta) throws SQLException {
            String quote = meta.getIdentifierQuoteString();
            if (quote == null) throw new SQLFeatureNotSupportedException("驱动未提供标识符引用规则。");
            open = quote.trim();
            close = "[".equals(open) ? "]" : open;
            schemas = meta.supportsSchemasInDataManipulation();
            catalogs = meta.supportsCatalogsInDataManipulation();
            catalogFirst = !catalogs || catalogAtStart(meta);
            separator = catalogs ? meta.getCatalogSeparator() : ".";
            if (separator == null) throw new SQLFeatureNotSupportedException("驱动未提供目录分隔符。");
        }

        /**
         * 读取目录在限定名中的位置。部分驱动（如 MaxCompute）声明支持目录限定却不实现此方法，
         * 此时按 SQL 标准的“目录在前”处理；其余异常仍视为命名规则不可用。
         */
        private static boolean catalogAtStart(DatabaseMetaData meta) throws SQLException {
            try {
                return meta.isCatalogAtStart();
            } catch (SQLFeatureNotSupportedException unsupported) {
                return true;
            }
        }

        /** 逐段引用真实名称；目录在末尾的驱动也不套用固定三段式。 */
        String qualify(String catalog, String schema, String table) {
            String result = quoted(table);
            if (schemas && !schema.isEmpty()) result = quoted(schema) + "." + result;
            if (catalogs && !catalog.isEmpty())
                result = catalogFirst ? quoted(catalog) + separator + result : result + separator + quoted(catalog);
            return result;
        }

        /** 转义引用符本身，名称里的点号不拆成新的限定段。 */
        private String quoted(String value) {
            return open.isEmpty() ? value : open + value.replace(close, close + close) + close;
        }
    }

    private void replyColumnCatalog(String id, Map<String, Object> request) throws Exception {
        List<Map<String, Object>> requested = readRequestedTables(request);
        boolean structure = "structure".equals(Json.text(request, "op"));
        List<String> warnings = new ArrayList<String>();
        if (requested.isEmpty()) {
            Map<String, Object> empty = new LinkedHashMap<String, Object>();
            empty.put("fields", new ArrayList<Map<String, Object>>());
            empty.put("commentNote", "");
            empty.put("commentFailed", Boolean.FALSE);
            reply(id, "columnCatalog", empty);
            return;
        }

        Connection connection = openConnection(id, request);
        try {
            String name = Json.text(request, "catalog");
            DatabaseMetaData meta = connection.getMetaData();
            boolean isCatalog = isCatalog(connection, meta, name);
            progress(id, "reading", "正在读取列…");
            List<Map<String, Object>> fields = new ArrayList<Map<String, Object>>();
            int withComment = 0;
            String note = "";
            boolean failed = false;
            boolean columnFailed = false;
            for (int i = 0; i < requested.size(); i++) {
                Map<String, Object> table = requested.get(i);
                ResultSet rows = null;
                try {
                    rows = openColumns(
                            meta,
                            name,
                            isCatalog,
                            Json.text(table, "schema"),
                            Json.text(table, "name"));
                    while (rows.next()) {
                        String tableName = rows.getString("TABLE_NAME");
                        String columnName = rows.getString("COLUMN_NAME");
                        if (tableName == null || tableName.trim().isEmpty() || columnName == null || columnName.trim().isEmpty()) {
                            continue;
                        }
                        if (!tableName.equalsIgnoreCase(Json.text(table, "name"))) {
                            continue;
                        }
                        String schema = rows.getString("TABLE_SCHEM");
                        String requestedSchema = Json.text(table, "schema");
                        if (!requestedSchema.isEmpty() && !requestedSchema.equalsIgnoreCase(schema)) {
                            continue;
                        }
                        String comment = "";
                        try {
                            comment = normalizeComment(rows.getString("REMARKS"));
                        } catch (SQLException exception) {
                            failed = true;
                            if (note.length() == 0) {
                                note = exception.getClass().getSimpleName() + ": " + exception.getMessage();
                            }
                        }
                        if (comment.length() > 0) {
                            withComment++;
                        }
                        Map<String, Object> item = new LinkedHashMap<String, Object>();
                        item.put("schema", schema == null ? "" : schema);
                        item.put("table", tableName);
                        item.put("name", columnName);
                        item.put("comment", comment);
                        item.put("dataType", columnType(rows));
                        if (structure) {
                            readColumnProperties(rows, item, "view".equals(Json.text(table, "kind")), warnings);
                        }
                        fields.add(item);
                    }
                } catch (SQLException exception) {
                    failed = true;
                    columnFailed = true;
                    if (note.length() == 0) {
                        note = exception.getClass().getSimpleName() + ": " + exception.getMessage();
                    }
                } finally {
                    if (rows != null) {
                        try {
                            rows.close();
                        } catch (SQLException ignored) {
                            // 单表目录已读完或失败，关闭失败不影响其余表。
                        }
                    }
                }
            }
            if (!failed && !fields.isEmpty() && withComment == 0) {
                note = "列注释均为空。";
            }
            if (structure && !columnFailed) {
                for (Map<String, Object> table : requested) {
                    if ("view".equals(Json.text(table, "kind"))) {
                        continue;
                    }
                    readKeys(meta, name, isCatalog, table, fields, false, warnings);
                    readKeys(meta, name, isCatalog, table, fields, true, warnings);
                }
            }
            Map<String, Object> payload = new LinkedHashMap<String, Object>();
            payload.put("fields", fields);
            payload.put("commentNote", note);
            payload.put("commentFailed", Boolean.valueOf(failed));
            payload.put("columnFailed", Boolean.valueOf(columnFailed));
            payload.put("warnings", warnings);
            reply(id, "columnCatalog", payload);
        } finally {
            connection.close();
        }
    }

    /**
     * 读取非必需列属性，失败保留基础列且返回可呈现诊断。
     * 读取器由调用方拥有；JDBC 的空默认值同时可能表示未提供信息，不能标成已知无默认值。
     */
    private static void readColumnProperties(ResultSet rows, Map<String, Object> item, boolean view, List<String> warnings) {
        try {
            int nullable = rows.getInt("NULLABLE");
            if (!rows.wasNull() && nullable != DatabaseMetaData.columnNullableUnknown) {
                item.put("isNullable", Boolean.valueOf(nullable == DatabaseMetaData.columnNullable));
            }
        } catch (SQLException exception) {
            addWarning(warnings, "读取可空性失败：" + describe(exception));
        }
        if (!view) {
            try {
                String expression = rows.getString("COLUMN_DEF");
                item.put("defaultExpression", expression);
                item.put("defaultValueKnown", Boolean.valueOf(expression != null));
            } catch (SQLException exception) {
                addWarning(warnings, "读取默认值失败：" + describe(exception));
            }
        }
    }

    /**
     * 完整读取键目录后再设置成员状态；驱动不支持时不把未知变成否。
     * 连接由调用方关闭，本方法负责关闭键目录读取器。
     */
    private static void readKeys(DatabaseMetaData meta, String name, boolean isCatalog,
            Map<String, Object> table, List<Map<String, Object>> fields, boolean foreign, List<String> warnings) {
        String schema = Json.text(table, "schema");
        String catalog = isCatalog ? name : null;
        String schemaArg = schema.isEmpty() ? (isCatalog ? null : name) : schema;
        Set<String> names = new HashSet<String>();
        try (ResultSet keys = foreign
                ? meta.getImportedKeys(catalog, schemaArg, Json.text(table, "name"))
                : meta.getPrimaryKeys(catalog, schemaArg, Json.text(table, "name"))) {
            while (keys.next()) {
                names.add(keys.getString(foreign ? "FKCOLUMN_NAME" : "COLUMN_NAME"));
            }
        } catch (SQLException exception) {
            addWarning(warnings, "读取" + (foreign ? "外键" : "主键") + "失败：" + describe(exception));
            return;
        }
        for (Map<String, Object> field : fields) {
            if (Json.text(field, "table").equals(Json.text(table, "name"))
                    && (schema.isEmpty() || schema.equals(Json.text(field, "schema")))) {
                field.put(foreign ? "isForeignKey" : "isPrimaryKey", Boolean.valueOf(names.contains(Json.text(field, "name"))));
            }
        }
    }

    /** 合并重复属性错误，避免每列重复返回相同驱动异常。 */
    private static void addWarning(List<String> warnings, String message) {
        if (!warnings.contains(message)) {
            warnings.add(message);
        }
    }

    /**
     * 按确切表名取列。表名用 % 时部分驱动（如 MaxCompute）会返回空结果。
     */
    private static ResultSet openColumns(
            DatabaseMetaData meta,
            String catalog,
            boolean isCatalog,
            String schema,
            String table) throws SQLException {
        String schemaArg = schema == null || schema.trim().isEmpty() ? null : schema;
        if (isCatalog) {
            return meta.getColumns(catalog, schemaArg, table, "%");
        }
        if (schemaArg != null) {
            return meta.getColumns(null, schemaArg, table, "%");
        }
        return meta.getColumns(null, catalog, table, "%");
    }

    /**
     * 保留 JDBC 驱动报告的原生类型名，仅为明确支持长度或精度的类型补全参数。
     *
     * @param rows 当前列目录行，由调用方关闭。
     * @return 可供用户查看的数据库原生类型，目录未提供时为空。
     * @throws SQLException 驱动无法读取列类型时交由目录读取错误路径处理。
     */
    private static String columnType(ResultSet rows) throws SQLException {
        String name = rows.getString("TYPE_NAME");
        if (name == null) {
            return "";
        }
        name = name.trim();
        if (name.isEmpty() || name.contains("(")) {
            return name;
        }
        int kind = rows.getInt("DATA_TYPE");
        if (kind == Types.CHAR || kind == Types.VARCHAR || kind == Types.NCHAR
                || kind == Types.NVARCHAR || kind == Types.BINARY || kind == Types.VARBINARY
                || kind == Types.DECIMAL || kind == Types.NUMERIC) {
            int size = rows.getInt("COLUMN_SIZE");
            if (size > 0) {
                if (kind == Types.DECIMAL || kind == Types.NUMERIC) {
                    int scale = rows.getInt("DECIMAL_DIGITS");
                    if (!rows.wasNull() && scale >= 0) {
                        return name + "(" + size + "," + scale + ")";
                    }
                    return name + "(" + size + ")";
                }
                return name + "(" + size + ")";
            }
        }
        return name;
    }

    private static List<Map<String, Object>> readRequestedTables(Map<String, Object> request) {
        List<Map<String, Object>> tables = new ArrayList<Map<String, Object>>();
        Object value = request.get("tables");
        if (!(value instanceof List)) {
            return tables;
        }
        List<?> items = (List<?>) value;
        for (int i = 0; i < items.size(); i++) {
            Object item = items.get(i);
            if (!(item instanceof Map)) {
                continue;
            }
            @SuppressWarnings("unchecked")
            Map<String, Object> row = (Map<String, Object>) item;
            if (Json.text(row, "name").trim().isEmpty()) {
                continue;
            }
            tables.add(row);
        }
        return tables;
    }

    /** 执行原始 SQL，双端限制结果行数；本方法负责关闭查询取得的 JDBC 资源。 */
    private void query(String id, Map<String, Object> request) {
        Connection connection = null;
        Statement statement = null;
        ResultSet rows = null;
        Session session = null;
        boolean failed = false;
        try {
            connection = openConnection(id, request);
            session = new Session(connection);
            sessions.put(id, session);
            applySelection(connection, Json.text(request, "catalog"));
            statement = connection.createStatement();
            session.statement = statement;
            int timeoutSeconds = Json.integer(request, "timeoutSeconds", 0);
            if (timeoutSeconds > 0) {
                try {
                    statement.setQueryTimeout(timeoutSeconds);
                } catch (SQLException ignored) {
                    // 部分驱动不支持查询超时，继续执行并由调用方取消。
                }
            }
            int rowLimit = Json.integer(request, "rowLimit", 0);
            long readLimit = rowLimit > 0 ? (long) rowLimit + 1L : 0L;
            if (readLimit > 0 && readLimit <= Integer.MAX_VALUE) {
                try {
                    statement.setMaxRows((int) readLimit);
                } catch (SQLFeatureNotSupportedException | AbstractMethodError ignored) {
                    // 可选驱动能力不可用时，仍由下方读取循环保证不遍历剩余结果。
                }
            }
            try {
                statement.setFetchSize(readLimit > 0 ? (int) Math.min(RowBatchSize, readLimit) : RowBatchSize);
            } catch (SQLException ignored) {
                // 驱动拒绝预取大小时仍按默认方式读取。
            }
            rows = statement.executeQuery(Json.text(request, "sql"));
            writeColumns(id, rows.getMetaData(), connection);
            writeRows(id, rows, session.cancelled, readLimit);
        } catch (Exception exception) {
            if (session == null || !session.cancelled.get()) {
                replyError(id, describe(exception));
                failed = true;
            }
        } finally {
            sessions.remove(id);
            if (rows != null) {
                try {
                    rows.close();
                } catch (SQLException ignored) {
                }
            }
            if (statement != null) {
                try {
                    statement.close();
                } catch (SQLException ignored) {
                }
            }
            if (connection != null) {
                try {
                    connection.close();
                } catch (SQLException ignored) {
                }
            }
        }
        if (!failed) {
            reply(id, "end", null);
        }
    }

    /** 传递结果来源及实际活动范围；不从 JDBC URL 或结果字段别名猜测基表。 */
    private void writeColumns(String id, ResultSetMetaData meta, Connection connection) throws Exception {
        int count = meta.getColumnCount();
        List<Map<String, Object>> columns = new ArrayList<Map<String, Object>>();
        for (int index = 1; index <= count; index++) {
            String name = meta.getColumnLabel(index);
            if (name == null || name.trim().isEmpty()) {
                name = "column" + index;
            }
            Map<String, Object> column = new LinkedHashMap<String, Object>();
            column.put("name", name);
            column.put("type", clrType(meta.getColumnType(index)));
            column.put("catalog", readColumnOrigin(meta, index, 0));
            column.put("schema", readColumnOrigin(meta, index, 1));
            column.put("table", readColumnOrigin(meta, index, 2));
            column.put("sourceColumn", readColumnOrigin(meta, index, 3));
            columns.add(column);
        }
        Map<String, Object> payload = new LinkedHashMap<String, Object>();
        payload.put("columns", columns);
        payload.put("activeScope", readActiveScope(connection));
        reply(id, "columns", payload);
    }

    /** 驱动未实现活动目录/架构时保留未知，交由宿主记录注释来源缺口。 */
    private static String readActiveScope(Connection connection) {
        try {
            String catalog = connection.getCatalog();
            if (catalog != null && !catalog.trim().isEmpty()) return catalog;
        } catch (SQLException ignored) {
            // 可选元数据；继续询问活动架构。
        }
        try {
            return connection.getSchema();
        } catch (SQLException | AbstractMethodError ignored) {
            // 可选元数据；不可用时不推测来源。
            return "";
        }
    }

    private static String readColumnOrigin(ResultSetMetaData meta, int index, int part) {
        try {
            if (part == 0) {
                return meta.getCatalogName(index);
            }
            if (part == 1) {
                return meta.getSchemaName(index);
            }
            if (part == 2) {
                return meta.getTableName(index);
            }
            return meta.getColumnName(index);
        } catch (SQLException exception) {
            return "";
        }
    }

    private static String normalizeComment(String comment) {
        if (comment == null) {
            return "";
        }
        String trimmed = comment.trim();
        if (trimmed.equalsIgnoreCase("VIEW")) {
            return "";
        }
        return trimmed;
    }

    /** 按批发送结果，最多读取上限加一行；不等待宿主取消才停止，不接管读取器所有权。 */
    private void writeRows(String id, ResultSet rows, AtomicBoolean cancelled, long readLimit) throws Exception {
        ResultSetMetaData meta = rows.getMetaData();
        int count = meta.getColumnCount();
        String[] types = new String[count];
        for (int index = 0; index < count; index++) {
            types[index] = clrType(meta.getColumnType(index + 1));
        }
        List<List<Object>> batch = new ArrayList<List<Object>>();
        long rowsRead = 0;
        while (!cancelled.get() && (readLimit <= 0 || rowsRead < readLimit) && rows.next()) {
            List<Object> row = new ArrayList<Object>();
            for (int index = 1; index <= count; index++) {
                row.add(cellValue(rows.getObject(index), types[index - 1]));
            }
            batch.add(row);
            rowsRead++;
            if (batch.size() >= RowBatchSize) {
                writeRowBatch(id, batch);
                batch = new ArrayList<List<Object>>();
            }
        }
        if (!batch.isEmpty()) {
            writeRowBatch(id, batch);
        }
    }

    private void writeRowBatch(String id, List<List<Object>> rows) {
        Map<String, Object> payload = new LinkedHashMap<String, Object>();
        payload.put("rows", rows);
        reply(id, "rows", payload);
    }

    private Object cellValue(Object value, String clrType) {
        if (value == null) {
            return null;
        }
        if ("bool".equals(clrType)) {
            if (value instanceof Boolean) {
                return value;
            }
            if (value instanceof Number) {
                return ((Number) value).intValue() != 0;
            }
            return Boolean.valueOf(String.valueOf(value));
        }
        if ("int".equals(clrType) || "long".equals(clrType)) {
            if (value instanceof Number) {
                return Long.valueOf(((Number) value).longValue());
            }
            return String.valueOf(value);
        }
        if ("double".equals(clrType)) {
            if (value instanceof Number) {
                return Double.valueOf(((Number) value).doubleValue());
            }
            return String.valueOf(value);
        }
        if ("decimal".equals(clrType)) {
            if (value instanceof BigDecimal) {
                return ((BigDecimal) value).toPlainString();
            }
            return String.valueOf(value);
        }
        if (value instanceof byte[]) {
            return Base64.getEncoder().encodeToString((byte[]) value);
        }
        return String.valueOf(value);
    }

    private static String clrType(int jdbcType) {
        switch (jdbcType) {
            case Types.TINYINT:
            case Types.SMALLINT:
            case Types.INTEGER:
                return "int";
            case Types.BIGINT:
                return "long";
            case Types.FLOAT:
            case Types.REAL:
            case Types.DOUBLE:
                return "double";
            case Types.DECIMAL:
            case Types.NUMERIC:
                return "decimal";
            case Types.BIT:
            case Types.BOOLEAN:
                return "bool";
            default:
                return "string";
        }
    }

    private Connection openConnection(String id, Map<String, Object> request) throws Exception {
        String driverName = Json.text(request, "driver");
        String url = Json.text(request, "url");
        progress(id, "connecting", driverCached(request, driverName)
                ? "驱动已在内存中，跳过加载。"
                : "正在加载 JDBC 驱动…");
        Driver driver = loadDriver(request, driverName);
        progress(id, "connecting", "正在用驱动打开连接…");
        Properties properties = new Properties();
        String user = Json.text(request, "user");
        String password = Json.text(request, "password");
        if (!user.isEmpty()) {
            properties.setProperty("user", user);
        }
        properties.setProperty("password", password);
        if (driverName.endsWith("OdpsDriver")) {
            if (!user.isEmpty()) {
                properties.setProperty("access_id", user);
            }
            properties.setProperty("access_key", password);
        }
        Connection connection = driver.connect(url, properties);
        if (connection == null) {
            throw new SQLException("驱动不接受该 JDBC URL：" + url);
        }
        try {
            connection.setReadOnly(true);
        } catch (SQLException ignored) {
            // 只读标志不是所有驱动都实现；写操作仍由插件侧的 SQL 校验拒绝。
        }
        return connection;
    }

    private boolean driverCached(Map<String, Object> request, String driverName) {
        if (driverName == null || driverName.trim().isEmpty()) {
            return false;
        }
        String signature = driverName + "|" + joinJars(readJarPaths(request));
        return drivers.get(signature) != null;
    }

    private Driver loadDriver(Map<String, Object> request, String driverName) throws Exception {
        if (driverName == null || driverName.trim().isEmpty()) {
            throw new SQLException("驱动类不能为空。");
        }
        List<String> jars = readJarPaths(request);
        String signature = driverName + "|" + joinJars(jars);
        Driver cached = drivers.get(signature);
        if (cached != null) {
            return cached;
        }
        ClassLoader loader = classLoaderFor(jars);
        Class<?> type;
        try {
            type = Class.forName(driverName, true, loader);
        } catch (ClassNotFoundException exception) {
            throw new SQLException("找不到驱动类 " + driverName + "。请在连接方案中添加正确的 JDBC 驱动 jar。");
        }
        Object instance = type.getDeclaredConstructor().newInstance();
        if (!(instance instanceof Driver)) {
            throw new SQLException(driverName + " 不是 JDBC 驱动类。");
        }
        Driver driver = (Driver) instance;
        drivers.put(signature, driver);
        return driver;
    }

    private ClassLoader classLoaderFor(List<String> jars) throws Exception {
        String signature = joinJars(jars);
        ClassLoader existing = loadersBySignature.get(signature);
        if (existing != null) {
            return existing;
        }
        List<java.net.URL> urls = new ArrayList<java.net.URL>();
        for (String jar : jars) {
            File file = new File(jar);
            if (!file.isFile()) {
                throw new SQLException("找不到驱动 jar：" + jar);
            }
            urls.add(file.toURI().toURL());
        }
        if (urls.isEmpty()) {
            throw new SQLException("请至少指定一个驱动 jar。");
        }
        ClassLoader loader = new java.net.URLClassLoader(urls.toArray(new java.net.URL[urls.size()]), Bridge.class.getClassLoader());
        loadersBySignature.put(signature, loader);
        return loader;
    }

    private static List<String> readJarPaths(Map<String, Object> request) {
        List<String> jars = new ArrayList<String>();
        Object value = request.get("jars");
        if (value instanceof List) {
            List<?> items = (List<?>) value;
            for (Object item : items) {
                if (item == null) continue;
                String path = String.valueOf(item).trim();
                if (!path.isEmpty()) {
                    jars.add(path);
                }
            }
        }
        return jars;
    }

    private static String joinJars(List<String> jars) {
        StringBuilder builder = new StringBuilder();
        for (String jar : jars) {
            if (builder.length() > 0) {
                builder.append('|');
            }
            builder.append(jar);
        }
        return builder.toString();
    }

    private List<String> readCatalogNames(String id, DatabaseMetaData meta) throws SQLException {
        List<String> names = new ArrayList<String>();
        ResultSet catalogs = meta.getCatalogs();
        try {
            while (catalogs.next()) {
                addName(names, catalogs.getString("TABLE_CAT"));
            }
        } finally {
            catalogs.close();
        }
        if (!names.isEmpty()) {
            return names;
        }
        progress(id, "reading", "数据库目录为空，正在改读架构列表…");
        ResultSet schemas = meta.getSchemas();
        try {
            while (schemas.next()) {
                addName(names, schemas.getString("TABLE_SCHEM"));
            }
        } finally {
            schemas.close();
        }
        return names;
    }

    private static boolean catalogExists(DatabaseMetaData meta, String name) throws SQLException {
        if (name == null || name.isEmpty()) {
            return false;
        }
        ResultSet catalogs = meta.getCatalogs();
        try {
            while (catalogs.next()) {
                if (name.equalsIgnoreCase(catalogs.getString("TABLE_CAT"))) {
                    return true;
                }
            }
        } finally {
            catalogs.close();
        }
        return false;
    }

    private static boolean isCatalog(Connection connection, DatabaseMetaData meta, String name) throws SQLException {
        if (catalogExists(meta, name)) {
            return true;
        }
        try {
            return name != null && name.equalsIgnoreCase(connection.getCatalog());
        } catch (SQLException ignored) {
            // Some drivers do not expose the active catalog; keep the metadata-list result.
            return false;
        }
    }

    private static void applySelection(Connection connection, String name) {
        if (name == null || name.trim().isEmpty()) {
            return;
        }
        try {
            DatabaseMetaData meta = connection.getMetaData();
            if (catalogExists(meta, name)) {
                connection.setCatalog(name);
                return;
            }
        } catch (SQLException ignored) {
            // 继续尝试按架构切换。
        }
        try {
            connection.setSchema(name);
        } catch (SQLException ignored) {
            // 驱动不支持切换架构时，查询仍使用连接 URL 中的默认库。
        }
    }

    private static void addName(List<String> names, String name) {
        if (name == null || name.trim().isEmpty()) {
            return;
        }
        for (String existing : names) {
            if (existing.equalsIgnoreCase(name)) {
                return;
            }
        }
        names.add(name);
    }

    private void closeSession(String id, boolean cancel) {
        Session session = sessions.remove(id);
        if (session == null) {
            return;
        }
        session.cancelled.set(true);
        if (cancel && session.statement != null) {
            try {
                session.statement.cancel();
            } catch (SQLException ignored) {
            }
        }
        try {
            session.connection.close();
        } catch (SQLException ignored) {
        }
    }

    private void progress(String id, String stage, String message) {
        Map<String, Object> payload = new LinkedHashMap<String, Object>();
        payload.put("stage", stage);
        payload.put("message", message);
        reply(id, "progress", payload);
    }

    private void replyOk(String id) {
        reply(id, "ok", null);
    }

    private void replyError(String id, String message) {
        Map<String, Object> payload = message("message", message == null || message.trim().isEmpty() ? "JDBC 操作失败。" : message);
        reply(id, "error", payload);
    }

    private void reply(String id, String type, Map<String, Object> extra) {
        Map<String, Object> payload = new LinkedHashMap<String, Object>();
        payload.put("id", id == null ? "" : id);
        payload.put("type", type);
        if (extra != null) {
            payload.putAll(extra);
        }
        synchronized (outputLock) {
            try {
                output.write(Json.write(payload));
                output.write('\n');
                output.flush();
            } catch (Exception exception) {
                // 标准输出中断后调用方会结束进程，这里不能再抛回查询线程。
            }
        }
    }

    private static Map<String, Object> message(String key, String value) {
        Map<String, Object> payload = new LinkedHashMap<String, Object>();
        payload.put(key, value);
        return payload;
    }

    private static String describe(Exception exception) {
        String message = exception.getMessage();
        if (message == null || message.trim().isEmpty()) {
            return exception.getClass().getSimpleName();
        }
        return message;
    }

    private static final class Session {
        private final Connection connection;
        private final AtomicBoolean cancelled = new AtomicBoolean();
        private volatile Statement statement;

        private Session(Connection connection) {
            this.connection = connection;
        }
    }
}
