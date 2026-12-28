using System.Text.RegularExpressions;

namespace EmuWarden;

enum ActorKind { Claude, Codex, Dsh, Remote, Script, Manual, Other, Injected, Test, Agy, Kimi, Human }

/// <summary>谁在操作。Key 相同算同一个操作者（用来判断是不是多方同时在动）。</summary>
sealed class Actor
{
    public ActorKind Kind;
    public string Name;   // 显示名：Claude / Codex / dsh / Mac 远程 / 脚本 xx.py …
    public string Key;    // 区分不同会话：claude:<pid> …
    public string Via;    // 经由的脚本，如 fish.py（可空）
    public int Pid;       // Claude：claude.exe 的 pid（对 ~/.claude/sessions/<pid>.json 查窗口名和忙闲）
    public string Pane;   // 所在 Herdr 面板（进程环境 HERDR_PANE_ID），显示窗口名用
}

/// <summary>一条厂商命令行干了什么、对哪台。</summary>
sealed class Operation
{
    public string Action;        // 中文动作摘要：启动模拟器
    public string EmuHint;       // "mumu" / "ld"
    public int EmuIndex = -1;    // 第几台；-1 = 没写
    public bool Quiet;           // 只是查询
}

static class Classifier
{
    static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "python.exe", "pythonw.exe", "py.exe", "node.exe", "bun.exe", "deno.exe", "powershell.exe", "pwsh.exe",
        "bash.exe", "sh.exe", "cmd.exe", "java.exe", "javaw.exe", "uv.exe", "AutoHotkey64.exe", "AutoHotkey.exe",
    };

    static readonly HashSet<string> ManualHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "WindowsTerminal.exe", "OpenConsole.exe", "Code.exe", "idea64.exe", "pycharm64.exe",
        "mintty.exe", "ConEmu64.exe", "wezterm-gui.exe", "Tabby.exe",
    };

    public static Actor Identify(List<ProcInfo> chain, AppPaths paths = null)
    {
        paths ??= AppPaths.Current;
        string via = null;
        foreach (var p in chain)
        {
            string n = p.Name ?? "";
            string path = p.Path ?? "";
            if (paths.IsClientProcess("claude", n) || n.StartsWith("claude.exe.old.", StringComparison.OrdinalIgnoreCase) ||   // 自动更新时正在跑的窗口被改名成 claude.exe.old.N
                (n.Equals("node.exe", StringComparison.OrdinalIgnoreCase) && (p.CmdLine ?? "").Contains("claude-code")))
                return new Actor { Kind = ActorKind.Claude, Name = "Claude", Key = "claude:" + p.Pid, Via = via, Pid = p.Pid };
            if (paths.IsClientProcess("codex", n) || path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase))
                return new Actor { Kind = ActorKind.Codex, Name = "Codex", Key = "codex:" + p.Pid, Via = via, Pid = p.Pid };
            if (paths.IsClientProcess("agy", n) || n.StartsWith("agy.exe.old.", StringComparison.OrdinalIgnoreCase))
                return new Actor { Kind = ActorKind.Agy, Name = "agy", Key = "agy:" + p.Pid, Via = via, Pid = p.Pid };
            if (paths.IsClientProcess("kimi", n))
                return new Actor {Kind=ActorKind.Kimi, Name="Kimi", Key="kimi:"+p.Pid, Via=via, Pid=p.Pid};
            if (path.Contains("DeepSeek Harness", StringComparison.OrdinalIgnoreCase) ||
                path.Contains("DeepSeekHarness", StringComparison.OrdinalIgnoreCase) ||
                (p.CmdLine ?? "").Contains("DeepSeekHarness", StringComparison.OrdinalIgnoreCase))
                return new Actor { Kind = ActorKind.Dsh, Name = "dsh", Key = "dsh", Via = via };
            if (n.Equals("sshd.exe", StringComparison.OrdinalIgnoreCase))
                return new Actor { Kind = ActorKind.Remote, Name = "Mac 远程(SSH)", Key = "ssh", Via = via };
            if (via == null && ScriptHosts.Contains(n)) via = ScriptName(p);
        }
        if (via != null)
            return new Actor { Kind = ActorKind.Script, Name = "脚本 " + via, Key = "script:" + via };
        if (chain.Exists(p => ManualHosts.Contains(p.Name ?? "")))
            return new Actor { Kind = ActorKind.Manual, Name = "手动命令行", Key = "manual" };
        string who = chain.Count > 1 ? Strip(chain[1].Name) : "来源不明";
        return new Actor { Kind = ActorKind.Other, Name = who, Key = "other:" + who };
    }

    static readonly string[] EmulatorProcs =
    {
        "dnplayer.exe", "dnmultiplayer", "Ld9Box", "Ld9VirtualBox",
        "MuMuNx", "MuMuPlayer", "MuMuVMM", "MuMuRemote", "NemuPlayer", "NemuHeadless", "NemuSVC",
    };

    /// <summary>
    /// 模拟器自己的界面和服务进程，它们连 adb 不受管。只按名单认：mumu-cli、MuMuManager、ldconsole 这些
    /// 命令行工具是别人拿来操作模拟器的，谁启动算谁。
    /// </summary>
    public static bool IsEmulatorSelf(string exe) =>
        !string.IsNullOrEmpty(exe) && EmulatorProcs.Any(p => exe.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    static string Strip(string exe) => string.IsNullOrEmpty(exe) ? "?" :
        exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;

    static readonly string[] ScriptExts = { ".py", ".pyw", ".js", ".mjs", ".cjs", ".ts", ".ps1", ".sh", ".bat", ".cmd", ".ahk", ".jar" };

    /// <summary>从脚本宿主的命令行里抠出脚本文件名；内联命令（bash -c ...）返回 null。</summary>
    static string ScriptName(ProcInfo p)
    {
        var a = Native.SplitArgs(p.CmdLine ?? "");
        string n = (p.Name ?? "").ToLowerInvariant();
        for (int i = 1; i < a.Length; i++)
        {
            string t = a[i];
            if (n.StartsWith("python") || n == "py.exe")
            {
                if (t == "-m" && i + 1 < a.Length) return a[i + 1];
                if (t == "-c") return null;
                if (t is "-X" or "-W") { i++; continue; }
            }
            if (n is "bash.exe" or "sh.exe" && t.StartsWith("-") && t.Contains('c')) return null;
            if (n is "powershell.exe" or "pwsh.exe")
            {
                if (t.Equals("-File", StringComparison.OrdinalIgnoreCase) && i + 1 < a.Length) return System.IO.Path.GetFileName(a[i + 1]);
                if (t.StartsWith("-Command", StringComparison.OrdinalIgnoreCase) || t.Equals("-c", StringComparison.OrdinalIgnoreCase)) return null;
                continue;
            }
            if (n == "cmd.exe")
            {
                if (t.Equals("/c", StringComparison.OrdinalIgnoreCase) || t.Equals("/k", StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (t.StartsWith("-")) continue;
            string file = System.IO.Path.GetFileName(t.Trim('"'));
            foreach (var ext in ScriptExts)
                if (file.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return file;
            return null; // 第一个非选项参数不是脚本，就不算脚本
        }
        return null;
    }

    static readonly HashSet<string> GenericDirs = new(StringComparer.OrdinalIgnoreCase)
        { "work", "src", "scripts", "script", "tools", "outputs", "output", "bin", "tmp", "temp", "test", "tests", "server", "app" };

    /// <summary>工作目录的短名，方便认出是哪个窗口的任务。</summary>
    public static string ShortPlace(string cwd)
    {
        if (string.IsNullOrEmpty(cwd)) return null;
        if (cwd.StartsWith(@"C:\WINDOWS", StringComparison.OrdinalIgnoreCase)) return null;
        if (cwd.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) return "~";
        var parts = cwd.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        string s = parts[^1];
        if (parts.Length >= 2 && (GenericDirs.Contains(s) || s.Length < 5)) s = parts[^2] + "\\" + s;
        if (parts.Length == 1) s = cwd;
        return s.Length > 32 ? "…" + s[^31..] : s;
    }

    // ================= 解析厂商命令行 =================

    /// <summary>按厂商命令行（ld.exe、ldconsole.exe、mumu-cli.exe 等）填操作内容。别的程序不认，当成查询。</summary>
    public static void Describe(Operation op, ProcInfo client)
    {
        var a = Native.SplitArgs(client.CmdLine ?? "");
        switch ((client.Name ?? "").ToLowerInvariant())
        {
            case "ld.exe": DescribeLd(op, a); break;
            case "ldconsole.exe":
            case "dnconsole.exe": DescribeLdConsole(op, a); break;
            case "mumu-cli.exe":
            case "mumumanager.exe": DescribeMuMuCli(op, a); break;
            default: op.Quiet = true; break;
        }
    }

    static string OptValue(string[] a, string name)
    {
        for (int i = 1; i < a.Length; i++)
        {
            if (a[i] == name && i + 1 < a.Length) return a[i + 1];
            if (a[i].StartsWith(name + "=")) return a[i][(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>只读的 adb 子命令。设备上的命令和网关查同一张表。</summary>
    static bool PassiveAdb(string cmd, string rest) => cmd switch
    {
        "pull" or "get-state" or "get-serialno" or "get-devpath" or "features" or "devices" => true,
        "shell" or "exec-out" => rest.Trim() != "" && ShellCommands.Classify(rest).Access == AccessClass.ReadOnly,
        "logcat" => ShellCommands.Classify("logcat " + rest).Access == AccessClass.ReadOnly,
        _ => false,
    };

    static bool PassiveConsole(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return true;   // 没带命令：只是连上或查地址
        var pair=command.Trim().Split(' ',2);
        return PassiveAdb(pair[0],pair.Length==2?pair[1]:"");
    }

    /// <summary>厂商命令行里带的 adb 子命令，只说类别，不带参数。</summary>
    static string ConsoleAdb(string c) => c.StartsWith("shell") ? Shell(c[5..]) : "adb " + c.Trim().Split(' ')[0];

    static void DescribeLd(Operation op, string[] a)
    {
        op.EmuHint = "ld";
        int i = 1;
        if (i + 1 < a.Length && a[i] == "-s") { op.EmuIndex = ParseInt(a[i + 1]); i += 2; }
        string rest = i < a.Length ? string.Join(' ', a, i, a.Length - i) : "";
        op.Quiet = PassiveAdb("shell",rest);
        op.Action = rest == "" ? "打开 shell" : Shell(rest);
    }

    static void DescribeLdConsole(Operation op, string[] a)
    {
        op.EmuHint = "ld";
        string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "";
        var idx = OptValue(a, "--index");
        if (idx != null) op.EmuIndex = ParseInt(idx);
        switch (sub)
        {
            case "adb":
                string c = OptValue(a, "--command") ?? "";
                op.Quiet = PassiveConsole(c);
                op.Action = ConsoleAdb(c);
                break;
            case "launch": case "launchex": op.Action = "启动模拟器"; break;
            case "quit": case "quitall": op.Action = "关闭模拟器"; break;
            case "reboot": op.Action = "重启模拟器"; break;
            case "runapp": op.Action = "启动 " + PkgName(OptValue(a, "--packagename")); break;
            case "killapp": op.Action = "关闭 " + PkgName(OptValue(a, "--packagename")); break;
            case "installapp": op.Action = "安装应用"; break;
            case "uninstallapp": op.Action = "卸载应用"; break;
            case "modify": case "globalsetting": case "setprop": op.Action = "改模拟器设置"; break;
            case "action": op.Action = "模拟器动作"; break;
            case "operaterecord": op.Action = "回放录制操作"; break;
            case "list": case "list2": case "list3": case "isrunning": case "getprop": case "runninglist": case "help": case "":
                op.Quiet = true; op.Action = "查询模拟器"; break;
            default: op.Action = "雷电控制台 " + sub; break;
        }
    }

    static void DescribeMuMuCli(Operation op, string[] a)
    {
        op.EmuHint = "mumu";
        var idx = OptValue(a, "--vmindex") ?? OptValue(a, "-v");
        if (idx != null) op.EmuIndex = ParseInt(idx.Split(',')[0]);
        string all = string.Join(' ', a.Skip(1)).ToLowerInvariant();
        // 实例号可以写在子命令前面
        all = Regex.Replace(all, @"^(?:(?:--vmindex|-v) \S+ )+", "");
        if (all is "" or "--version") { op.Quiet = true; op.Action = "查询模拟器"; return; }
        // MuMu emits help for this invocation without touching the guest. Match
        // the command grammar so literal "--help" passed to --text stays input.
        if (Regex.IsMatch(all, @"^(?:(?:control|app|tool|func|cmd|shortcut|info|(?:--vmindex|-v) (?:\d+(?:,\d+)*|all)|--version (?:auto|\d+)) )*(?:--help|-h)$"))
        {
            op.Quiet = true;
            op.Action = "查询模拟器帮助";
            return;
        }
        if (all.StartsWith("adb"))
        {
            string c = OptValue(a, "-c") ?? OptValue(a, "--cmd") ?? "";
            op.Quiet = PassiveConsole(c);
            op.Action = ConsoleAdb(c);
        }
        else if (all.Contains(" launch") && all.Contains(" app")) op.Action = "启动应用";
        else if (all.Contains(" launch")) op.Action = "启动模拟器";
        else if (all.Contains(" shutdown")) op.Action = "关闭模拟器";
        else if (all.Contains(" restart")) op.Action = "重启模拟器";
        else if (all.StartsWith("info") || all.StartsWith("version") || all.StartsWith("list")) { op.Quiet = true; op.Action = "查询模拟器"; }
        else if (all.StartsWith("setting")) op.Action = "改模拟器设置";
        else op.Action = "MuMu 控制 " + (a.Length > 1 ? a[1] : "");
    }

    static int ParseInt(string s) => int.TryParse(s, out int v) ? v : -1;

    static readonly (Regex re, Func<Match, string> f)[] ShellRules =
    {
        (new Regex(@"input\s+(?:\w+\s+)?tap\s+(\d+)\s+(\d+)"), m => $"点击 ({m.Groups[1]},{m.Groups[2]})"),
        (new Regex(@"input\s+(?:\w+\s+)?(?:swipe|draganddrop)\s+(\d+)\s+(\d+)\s+(\d+)\s+(\d+)"), m =>
            m.Groups[1].Value == m.Groups[3].Value && m.Groups[2].Value == m.Groups[4].Value
                ? $"长按 ({m.Groups[1]},{m.Groups[2]})"
                : $"滑动 ({m.Groups[1]},{m.Groups[2]})→({m.Groups[3]},{m.Groups[4]})"),
        (new Regex(@"input\s+(?:\w+\s+)?text\s"), _ => "输入文字"),
        (new Regex(@"input\s+(?:\w+\s+)?keyevent\s+(\S+)"), m => "按键 " + KeyName(m.Groups[1].Value)),
        (new Regex(@"input\s+(?:\w+\s+)?motionevent"), _ => "触摸操作"),
        (new Regex(@"\bscreencap\b"), _ => "截图"),
        (new Regex(@"\bscreenrecord\b"), _ => "录屏"),
        (new Regex(@"uiautomator\s+dump"), _ => "读取界面"),
        (new Regex(@"\bmonkey\b.*?-p\s+(\S+)"), m => "启动 " + PkgName(m.Groups[1].Value)),
        (new Regex(@"\bam\s+start\b.*?(?:-n\s+)?([\w.]+)/"), m => "启动 " + PkgName(m.Groups[1].Value)),
        (new Regex(@"\bam\s+start\b"), _ => "启动页面"),
        (new Regex(@"\bam\s+force-stop\s+(\S+)"), m => "关闭 " + PkgName(m.Groups[1].Value)),
        (new Regex(@"\bpm\s+install"), _ => "安装应用"),
        (new Regex(@"\bpm\s+uninstall"), _ => "卸载应用"),
        (new Regex(@"\bpm\s+clear\s+(\S+)"), m => "清数据 " + PkgName(m.Groups[1].Value)),
        (new Regex(@"\bpm\s+(?:list|path|dump)"), _ => "查询应用"),
        (new Regex(@"\bsettings\s+put"), _ => "改系统设置"),
        (new Regex(@"\bdumpsys\b"), _ => "查询状态"),
        (new Regex(@"\bgetprop\b"), _ => "读属性"),
        (new Regex(@"\blogcat\b"), _ => "读日志"),
        (new Regex(@"\breboot\b"), _ => "重启设备"),
        (new Regex(@"^\s*(?:su\s+-c\s+)?['""]?\s*(cat|ls|cp|mv|rm|mkdir|chmod|chown|find|stat|md5sum|tar|unzip)\b"), _ => "读写文件"),
        (new Regex(@"^\s*(?:su\b|echo\b)"), _ => "执行命令"),
    };

    static string Shell(string s)
    {
        foreach (var (re, f) in ShellRules)
        {
            var m = re.Match(s);
            if (m.Success) return f(m);
        }
        var first = s.Trim().Trim('\'', '"').Split(' ', ';', '&', '|')[0];
        return first == "" ? "执行命令" : "执行 " + (first.Length > 20 ? first[..20] : first);
    }

    static string KeyName(string k)
    {
        k = k.Replace("KEYCODE_", "");
        return k switch
        {
            "3" or "HOME" => "主页",
            "4" or "BACK" => "返回",
            "66" or "ENTER" => "回车",
            "187" or "APP_SWITCH" => "多任务",
            "26" or "POWER" => "电源",
            "24" or "VOLUME_UP" => "音量+",
            "25" or "VOLUME_DOWN" => "音量-",
            "111" or "ESCAPE" => "Esc",
            "67" or "DEL" => "删除",
            "82" or "MENU" => "菜单",
            _ => k,
        };
    }

    /// <summary>用户配置的应用中文名；测试可替换。</summary>
    internal static Func<IEnumerable<(string Match, string Label)>> AppNames = () => AppPaths.Current.AppNames();

    static readonly HashSet<string> AboutApp = new() { "启动应用", "强停应用", "安装应用", "卸载/清数据" };

    /// <summary>经网关的命令动了哪个应用：配置里给它起过名字，就写在动作后面，如「启动应用（示例游戏）」。</summary>
    public static string WithAppName(string action, string command) =>
        AboutApp.Contains(action) && AppNames().FirstOrDefault(a => command.Contains(a.Match, StringComparison.OrdinalIgnoreCase)).Label is { } name
            ? $"{action}（{name}）" : action;

    public static string PkgName(string pkg)
    {
        if (string.IsNullOrEmpty(pkg)) return "应用";
        pkg = pkg.Trim('\'', '"');
        foreach (var (match, label) in AppNames())
            if (pkg.Contains(match, StringComparison.OrdinalIgnoreCase)) return label;
        if (pkg.StartsWith("me.weishu.kernelsu")) return "KernelSU";
        if (pkg.StartsWith("com.taptap")) return "TapTap";
        var parts = pkg.Split('.');
        return parts[^1].Length > 2 ? parts[^1] : pkg;
    }
}
