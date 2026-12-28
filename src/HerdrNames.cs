using System.Diagnostics;
using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// Herdr 面板编号（HERDR_PANE_ID，如 w1:p4Z）→ 窗口名（标签名，如「子·项目·改登录页」），用来让人看出是哪个窗口在用。
/// 名字取 herdr tab list 的标签（双命名后就是窗口名）；标签是纯数字（没改过名）时退回面板标题。
/// 查不到先返回 null，后台刷新（最多每 3 秒跑一次 herdr），下一帧就能显示。只在界面线程读。
/// 认面板两条路：进程链上 herdr.exe 下面那个 shell 的 pid 对 `herdr pane process-info` 的 shell_pid（AI 终端多是管理员，
/// EmuWarden 普通权限读不了它们的内存，但链能走通）；链断了再读进程环境 HERDR_PANE_ID（同权限才读得到）。
/// shell 对上面板之前先记成「shell:pid」，显示时再换。
/// </summary>
static class HerdrNames
{
    internal const int MaxLength = 24;
    /// <summary>测试替换：直接给出 面板 → 名字。</summary>
    internal static Func<string, string> Override;
    static Dictionary<string, string> _names = new();
    static Dictionary<int, string> _shells = new();
    static Dictionary<string, (string Client, string Session)> _sessions = new();

    internal static (string Client, string Session) SessionOf(string pane)
    {
        if (string.IsNullOrEmpty(pane)) return default;
        if (pane.StartsWith("shell:") && int.TryParse(pane[6..], out int pid))
            pane = _shells.GetValueOrDefault(pid);
        return pane != null ? _sessions.GetValueOrDefault(pane) : default;
    }

    /// <summary>反过来找：哪个面板挂着这个会话编号（后台任务要回头找派它的主窗时用）。查不到返回 null，并在后台刷新。</summary>
    internal static Func<string, string, string> PaneOfSession = (client, session) =>
    {
        if (string.IsNullOrEmpty(session)) return null;
        foreach (var (pane, s) in _sessions)
            if (s.Session == session && (string.IsNullOrEmpty(client) || s.Client == client)) return pane;
        Refresh();
        return null;
    };

    /// <summary>「shell:pid」换成真正的面板编号；还没对上返回 null，并在后台去查。</summary>
    internal static string RealPane(string pane)
    {
        if (!pane.StartsWith("shell:")) return pane;
        if (int.TryParse(pane[6..], out int pid) && _shells.TryGetValue(pid, out var real)) return real;
        Refresh();
        return null;
    }

    /// <summary>进程链（从操作进程往上）→ 面板编号或「shell:pid」；不在 Herdr 里返回 null。</summary>
    public static string PaneOf(List<ProcInfo> chain)
    {
        int i = chain.FindIndex(p => (p.Name ?? "").Equals("herdr.exe", StringComparison.OrdinalIgnoreCase));
        if (i > 0) return "shell:" + chain[i - 1].Pid;
        return ProcInfo.HerdrPaneOf(chain);
    }
    static DateTime _fetched = DateTime.MinValue, _tried = DateTime.MinValue;
    static int _busy;

    public static string Get(string pane)
    {
        if (string.IsNullOrEmpty(pane)) return null;
        if (Override != null) return Short(Override(pane));
        if (pane.StartsWith("shell:") && int.TryParse(pane[6..], out int shell))
        {
            if (!_shells.TryGetValue(shell, out var mapped))
            {
                if ((DateTime.Now - _tried).TotalSeconds > 3) Refresh();
                return null;
            }
            pane = mapped;
        }
        var names = _names;
        bool hit = names.TryGetValue(pane, out var name);
        if ((!hit || (DateTime.Now - _fetched).TotalSeconds > 30) && (DateTime.Now - _tried).TotalSeconds > 3) Refresh();
        return Short(name);
    }

