using System.Text.Json;
using Microsoft.Win32;

namespace EmuWarden;

/// <summary>
/// 全部本机路径的唯一解析处，规则与 emuwarden_mcp/emuwarden_paths.py 一一对应（改一边要改另一边）。
/// 优先级：安装目录下的 paths.json → 数据目录下的 config.json → 自动发现 → 不含个人路径的默认值。
/// DataDir 只能来自环境变量 EMUWARDEN_DATA_DIR 或 paths.json。paths.json 的位置可用 EMUWARDEN_PATHS_FILE 改。
/// </summary>
sealed class AppPaths
{
    static readonly Lazy<AppPaths> Shared = new(() =>
    {
        // 日志、占用、令牌、设备锁、模拟器目录都从这里取：测试和隔离实例指到真的就不让起
        var paths = new AppPaths(AppContext.BaseDirectory);
        if (!Isolation.TestHost) Isolation.Require(paths);
        if (Isolation.TestHost || paths.Isolated)
            foreach (var place in new[] { paths.DataDir, paths.LockFile, paths.CacheDir }) WriteGuard.Check(place, paths);
        return paths;
    });
    public static AppPaths Current => Shared.Value;

    /// <summary>这个程序的版本号，和安装包清单、中控台插件说明里写的是同一个。</summary>
    public static readonly string Version = typeof(AppPaths).Assembly.GetName().Version.ToString();

    readonly Func<string, string> _env;
    readonly Func<IEnumerable<string>> _ldFound, _mumuFound;
    readonly Dictionary<string, JsonElement> _paths, _config;

    public string InstallRoot { get; }
    public string PathsFile { get; }
    internal int[] AutoReversePorts { get; }
    public string DataDir { get; }

