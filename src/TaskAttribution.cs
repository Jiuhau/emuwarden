using System.Runtime.InteropServices;

namespace EmuWarden;

/// <summary>后台任务归属的来源。以后换成 Herdwarden 的接口时只换这里的实现。</summary>
interface ITaskSource
{
    /// <summary>进程链（操作进程在前）属于哪个后台任务；没有来源或对不上返回 null。</summary>
    TaskAttribution Find(ProcessStamp[] chain);
}

/// <summary>直接读调度程序的记账库。库不存在或结构不符都按没有处理。</summary>
sealed class SchedulerDatabaseSource(Func<string> file) : ITaskSource
{
    public TaskAttribution Find(ProcessStamp[] chain) => TaskAttribution.Lookup(file(), chain);
}

// 只取派活关系与会话编号，不能用派活配置代替实际调用模型。
/// <param name="TaskId">后台任务编号，给主窗转告时写明用。</param>
/// <param name="ParentId">派活方的会话编号（主窗那一方），用来回头找主窗在哪个面板。</param>
sealed record TaskAttribution(string Parent, string Child, string Client, string Session,
    string TaskId = null, string ParentId = null)
{
    // 仅在界面线程维护缓存。同一 AI 的 ADB、MCP 进程可复用结果，定期复查主窗接管。
    static readonly Dictionary<ProcessStamp, (long At, Task<TaskAttribution> Read, TaskAttribution Last)> Cache = new();
    internal static ITaskSource Source = new SchedulerDatabaseSource(() => AppPaths.Current.SchedulerDatabase);

    internal static TaskAttribution Get(ClientIdentity who)
    {
        var key = who?.AiClientStamp ?? who?.OwnerStamp;
        if (key == null || key.Birth <= 0) return null;
        long now = Environment.TickCount64;
        Cache.TryGetValue(key, out var entry);
        if (entry.Read is { IsCompleted: false }) return entry.Last;
        var result = entry.Read?.Result;
        if (entry.Read != null && now - entry.At < (result == null ? 3000 : 10000)) return result;
        if (Cache.Count >= 128) Cache.Clear();
        Cache[key] = (now, Task.Run(() =>
        {
            try
            {
                var chain = who.Lineage;
                if (chain.Length == 0) // 从上次保存的占用恢复时，先核对进程是否还是原来那个
                {
                    var proc = ProcInfo.Read(key.Pid, deep: false);
                    if (proc?.CreateTime != key.Birth) return null;
                    chain = ProcInfo.Chain(proc, 48).Select(p => new ProcessStamp(p.Pid, p.CreateTime)).ToArray();
                }
                return Source.Find(chain);
            }
            catch (Exception) { return null; } // 调度程序未安装、记账库不可读时沿用原来的气泡
        }), result);
        return result;
    }

    // 用系统自带的 SQLite 只读查询。进程登记和 GetProcessTimes 都使用原始 FILETIME，
    // 不转换成毫秒。只拼进程号和创建时间这两种整数，按离操作者最近的登记取一条。
    internal static TaskAttribution Lookup(string file, ProcessStamp[] chain)
    {
        if (chain.Length == 0 || !File.Exists(file)) return null;
        var values = string.Join(",", chain.Select((p, i) => FormattableString.Invariant($"({i},{p.Pid},'{p.Birth}')")));
        var sql = $"""
            WITH lineage(n,pid,birth) AS (VALUES {values})
            SELECT COALESCE(NULLIF(trim(t.parent_name),''),substr(t.parent,1,8)), t.name, t.client, s.session_id,
                   t.id, t.parent
            FROM lineage l JOIN processes p ON p.pid=l.pid AND p.started_at=l.birth
            JOIN tasks t ON t.id=p.task LEFT JOIN sessions s ON s.task=t.id ORDER BY l.n LIMIT 1
            """;
        const int ReadOnly = 1, Row = 100;
        IntPtr db = default, stmt = default;
        try
        {
            if (sqlite3_open_v2(file, out db, ReadOnly, IntPtr.Zero) != 0 ||
                sqlite3_prepare_v2(db, sql, -1, out stmt, IntPtr.Zero) != 0 || sqlite3_step(stmt) != Row)
                return null;
            string Field(int i) => Marshal.PtrToStringUni(sqlite3_column_text16(stmt, i))?.ReplaceLineEndings(" ").Trim();
            return new(Field(0), Field(1), Field(2), Field(3), Field(4), Field(5));
        }
        finally
        {
            if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text16(IntPtr stmt, int column);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
}
