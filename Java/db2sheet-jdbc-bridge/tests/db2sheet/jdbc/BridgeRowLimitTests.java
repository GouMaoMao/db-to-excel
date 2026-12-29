package db2sheet.jdbc;

import java.io.BufferedWriter;
import java.io.StringWriter;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationHandler;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.lang.reflect.Proxy;
import java.sql.Connection;
import java.sql.Driver;
import java.sql.ResultSet;
import java.sql.ResultSetMetaData;
import java.sql.SQLException;
import java.sql.SQLFeatureNotSupportedException;
import java.sql.Statement;
import java.sql.Types;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * 纯 JDK 隔离回归入口：反射调用桥接器，使用惰性 JDBC 替身验证行上限和协议。
 * 不打开数据库、不读取用户配置、不生成 jar；调用线程拥有替身和输出缓冲并负责释放线程池。
 */
public final class BridgeRowLimitTests {
    private static int passed;
    private static int failed;

    /** 顺序运行全部用例并汇总；任一断言失败时以非零进程退出码报告。 */
    public static void main(String[] args) throws Exception {
        for (final int size : new int[] { 0, 9, 10, 11, 1000000 }) {
            run("query limit10 source=" + size, () -> checkQuery(size, 10, 0));
        }
        for (final int limit : new int[] { 1, 199, 200, 201 }) {
            run("query boundary limit=" + limit, () -> checkQuery(1000000, limit, 0));
        }
        for (final int limit : new int[] { 0, -1, Integer.MIN_VALUE }) {
            run("query unlimited limit=" + limit, () -> checkQuery(401, limit, 0));
        }
        run("query missing rowLimit", () -> checkQuery(201, null, 0));
        run("query int max minus one", () -> checkQuery(11, Integer.MAX_VALUE - 1, 0));
        run("query int overflow sentinel", () -> checkQuery(11, Integer.MAX_VALUE, 0));
        run("query setMaxRows unsupported", () -> checkQuery(1000000, 10, 1));
        run("query setMaxRows AbstractMethodError", () -> checkQuery(1000000, 10, 2));
        run("query fetchSize unsupported", () -> checkQuery(1000000, 10, 3));
        for (final String failure : new String[] { "connect", "setMaxRows", "executeQuery", "getMetaData", "getObject" }) {
            run("query error " + failure, () -> checkError(failure));
        }
        run("query cancellation closes session", BridgeRowLimitTests::checkCancellation);
        for (final long limit : new long[] { 0L, 1L, 11L, 199L, 200L, 201L, 2147483648L }) {
            run("writeRows readLimit=" + limit, () -> checkWriteRows(limit, false));
        }
        run("writeRows already cancelled", () -> checkWriteRows(11L, true));
        System.out.println("RESULT passed=" + passed + " failed=" + failed);
        if (failed != 0) {
            throw new AssertionError("Row-limit regression failures: " + failed);
        }
    }

    /** 同时断言请求参数传递、N+1 哨兵、分批协议及成功路径资源关闭。 */
    private static void checkQuery(int source, Integer limit, int unsupported) throws Exception {
        try (Fixture f = new Fixture(source)) {
            f.unsupported = unsupported;
            Map<String, Object> request = request(limit);
            invoke(f.bridge, "query", new Class<?>[] { String.class, Map.class }, "q", request);
            long readLimit = limit == null || limit <= 0 ? 0L : (long) limit + 1L;
            int expected = (int) (readLimit == 0 ? source : Math.min(source, readLimit));
            List<Map<String, Object>> messages = f.messages();
            equal(0, count(messages, "error"), "no error");
            equal(1, count(messages, "columns"), "columns exactly once");
            equal(1, count(messages, "end"), "end exactly once");
            equal("end", messages.get(messages.size() - 1).get("type"), "terminal end");
            checkRows(messages, expected);
            equal(expected + (readLimit == 0 || source < readLimit ? 1 : 0), f.nextCalls,
                    "next must not probe past readLimit");
            equal(readLimit == 0 ? 200 : (int) Math.min(200L, readLimit), f.fetchSize, "fetch size");
            boolean maxRowsExpected = readLimit > 0 && readLimit <= Integer.MAX_VALUE;
            equal(maxRowsExpected ? 1 : 0, f.maxRowsCalls, "setMaxRows call count");
            if (maxRowsExpected) equal((int) readLimit, f.maxRows, "setMaxRows sentinel");
            equal(7, f.timeout, "timeout forwarded");
            equal("select value", f.sql, "SQL forwarded");
            equal("jdbc:isolated:rows", f.url, "URL forwarded");
            equal("fake-user", f.properties.getProperty("user"), "user forwarded");
            equal("fake-password", f.properties.getProperty("password"), "password forwarded");
            equal(true, f.readOnly, "read-only requested");
            equal(Arrays.asList("rows", "statement", "connection"), f.closed, "close order");
            f.checkSessionsEmpty();
        }
    }

