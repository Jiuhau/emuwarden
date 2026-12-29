using System.Text.RegularExpressions;

namespace EmuWarden;

enum Verdict { Read, Write, Unknown }

/// <summary>
/// 一条设备命令是读还是写。先由 <see cref="ShellSyntax"/> 拆成一条条简单命令，再逐条查下面这张表。
/// 有一条写入，整条就是写入；有一条不在表里（认不出），也按写入，宁可多占不能漏。
/// 要看参数才知道读写的命令，参数里有变量、命令替换，或参数从管道来（xargs），同样算认不出。
/// 加一条命令 = 在 Rules 里加一行。
/// </summary>
static class ShellCommands
{
    /// <summary>
    /// 表里的一行。Except 命中时读写颠倒；Unwrap 非空表示它只是外壳，真正的命令在参数里；
    /// Scratch 说出这条命令只动了哪个文件，那个文件要是同一段脚本里读界面用的临时文件，就仍算读。
    /// </summary>
    sealed record Rule(string Names, Verdict Usual, Func<string[], bool> Except = null, string Label = null,
        string ExceptLabel = null, Func<List<ShellWord>, Inner> Unwrap = null, Func<string[], string> Scratch = null);

    static Rule Reads(string names, string label = null, Func<string[], bool> writesIf = null, string writeLabel = null) =>
        new(names, Verdict.Read, writesIf, label, writeLabel);
    static Rule Writes(string names, string label = null, Func<string[], bool> readsIf = null, string readLabel = null) =>
        new(names, Verdict.Write, readsIf, label, readLabel);
    static Rule Wraps(string names, Func<List<ShellWord>, Inner> unwrap) => new(names, Verdict.Unknown, Unwrap: unwrap);

    const string Files = "查文件", Processes = "查进程", Info = "查信息", Edit = "修改文件/设置", ReadScreen = "读取界面";

