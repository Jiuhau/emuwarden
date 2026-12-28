using System.Text.Json;
using System.Text.Json.Nodes;

namespace EmuWarden;

/// <summary>EmuWarden v2 统一配置：端口设置、开关与受管实例定义。</summary>
sealed class EmuConfig
{
    public int GatewayPort { get; set; } = 5037;
    public int[] AutoReversePorts { get; set; } = [];
    public int UpstreamPort { get; set; } = 15037;
    public bool EnableGateway { get; set; } = true;
    /// <summary>给中控台插件页的本机数据接口（只听 127.0.0.1）。端口被占时换一个，已登记页面的说明跟着改。</summary>
    public bool EnableWeb { get; set; } = true;
    public int WebPort { get; set; } = 6820;
    public bool AutoClose { get; set; } = true;
    /// <summary>开机后等系统就绪的上限。要比 MCP 控制面 95 秒的管道超时短，不然客户端先断。</summary>
    public int BootReadySeconds { get; set; } = 85;
    public bool ShowInjectedGlow { get; set; } = true;
    public double IdleCloseSeconds { get; set; } = 300;
    public double CountdownShowSeconds { get; set; } = 60;
    public double HumanPauseSeconds { get; set; } = 30;
    /// <summary>无感占位的持有者多久没有任何命令就自动放开；0 = 不自动放。显式领用（acquire）不受影响。</summary>
    public double ImplicitHoldIdleSeconds { get; set; } = 600;
    public double PreemptionWaitSeconds { get; set; } = 30;
    /// <summary>人工暂停期间 AI 要用前台时，气泡弹「AI 申请使用」等他点同意的秒数；到点没人理就按原逻辑继续等。</summary>
    public double ConsentPromptSeconds { get; set; } = 10;
    /// <summary>用户没理会那次申请之后，多久才允许再弹一次，免得一直骚扰。</summary>
    public double ConsentIgnoreCooldownSeconds { get; set; } = 60;
    /// <summary>用户点过「拒绝」之后多久不再弹。</summary>
    public double ConsentDenyCooldownSeconds { get; set; } = 180;
    public int MinFreeMemoryMb { get; set; } = 1024;
    /// <summary>
    /// 雷电虚拟机进程的私有字节超过这个数（MB）就提醒正在用它的 AI，之后每再涨 1 GB 提醒一次；0 = 不提醒。
    /// 只看雷电，MuMu 不管。
    /// </summary>
    public int LdMemoryWarnMb { get; set; } = 6144;
    /// <summary>
    /// 雷电的截图（`exec-out screencap`）改走厂商 ldopengl 接口取帧，不让安卓里的 screencap 把虚拟机内存越撑越大。
    /// 关掉就完全是原来的行为：所有截图都转给真 adb。MuMu 不受这个开关影响，一直走真 adb。见 <see cref="VendorScreencap"/>。
    /// </summary>
    public bool LdVendorScreencap { get; set; } = true;
    public string LdPlayerDir { get; set; }
    public string MuMuDir { get; set; }
    public string HerdrBin { get; set; }

    // 目录解析（paths.json → config.json → 自动发现）全在 AppPaths，MCP 那边按同一套读
    public string LdConsoleExe => Under(AppPaths.Current.LdPlayerDir, "ldconsole.exe");

    public string LdAdbExe => Under(AppPaths.Current.LdPlayerDir, "adb.exe");

    public string MuMuCliExe => Under(AppPaths.Current.MuMuDir, Path.Combine("nx_main", "mumu-cli.exe"), "mumu-cli.exe");

    public string MuMuAdbExe => Under(AppPaths.Current.MuMuDir, Path.Combine("nx_main", "adb.exe"));

    static string Under(string dir, params string[] names) =>
        dir == null ? null : FirstExisting(names.Select(n => Path.Combine(dir, n)).ToArray());

    /// <summary>选择上游托管 adb.exe，优先版本号更高的可用 adb（本机 MuMu 为 36.0.0，兼容雷电 34.0.4）。</summary>
    public string PreferredAdbExe => FirstExisting(MuMuAdbExe, LdAdbExe);

    /// <summary>没装 Herdr 返回 null。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string HerdrExe => AppPaths.Current.HerdrExe;

    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ConfigPath => Path.Combine(Log.DataDir, "config.json");

