using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// Claude Code 每个窗口在 %USERPROFILE%\.claude\sessions\&lt;claude.exe 的 pid&gt;.json 里记着
/// 窗口名（name，/rename 改的 nameSource=user）、忙闲（status：busy = 这一轮还没干完，idle = 等他说话）
/// 和当前对话（sessionId，/clear 之类开了新对话会变）。
/// </summary>
static class ClaudeSessions
{
    /// <param name="Busy">null = 读不到忙闲</param>
    /// <param name="Alive">claude.exe 进程还在 = 窗口还开着</param>
    public sealed record Info(string Name, bool UserNamed, bool? Busy, bool Alive, string SessionId);

    static readonly Info Dead = new(null, false, false, false, null);
    static readonly Dictionary<int, (DateTime at, Info info)> Cache = new();

    /// <summary>某个 claude.exe 进程对应的窗口。一秒内重复问直接用缓存。只在界面线程用。</summary>
    public static Info Get(int pid)
    {
        if (pid <= 0) return Dead;
        var now = DateTime.Now;
        if (Cache.TryGetValue(pid, out var c) && (now - c.at).TotalSeconds < 1) return c.info;
        string exe = ProcInfo.NameOf(pid);
        bool alive = exe != null && (AppPaths.Current.IsClientProcess("claude", exe) ||
                                     exe.StartsWith("claude.exe.old.", StringComparison.OrdinalIgnoreCase) ||   // 自动更新后正在跑的窗口
                                     exe.Equals("node.exe", StringComparison.OrdinalIgnoreCase));
        Info info;
        if (!alive) info = Dead;
        else
        {
            info = new Info(null, false, null, true, null);
            try
            {
                string f = Path.Combine(AppPaths.Current.ClaudeSessionDir(exe), pid + ".json");
                if (File.Exists(f))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    string status = Str(r, "status");
                    info = new Info(Str(r, "name"), Str(r, "nameSource") == "user",
                        status == null ? null : status != "idle", true, Str(r, "sessionId"));
                }
            }
            catch { if (c.info != null && c.info.Alive) info = c.info; }   // 正好在写、读坏了：沿用上一次
        }
        if (Cache.Count > 200) Cache.Clear();
        Cache[pid] = (now, info);
        return info;
    }

    static string Str(JsonElement r, string k) =>
        r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
