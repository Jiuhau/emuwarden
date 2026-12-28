using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// 每台 MuMu 的 adb 地址。只有 mumu-cli 说得准，问一次平时 0.2 秒、卡住要 3 秒，所以：
/// 同一时间只有一个在问，别的一起等它；问到的记下来，连同当时是哪个进程，模拟器重开过就不再作数；
/// 没问到时 5 秒内不再问，沿用记着的。自己有锁，不碰管家的锁。
/// </summary>
/// <param name="runningPids">现在开着的设备 → 主进程号。</param>
sealed class MuMuAddresses(EmuConfig cfg, Func<Dictionary<string, int>> runningPids)
{
    internal const int QueryTimeoutMs = 3000;
    const int FreshMs = 5000, ShortWaitMs = 500;

    /// <param name="Found">设备 → 地址和问的时候它的进程号（没开着是 0）。</param>
    /// <param name="Asked">这次问的时候各台的进程号，不管问没问到。</param>
    /// <param name="Round">第几次问。</param>
    sealed record Answer(long At, Dictionary<string, (string Serial, int Pid)> Found, Dictionary<string, int> Asked, int Round);

    volatile Answer _last = new(long.MinValue / 2, new(), new(), 0);
    volatile int _rounds;
    readonly object _sync = new();
    Task _asking = Task.CompletedTask;

    /// <summary>跑 mumu-cli info --vmindex all；测试替换。</summary>
    internal Func<(int code, string output)> Query = () =>
        cfg.MuMuCliExe is { } cli ? ExternalCommand.Run(cli, "info --vmindex all", QueryTimeoutMs) : (-1, "");

    /// <summary>这台现在的 adb 地址，不知道返回 null。</summary>
    /// <param name="pid">它现在的主进程号，没开着是 0。</param>
    /// <param name="latest">true = 要 5 秒内问到的，没有就当场再问一次；false = 有记着的就直接用、在后台更新，没有才稍等一下。</param>
    public string Of(string key, int pid, bool latest)
    {
        int before = _rounds;
        // 最多两次：正好赶上别人问到一半的，可能问的是重开之前、或端口还没就绪的时候，再问一次
        for (int i = 0; i < 2; i++)
        {
            var last = _last;
            bool known = Known(key, pid) != null, again = latest && !known && last.Round <= before;
            if (!again && Fresh(last) && last.Asked.GetValueOrDefault(key) == pid) break;
            var asking = Ask(key, pid, again);
            if (!latest && known) break;
            if (!asking.Wait(latest ? QueryTimeoutMs + 2000 : ShortWaitMs)) break;
        }
        return Known(key, pid);
    }

    /// <summary>这个地址是哪台，不知道返回 null。没记过才等外部命令。</summary>
    public async Task<string> KeyOf(string serial)
    {
        string Find() => _last.Found.FirstOrDefault(f => f.Value.Serial == serial).Key;
        if (Find() is { } key)
        {
            if (!Fresh(_last)) _ = Ask();
            return key;
        }
        await Ask().ConfigureAwait(false);
        if (Find() is { } found) return found;
        // 刚问过也没有：可能是问完以后才开起来的，漏认了命令就不受管
        if (runningPids().FirstOrDefault(r => r.Key.StartsWith("mumu:") && _last.Asked.GetValueOrDefault(r.Key) != r.Value) is not { Key: { } fresh } started) return null;
        await Ask(fresh, started.Value).ConfigureAwait(false);
        return Find();
    }

    /// <summary>巡检时叫一下：刚开起来、还不知道地址的先在后台问着，查状态时就不用等。</summary>
    public void Prepare(string key, int pid)
    {
        if (Known(key, pid) == null) _ = Ask(key, pid);
    }

    string Known(string key, int pid) => _last.Found.TryGetValue(key, out var f) && f.Pid == pid ? f.Serial : null;

    static bool Fresh(Answer a) => Environment.TickCount64 - a.At < FreshMs;

    /// <summary>去问一次；正在问就等同一次。刚问过、问的又是同一个进程，就不再问，除非 again。</summary>
    Task Ask(string key = null, int pid = 0, bool again = false)
    {
        lock (_sync)
        {
            if (!_asking.IsCompleted) return _asking;
            if (!again && Fresh(_last) && (key == null || _last.Asked.GetValueOrDefault(key) == pid)) return _asking;
            int round = ++_rounds;
            return _asking = Task.Run(() => AskNow(round));
        }
    }

    void AskNow(int round)
    {
        try
        {
            var before = runningPids();
            var rows = Parse(Query());
            var after = runningPids();
            // 问的途中关了、重开了的不作数，下次再问
            bool Same(string key) => before.GetValueOrDefault(key) == after.GetValueOrDefault(key);
            var asked = after.Where(p => Same(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            var found = rows?.Where(r => Same(r.Key)).ToDictionary(r => r.Key, r => (r.Value, after.GetValueOrDefault(r.Key)));
            _last = new(Environment.TickCount64, found ?? _last.Found, asked, round);
        }
        catch (Exception e)
        {
            Log.Error("查 MuMu 的 adb 地址失败", e);
            _last = _last with { At = Environment.TickCount64, Round = round };
        }
    }

    /// <summary>设备 → 地址；没问到返回 null。只有一台时 mumu-cli 直接给那台，几台时外面多包一层编号。</summary>
    static Dictionary<string, string> Parse((int code, string output) reply)
    {
        if (reply.output?.TrimStart().StartsWith('{') != true) return null;
        using var doc = JsonDocument.Parse(reply.output);
        var root = doc.RootElement;
        var entries = root.TryGetProperty("index", out _) ? new[] { root }.AsEnumerable() : root.EnumerateObject().Select(p => p.Value);
        var found = new Dictionary<string, string>();
        foreach (var row in entries)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("index", out var iv)) continue;
            int index = iv.ValueKind == JsonValueKind.Number ? iv.GetInt32() : int.Parse(iv.GetString() ?? "-1");
            if (index < 0 || !row.TryGetProperty("adb_port", out var pv) || !pv.TryGetInt32(out int port) || port <= 0) continue;
            string ip = row.TryGetProperty("adb_host_ip", out var hv) ? hv.GetString() : null;
            if (string.IsNullOrEmpty(ip) || ip == "0.0.0.0") ip = "127.0.0.1";
            found[$"mumu:{index}"] = $"{ip}:{port}";
        }
        return found;
    }
}
