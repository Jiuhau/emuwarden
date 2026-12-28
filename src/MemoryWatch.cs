using System.Text.RegularExpressions;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>
/// 看在跑的雷电虚拟机进程（Ld9BoxHeadless）吃了多少私有字节：到线提醒正在用这台的 AI，
/// 之后每再涨 1 GB 提醒一次；这台重启过、或换了占用者就重新算。只提醒，不关机也不重启。
/// MuMu 不看。读不到内存、没人占用、用户自己在用（持续接管或人工暂停）时都不出声，只在接口里留一句提示。
/// 扫进程、查记账库和发消息都在后台线程做，不占网关和控制管道。
/// </summary>
sealed class MemoryWatch(DeviceTable table, EmuConfig cfg, HumanUse human)
{
    /// <summary>到线之后每涨这么多（MB）再提醒一次。</summary>
    internal const long StepMb = 1024;
    internal const double IntervalSeconds = 60;
    /// <summary>对方输入框里有草稿时最多等这么久，等不到就算这轮没送到，下一轮再试。</summary>
    internal const double DeliverWaitSeconds = 60;

    /// <summary>(面板, 正文, 还要不要送) → 送到了、没发出去，还是发了不知道结果。</summary>
    internal Func<string, string, Func<bool>, NoticeResult> NotifyPaneHandler = HerdrNotice.SendResult;
    /// <summary>测试替换：现在每台雷电的虚拟机进程和它的私有字节。</summary>
    internal Func<Dictionary<string, (int Pid, long Bytes)>> Sample = ReadLdMemory;
    /// <summary>测试替换：这个占用者属于哪个后台任务。要查调度程序的记账库，只在后台线程调。</summary>
    internal Func<ClientIdentity, TaskAttribution> TaskOf = LookupTask;
    /// <summary>测试替换：派活的主窗在哪个面板。</summary>
    internal Func<string, string, string> PaneOfSession = (c, s) => HerdrNames.PaneOfSession(c, s);

    /// <summary>某台已经提醒到哪一档了。</summary>
    sealed class Note
    {
        public ProcessStamp Inst;
        public long NotifiedMb;
        public string NotifiedActor;
        /// <summary>这个占用者这一档已经记过一次「没送到」：接着失败就不再刷日志。</summary>
        public long FailedMb;
        public string FailedActor;
    }

    readonly Dictionary<string, Note> _notes = new();
    DateTime _lastAt = DateTime.MinValue;
    int _busy;