    internal static int[] ReadPorts(JsonElement value, string file)
    {
        if (value.ValueKind != JsonValueKind.Array) throw BadPorts(file);
        var ports = new HashSet<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int port) || port is < 1 or > 65535)
                throw BadPorts(file);
            ports.Add(port);
        }
        return ports.ToArray();
    }

    static InvalidDataException BadPorts(string file) =>
        new($"{file} 的 AutoReversePorts 必须是 1 到 65535 的整数端口数组，例如 [8080]，关闭用 []");

    public static EmuConfig Load(string[] args = null)
    {
        var cfg = new EmuConfig();
        try
        {
            if (File.Exists(ConfigPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
                var root = doc.RootElement;
                int[] ports = [];
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(nameof(AutoReversePorts), out var value))
                    ports = ReadPorts(value, ConfigPath);
                cfg = JsonSerializer.Deserialize<EmuConfig>(root) ?? cfg;
                cfg.AutoReversePorts = ports;
            }
            else
            {
                // 首次迁移旧 settings.ini 里的开关偏好
                string legacyIni = Path.Combine(Log.DataDir, "settings.ini");
                if (File.Exists(legacyIni))
                {
                    foreach (var line in File.ReadAllLines(legacyIni))
                    {
                        if (line.StartsWith("input_hook=")) cfg.ShowInjectedGlow = line.EndsWith("1");
                        else if (line.StartsWith("auto_close=")) cfg.AutoClose = line.EndsWith("1");
                    }
                }
            }
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex)
        {
            Log.Error("读取 config.json 失败，使用默认配置", ex);
        }

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--no-gateway") cfg.EnableGateway = false;
                else if (args[i] == "--adb-port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int gp)) cfg.GatewayPort = gp;
                else if (args[i] == "--web-port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int wp)) cfg.WebPort = wp;
                else if (args[i] == "--adb-upstream-port" && i + 1 < args.Length && int.TryParse(args[i + 1], out int up)) cfg.UpstreamPort = up;
                else if (args[i] == "--close-delay" && i + 1 < args.Length && double.TryParse(args[i + 1], out double cd)) cfg.IdleCloseSeconds = cd;
                else if (args[i] == "--extra-proc" && i + 1 < args.Length) TargetResolver.ExtraWindowProcs.Add(args[i + 1]);
            }
        }
        if (cfg.EnableGateway && (cfg.UpstreamPort == cfg.GatewayPort || cfg.UpstreamPort == 5037))
            throw new InvalidDataException("UpstreamPort 必须和 GatewayPort、5037 分开，避免管家连回自己的网关");
        cfg._pathPorts = AppPaths.Current.AutoReversePorts;
        cfg.AutoReversePorts = cfg._pathPorts ?? cfg.AutoReversePorts;
        if (!Isolation.TestHost) Isolation.RequirePorts(AppPaths.Current, cfg);
        cfg._saved = cfg.Settings();
        return cfg;
    }

    /// <summary>载入或上次保存时各设置项的值，保存时据此认出程序改过哪几项。</summary>
    Dictionary<string, object> _saved;
    int[] _pathPorts;

    Dictionary<string, object> Settings() =>
        typeof(EmuConfig).GetProperties().Where(p => p.CanWrite).ToDictionary(p => p.Name, p => p.GetValue(this));

    /// <summary>
    /// 文件已存在时只改写程序改过的项，其余（手写路径、不认识的字段、运行中手改的值）原样保留；
    /// 文件读不懂就不动它。
    /// </summary>
    public void Save()
    {
        string tmp = null;
        try
        {
            Directory.CreateDirectory(Log.DataDir);
            var now = Settings();
            string json;
            if (File.Exists(ConfigPath))
            {
                string text = File.ReadAllText(ConfigPath);
                // 类型不对的值 Load 也读不了，同样算坏文件
                _ = JsonSerializer.Deserialize<EmuConfig>(text);
                var root = JsonNode.Parse(text) as JsonObject ?? throw new InvalidDataException("config.json 必须是 JSON 对象");
                foreach (var (name, value) in now)
                    if (_saved == null || !Equals(_saved[name], value))
                        root[name] = JsonSerializer.SerializeToNode(value, JsonOpts);
                json = root.ToJsonString(JsonOpts);
            }
            else
            {
                var root = JsonSerializer.SerializeToNode(this, JsonOpts).AsObject();
                // paths.json 的机器配置不能因为点了托盘开关就变成 config.json 的默认值。
                if (_pathPorts != null) root.Remove(nameof(AutoReversePorts));
                json = root.ToJsonString(JsonOpts);
            }

            tmp = ConfigPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                file.Write(System.Text.Encoding.UTF8.GetBytes(json));
                file.Flush(true);
            }
            File.Move(tmp, ConfigPath, true);
            _saved = now;
        }
        catch (Exception ex)
        {
            Log.Error("保存 config.json 失败", ex);
            try { if (tmp != null) File.Delete(tmp); }
            catch (Exception cleanup) { Log.Error("删除 config.json 临时文件失败", cleanup); }
        }
    }

    static string FirstExisting(params string[] paths) =>
        paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
}