    // ===== 命令表 =====
    static readonly Rule[] Rules =
    {
        // 只影响这个 shell 自己，或者什么都不做
        Reads("cd pwd echo printf true false : test [ for export unset set shift local readonly read umask exit return break continue wait sleep seq expr basename dirname type"),

        // 看文件、过滤文字
        Reads("cat head tail ls stat wc du df readlink realpath md5sum sha1sum sha256sum cksum file which grep egrep fgrep zcat cut tr nl tac rev od hexdump strings base64 cmp diff comm", Files),
        Reads("find", Files, a => a.Any(x => Is(x, "^-(delete|exec|execdir|ok|okdir|fls|fprint.*)$"))),
        Reads("sort", Files, a => a.Any(x => Flag(x, 'o', "ktST") || Is(x, "^--(o|co)"))),   // --compress-program 会运行程序
        Reads("uniq", Files, a => Plain(a, "fsw") is var f && (f.Count > 1 || f.Any(Glob))),   // 第二个文件是输出
        Reads("xxd", Files, a => Plain(a, "cglos") is var f && (f.Count > 1 || f.Any(Glob))),
        Reads("sed", Files, a => a.Any(x => Flag(x, 'i', "efl") || Flag(x, 'f', "el") || Is(x, "^--[if]")) || SedScripts(a).Any(SedWrites)),
        Reads("awk", Files, AwkWrites),
        Reads("dd", null, a => a.Any(x => x.StartsWith("of=") && !ShellCommands.Harmless(x[3..]))),

        // 看系统
        Reads("ps pidof pgrep top lsof netstat", Processes),
        Reads("ss", Processes, a => a.Any(x => Flag(x, 'K', "fAF") || Flag(x, 'D', "fAF") || Is(x, "^--(k|di)"))),
        Reads("id whoami uname uptime free getenforce getprop", Info),
        Reads("date", Info, a => a.Any(x => Flag(x, 's', "dDrI") || Is(x, "^--s")) || Plain(a, "dDrI").Any(x => !x.StartsWith('+')), "改系统时间"),
        Reads("dmesg", Info, a => a.Any(x => Is(x, "^-[^-]*[cCDEn]") || Is(x, "^--(c|rea)"))),
        Reads("logcat", "读日志", a => a.Any(x => "cGPf".Any(f => Flag(x, f, "bemnrtTv")) || Is(x, "^--(c|fi|pru|buffer-)")), "清理/设置日志"),
        Reads("dumpsys", Info, a => a.Any(DumpsysVerb) || a.SkipWhile(x => !x.EndsWith("whitelist")).Skip(1).Any()),   // 白名单后面带包名是增删

        // 看画面
        Reads("screencap", "截图"),
        Writes("uiautomator", null, a => First(a, "dump"), ReadScreen),
        // 读界面的通行写法会顺手删掉自己那份 dump（开头删旧的，或读完再删）
        new("rm", Verdict.Write, Label: Edit, ExceptLabel: ReadScreen, Scratch: a => a is ["-f", var file] ? file : null),

        // 看子命令才知道
        Writes("pm", null, a => First(a, "list", "path", "dump"), "查询应用"),
        Writes("cmd", null, a => a is ["clipboard", "get"] or ["package", "list" or "path" or "dump" or "resolve-activity", ..], "查询信息"),
        Writes("settings", Edit, a => First(a, "get"), Info),
        Writes("wm", "改屏幕分辨率", a => a is ["size" or "density"], Info),

        // 明确是改东西的
        Writes("input", "操作屏幕"),
        Writes("am monkey svc kill killall pkill reboot start stop setenforce sendevent screenrecord"),
        Writes("rmdir mv cp ln mkdir touch chmod chown chcon tee truncate mount umount setprop", Edit),

        // 外壳：真正的命令在参数里
        Wraps("su", Su),
        Wraps("sh bash mksh ash", Shell),
        Wraps("run-as", RunAs),
        Wraps("exec nohup setsid time builtin toybox busybox", a => Rest(a, 0)),
        Wraps("command", a => a.Count > 0 && Is(a[0].Text, "^-[vV]") ? Inner.Nothing : Rest(a, 0)),
        // 外壳自己的参数定不了时，不知道从哪个词开始才是命令
        Wraps("nice", a => Rest(a, AfterOptions(a, "n"))),
        Wraps("timeout", a => Rest(a, AfterOptions(a, "ks") + 1)),
        Wraps("xargs", Xargs),
        Wraps("env", a => { if (a.Any(w => Is(w.Text, "^(-S|--split-string)"))) return default; int i = AfterOptions(a, "u"); while (i < a.Count && Assignment.IsMatch(a[i].Text)) i++; return Rest(a, i); }),
    };

    static readonly Dictionary<string, Rule> Table =
        Rules.SelectMany(r => r.Names.Split(' ').Select(n => (n, r))).ToDictionary(x => x.n, x => x.r);

    // ===== 判定 =====

    public static (AccessClass Access, string Label) Classify(string script)
    {
        var (verdict, label) = Judge(script, 0);
        return (verdict == Verdict.Read ? AccessClass.ReadOnly : AccessClass.ForegroundWrite, label ?? Plainly);
    }

    /// <summary>参数已经分好的命令（abb 通道）。</summary>
    public static AccessClass Classify(params string[] argv) =>
        Judge(argv.Select(a => new ShellWord(a)).ToList(), 0).Verdict == Verdict.Read ? AccessClass.ReadOnly : AccessClass.ForegroundWrite;

    const string Plainly = "执行命令";
    const int MaxDepth = 8;
    static readonly Regex Assignment = new(@"^[A-Za-z_][A-Za-z0-9_]*\+?=");

