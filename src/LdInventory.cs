using System.Diagnostics;
using System.Globalization;

namespace EmuWarden;

/// <summary>管家进程内唯一的 list2 入口。只拿自己的锁，调用方不能持有设备表的锁。</summary>
sealed class LdInventory(EmuConfig cfg)
{
    // 连续读屏共用一份，面板每 5 秒刷新时能重新查。失败只交给已经在等的调用方。
    const int ShareMs = 2000;
    readonly object _queryGate = new();
    readonly object _cacheGate = new();
    long _generation;
    volatile Answer _last;

    internal sealed record Answer(string Text, Dictionary<int, bool> Running, string Error, long At = 0);

    internal Func<string, int, Action<int>, (int code, string output)> Run = (args, ms, launched) =>
        ExternalCommand.Run(cfg.LdConsoleExe ?? throw new FileNotFoundException("找不到 ldconsole.exe"),
            args, ms, launched, stdoutOnly: args == "list2");

    internal Func<long> Clock = () => Environment.TickCount64;
    internal Action<int> Pause = Thread.Sleep;

    public Answer Query(string who, bool fresh = false)
    {
        var before = _last;
        lock (_queryGate)
        {
            long generation;
            lock (_cacheGate)
            {
                // 等锁期间有一轮刚结束，连失败也一起交付。电源操作会清掉这一轮。
                if (!fresh && _last != null && (_last != before ||
                        (_last.Error == null && Clock() - _last.At < ShareMs)))
                    return _last;
                generation = _generation;
            }

            var answer = Read(who);
            lock (_cacheGate)
            {
                // 查询期间发过电源命令，旧结果只交给发起者，不能再供后来的请求共用。
                if (_generation == generation) _last = answer;
            }
            return answer;
        }
    }

    Answer Read(string who)
    {
        var elapsed = Stopwatch.StartNew();
        int[] delays = [100, 200, 400, 800];
        for (int attempt = 1; ; attempt++)
        {
            string reason;
            try
            {
                int timeout = Math.Max(1, 7000 - (int)elapsed.ElapsedMilliseconds);
                var (code, output) = Invoke("list2", "list2", timeout, who, attempt);
                if (code != 0)
                {
                    // 原约定先看退出码。即使已有完整行，也无法知道崩溃前是否写完了全部实例。
                    reason = code == -1 ? output : $"退出码 0x{code:x8}";
                    if (!ExitWatch.IsCrash((uint)code)) return Failed(reason);
                }
                else if (string.IsNullOrWhiteSpace(output)) reason = "清单为空";
                else
                {
                    var rows = Parse(output);
                    return new(output.Trim(), rows, null, Clock());
                }
            }
            catch (Exception ex) { return Failed(ex.Message); }

            if (attempt > delays.Length || elapsed.ElapsedMilliseconds + delays[attempt - 1] >= 7000)
                return Failed(reason);
            Pause(delays[attempt - 1]);
        }
    }

    static Answer Failed(string reason) => new(null, null, $"雷电 list2 查询失败（{reason}）");

    // 名称里可以有逗号，末尾固定是八个数字。整份校验通过才允许共用。
    static Dictionary<int, bool> Parse(string text)
    {
        var rows = new Dictionary<int, bool>();
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split(',');
            if (fields.Length < 10 || !int.TryParse(fields[0], out int index) || index < 0)
                throw new InvalidDataException("实例字段不完整");
            var values = fields[^8..].Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
            if (!rows.TryAdd(index, values[2] != 0 || values[3] > 0 || values[4] > 0))
                throw new InvalidDataException("实例编号重复");
        }
        if (rows.Count == 0) throw new InvalidDataException("清单为空");
        return rows;
    }

    void Invalidate()
    {
        lock (_cacheGate)
        {
            ++_generation;
            _last = null;
        }
    }

    // 命令前后各作废一次。等厂商命令退出时，别的设备仍可查清单。
    public (int code, string output) Send(string command, int index, int timeout, string who, int attempt = 1, Action<int> launched = null)
    {
        Invalidate();
        try { return Invoke(command, $"{command} --index {index}", timeout, who, attempt, launched); }
        finally { Invalidate(); }
    }

    (int code, string output) Invoke(string command, string args, int timeout, string who, int attempt, Action<int> launched = null)
    {
        int pid = 0;
        var result = Run(args, timeout, id => { pid = id; launched?.Invoke(id); });
        if (result.code != 0)
            Log.Line($"ldconsole {command} 第 {attempt} 次 退出码 0x{result.code:x8} PID {pid} 调用方 {who}");
        return result;
    }
}
