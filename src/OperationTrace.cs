using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace EmuWarden;

sealed record ToolActor(string Agent, string Model, string Effort);
sealed record OperatorInfo(string Parent, string Child, ToolActor Actor)
{
    public string Selection => Actor == null ? "操作者未确认" : $"{Actor.Model} · {Actor.Effort}";
    public string Role => Actor == null ? null : !string.IsNullOrEmpty(Actor.Agent)
        ? $"子代理 {Actor.Agent}" : Child == null ? "窗口本人" : "后台任务本人";

    internal static OperatorInfo For(ClientIdentity who, OperationTrace operation)
    {
        var task = TaskAttribution.Get(who);
        if (task != null)
            return new(task.Parent, task.Child, operation?.Resolve(task.Client, task.Session));
        if (who == null || !ClientIdentity.IsAiKind(who.Kind)) return null;
        string name = HerdrNames.Get(who.Pane);
        var (client, session) = HerdrNames.SessionOf(who.Pane);
        if (session == null && who.Kind == ActorKind.Claude && who.AiClientStamp is { } ai &&
            ClaudeSessions.Get(ai.Pid) is { Alive: true, SessionId: not null } live)
        {
            (client, session) = ("claude", live.SessionId);
            name ??= live.Name;
        }
        // 没装 Herdr 就没有窗口名，显示 AI 客户端名或进程名
        return new(name ?? (HerdrNames.Available ? "窗口名未确认" : who.DisplayName), null, operation?.Resolve(client, session));
    }
}

// One instance per accepted operation, separate from the lease identity. A late lookup
// belongs only to this operation and cannot overwrite a subsequent caller.
sealed class OperationTrace(DateTime when, string device, string op, string label = null,
                            string service = null, string serial = null, ClientIdentity caller = null, string action = null)
{
    internal string Action => action;
    internal DateTime At => when;
    Task<ToolActor> pending;
    long retry;
    int attempts;
    string boundSession;
    internal bool IsReadTool => op == "read";

    /// <summary>
    /// 同一台设备、同一个会话上次认出来的是谁。每条新命令都要重新查，查到之前先沿用它，
    /// 否则气泡每来一条命令就闪一下「操作者未确认」。沿用超过 HoldMs 还没查到才算没认出来。
    /// </summary>
    static readonly ConcurrentDictionary<(string, string, string), (ToolActor Actor, long At)> Last = new();
    internal static int HoldMs = 10_000;
    /// <summary>测试替换：查一条命令是谁发的。</summary>
    internal static Func<string, Task<ToolActor>> Query = QueryAsync;

    internal ToolActor Resolve(string client, string session)
    {
        if (string.IsNullOrWhiteSpace(session) || client is not ("codex" or "claude" or "agy" or "kimi")) return null;
        if (boundSession != null && boundSession != session) return null;
        var key = (device, client, session);
        if (Lookup(client, session) is { } found)
        {
            Last[key] = (found, Environment.TickCount64);
            return found;
        }
        return Last.TryGetValue(key, out var last) && Environment.TickCount64 - last.At < HoldMs ? last.Actor : null;
    }

    ToolActor Lookup(string client, string session)
    {
        if (pending is { IsCompleted: false }) return null;
        if (pending?.Result is { } result) return result;
        long now = Environment.TickCount64;
        if (now < retry || attempts >= 5 || !Gate.Wait(0)) return null;
        boundSession = session;
        retry = now + (++attempts switch { 1 => 350, 2 => 1200, 3 => 3000, _ => 8000 });
        pending = Task.Run(async () =>
        {
            try
            {
                var request = new
                {
                    client, session, device, op, label, serial,
                    at = new DateTimeOffset(when).ToUnixTimeMilliseconds(),
                    service = service?.Length <= 2048 ? service : null,
                    script = caller?.ViaScript,
                    started = caller?.ScriptBirth > 0 ? DateTimeOffset.FromFileTime(caller.ScriptBirth).ToUnixTimeMilliseconds() : 0
                };
                return await Query(JsonSerializer.Serialize(request));
            }
            catch (Exception)
            {
                Reset();
                return null;
            }
            finally { Gate.Release(); }
        });
        return null;
    }

    // Reuse the installed private Python runtime. The child reads stdin until the tray exits.
    // Never start a process, scan a log or wait on a pipe inside the ADB or drawing path.
    static readonly SemaphoreSlim Gate = new(1);
    static Process worker;

    static void Reset()
    {
        try { if (worker is { HasExited: false }) worker.Kill(); } catch { }
        worker?.Dispose();
        worker = null;
    }

    static async Task<ToolActor> QueryAsync(string request)
    {
        if (worker == null || worker.HasExited)
        {
            Reset();
            string root = AppContext.BaseDirectory;
            string python = Path.Combine(root, "python-env", "Scripts", "python.exe");
            string script = Path.Combine(root, "mcp", "operator_trace.py");
            if (!File.Exists(python) || !File.Exists(script)) return null;
            var start = new ProcessStartInfo(python)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { "-I", "-B", "-u", "-X", "utf8", script },
            };
            worker = Process.Start(start);
        }
        await worker.StandardInput.WriteLineAsync(request).WaitAsync(TimeSpan.FromSeconds(2));
        string response = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        return response == null ? null : JsonSerializer.Deserialize<ToolActor>(response);
    }
}