    static (Verdict Verdict, string Label) Judge(string script, int depth)
    {
        var parts = depth > MaxDepth ? null : ShellSyntax.Split(script);
        if (parts == null) return (Verdict.Unknown, Describe(script));

        var dumps = parts.Select(p => DumpFile(p.Words)).Where(f => f != null).ToHashSet();
        string label = null;
        foreach (var part in parts)
        {
            var one = Judge(part.Words, depth, dumps);
            if (one.Verdict == Verdict.Read && part.Redirects.Any(WritesFile)) one = (Verdict.Write, "写文件");
            if (one.Verdict != Verdict.Read) return one;
            // 几条都是读：读内存最要紧，其余取第一条说得出名堂的
            if (label == null || one.Label == ReadMemory) label = one.Label;
        }
        return (Verdict.Read, label);
    }

    /// <summary>uiautomator dump 写到 /data/local/tmp 下的哪个 .xml；不是这种命令返回 null。名字只认普通字符，通配符和变量不算。</summary>
    static string DumpFile(List<ShellWord> words)
    {
        if (words.Count < 3 || NameOf(words[0].Text) != "uiautomator" || words[1].Text != "dump") return null;
        var files = words.Skip(2).Select(w => w.Text).Where(t => !t.StartsWith('-')).ToList();
        return files.Count == 1 && Is(files[0], @"^/data/local/tmp/[A-Za-z0-9_][A-Za-z0-9_.-]*\.xml\z") ? files[0] : null;
    }

    /// <param name="dumps">同一段脚本里读界面写出的临时文件。</param>
    static (Verdict Verdict, string Label) Judge(List<ShellWord> words, int depth, HashSet<string> dumps = null)
    {
        words = words.SkipWhile(w => Assignment.IsMatch(w.Text)).ToList();
        if (words.Count == 0) return (Verdict.Read, null);
        string text = string.Join(' ', words.Select(w => w.Text));
        if (words[0].Dynamic || !Table.TryGetValue(NameOf(words[0].Text), out var rule)) return (Verdict.Unknown, Describe(text));

        var args = words.Skip(1).ToList();
        if (rule.Unwrap != null)
        {
            var inner = rule.Unwrap(args);
            return inner.Script != null ? Judge(inner.Script, depth + 1)
                : inner.Argv == null ? (Verdict.Unknown, Plainly)
                : depth > MaxDepth ? (Verdict.Unknown, Plainly)
                : Judge(inner.Argv, depth + 1);
        }
        if (rule is { Usual: Verdict.Read, Except: not null } && args.Any(a => a.Open)) return (Verdict.Unknown, Describe(text));
        var texts = args.Select(a => a.Text).ToArray();
        bool flipped = rule.Except?.Invoke(texts) == true || rule.Scratch?.Invoke(texts) is { } file && dumps?.Contains(file) == true;
        var verdict = !flipped ? rule.Usual : rule.Usual == Verdict.Read ? Verdict.Write : Verdict.Read;
        string known = flipped ? rule.ExceptLabel : rule.Label;
        string said = Describe(text);
        return (verdict, said == ReadMemory ? said : known ?? (said == Plainly && verdict == Verdict.Read ? null : said));
    }

    /// <summary>系统目录里的程序按名字查表；别处的同名程序不知道是什么。</summary>
    static string NameOf(string command)
    {
        var m = Regex.Match(command, @"^/(?:system|vendor|apex|system_ext|product|sbin)/(?:.*/)?([^/]+)$");
        return m.Success ? m.Groups[1].Value : command;
    }

    static bool WritesFile(ShellRedirect r) => r.Op switch
    {
        "<" or "<&" or "<<<" => false,
        ">&" when Is(r.Target.Text, @"^(\d+-?|-)$") => false,
        _ => r.Target.Dynamic || !Harmless(r.Target.Text),
    };

    static bool Harmless(string file) => file is "/dev/null" or "/dev/stdout" or "/dev/stderr" or "/dev/tty";

    // ===== 表里用到的条件 =====

    static bool Is(string arg, string pattern) => Regex.IsMatch(arg, pattern);