    /** 驱动各阶段失败必须只输出错误终态，并关闭此前已取得的资源。 */
    private static void checkError(String failure) throws Exception {
        try (Fixture f = new Fixture(100)) {
            f.failure = failure;
            invoke(f.bridge, "query", new Class<?>[] { String.class, Map.class }, "q", request(10));
            List<Map<String, Object>> messages = f.messages();
            equal(1, count(messages, "error"), "one error");
            equal(0, count(messages, "end"), "no success end");
            Map<String, Object> error = messages.get(messages.size() - 1);
            equal("error", error.get("type"), "terminal error");
            equal("injected " + failure, error.get("message"), "failure retained");
            equal("connect".equals(failure) ? new ArrayList<String>()
                    : "executeQuery".equals(failure) || "setMaxRows".equals(failure)
                    ? Arrays.asList("statement", "connection")
                    : Arrays.asList("rows", "statement", "connection"), f.closed, "failure closes resources");
            f.checkSessionsEmpty();
        }
    }

    /** 在读取第三行时同步触发取消，验证无额外 next、取消传递及会话移除。 */
    private static void checkCancellation() throws Exception {
        try (Fixture f = new Fixture(1000000)) {
            f.cancelAt = 3;
            invoke(f.bridge, "query", new Class<?>[] { String.class, Map.class }, "q", request(10));
            List<Map<String, Object>> messages = f.messages();
            checkRows(messages, 3);
            equal(3, f.nextCalls, "cancel stops next");
            equal(1, f.cancelCalls, "Statement.cancel called");
            equal(0, count(messages, "error"), "cancel not an error");
            equal(1, count(messages, "end"), "cancel terminal end");
            equal(Arrays.asList("connection", "rows", "statement", "connection"), f.closed,
                    "cancel closes connection then query cleanup");
            f.checkSessionsEmpty();
        }
    }

    /** 直接验证 long 读取上限、200 行批次及预取消；读取器仍由调用方拥有。 */
    private static void checkWriteRows(long readLimit, boolean cancelled) throws Exception {
        try (Fixture f = new Fixture(401)) {
            invoke(f.bridge, "writeRows",
                    new Class<?>[] { String.class, ResultSet.class, AtomicBoolean.class, long.class },
                    "q", f.rows, new AtomicBoolean(cancelled), readLimit);
            int expected = cancelled ? 0 : (int) (readLimit == 0 ? 401 : Math.min(401L, readLimit));
            checkRows(f.messages(), expected);
            equal(cancelled ? 0 : expected + (readLimit == 0 || 401 < readLimit ? 1 : 0),
                    f.nextCalls, "direct next bound");
            equal(0, f.closed.size(), "writeRows does not own ResultSet");
        }
    }

