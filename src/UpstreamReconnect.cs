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
    readonly Dictionary<string, CancellationTokenSource> _jobs = new();
    int _generation;

    internal int Attempts = 6;
    internal int BootAttempts = 30;
    internal int ReverseAttempts = 30;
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

    /// <summary>上游换了，作废旧任务。进程扫描和外部命令都在后台，巡检拿着设备锁时也能安排任务。</summary>
    public void Trigger()
    {
        lock (_sync)
        {
            if (_stop.IsCancellationRequested) return;
            foreach (var job in _jobs.Values) job.Cancel();
            _jobs.Clear();
            int generation = ++_generation;
            Current = Task.Run(async () =>
            {
                try
                {
                    var keys = _runningKeys();
                    Task[] jobs;
                    lock (_sync)
                    {
                        if (generation != _generation || _stop.IsCancellationRequested) return;
                        // 扫描期间新开机的设备已经有自己的任务。
                        jobs = keys.Where(k => DeviceCatalog.IsKey(k) && !_jobs.ContainsKey(k))
                            .Select(k => StartLocked(k, Attempts)).ToArray();
                    }
                    await Task.WhenAll(jobs);
                }
                catch (Exception ex) { Log.Error("扫描待重连的模拟器失败", ex); }
            });
        }
    }

    /// <summary>刚开机时 adbd 可能还没开始监听，给它比上游重启更长的等待时间。</summary>
    public void Trigger(string key)
    {
        lock (_sync)
        {
            if (_stop.IsCancellationRequested || !DeviceCatalog.IsKey(key)) return;
            Cancel(key);
            Current = StartLocked(key, BootAttempts);
        }
    }

    public void Cancel(string key)
    {
        lock (_sync)
            if (_jobs.Remove(key, out var job)) job.Cancel();
    }

    Task StartLocked(string key, int attempts)
    {
        var job = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _jobs[key] = job;
        return Task.Run(async () =>
        {
            try { await RestoreAsync(key, attempts, job.Token); }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { }
            catch (Exception ex) { Log.Error($"恢复 adb {key} 失败", ex); }
            finally
            {
                lock (_sync)
                {
                    if (_jobs.GetValueOrDefault(key) == job) _jobs.Remove(key);
                    job.Dispose();
                }
            }
        });
    }

    async Task RestoreAsync(string key, int attempts, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string adb = AdbExe();
            string serial = SerialFor(key);
            if (!string.IsNullOrEmpty(adb) && serial != null && Connected(adb, serial, ct))
            {
                Log.Line($"重连 adb：{key} 已连上 {serial}");
                if (_cfg.AutoReversePorts.Length != 0)
                    await RestorePortsAsync(key, adb, serial, ct);
                return;
            }
            if (attempt == attempts) break;
            await Task.Delay(RetryDelay, ct);
            if (!_runningKeys().Contains(key)) return;
        }
        Log.Line($"[警告] 重连 adb：{key} 试了 {attempts} 次仍连不上，不再重试");
    }

    (int code, string output) Adb(string exe, string command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Isolation.MayUsePort(_cfg.UpstreamPort)) return (-1, "");
        return RunCommand(exe, $"-P {_cfg.UpstreamPort} {command}");
    }

    (int code, string output) RunCommand(string exe, string args)
    {
        try { return Run(exe, args, 4000); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            Log.Error("后台 adb 命令失败", e);
            return (-1, "");
        }
    }

    bool Connected(string adb, string serial, CancellationToken ct)
    {
        var (code, output) = Adb(adb, $"connect {serial}", ct);
        // connect 失败也可能返回 0；already connected 也可能还在 offline。
        if (code != 0 || !output.Split('\n').Any(line =>
            line.Trim() == $"connected to {serial}" || line.Trim() == $"already connected to {serial}")) return false;
        var state = Adb(adb, $"-s {serial} get-state", ct);
        return state.code == 0 && state.output.Trim() == "device";
    }

    async Task RestorePortsAsync(string key, string adb, string serial, CancellationToken ct)
    {
        for (int retry = 1; retry <= ReverseAttempts; retry++)
        {
            if (RestorePorts(key, adb, serial, ct)) return;
            if (retry == ReverseAttempts) break;
            await Task.Delay(RetryDelay, ct);
            if (!_runningKeys().Contains(key)) return;
        }
        Log.Line($"[警告] {key} 反向转发恢复超时");
    }

    bool RestorePorts(string key, string adb, string serial, CancellationToken ct)
    {
        string target = $"-s {serial} reverse";
        var (code, output) = Adb(adb, $"{target} --list", ct);
        if (code != 0) return false;
        var existing = new HashSet<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // adb 返回「设备标记 远端 本地」，也兼容只列两端的版本。
            var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length is not (2 or 3) || !fields[^2].Contains(':') || !fields[^1].Contains(':')) return false;
            existing.Add(fields[^2]);
        }
        bool complete = true;
        foreach (int port in _cfg.AutoReversePorts)
        {
            string endpoint = $"tcp:{port}";
            if (!existing.Add(endpoint)) continue;
            // 查表和写入之间也可能有人加了临时转发，交给 adbd 原子拒绝覆盖。
            if (Adb(adb, $"{target} --no-rebind {endpoint} {endpoint}", ct).code == 0)
                Log.Line($"反向转发 {key}：{endpoint} → {endpoint}");
            else complete = false;
        }
        return complete;
    }

    string SerialFor(string key)
    {
        if (!int.TryParse(key[(key.IndexOf(':') + 1)..], out int idx)) return null;
        if (key.StartsWith("ld:")) return $"127.0.0.2:{5555 + idx * 2}";
        string cli = MuMuCliExe();
        if (string.IsNullOrEmpty(cli)) return null;
        var (code, info) = RunCommand(cli, $"info --vmindex {idx}");
        var m = Regex.Match(info, @"""adb_port""\s*:\s*(\d+)");
        return code == 0 && int.TryParse(m.Groups[1].Value, out int port) && port is >= 1 and <= 65535
            ? $"127.0.0.1:{port}" : null;
    }
}
