using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// 证人：一个 AI 客户端下面能替网关核对任务编号的进程（emuwarden MCP 服务）。
/// ask 传入终端根进程，返回它是不是同一个后台任务；没问到返回 null。
/// </summary>
sealed class Witness(List<ProcInfo> chain, ProcessStamp source, Func<ProcessStamp, bool?> ask)
{
    /// <summary>从 AI 客户端进程往上。</summary>
    internal List<ProcInfo> Chain { get; } = chain;
    internal ProcessStamp Source { get; } = source;

    // 终端根进程的环境是起它时定死的，问到一次就记住
    readonly ConcurrentDictionary<ProcessStamp, bool> _answers = new();
    /// <summary>管道上一次只能有一问一答，对方最长 4 秒才回。只挡问同一个证人、又没有现成答案的。</summary>
    readonly object _asking = new();

    internal bool Vouches(ProcessStamp root)
    {
        if (_answers.TryGetValue(root, out bool known)) return known;
        lock (_asking)
        {
            if (_answers.TryGetValue(root, out known)) return known;
            if (ask(root) is not { } answer) return false;
            if (_answers.Count >= 256) _answers.Clear();
            return _answers[root] = answer;
        }
    }
}

/// <summary>
/// 走 ACP 的客户端（后台任务里的 Kimi）把 shell 命令交给派活宿主代起终端：终端和 kimi.exe 是兄弟进程，
/// 进程链上认不到客户端。两边只共有任务编号这个环境变量，而 AI 进程多是管理员权限、EmuWarden 读不到，
/// 所以请客户端下面同权限的 MCP 服务当证人代为比对，对上了就当终端是客户端的子进程。
/// </summary>
static class Witnesses
{
    const int AskTimeoutMs = 2000;
    static readonly List<Witness> All = new();

    internal static void Add(Witness w)
    {
        lock (All) All.Add(w);
    }

    internal static void Remove(Witness w)
    {
        lock (All) All.Remove(w);
    }

    /// <summary>
    /// 进程链里没有任何 AI，而往上和某个证人的客户端共有一个宿主、证人又认这个宿主下面的终端根进程时，
    /// 返回「终端接在客户端下面」的链；认不出、有两个客户端都认，一律原样返回。
    /// </summary>
    internal static List<ProcInfo> Reattach(List<ProcInfo> chain)
    {
        Witness[] all;
        lock (All)
        {
            if (All.Count == 0) return chain;
            all = All.ToArray();
        }
        if (chain.Exists(p => p.Pid == Environment.ProcessId || Classifier.IsEmulatorSelf(p.Name))) return chain;
        if (ClientIdentity.IsAiKind(Classifier.Identify(chain).Kind)) return chain;

        List<ProcInfo> found = null;
        ProcessStamp client = null;
        foreach (var w in all)
        {
            int host = chain.FindIndex(p => p.CreateTime > 0 && w.Chain.Exists(q => q.Pid == p.Pid && q.CreateTime == p.CreateTime));
            if (host < 1 || IdentityResolver.IsSharedHost(chain[host].Name)) continue;
            var owner = new ProcessStamp(w.Chain[0].Pid, w.Chain[0].CreateTime);
            if (owner == client) continue;
            var root = chain[host - 1];
            if (!w.Vouches(new(root.Pid, root.CreateTime))) continue;
            if (client != null) return chain;
            client = owner;
            found = chain.Take(host).Concat(w.Chain).ToList();
        }
        return found ?? chain;
    }

    /// <summary>控制管道上的证人登记。成功时接手这条连接（之后由网关在上面提问），返回 true。</summary>
    internal static async Task<bool> TryAccept(NamedPipeServerStream pipe, int pid, CancellationToken stop)
    {
        var first = ProcInfo.Read(pid, deep: false);
        if (first == null) return false;
        var chain = ProcInfo.Chain(first, 48);
        // 按进程链认客户端，不看占用身份（领用着高优更新时身份是「脚本」）。
        // 只有 Kimi 走代起终端；别家的 shell 本来就在客户端进程链下，不改它们的判断。
        var actor = Classifier.Identify(chain);
        if (actor.Kind != ActorKind.Kimi) return false;
        int at = chain.FindIndex(p => p.Pid == actor.Pid);
        if (at < 0) return false;

        await pipe.WriteAsync(Encoding.UTF8.GetBytes("{\"ok\":true,\"state\":\"witnessing\"}\n"), stop).ConfigureAwait(false);
        Witness witness = null;
        witness = new Witness(chain.Skip(at).ToList(), new(first.Pid, first.CreateTime), root =>
        {
            var answer = Ask(pipe, root);
            if (answer == null) // 超时或断开后问答会错位，整条扔掉，证人自己重连
            {
                Remove(witness);
                pipe.Dispose();
            }
            return answer;
        });
        lock (All)
        {
            All.RemoveAll(w => !ProcessStamp.IsAlive(w.Source));
            All.Add(witness);
        }
        return true;
    }

    static bool? Ask(NamedPipeServerStream pipe, ProcessStamp root)
    {
        try
        {
            using var timeout = new CancellationTokenSource(AskTimeoutMs);
            var question = Encoding.UTF8.GetBytes($"{{\"pid\":{root.Pid},\"birth\":\"{root.Birth}\"}}\n");
            pipe.WriteAsync(question, timeout.Token).AsTask().GetAwaiter().GetResult();
            var buf = new byte[256];
            int total = 0;
            while (total < buf.Length)
            {
                int got = pipe.ReadAsync(buf.AsMemory(total), timeout.Token).AsTask().GetAwaiter().GetResult();
                if (got == 0) return null;
                total += got;
                if (buf[total - 1] != (byte)'\n') continue;
                using var doc = JsonDocument.Parse(buf.AsMemory(0, total - 1));
                return doc.RootElement.GetProperty("match").GetBoolean();
            }
            return null;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException
            or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }
}