    /// <param name="installRoot">EmuWarden.exe 所在目录</param>
    /// <param name="env">测试替换环境变量</param>
    /// <param name="ldFound">测试替换雷电自动发现</param>
    public AppPaths(string installRoot, Func<string, string> env = null,
                    Func<IEnumerable<string>> ldFound = null, Func<IEnumerable<string>> mumuFound = null)
    {
        InstallRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));
        _env = env ?? Environment.GetEnvironmentVariable;
        // 测试程序不去注册表和各个盘上找真的模拟器
        _ldFound = ldFound ?? (Isolation.TestHost ? () => [] : DiscoverLd);
        _mumuFound = mumuFound ?? (Isolation.TestHost ? () => [] : DiscoverMuMu);
        PathsFile = NonEmpty(_env("EMUWARDEN_PATHS_FILE")) ?? Path.Combine(InstallRoot, "paths.json");
        // paths.json 写坏了必须直接报错：悄悄退回默认值会换掉更新锁和日志位置
        _paths = File.Exists(PathsFile) ? CheckKeys(ReadObject(PathsFile)) : new();
        if (_paths.TryGetValue("AutoReversePorts", out var ports))
        {
            try { AutoReversePorts = EmuConfig.ReadPorts(ports, PathsFile); }
            catch (InvalidDataException e) when (Isolated) { throw new IsolationException(e.Message); }
        }
        DataDir = NonEmpty(_env("EMUWARDEN_DATA_DIR")) ?? Configured(_paths, "DataDir") ??
                  Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), "EmuWarden");
        string config = Path.Combine(DataDir, "config.json");
        try { _config = File.Exists(config) ? ReadObject(config) : new(); }
        catch (Exception) { _config = new(); }   // config.json 读坏由 EmuConfig.Load 记日志
    }

    /// <summary>和自动更新任务共用的设备范围锁。默认放在数据目录旁边。</summary>
    public string LockFile => Value("LockFile") ?? Beside("emu-update.lock");
    public string CacheDir => Value("CacheDir") ?? Path.Combine(DataDir, "cache");
    /// <summary>后台调度程序的记账库；文件不存在就当没装。</summary>
    public string SchedulerDatabase => Value("SchedulerDatabase") ?? Beside(Path.Combine("agent-scheduler", "scheduler.sqlite"));

    /// <summary>
    /// 隔离实例名，只认 paths.json。设了就换一套控制管道、单实例锁和退出信号，能和正式实例并存（冒烟测试用）。
    /// </summary>
    public string Instance => Configured(_paths, "Instance") is { } name &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? name : null;

    /// <summary>测试用的沙盒目录：环境变量 EMUWARDEN_SANDBOX，或 paths.json 的 Sandbox。</summary>
    public string Sandbox => NonEmpty(_env("EMUWARDEN_SANDBOX")) ?? Configured(_paths, "Sandbox");

    /// <summary>隔离实例或开着沙盒：只认写明的、沙盒里的东西，见 <see cref="Isolation"/>。</summary>
    public bool Isolated => Sandbox != null || _paths.ContainsKey("Instance") || _paths.ContainsKey("TestEmulatorProcess");

    /// <summary>给系统级名字加实例后缀；没设 Instance 时原样返回。</summary>
    public string Scoped(string name) => Instance is { } i ? name + "." + i : name;

    /// <summary>
    /// 只在隔离实例里有效：只把这个进程名当雷电，真的模拟器一概不看，免得测试实例去碰正在用的模拟器。
    /// </summary>
    public string TestEmulatorProcess => Instance != null ? Configured(_paths, "TestEmulatorProcess") : null;

    /// <summary>气泡和记录里应用的显示名：AppNames 是 { "包名里的一段": "显示名" }。</summary>
    public IEnumerable<(string Match, string Label)> AppNames()
    {
        foreach (var source in new[] { _paths, _config })
            if (source.TryGetValue("AppNames", out var map) && map.ValueKind == JsonValueKind.Object)
                foreach (var p in map.EnumerateObject())
                    if (p.Name.Length > 0 && p.Value.ValueKind == JsonValueKind.String)
                        yield return (p.Name, p.Value.GetString());
    }

    /// <summary>雷电和 MuMu 都没找到时告诉用户怎么填；找到任意一个返回 null。</summary>
    public string MissingEmulatorHint => LdPlayerDir != null || MuMuDir != null ? null :
        $"未检测到雷电模拟器或 MuMu。请在 {Path.Combine(DataDir, "config.json")} 中填写安装目录（反斜杠需双写），" +
        @"例如 {""LdPlayerDir"": ""D:\\leidian\\LDPlayer9""} 或 {""MuMuDir"": ""D:\\MuMu""}，然后退出管家并重启。";

    public string LdPlayerDir => FirstDir("LdPlayerDir", _ldFound, "ldconsole.exe");
    public string MuMuDir => FirstDir("MuMuDir", _mumuFound, Path.Combine("nx_main", "mumu-cli.exe"), "mumu-cli.exe");

    /// <summary>herdr.exe；没装返回 null。</summary>
    public string HerdrExe => Isolated ? IsolatedHerdr : new[]
    {
        NonEmpty(_env("HERDR_BIN_PATH")),
        Value("HerdrBin"),
        Path.GetDirectoryName(InstallRoot) is { } tools ? Path.Combine(tools, "herdr", "bin", "herdr.exe") : null,
    }.Concat((_env("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(d => SafeCombine(d.Trim().Trim('"'), "herdr.exe")))
        .FirstOrDefault(p => p != null && File.Exists(p));

    // 真的 Herdr 会往真窗口里发话
    string IsolatedHerdr => Value("HerdrBin") is { } exe && File.Exists(exe) && Sandbox is { } box && Isolation.Inside(exe, box) ? exe : null;

    /// <summary>Claude Code 会话目录。paths.json 的 ClaudeSessionDirs 可按客户端进程名另指。</summary>
    public string ClaudeSessionDir(string processName)
    {
        if (_paths.TryGetValue("ClaudeSessionDirs", out var map) && map.ValueKind == JsonValueKind.Object)
            foreach (var p in map.EnumerateObject())
                if (p.Name.Equals(processName, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    return Expand(p.Value.GetString());
        return Path.Combine(Folder(Environment.SpecialFolder.UserProfile), ".claude", "sessions");
    }

    static readonly Dictionary<string, string> OfficialClients = new()
    {
        ["claude"] = "claude.exe", ["codex"] = "codex.exe", ["agy"] = "agy.exe", ["kimi"] = "kimi.exe",
    };

    /// <summary>这个进程名算不算某家客户端：官方进程名，加上配置里 ClientProcessNames 另外登记的。</summary>
    public bool IsClientProcess(string client, string exe)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        if (OfficialClients.TryGetValue(client, out var official) && official.Equals(exe, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var source in new[] { _paths, _config })
            if (source.TryGetValue("ClientProcessNames", out var map) && map.ValueKind == JsonValueKind.Object &&
                map.TryGetProperty(client, out var names) && names.ValueKind == JsonValueKind.Array)
                return names.EnumerateArray().Any(n => n.ValueKind == JsonValueKind.String &&
                    exe.Equals(n.GetString(), StringComparison.OrdinalIgnoreCase));
        return false;
    }

    /// <summary>
    /// 除 RustDesk 外还有哪些进程算远程软件。RemoteProcessNames 的每一项写进程名（.exe 可省），
    /// 或 { "Name": 进程名, "Args": 命令行里的一段 }：进程名太通用、或进程平时也在时，靠命令行区分。
    /// 只有 C# 这边用。
    /// </summary>
    public bool IsRemoteProcess(string exe, Func<string> cmdLine)
    {
        if (string.IsNullOrEmpty(exe)) return false;
        _remotes ??= ReadRemotes();
        string bare = BareName(exe), cmd = null;
        foreach (var (name, args) in _remotes)
        {
            if (!name.Equals(bare, StringComparison.OrdinalIgnoreCase)) continue;
            if (args == null || (cmd ??= cmdLine() ?? "").Contains(args, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    List<(string Name, string Args)> _remotes;

    static string BareName(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;

    List<(string Name, string Args)> ReadRemotes()
    {
        static string Text(JsonElement e) => e.ValueKind == JsonValueKind.String && e.GetString().Length > 0 ? e.GetString() : null;
        var found = new List<(string, string)>();
        foreach (var source in new[] { _paths, _config })
        {
            if (!source.TryGetValue("RemoteProcessNames", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (Text(item) is { } plain) found.Add((BareName(plain), null));
                // 写了 Args 却写坏的整项不算，免得放宽成只看进程名
                else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("Name", out var n) && Text(n) is { } name &&
                         item.TryGetProperty("Args", out var a) && Text(a) is { } args) found.Add((BareName(name), args));
            }
            break;
        }
        return found;
    }

    string Value(string key) => Configured(_paths, key) ?? Configured(_config, key);

    string Beside(string name) => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(DataDir))) ?? DataDir, name);

    string FirstDir(string key, Func<IEnumerable<string>> found, params string[] markers)
    {
        bool Has(string dir) => !string.IsNullOrEmpty(dir) && markers.Any(m => SafeCombine(dir, m) is { } f && File.Exists(f));
        if (Isolated)
        {
            // 只认写明的那一个：不能用就报错，绝不退到自动发现，那找到的是真模拟器
            if (Value(key) is not { } only) return null;
            if (!Has(only)) throw new IsolationException($"隔离实例的 {key} 写的是 {only}，里面没有 {string.Join(" 或 ", markers)}。不会去别处找");
            if (Sandbox is not { } box) throw new IsolationException($"隔离实例写了 {key}，却没写 Sandbox（沙盒目录）");
            foreach (var file in new[] { only }.Concat(markers.Append("adb.exe").Append(Path.Combine("nx_main", "adb.exe")).Select(m => Path.Combine(only, m))))
                if (!Isolation.Inside(file, box)) throw new IsolationException($"隔离实例的 {key} 指到了沙盒 {box} 外面：{file}");
            return only;
        }
        foreach (var configured in new[] { Configured(_paths, key), Configured(_config, key) })
            if (Has(configured)) return configured;
        return found().FirstOrDefault(Has);
    }

    /// <summary>paths.json 能写的键。InstallRoot 是以前的安装脚本写的，现在不用。</summary>
    static readonly string[] Keys =
    {
        "DataDir", "LockFile", "CacheDir", "LdPlayerDir", "MuMuDir", "HerdrBin", "SchedulerDatabase", "SchedulerPort", "AgentRegistryDir",
        "ClientProcessNames", "ClaudeSessionDirs", "RemoteProcessNames", "AppNames", "AutoReversePorts", "InstallRoot",
    }, IsolationKeys = { "Instance", "Sandbox", "TestEmulatorProcess" };

    /// <summary>
    /// 键名不分大小写，换成标准写法。认不出的、写重的、隔离用的三个键写了却是空的，都报错：
    /// 当没看见的话，写错一个字的隔离实例就成了正式的，会去找真模拟器。
    /// </summary>
    Dictionary<string, JsonElement> CheckKeys(Dictionary<string, JsonElement> map)
    {
        static string Find(string[] keys, string name) => keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        bool isolated = NonEmpty(_env("EMUWARDEN_SANDBOX")) != null || map.Keys.Any(k => Find(IsolationKeys, k) != null);
        Exception Bad(string why) => isolated ? new IsolationException($"隔离实例没有启动：{PathsFile} {why}") : new InvalidDataException($"{PathsFile} {why}");

        var known = new Dictionary<string, JsonElement>();
        foreach (var (name, value) in map)
        {
            string key = Find(IsolationKeys, name) ?? Find(Keys, name) ?? throw Bad($"里有认不出的键 {name}，改对或删掉");
            if (!known.TryAdd(key, value)) throw Bad($"里 {key} 写了两遍");
            if (IsolationKeys.Contains(key) && (value.ValueKind != JsonValueKind.String || NonEmpty(value.GetString()) == null))
                throw Bad($"里的 {key} 是空的，写上或整行删掉");
        }
        return known;
    }

    static Dictionary<string, JsonElement> ReadObject(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(file + " 必须是 JSON 对象");
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    static string Configured(Dictionary<string, JsonElement> map, string key) =>
        map.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? Expand(v.GetString()) : null;

    static string Expand(string value) => NonEmpty(value) is { } v ? Environment.ExpandEnvironmentVariables(v) : null;
    static string NonEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
    static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    static string SafeCombine(string dir, string name)
    {
        try { return Path.Combine(dir, name); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>这台机器上真的模拟器装在哪。隔离实例只拿它来拒绝，绝不拿来用。</summary>
    internal static IEnumerable<string> RealEmulators() =>
        DiscoverLd().Where(d => SafeCombine(d ?? "", "ldconsole.exe") is { } f && File.Exists(f))
            .Concat(DiscoverMuMu().Where(d => d != null && (File.Exists(Path.Combine(d, "nx_main", "mumu-cli.exe")) || File.Exists(Path.Combine(d, "mumu-cli.exe")))));

    // ===== 模拟器安装目录自动发现：先问注册表，再试各固定盘上厂商安装器的默认目录名 =====

    static IEnumerable<string> DiscoverLd()
    {
        yield return Registry(RegistryHive.CurrentUser, @"Software\leidian\ldplayer9", "InstallDir");
        foreach (var root in Roots())
        {
            yield return Path.Combine(root, "leidian", "LDPlayer9");
            yield return Path.Combine(root, "LDPlayer", "LDPlayer9");
        }
    }

    static IEnumerable<string> DiscoverMuMu()
    {
        yield return Registry(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayer", "InstallLocation");
        foreach (var root in Roots())
        {
            yield return Path.Combine(root, "MuMu");
            yield return Path.Combine(root, "Netease", "MuMu");
        }
    }

    static IEnumerable<string> Roots() => new[] { Folder(Environment.SpecialFolder.ProgramFiles) }
        .Concat(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed).Select(d => d.Name));

    static string Registry(RegistryHive hive, string key, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(key);
            return (k?.GetValue(name) as string)?.Trim().Trim('"').TrimEnd('\\') is { Length: > 2 } v ? v : null;
        }
        catch (Exception) { return null; }
    }
}