    /// <summary>巡检调用：每分钟最多扫一次，立刻返回。</summary>
    public void Tick(DateTime now)
    {
        if ((now - _lastAt).TotalSeconds < IntervalSeconds) return;
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        _lastAt = now;
        Task.Run(() =>
        {
            try { Scan(); }
            catch (Exception ex) { Log.Error("查雷电虚拟机内存失败", ex); }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }

    /// <summary>扫一轮：更新提示字段，该提醒的提醒。不在管家的锁里发消息。</summary>
    internal void Scan()
    {
        long warnMb = cfg.LdMemoryWarnMb;
        var sample = warnMb > 0 ? Sample() ?? new() : new();
        var now = table.Now();
        var candidates = new List<(string Key, string Name, long Mb, long Level, ClientIdentity Holder)>();
        lock (table.Gate)
        {
            // 没在跑、或这一轮读不到内存的，提示和记账一起清掉
            foreach (var d in table.Devices.Values)
                if (!sample.ContainsKey(d.DeviceKey))
                {
                    d.MemoryHint = null;
                    _notes.Remove(d.DeviceKey);
                }

            foreach (var (key, got) in sample)
            {
                var d = table.GetOrCreate(key);
                long mb = got.Bytes / (1024 * 1024);
                var inst = table.StampOf(got.Pid);
                if (!_notes.TryGetValue(key, out var note) || note.Inst != inst)
                    _notes[key] = note = new Note { Inst = inst };   // 这台重启过：从头算

                if (mb < warnMb)
                {
                    d.MemoryHint = null;
                    note.NotifiedMb = note.FailedMb = 0;
                    note.NotifiedActor = note.FailedActor = null;
                    continue;
                }
                d.MemoryHint = Hint(key, d.DisplayName, mb, warnMb);
                if (d.HumanHold || human.HumanPauseWaitLocked(d, now) > 0) continue;   // 用户自己在用，等他用完
                if (d.Foreground?.Identity is not { } holder) continue;                 // 没人占用就不发，等空闲自动关机
                candidates.Add((key, d.DisplayName, mb, warnMb + (mb - warnMb) / StepMb * StepMb, holder));
            }
        }

        foreach (var c in candidates) Deliver(c.Key, c.Name, c.Mb, c.Level, c.Holder);
    }

    /// <summary>认出该发给谁，记上账再发。锁外做：要查调度程序的记账库和 Herdr。</summary>
    void Deliver(string key, string name, long mb, long level, ClientIdentity holder)
    {
        string where = Where(key, name);
        string actor, pane, message;
        if (!string.IsNullOrEmpty(holder.Pane))
        {
            actor = "pane:" + holder.Pane;
            pane = holder.Pane;
            message = $"【EmuWarden 内存提醒】（模拟器管家自动发送，不是用户说的话）{where}这台雷电内存已到 {Gb(mb)}，" +
                "会一直涨。做完手上这一步、游戏存好档后，用 emuwarden 的 power 重启它；不急，别中途打断。";
        }
        else if (TaskOf(holder) is { TaskId: not null } task)
        {
            actor = "task:" + task.TaskId;
            pane = PaneOfSession(null, task.ParentId);
            message = $"【EmuWarden 内存提醒】（模拟器管家自动发送，不是用户说的话）你派的后台任务「{task.Child}」" +
                $"（任务编号 {task.TaskId}）正在用的雷电 {where}内存已到 {Gb(mb)}，会一直涨。请用 agent_control 的 say 转告它：" +
                "做完手上这一步、游戏存好档后用 emuwarden 的 power 重启这台；不急，别中途打断。";
        }
        else return;   // 既不是窗口里的 AI，也认不出是哪个后台任务：只留接口里的提示

        Note before;
        lock (table.Gate)
        {
            // 走到这里才知道是谁：同一个占用者同一档只发一次，换了人或又涨了 1 GB 才再发
            if (!_notes.TryGetValue(key, out before)) return;
            if (before.NotifiedActor == actor && level <= before.NotifiedMb) return;
        }

        string who = string.IsNullOrEmpty(holder.Pane)
            ? $"后台任务的主窗（面板 {pane ?? "还没查到"}）" : $"占用它的窗口（面板 {pane}）";
        // 面板还没查到（缓存刚起来时会这样）算没发出去，下一轮再试
        var result = NoticeResult.NotSent;
        string detail = "找不到派它的主窗";
        if (pane != null)
        {
            var deadline = table.Now().AddSeconds(DeliverWaitSeconds);
            result = NotifyPaneHandler(pane, message, () => table.Now() < deadline);
            detail = result == NoticeResult.Unknown ? "发了但命令报错，不知道收没收到，不再重发" : "对方输入框一直有字，或认不出窗口";
        }

        lock (table.Gate)
        {
            // 发的这会儿这台重启过、或记账被清掉了：这笔不记到新的那条上
            if (!_notes.TryGetValue(key, out var note) || !ReferenceEquals(note, before)) return;
            bool done = result != NoticeResult.NotSent;   // 送到了，或发了不知道结果：都不再发
            if (done)
            {
                note.NotifiedActor = actor;
                note.NotifiedMb = level;
                note.FailedActor = null;
                note.FailedMb = 0;
                Log.Line($"内存提醒 {key}：{Gb(mb)}，发给{who}，" +
                    (result == NoticeResult.Sent ? "已送到" : "没确认（" + detail + "）"));
                return;
            }
            // 没送出去：不记账，下一轮接着试；同一个人同一档只记第一次，免得每分钟刷一行
            if (note.FailedActor == actor && note.FailedMb == level) return;
            note.FailedActor = actor;
            note.FailedMb = level;
            Log.Line($"内存提醒 {key}：{Gb(mb)}，想发给{who}，没送到（{detail}），下一轮再试");
        }
    }

    internal static string Gb(long mb) => (mb / 1024.0).ToString("0.0") + "GB";

    static string Where(string key, string name) =>
        string.IsNullOrEmpty(name) || name == key ? key + " " : $"{name}（{key}）";

    internal static string Hint(string key, string name, long mb, long warnMb) =>
        $"{Where(key, name)}内存已到 {Gb(mb)}，超过 {Gb(warnMb)}，还会接着涨；手上这一步做完、游戏存好档后用 power 重启这台。";

    static readonly Regex LdVmIndex = new(@"leidian(\d+)", RegexOptions.IgnoreCase);

    /// <summary>这个进程是哪台雷电的虚拟机进程；不是就返回 null。多开按命令行里的 leidianN 各认各的。</summary>
    internal static string KeyOfVmProcess(string name, string cmdLine)
    {
        if (name == null) return null;
        string lower = name.ToLowerInvariant();
        if (!lower.StartsWith("ld9box") || !lower.Contains("headless")) return null;
        var m = LdVmIndex.Match(cmdLine ?? "");
        return m.Success && int.TryParse(m.Groups[1].Value, out int idx) ? "ld:" + idx : null;
    }

    /// <summary>扫一遍进程，取各台雷电虚拟机进程的私有字节。读不到的那台直接不出现。</summary>
    internal static Dictionary<string, (int Pid, long Bytes)> ReadLdMemory()
    {
        var map = new Dictionary<string, (int Pid, long Bytes)>();
        if (AppPaths.Current.Isolated) return map;   // 沙盒和隔离实例不看真模拟器
        var pids = new int[8192];
        if (!EnumProcesses(pids, pids.Length * 4, out int needed)) return map;
        for (int i = 0; i < needed / 4; i++)
        {
            int pid = pids[i];
            if (pid <= 4) continue;
            string name = ProcInfo.NameOf(pid);
            if (name == null || !name.StartsWith("ld9box", StringComparison.OrdinalIgnoreCase)) continue;
            string key = KeyOfVmProcess(name, ProcInfo.CmdLineOf(pid));
            if (key == null) continue;
            long bytes = ProcInfo.PrivateBytesOf(pid);
            if (bytes > 0 && (!map.TryGetValue(key, out var old) || bytes > old.Bytes)) map[key] = (pid, bytes);
        }
        return map;
    }

    /// <summary>占用者属于哪个后台任务：按进程链去调度程序的记账库里查。</summary>
    internal static TaskAttribution LookupTask(ClientIdentity who)
    {
        var key = who?.AiClientStamp ?? who?.OwnerStamp;
        if (key == null || key.Birth <= 0) return null;
        try
        {
            var chain = who.Lineage;
            if (chain == null || chain.Length == 0)
            {
                var proc = ProcInfo.Read(key.Pid, deep: false);
                if (proc?.CreateTime != key.Birth) return null;
                chain = ProcInfo.Chain(proc, 48).Select(p => new ProcessStamp(p.Pid, p.CreateTime)).ToArray();
            }
            return TaskAttribution.Lookup(AppPaths.Current.SchedulerDatabase, chain);
        }
        catch (Exception) { return null; }   // 没装调度程序、库读不了：当认不出
    }
}