    /** 构造完整协议请求，缺省上限用例刻意不写 rowLimit。 */
    private static Map<String, Object> request(Integer limit) throws Exception {
        Map<String, Object> result = Json.parseObject("{\"id\":\"q\",\"op\":\"query\","
                + "\"driver\":\"isolated.FakeDriver\",\"url\":\"jdbc:isolated:rows\",\"jars\":[],"
                + "\"user\":\"fake-user\",\"password\":\"fake-password\","
                + "\"catalog\":\"\",\"sql\":\"select value\",\"timeoutSeconds\":7}");
        if (limit != null) result.put("rowLimit", limit);
        return result;
    }

    /** 校验每条协议的请求标识、行顺序和批次，避免仅比较总数漏掉重复或空批次。 */
    private static void checkRows(List<Map<String, Object>> messages, int expected) {
        int seen = 0;
        int batches = 0;
        for (Map<String, Object> message : messages) {
            equal("q", message.get("id"), "request id");
            if (!"rows".equals(message.get("type"))) continue;
            List<?> rows = (List<?>) message.get("rows");
            equal(Math.min(200, expected - seen), rows.size(), "batch size");
            if (rows.isEmpty()) throw new AssertionError("empty row batch");
            for (Object row : rows) {
                List<?> cells = (List<?>) row;
                equal(1, cells.size(), "column count");
                equal(++seen, ((Number) cells.get(0)).intValue(), "ordered value");
            }
            batches++;
        }
        equal(expected, seen, "total rows including sentinel");
        equal((expected + 199) / 200, batches, "batch count");
    }

    private static int count(List<Map<String, Object>> messages, String type) {
        int count = 0;
        for (Map<String, Object> message : messages) if (type.equals(message.get("type"))) count++;
        return count;
    }

    private static void equal(Object expected, Object actual, String label) {
        if (!expected.equals(actual)) throw new AssertionError(label + ": expected=" + expected + " actual=" + actual);
    }

    /** 运行失败后继续其他用例，完整暴露接口尚未实现时的失败范围。 */
    private static void run(String name, Checked test) {
        try {
            test.run();
            passed++;
            System.out.println("PASS " + name);
        } catch (Throwable error) {
            failed++;
            System.out.println("FAIL " + name);
            error.printStackTrace(System.out);
        }
    }

    private interface Checked { void run() throws Exception; }

    /** 解包反射异常，保留生产异常原始类型和堆栈供测试诊断。 */
    private static Object invoke(Object target, String name, Class<?>[] types, Object... args) throws Exception {
        Method method = target.getClass().getDeclaredMethod(name, types);
        method.setAccessible(true);
        try {
            return method.invoke(target, args);
        } catch (InvocationTargetException error) {
            Throwable cause = error.getCause();
            if (cause instanceof Exception) throw (Exception) cause;
            if (cause instanceof Error) throw (Error) cause;
            throw error;
        }
    }

    private static Field field(Object target, String name) throws Exception {
        Field field = target.getClass().getDeclaredField(name);
        field.setAccessible(true);
        return field;
    }

    /**
     * 单用例替身与协议捕获器；缓存注入绕过驱动文件加载，未知 JDBC 调用立即失败。
     * 替换实例输出 writer 而非 System.out，因为生产构造器直接使用 FileDescriptor.out。
     * setMaxRows 仅记录请求，故意不限制结果，以验证应用循环的兜底上限。
     */
    private static final class Fixture implements AutoCloseable {
        final Object bridge;
        final StringWriter output = new StringWriter();
        final List<String> closed = new ArrayList<String>();
        final ResultSet rows;
        int nextCalls;
        int position;
        int maxRowsCalls;
        int maxRows;
        int fetchSize;
        int timeout;
        int unsupported;
        int cancelAt;
        int cancelCalls;
        boolean readOnly;
        String failure = "";
        String sql;
        String url;
        java.util.Properties properties;

