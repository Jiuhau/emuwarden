using System.Text.Json;
using System.Text.Json.Serialization;

namespace EmuWarden;

/// <summary>占用和持续接管存盘，管家重开后接着认。只存必要的，坏文件自动隔离。</summary>
sealed class StateStore(DeviceTable table)
{
    static string StatePath => Path.Combine(Log.DataDir, "state-v2.json");
    public DateTime LastSave = DateTime.MinValue;

    // 紧凑原子持久化：只存必要的存活恢复状态，坏文件自动隔离
    public sealed class SavedState
    {
        public DateTime SavedAt { get; set; }
        /// <summary>抓取的先后，不落盘。</summary>
        [JsonIgnore] public int Version { get; init; }
        public List<SavedDevice> Devices { get; set; } = new();
    }

    public sealed class SavedDevice
    {
        public string DeviceKey { get; set; }
        public bool HumanHold { get; set; }
        public string Token { get; set; }
        public bool IsExplicit { get; set; }
        public bool IsUpdatePriority { get; set; }
        public string Label { get; set; }
        public string RequestId { get; set; }
        public string ActorKey { get; set; }
        public ActorKind Kind { get; set; }
        public string Pane { get; set; }
        public string Place { get; set; }
        public int OwnerPid { get; set; }
        public long OwnerBirth { get; set; }
        public int AiPid { get; set; }
        public long AiBirth { get; set; }
        public string LastAction { get; set; }
        public DateTime LastActivityAt { get; set; }
    }

    public void SaveState()
    {
        SavedState now;
        lock (table.Gate) now = CaptureLocked();
        WriteState(now);
    }

    public SavedState CaptureLocked()
    {
        table.Dirty = false;
        LastSave = table.Now();
        var payload = new SavedState { SavedAt = LastSave, Version = ++_captured };
        foreach (var d in table.Devices.Values)
        {
            if (d.Foreground == null && !d.HumanHold) continue;
            var row = new SavedDevice
            {
                DeviceKey = d.DeviceKey,
                HumanHold = d.HumanHold,
            };
            if (d.Foreground != null)
            {
                var fg = d.Foreground;
                row.Token = fg.Token;
                row.IsExplicit = fg.IsExplicit;
                row.IsUpdatePriority = fg.IsUpdatePriority;
                row.Label = fg.Label;
                row.RequestId = fg.RequestId;
                row.ActorKey = fg.Identity?.ActorKey;
                row.Kind = fg.Identity?.Kind ?? ActorKind.Other;
                row.Pane = fg.Identity?.Pane;
                row.Place = fg.Identity?.Place;
                row.OwnerPid = fg.Identity?.OwnerStamp?.Pid ?? 0;
                row.OwnerBirth = fg.Identity?.OwnerStamp?.Birth ?? 0;
                row.AiPid = fg.Identity?.AiClientStamp?.Pid ?? 0;
                row.AiBirth = fg.Identity?.AiClientStamp?.Birth ?? 0;
                row.LastAction = fg.LastAction;
                row.LastActivityAt = fg.LastActivityAt;
            }
            payload.Devices.Add(row);
        }
        return payload;
    }

    readonly object _saveLock = new();
    int _captured, _written;

    /// <summary>写盘在管家的锁外；两处同时要存时，后抓的那份为准。</summary>
    public void WriteState(SavedState payload)
    {
        lock (_saveLock)
        {
            if (payload.Version < _written) return;
            _written = payload.Version;
            try
            {
                Directory.CreateDirectory(Log.DataDir);
                string tmp = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, StatePath, true);
            }
            catch (Exception ex) { Log.Error("保存状态失败", ex); }
        }
    }

    public void LoadState()
    {
        if (!File.Exists(StatePath)) return;
        try
        {
            var boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var saved = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StatePath));
            if (saved == null || saved.SavedAt < boot) return;
            foreach (var r in saved.Devices ?? new())
            {
                if (!DeviceCatalog.IsKey(r.DeviceKey)) continue;
                var d = table.GetOrCreate(r.DeviceKey);
                d.HumanHold = r.HumanHold;
                if (!string.IsNullOrEmpty(r.Token) && r.OwnerPid > 0 && r.OwnerBirth > 0)
                {
                    var ownerStamp = new ProcessStamp(r.OwnerPid, r.OwnerBirth);
                    var aiStamp = r.AiPid > 0 && r.AiBirth > 0 ? new ProcessStamp(r.AiPid, r.AiBirth) : null;
                    if (ProcessStamp.IsAlive(ownerStamp, table.StampOf))
                    {
                        d.Foreground = new ForegroundHolder
                        {
                            Token = r.Token,
                            IsExplicit = r.IsExplicit,
                            IsUpdatePriority = r.IsUpdatePriority,
                            Label = r.Label,
                            RequestId = r.RequestId,
                            AcquiredAt = r.LastActivityAt,
                            LastActivityAt = r.LastActivityAt,
                            LastContactAt = table.Now(),
                            LastAction = r.LastAction,
                            InFlight = 0,
                            Identity = new ClientIdentity
                            {
                                Kind = r.Kind,
                                ActorKey = r.ActorKey,
                                DisplayName = r.Label,
                                Pane = r.Pane,
                                Place = r.Place,
                                OwnerStamp = ownerStamp,
                                AiClientStamp = aiStamp,
                                ExplicitLeaseToken = r.IsExplicit ? r.Token : null,
                                IsUpdatePriority = r.IsUpdatePriority,
                            },
                        };
                        table.TryHoldRangeLocked(r.DeviceKey);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("恢复 state-v2.json 失败，已自动隔离损坏文件", ex);
            try { File.Move(StatePath, StatePath + ".corrupt." + DateTime.Now.ToString("yyyyMMddHHmmss"), true); } catch { }
        }
    }
}