    /// <summary>短选项里有没有这一个，连写的也认（-uo）；valued 是带值的选项，它后面的字母是值。</summary>
    static bool Flag(string arg, char flag, string valued)
    {
        if (arg.Length < 2 || arg[0] != '-' || arg[1] == '-') return false;
        foreach (char c in arg.AsSpan(1))
        {
            if (c == flag) return true;
            if (valued.Contains(c)) return false;
        }
        return false;
    }

    /// <summary>不是选项、也不是选项的值的那些参数。</summary>
    static List<string> Plain(string[] args, string valued)
    {
        var plain = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Length < 2 || args[i][0] != '-') plain.Add(args[i]);
            else if (args[i].Length == 2 && valued.Contains(args[i][1])) i++;
        }
        return plain;
    }

    /// <summary>第一个子命令是不是这几个之一；前面的 --user N 跳过。子命令之前有定不了的词就不算。</summary>
    static bool First(string[] args, params string[] names)
    {
        int i = 0;
        while (i < args.Length && args[i].StartsWith('-')) i += args[i] == "--user" ? 2 : 1;
        return i < args.Length && names.Contains(args[i]) && !args.Take(i).Any(a => a.Contains(ShellSyntax.Hole) || a.Contains('{'));
    }

    static bool Glob(string arg) => arg.IndexOfAny(['*', '?', '[']) >= 0;

    static readonly HashSet<string> DumpsysVerbs = ("set reset unset plug unplug enable disable write clear clean step poll force unforce start stop commit " +
        "add remove delete kill kick restart trim compact flush put grant revoke simulate inject send trigger run schedule cancel suspend resume toggle " +
        "crash lock unlock wipe update sync apply override tempwhitelist import restore").Split(' ').ToHashSet();

    /// <summary>dumpsys 各服务自己定的动作，按词认：battery reset、--latency-clear、set-debug-app 都算。</summary>
    static bool DumpsysVerb(string arg) => arg.ToLowerInvariant().Split('-', '_').Any(DumpsysVerbs.Contains);

    /// <summary>sed 参数里的脚本：每个 -e 的值；一个 -e 都没有时是第一个普通参数。</summary>
    static List<string> SedScripts(string[] args)
    {
        var scripts = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--expression=")) scripts.Add(a["--expression=".Length..]);
            else if (a == "--expression" || Flag(a, 'e', "l"))
            {
                string rest = a.StartsWith("--") ? "" : a[(a.IndexOf('e') + 1)..];
                if (rest.Length > 0) scripts.Add(rest);
                else if (++i < args.Length) scripts.Add(args[i]);
            }
        }
        return scripts.Count > 0 ? scripts : Plain(args, "l").Take(1).ToList();
    }

    /// <summary>
    /// sed 脚本里有没有写文件（w、W、s///w）或执行命令（e、s///e）。
    /// 逐条走：地址、命令、它的参数；走不明白的按有处理。
    /// </summary>
    static bool SedWrites(string s)
    {
        int i = 0;
        bool Pattern(char end)
        {
            for (; i < s.Length; i++)
            {
                char c = s[i];
                if (c == end) { i++; return true; }
                if (c == '\\') i++;
                else if (c == '[' && !Set()) return false;
            }
            return false;
        }
        // 方括号里的内容，停在右括号上；里面的分隔符只是普通字符。有反斜杠时各家 sed 收尾不一样，不猜
        bool Set()
        {
            i++;
            if (i < s.Length && s[i] == '^') i++;
            for (bool first = true; i < s.Length; i++, first = false)
            {
                char c = s[i];
                if (c == ']' && !first) return true;
                if (c is '\\' or '\n') return false;
                if (c == '[' && i + 1 < s.Length && s[i + 1] is ':' or '.' or '=')
                {
                    int close = s.IndexOf(s[i + 1] + "]", i + 2, StringComparison.Ordinal);
                    if (close < 0) return false;
                    i = close + 1;
                }
            }
            return false;
        }
        // 到行尾；行尾的反斜杠把下一行也接上（a\ 后面的正文）
        void Line() { while (i < s.Length && s[i] != '\n') i += s[i] == '\\' ? 2 : 1; }

        while (true)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] is ';' or '{' or '}')) i++;
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || char.IsAsciiDigit(s[i]) || s[i] is '$' or ',' or '!' or '+' or '~' or '/' or '\\'))
            {
                char c = s[i++];
                if (c == '/' ? !Pattern('/') : c == '\\' && (i >= s.Length || !Pattern(s[i++]))) return true;
                if (c == '/' && i < s.Length && s[i] == 'I') i++;
            }
            if (i >= s.Length) return false;
            char command = s[i++];
            switch (command)
            {
                case '{' or '}' or ';' or '=' or 'd' or 'D' or 'g' or 'G' or 'h' or 'H' or 'n' or 'N' or 'p' or 'P' or 'x' or 'z' or 'F' or 'l' or 'q' or 'Q':
                    break;
                case '#' or 'a' or 'i' or 'c' or 'r' or 'R':
                    Line();
                    break;
                case ':' or 'b' or 't' or 'T':
                    while (i < s.Length && s[i] is not (';' or '\n' or '}')) i++;
                    break;
                case 's' or 'y':
                    if (i >= s.Length || s[i++] is var end && (!Pattern(end) || !Pattern(end))) return true;
                    for (; i < s.Length && s[i] is not (';' or '\n' or '}'); i++)
                        if (s[i] is 'w' or 'e') return true;
                    break;
                default:
                    return true;   // w、W、e，和不认识的
            }
        }
    }

    /// <summary>
    /// awk 程序里执行命令（system、管道、getline）或把输出写进文件。
    /// 字符串和正则的引号互相混着，不去分辨：程序里出现就算。print 之前的 &gt; 和 | 只能是比较和「或」。
    /// </summary>
    static bool AwkWrites(string[] args)
    {
        int i = 0;
        for (; i < args.Length && args[i].StartsWith('-') && args[i] != "--"; i++)
        {
            if (args[i] is "-F" or "-v") i++;
            else if (!args[i].StartsWith("-F") && !args[i].StartsWith("-v")) return true;   // -f 读文件里的程序，其余的不认识
        }
        if (i < args.Length && args[i] == "--") i++;
        if (i >= args.Length) return true;

        string code = args[i];
        if (code.Contains("system") || code.Contains("getline") || code.Contains('@')) return true;   // @ 是间接调用和载入
        int print = code.IndexOf("print", StringComparison.Ordinal);
        if (print < 0) return false;
        // 只放过写到标准输出、标准错误、/dev/null 的：后面必须就是语句结尾
        string after = Regex.Replace(code[print..], @">>?[ \t]*""/dev/(?:null|stdout|stderr)""[ \t]*(?=[;}\n]|$)", "").Replace("||", "");
        return after.IndexOfAny(['>', '|']) >= 0;
    }

    // ===== 外壳 =====

    /// <summary>外壳里真正要执行的：一段脚本，或一条分好的命令。两个都空 = 交互式或看不出，按认不出处理。</summary>
    readonly record struct Inner(string Script, List<ShellWord> Argv)
    {
        public static Inner Nothing => new("", null);
    }

    /// <summary>从第几个词开始是真正的命令；前面跳过的词里有定不了的就认不出。</summary>
    static Inner Rest(List<ShellWord> args, int from) =>
        args.Take(from).Any(a => a.Open) ? default
        : from >= args.Count ? Inner.Nothing
        : new(null, args.Skip(from).ToList());

    /// <summary>xargs 把管道里的内容当参数接在后面，或填到 -I 指定的记号上：这些词现在都定不了。</summary>
    static Inner Xargs(List<ShellWord> args)
    {
        int from = AfterOptions(args, "aEILnPsd");
        var inner = Rest(args, from);
        if (inner.Argv == null) return inner;
        string mark = null;
        for (int i = 0; i < from; i++)
        {
            string a = args[i].Text;
            if (a == "-I" && i + 1 < from) mark = args[i + 1].Text;
            else if (a.StartsWith("-I") || a.StartsWith("-i")) mark = a.Length > 2 ? a[2..] : "{}";
            else if (a.StartsWith("--replace")) mark = a.Contains('=') ? a[(a.IndexOf('=') + 1)..] : "{}";
        }
        var words = inner.Argv.Select(w => string.IsNullOrEmpty(mark) || !w.Text.Contains(mark) ? w
            : new ShellWord(w.Text.Replace(mark, ShellSyntax.Hole.ToString()), Doubt.Open)).ToList();
        words.Add(new(ShellSyntax.Hole.ToString(), Doubt.Open));
        return new(null, words);
    }

    static int AfterOptions(List<ShellWord> args, string valued)
    {
        int i = 0;
        while (i < args.Count && args[i].Text is ['-', _, ..] option)
            i += option.Length == 2 && valued.Contains(option[1]) ? 2 : 1;
        return i;
    }

    /// <summary>su -c '…'、su 0 命令…、su 0 sh -c '…'、su root -c '…'；光一个 su 是交互式。</summary>
    static Inner Su(List<ShellWord> args)
    {
        bool user = false;
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i].Text;
            if (i > 0 && args[i - 1].Open) return default;
            if (a is "-c" or "--command")
                // Magisk 把 -c 后面的词全部拼成一条命令
                return i + 1 < args.Count ? new(string.Join(' ', args.Skip(i + 1).Select(w => w.Text)), null) : default;
            if (a is "-s" or "--shell" or "-z" or "--context" or "-t" or "--target" or "-g" or "--group" or "-G") i++;
            else if (a.StartsWith('-')) continue;
            else if (!user && Is(a, @"^(root|shell|system|\d+([,:]\d+)*|u\d+_\w+)$")) user = true;
            else return Rest(args, i);
        }
        return default;
    }

    static Inner Shell(List<ShellWord> args)
    {
        for (int i = 0; i < args.Count && args[i].Text is ['-', _, ..] option; i++)
            if (Flag(option, 'c', "o"))
                return i + 1 < args.Count ? new(args[i + 1].Text, null) : default;
        return default;   // 执行脚本文件或标准输入，看不到内容
    }

    static Inner RunAs(List<ShellWord> args)
    {
        int i = 1;
        if (args.Count > 2 && args[1].Text == "--user") i = 3;
        return i < args.Count ? new(null, args.Skip(i).ToList()) : default;   // 包名是变量不影响后面是什么命令
    }

    // ===== 给气泡和记录用的说法 =====

    const string ReadMemory = "读内存中";

    static readonly (Regex When, string Label)[] Labels = new[]
    {
        (@"\bdd\b.*\bif=/proc/[^/\s]+/mem\b|\bcat\s+/proc/[^/\s]+/maps\b", ReadMemory),
        (@"^input\b|\binput\s+(?:\w+\s+)?(?:tap|swipe|draganddrop|text|keyevent|motionevent)\b", "操作屏幕"),
        (@"\bscreencap\b", "截图"),
        (@"\blogcat\b", "读日志"),
        (@"\b(?:pm|package)\s+install", "安装应用"),
        (@"\b(?:pm|package)\s+(?:uninstall|clear)\b", "卸载/清数据"),
        (@"\bam\s+force-stop\b|^(?:p|)kill(?:all)?\b", "强停应用"),
        (@"\bam\s+start\b|\bmonkey\b", "启动应用"),
        (@"^dd\b", Files),
    }.Select(x => (new Regex(x.Item1), x.Item2)).ToArray();

    /// <summary>只看开头一段：说法用不着更多，命令又可能很长。</summary>
    static string Describe(string text) => text.Length > 1000 ? Describe(text[..1000]) : Labels.FirstOrDefault(l => l.When.IsMatch(text)).Label ?? Plainly;
}