        @SuppressWarnings("unchecked")
        Fixture(final int source) throws Exception {
            Constructor<Bridge> constructor = Bridge.class.getDeclaredConstructor();
            constructor.setAccessible(true);
            bridge = constructor.newInstance();
            field(bridge, "output").set(bridge, new BufferedWriter(output));
            ResultSetMetaData metadata = proxy(ResultSetMetaData.class, (p, m, a) -> {
                switch (m.getName()) {
                    case "getColumnCount": return 1;
                    case "getColumnType": return Types.INTEGER;
                    case "getColumnLabel": case "getColumnName": return "value";
                    case "getCatalogName": case "getSchemaName": case "getTableName": return "";
                    default: throw unexpected(m);
                }
            });
            rows = proxy(ResultSet.class, (p, m, a) -> {
                if (m.getName().equals(failure)) throw new SQLException("injected " + failure);
                switch (m.getName()) {
                    case "getMetaData": return metadata;
                    case "next": nextCalls++; return ++position <= source;
                    case "getObject":
                        if (position == cancelAt) invoke(bridge, "closeSession",
                                new Class<?>[] { String.class, boolean.class }, "q", true);
                        return position;
                    case "close": closed.add("rows"); return null;
                    default: throw unexpected(m);
                }
            });
            Statement statement = proxy(Statement.class, (p, m, a) -> {
                if (m.getName().equals(failure)) throw new SQLException("injected " + failure);
                switch (m.getName()) {
                    case "setMaxRows":
                        maxRowsCalls++; maxRows = (Integer) a[0];
                        if (unsupported == 1) throw new SQLFeatureNotSupportedException("maxRows unsupported");
                        if (unsupported == 2) throw new AbstractMethodError("maxRows unsupported");
                        return null;
                    case "setFetchSize":
                        fetchSize = (Integer) a[0];
                        if (unsupported == 3) throw new SQLFeatureNotSupportedException("fetchSize unsupported");
                        return null;
                    case "setQueryTimeout": timeout = (Integer) a[0]; return null;
                    case "executeQuery": sql = (String) a[0]; return rows;
                    case "cancel": cancelCalls++; return null;
                    case "close": closed.add("statement"); return null;
                    default: throw unexpected(m);
                }
            });
            Connection connection = proxy(Connection.class, (p, m, a) -> {
                switch (m.getName()) {
                    case "createStatement": return statement;
                    case "setReadOnly": readOnly = (Boolean) a[0]; return null;
                    case "getCatalog": case "getSchema": return "";
                    case "close": closed.add("connection"); return null;
                    default: throw unexpected(m);
                }
            });
            Driver driver = proxy(Driver.class, (p, m, a) -> {
                if (!"connect".equals(m.getName())) throw unexpected(m);
                if ("connect".equals(failure)) throw new SQLException("injected connect");
                url = (String) a[0]; properties = (java.util.Properties) a[1];
                return connection;
            });
            ((Map<String, Driver>) field(bridge, "drivers").get(bridge)).put("isolated.FakeDriver|", driver);
        }

        /** 解析与标准输出相同的逐行 JSON 协议，不接触真实标准输出描述符。 */
        List<Map<String, Object>> messages() throws Exception {
            List<Map<String, Object>> result = new ArrayList<Map<String, Object>>();
            for (String line : output.toString().split("\n")) {
                if (!line.isEmpty()) result.add(Json.parseObject(line));
            }
            return result;
        }

        void checkSessionsEmpty() throws Exception {
            equal(true, ((Map<?, ?>) field(bridge, "sessions").get(bridge)).isEmpty(), "session removed");
        }

        /** 仅关闭桥接器自有线程池；不关闭原构造器对标准输出描述符的包装。 */
        @Override
        public void close() throws Exception {
            ((ExecutorService) field(bridge, "workers").get(bridge)).shutdownNow();
        }
    }

    private static AssertionError unexpected(Method method) {
        return new AssertionError("Unexpected JDBC call: " + method);
    }

    private static <T> T proxy(Class<T> type, InvocationHandler handler) {
        return type.cast(Proxy.newProxyInstance(BridgeRowLimitTests.class.getClassLoader(),
                new Class<?>[] { type }, handler));
    }
}