    /// <summary>太长就截断，保留开头（「子·项目·」前缀）。</summary>
    internal static string Short(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        return name.Length <= MaxLength ? name : name[..(MaxLength - 1)] + "…";
    }

    static void Refresh()
    {
        if ((DateTime.Now - _tried).TotalSeconds <= 3 || Interlocked.Exchange(ref _busy, 1) == 1) return;
        _tried = DateTime.Now;
        if (Exe() is not { } exe) { Volatile.Write(ref _busy, 0); return; }
        Task.Run(() =>
        {
            try
            {
                var map = new Dictionary<string, string>();
                var labels = new Dictionary<string, string>();
                var sessions = new Dictionary<string, (string, string)>();
                using (var tabs = JsonDocument.Parse(Run(exe, "tab list") ?? "{}"))
                    if (tabs.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("tabs", out var list))
                        foreach (var t in list.EnumerateArray())
                            if (t.TryGetProperty("tab_id", out var id) && t.TryGetProperty("label", out var label))
                                labels[id.GetString() ?? ""] = label.GetString();
                using (var panes = JsonDocument.Parse(Run(exe, "pane list") ?? "{}"))
                    if (panes.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("panes", out var list))
                        foreach (var p in list.EnumerateArray())
                        {
                            string pane = p.TryGetProperty("pane_id", out var v) ? v.GetString() : null;
                            if (pane == null) continue;
                            string tab = p.TryGetProperty("tab_id", out var tv) ? tv.GetString() : null;
                            string label = tab != null ? labels.GetValueOrDefault(tab) : null;
                            string title = p.TryGetProperty("terminal_title_stripped", out var tt) ? tt.GetString() : null;
                            map[pane] = Pick(label, title);
                            if (p.TryGetProperty("agent_session", out var session) && session.ValueKind == JsonValueKind.Object &&
                                session.TryGetProperty("kind", out var kind) && kind.GetString() == "id" &&
                                session.TryGetProperty("agent", out var agent) && session.TryGetProperty("value", out var sid) &&
                                p.TryGetProperty("agent", out var paneAgent) && session.TryGetProperty("source", out var source))
                            {
                                string client = Canonical(agent.GetString());
                                string expected = client == "agy" ? "herdr:antigravity_cli" : "herdr:" + client;
                                if (client == Canonical(paneAgent.GetString()) && source.GetString() == expected)
                                    sessions[pane] = (client, sid.GetString());
                            }
                        }
                var shells = new Dictionary<int, string>();
                foreach (var pane in map.Keys)
                    using (var info = JsonDocument.Parse(Run(exe, "pane process-info --pane " + pane) ?? "{}"))
                        if (info.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("process_info", out var pi) &&
                            pi.TryGetProperty("shell_pid", out var sp) && sp.TryGetInt32(out int pid))
                            shells[pid] = pane;
                if (map.Count > 0) { _names = map; _shells = shells; _sessions = sessions; _fetched = DateTime.Now; }
            }
            catch (Exception e) { Log.Error("读 Herdr 窗口名失败", e); }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    /// <summary>标签改过名就用标签；纯数字（Herdr 默认编号）退回面板标题；「pwsh in xx」这类默认标题不当窗口名。</summary>
    internal static string Pick(string label, string title)
    {
        if (!string.IsNullOrWhiteSpace(label) && !label.Trim().All(char.IsDigit)) return label.Trim();
        if (string.IsNullOrWhiteSpace(title) || title.StartsWith("pwsh in ") || title.StartsWith("bash in ")) return null;
        return title.Trim();
    }

    static string Canonical(string client) => client == "antigravity-cli" ? "agy" : client;

    /// <summary>没装 Herdr 就是 null，不去试着启动。</summary>
    internal static Func<string> Exe = () => AppPaths.Current.HerdrExe;
    internal static bool Available => Override != null || Exe() != null;

    static string Run(string exe, string args)
    {
        Isolation.CheckProgram(exe);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        using var p = Process.Start(psi);
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return null; }
        return output.Result;
    }
}
