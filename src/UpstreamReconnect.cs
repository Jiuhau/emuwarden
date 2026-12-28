using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>
/// 上游 adb 服务换了一个之后，TCP 序列号的设备要重新 connect 才存在。
/// 只给正在运行的雷电 / MuMu 补 connect：后台跑、次数有限；命令直接发给上游端口，
/// 不经网关，所以不占用设备、不算有人在用，也不开关模拟器。
/// </summary>
sealed class UpstreamReconnect
{
    readonly EmuConfig _cfg;
    readonly Func<List<string>> _runningKeys;
    readonly CancellationToken _stop;
    readonly object _sync = new();
    CancellationTokenSource _round;

    internal int Attempts = 6;
    internal TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    internal Func<string, string, int, (int code, string output)> Run = ExternalCommand.Run;
    internal Func<string> AdbExe;
    internal Func<string> MuMuCliExe;
    internal Task Current { get; private set; } = Task.CompletedTask;

    public UpstreamReconnect(EmuConfig cfg, Func<List<string>> runningKeys, CancellationToken stop)
    {
        _cfg = cfg;
        _runningKeys = runningKeys;
        _stop = stop;
        AdbExe = () => _cfg.PreferredAdbExe;
        MuMuCliExe = () => _cfg.MuMuCliExe;
    }

    /// <summary>开始新一轮；上一轮是对着旧服务做的，直接作废。立即返回。</summary>
    public void Trigger()
    {
        lock (_sync)
        {
            if (_stop.IsCancellationRequested) return;
            _round?.Cancel();
            _round = CancellationTokenSource.CreateLinkedTokenSource(_stop);
            var ct = _round.Token;
            Current = Task.Run(() => RunRoundAsync(ct));
        }
    }

    async Task RunRoundAsync(CancellationToken ct)
    {
        try
        {
            var pending = _runningKeys();
            for (int attempt = 1; pending.Count > 0; attempt++)
            {
                pending.RemoveAll(key =>
                {
                    ct.ThrowIfCancellationRequested();
                    return TryConnect(key);
                });
                if (pending.Count == 0) return;
                if (attempt >= Attempts)
                {
                    Log.Line($"[警告] 重连 adb：{string.Join("、", pending)} 试了 {Attempts} 次仍连不上，不再重试");
                    return;
                }
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
                var running = _runningKeys();
                pending.RemoveAll(k => !running.Contains(k));   // 期间关掉的不再连
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("重连模拟器 adb 失败", ex); }
    }

    bool TryConnect(string key)
    {
        try
        {
            string adb = AdbExe();
            string serial = SerialFor(key);
            if (string.IsNullOrEmpty(adb) || serial == null) return false;
            var (_, output) = Run(adb, $"-P {_cfg.UpstreamPort} connect {serial}", 4000);
            // adb connect 失败时退出码也是 0，只能看输出（成功为 connected to / already connected to）
            if (!output.Contains("connected to", StringComparison.OrdinalIgnoreCase)) return false;
            Log.Line($"重连 adb：{key} 已连上 {serial}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"重连 adb：{key} 出错", ex);
            return false;
        }
    }

    string SerialFor(string key)
    {
        if (!int.TryParse(key[(key.IndexOf(':') + 1)..], out int idx)) return null;
        if (key.StartsWith("ld:")) return $"127.0.0.2:{5555 + idx * 2}";
        string cli = MuMuCliExe();
        if (string.IsNullOrEmpty(cli)) return null;
        var (_, info) = Run(cli, $"info --vmindex {idx}", 4000);
        var m = Regex.Match(info, @"""adb_port""\s*:\s*(\d+)");
        return m.Success ? $"127.0.0.1:{m.Groups[1].Value}" : null;
    }
}
