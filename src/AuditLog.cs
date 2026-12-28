using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EmuWarden;

/// <summary>一条事件。Repeat 是同样的事在合并时间内又发生了几次。</summary>
sealed class AuditRecord
{
    [JsonPropertyName("at")] public DateTimeOffset At { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; init; }
    [JsonPropertyName("device")] public string Device { get; init; }
    [JsonPropertyName("who")] public string Who { get; init; }
    [JsonPropertyName("text")] public string Text { get; init; }
    [JsonPropertyName("repeat"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Repeat { get; set; }
}

/// <summary>
/// 事后查得到的事件记录：数据目录里的 events.jsonl，一行一条，只追加；超过大小就改名另起一个，留最近几个。
/// 不记只读放行，不记命令全文，只记动作类别。写不进去不影响管家干活。
/// </summary>
sealed class AuditLog
{
    public const string Block = "block", Hold = "hold", Release = "release", Force = "force",
        ExternalPower = "external_power", Bypass = "bypass", Channel = "channel", Gap = "gap", InputLost = "input_lost";

    static readonly Dictionary<string, string> KindNames = new()
    {
        [Block] = "拦截", [Hold] = "占用", [Release] = "释放", [Force] = "强制操作",
        [ExternalPower] = "不经管家开关机", [Bypass] = "绕过管家", [Channel] = "开通道", [Gap] = "管家没在运行", [InputLost] = "看不到你动手",
    };
    internal static string KindName(string kind) => KindNames.GetValueOrDefault(kind, kind);

    /// <summary>占用、释放和开通道是日常流水，只进文件，免得把拦截和绕过挤出状态里能看到的那几条。</summary>
    static bool Notable(AuditRecord r) => r.Kind is not (Hold or Release or Channel);

    static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    const int RecentLimit = 200;

    readonly string _dir;
    readonly object _lock = new();
    readonly LinkedList<AuditRecord> _recent = new();   // 新的在前
    readonly Dictionary<(string, string, string, string), (DateTime Until, AuditRecord Shown, int Extra, DateTime Last)> _merging = new();
    DateTime _aliveAt;
    bool _rollFailed;

    internal long MaxBytes = 1024 * 1024;
    internal int KeepFiles = 5;

    public AuditLog(string dir)
    {
        _dir = dir;
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (string line in File.ReadLines(FilePath))
            {
                try { if (JsonSerializer.Deserialize<AuditRecord>(line) is { Kind: not null } r) Remember(r); }
                catch (JsonException) { }   // 断电时写了一半的那行
            }
        }
        catch (Exception e) { Log.Error("读取事件记录失败", e); }
    }

    internal string FilePath => Path.Combine(_dir, "events.jsonl");
    string AlivePath => Path.Combine(_dir, "events.alive");

    /// <param name="merge">这段时间里完全一样的事合成一条，只数次数，免得重试刷屏。</param>
    public void Add(string kind, string device, string who, string text, DateTime at, TimeSpan merge = default)
    {
        lock (_lock)
        {
            var key = (kind, device, who, text);
            if (merge > TimeSpan.Zero && _merging.TryGetValue(key, out var same))
            {
                if (at < same.Until)
                {
                    same.Shown.Repeat++;
                    _merging[key] = same with { Extra = same.Extra + 1, Last = at };
                    return;
                }
                WriteMerged(key);
            }
            var record = new AuditRecord { At = new(at), Kind = kind, Device = device, Who = who, Text = text };
            Remember(record);
            Write(record);
            if (merge > TimeSpan.Zero) _merging[key] = (at + merge, record, 0, at);
        }
    }

    void Remember(AuditRecord r)
    {
        if (!Notable(r)) return;
        _recent.AddFirst(r);
        if (_recent.Count > RecentLimit) _recent.RemoveLast();
    }

    /// <summary>合并时间过了，把期间又发生的次数补记一行。</summary>
    void WriteMerged((string, string, string, string) key)
    {
        if (!_merging.Remove(key, out var m) || m.Extra == 0) return;
        Write(new AuditRecord { At = new(m.Last), Kind = m.Shown.Kind, Device = m.Shown.Device, Who = m.Shown.Who, Text = m.Shown.Text, Repeat = m.Extra });
    }

    void Write(AuditRecord record)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var file = new FileInfo(FilePath);
            if (file.Exists && file.Length >= MaxBytes) Roll();
            File.AppendAllText(FilePath, JsonSerializer.Serialize(record, Json) + "\n", new UTF8Encoding(false));
        }
        catch (Exception e) { Log.Error("写事件记录失败", e); }
    }

    /// <summary>换文件。文件正被别的程序开着就改不了名：接着往当前文件写，下一条再试，不能因此丢记录。</summary>
    void Roll()
    {
        try
        {
            File.Move(FilePath, Path.Combine(_dir, $"events-{DateTime.Now:yyyyMMdd-HHmmss-fff}.jsonl"), true);
            _rollFailed = false;
            foreach (string old in Directory.GetFiles(_dir, "events-*.jsonl").OrderDescending().Skip(KeepFiles)) File.Delete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_rollFailed) Log.Error("事件记录换文件没成，先接着写当前文件", e);
            _rollFailed = true;
        }
    }

    /// <summary>最近的拦截、强制、绕过等，新的在前。</summary>
    public List<AuditRecord> Recent(int count, string device = null)
    {
        lock (_lock)
            return _recent.Where(r => device == null || r.Device == device).Take(count)
                .Select(r => new AuditRecord { At = r.At, Kind = r.Kind, Device = r.Device, Who = r.Who, Text = r.Text, Repeat = r.Repeat }).ToList();
    }

    /// <summary>巡检时叫一下：补记到期的合并次数；每半分钟留一次「还活着」的时间。</summary>
    public void Tick(DateTime now)
    {
        lock (_lock)
        {
            if (_merging.Count > 0)
                foreach (var key in _merging.Where(m => now >= m.Value.Until).Select(m => m.Key).ToList()) WriteMerged(key);
            if (Math.Abs((now - _aliveAt).TotalSeconds) >= 30) MarkAlive(now);
        }
    }

    void MarkAlive(DateTime now)
    {
        _aliveAt = now;
        try { File.WriteAllText(AlivePath, new DateTimeOffset(now).ToString("O")); }
        catch (Exception e) { Log.Error("写运行时间失败", e); }
    }

    /// <summary>管家启动：记下上次停到这次启之间的空档，这段时间没有任何监管和记录。</summary>
    public void Started(DateTime now, DateTime boot)
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(AlivePath) && DateTimeOffset.TryParse(File.ReadAllText(AlivePath), out var last) && last.LocalDateTime < now)
                {
                    var from = last.LocalDateTime;
                    string rebooted = boot > from ? $"，其中电脑 {boot:MM-dd HH:mm} 才开机" : "";
                    Add(Gap, "-", "模拟器管家", $"{from:MM-dd HH:mm:ss} 到 {now:MM-dd HH:mm:ss} 没在运行（{Span(now - from)}{rebooted}），这段时间没有监管和记录", now);
                }
            }
            catch (Exception e) { Log.Error("读取上次运行时间失败", e); }
            MarkAlive(now);
        }
    }

    public void Stopped(DateTime now)
    {
        lock (_lock)
        {
            foreach (var key in _merging.Keys.ToList()) WriteMerged(key);
            MarkAlive(now);
        }
    }

    static string Span(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds} 秒" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} 分钟" : $"{(int)t.TotalHours} 小时 {t.Minutes} 分钟";
}
