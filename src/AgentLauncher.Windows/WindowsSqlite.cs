using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentLauncher.Windows;

// Read-only, transaction-consistent configuration import. Never opens a source with CREATE/READWRITE.
public static class WindowsSqlite
{
    public static Dictionary<string, JsonElement[]> ReadTables(string path, IEnumerable<string> names)
        => ReadSnapshot(path, names, null, true);

    public static Dictionary<string, JsonElement[]> ReadConfigurationTables(string path, IEnumerable<string> excludedTables, bool includeSchema = false)
        => ReadSnapshot(path, null, excludedTables.ToHashSet(StringComparer.Ordinal), includeSchema);

    private static Dictionary<string, JsonElement[]> ReadSnapshot(string path, IEnumerable<string>? names, HashSet<string>? excludedTables, bool includeSchema)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path) || new FileInfo(path).Length == 0) throw new InvalidDataException("SQLite 配置数据库不存在或为空。");
        var tables = names?.Distinct(StringComparer.Ordinal).ToList() ?? ["sqlite_master"];
        ValidateTableNames(tables);
        IntPtr db = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(path, out db, 1 | 0x10000, IntPtr.Zero) != 0) throw new IOException("无法只读打开配置数据库。");
            sqlite3_busy_timeout(db, 3000);
            Execute(db, "PRAGMA query_only=ON"); Execute(db, "BEGIN");
            long bytes = 0;
            var result = new Dictionary<string, JsonElement[]>(StringComparer.Ordinal);
            for (var tableIndex = 0; tableIndex < tables.Count; tableIndex++)
            {
                var name = tables[tableIndex];
                IntPtr statement = IntPtr.Zero;
                try
                {
                    if (sqlite3_prepare_v2(db, "SELECT * FROM \"" + name + "\"", -1, out statement, IntPtr.Zero) != 0)
                        throw new InvalidDataException("配置表不可读：" + name);
                    var rows = new List<JsonElement>();
                    int step;
                    while ((step = sqlite3_step(statement)) == 100)
                    {
                        if (rows.Count >= 10000) throw new InvalidDataException("配置表记录超过 10000 条：" + name);
                        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                        for (var i = 0; i < sqlite3_column_count(statement); i++)
                        {
                            var field = Marshal.PtrToStringUTF8(sqlite3_column_name(statement, i)) ?? throw new InvalidDataException("无效数据库字段。");
                            var length = sqlite3_column_bytes(statement, i);
                            if (length > 4 * 1024 * 1024 || (bytes += length) > 64 * 1024 * 1024) throw new InvalidDataException("配置导入超过大小上限。");
                            var type = sqlite3_column_type(statement, i);
                            object? value = type switch
                            {
                                1 => sqlite3_column_int64(statement, i),
                                2 => sqlite3_column_double(statement, i),
                                3 => Marshal.PtrToStringUTF8(sqlite3_column_text(statement, i), length) ?? "",
                                4 => ReadBlob(statement, i, length),
                                5 => null,
                                _ => throw new InvalidDataException("未知 SQLite 字段类型。")
                            };
                            row.Add(field, value);
                        }
                        rows.Add(JsonSerializer.SerializeToElement(row));
                    }
                    if (step != 101) throw new IOException("配置数据库读取失败，未完成导入：" + name);
                    result.Add(name, rows.ToArray());
                    if (excludedTables is not null && name == "sqlite_master")
                    {
                        tables.AddRange(rows.Where(row => row.GetProperty("type").GetString() == "table")
                            .Select(row => row.GetProperty("name").GetString()!)
                            .Where(table => !table.StartsWith("sqlite_", StringComparison.Ordinal) && !excludedTables.Contains(table)));
                        ValidateTableNames(tables);
                    }
                }
                finally { if (statement != IntPtr.Zero) sqlite3_finalize(statement); }
            }
            Execute(db, "COMMIT");
            if (!includeSchema) result.Remove("sqlite_master");
            return result;
        }
        finally { if (db != IntPtr.Zero) sqlite3_close_v2(db); }
    }

    private static void ValidateTableNames(IReadOnlyCollection<string> names)
    {
        if (names.Count > 64 || names.Any(name => !Regex.IsMatch(name, "^[a-zA-Z_][a-zA-Z0-9_]{0,127}$"))) throw new InvalidDataException("数据库表名无效。");
    }

    private static byte[] ReadBlob(IntPtr statement, int column, int length)
    {
        var value = new byte[length]; if (length > 0) Marshal.Copy(sqlite3_column_blob(statement, column), value, 0, length); return value;
    }
    private static void Execute(IntPtr db, string sql)
    {
        if (sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error) == 0) return;
        if (error != IntPtr.Zero) sqlite3_free(error);
        throw new IOException("无法获取一致的只读配置快照。");
    }
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_name(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_type(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, out IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr pointer);
}
