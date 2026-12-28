using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>
/// 和中控台里那一页的联系。页面随安装包由中控台装进去，这里不拷文件，只做三件事：
/// 1. 记下页面装在哪个文件夹（安装程序调 link 告诉我们）；
/// 2. 管家在跑的时候，把接口令牌放进那个文件夹，端口换了就改它说明里的端口；退出时都还原，
///    免得中控台把改过的文件当成用户的东西留下来；
/// 3. 清掉以前（2.0 及更早）自己拷进去的旧页面。
/// 记录在数据目录的 console-plugin.json：folders 是旧页面，packages 是中控台装的。
/// </summary>
static class ConsolePlugin
{
    public const string LegacyFolder = "emuwarden", Id = "emulators";
    const string Record = "console-plugin.json", Manifest = "plugin.json", PackageList = "manifest.json";
    static readonly string[] LegacyFiles = { "plugin.json", "ui/emulators.js", "ui/emulators.css" };   // 说明先删
    static readonly Regex PortInUrl = new(@"(""url""\s*:\s*""http://127\.0\.0\.1:)(\d+)(?="")");

    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>中控台刚把页面装进这个文件夹：记下来，把端口和令牌接好。</summary>
    public static void Link(string folder, string dataDir, int port)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!IsOurs(folder) || !IsPackage(folder)) throw new InvalidOperationException(folder + " 里不是模拟器管家的安装包");
        SetPort(folder, port);
        var record = Read(dataDir);
        record.Packages.RemoveAll(p => Same(p.Folder, folder));
        record.Packages.Add((folder, port));
        Write(dataDir, record);
        WriteToken(folder, dataDir);
    }

    /// <summary>接口起来了：登记过的页面都改成这次的端口和令牌。任何问题只记日志。</summary>
    public static void Attach(string dataDir, int port)
    {
        foreach (var folder in Folders(dataDir))
            Try(folder, () =>
            {
                if (!IsOurs(folder)) return;
                if (SetPort(folder, port)) Log.Line($"插件说明里的接口端口改为 {port}：{folder}");
                if (IsPackage(folder)) WriteToken(folder, dataDir);
            });
    }

    /// <summary>接口关了：令牌收回，端口还原成装的时候那个。</summary>
    public static void Detach(string dataDir)
    {
        foreach (var (folder, port) in Read(dataDir).Packages)
            Try(folder, () =>
            {
                if (!IsOurs(folder) || !IsPackage(folder)) return;
                File.Delete(WriteGuard.Check(Path.Combine(folder, WebApi.TokenFileName)));
                SetPort(folder, port);
            });
    }

    /// <summary>
    /// 清掉旧版本自己拷进去的页面：只删自己写的文件，目录空了才删目录。中控台装的不动。
    /// </summary>
    /// <param name="pluginsDir">中控台的插件目录；不给就按以前的记录找</param>
    /// <returns>清掉了哪几个文件夹</returns>
    public static List<string> RemoveLegacy(string dataDir, string pluginsDir = null)
    {
        var record = Read(dataDir);
        var folders = pluginsDir == null ? record.Legacy.ToList() : new() { Path.Combine(Path.GetFullPath(pluginsDir), LegacyFolder) };
        var removed = new List<string>();
        foreach (var folder in folders)
        {
            if (IsOurs(folder) && !IsPackage(folder))
            {
                WriteGuard.Check(folder);
                foreach (var name in LegacyFiles) File.Delete(Path.Combine(folder, name));
                foreach (var dir in new[] { Path.Combine(folder, "ui"), folder })
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                removed.Add(folder);
            }
            record.Legacy.RemoveAll(f => Same(f, folder));
        }
        if (File.Exists(Path.Combine(dataDir, Record))) Write(dataDir, record);
        return removed;
    }

    /// <summary>登记过的页面都在哪几个文件夹。</summary>
    public static IEnumerable<string> Folders(string dataDir)
    {
        var record = Read(dataDir);
        return record.Legacy.Concat(record.Packages.Select(p => p.Folder));
    }

    static bool IsOurs(string folder)
    {
        try
        {
            var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, Manifest)));
            return manifest?["id"]?.GetValue<string>() == Id &&
                Path.GetFileName(manifest["api"]?["tokenFile"]?.GetValue<string>() ?? "") == WebApi.TokenFileName;
        }
        catch (Exception) { return false; }
    }

    /// <summary>安装包里带文件清单，以前自己拷的只有页面那三个文件。</summary>
    static bool IsPackage(string folder) => File.Exists(Path.Combine(folder, PackageList));

    /// <summary>只换说明里的端口数字，别的字节不动，还原以后和装的时候一模一样。</summary>
    static bool SetPort(string folder, int port)
    {
        string file = Path.Combine(folder, Manifest), text = File.ReadAllText(file);
        string changed = PortInUrl.Replace(text, "${1}" + port, 1);
        if (changed == text) return false;
        Replace(file, new UTF8Encoding(false).GetBytes(changed));
        return true;
    }

    static void WriteToken(string folder, string dataDir)
    {
        if (WebApi.Token(dataDir) is { } token) WebApi.WriteOwnerOnly(Path.Combine(folder, WebApi.TokenFileName), token);
    }

    sealed record Places(List<string> Legacy, List<(string Folder, int Port)> Packages);

    static Places Read(string dataDir)
    {
        var places = new Places(new(), new());
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, Record)));
            foreach (var n in root["folders"] as JsonArray ?? new()) places.Legacy.Add(n.GetValue<string>());
            foreach (var n in root["packages"] as JsonArray ?? new()) places.Packages.Add((n["folder"].GetValue<string>(), n["port"].GetValue<int>()));
        }
        catch (Exception) { }   // 没有或读不懂就当没登记过
        return places;
    }

    static void Write(string dataDir, Places places)
    {
        Directory.CreateDirectory(WriteGuard.Check(dataDir));
        string text = JsonSerializer.Serialize(new
        {
            folders = places.Legacy,
            packages = places.Packages.Select(p => new { folder = p.Folder, port = p.Port }),
        }, Pretty);
        Replace(Path.Combine(dataDir, Record), Encoding.UTF8.GetBytes(text));
    }

    static void Try(string folder, Action work)
    {
        try { work(); }
        catch (Exception ex) { Log.Error("接中控台页面失败 " + folder, ex); }
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static void Replace(string path, byte[] content)
    {
        WriteGuard.Check(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, content);
        WebApi.MoveOver(temp, path);
    }

    /// <summary>EmuWarden.exe console-plugin remove [--dir 中控台插件目录]；link --dir 页面文件夹 由安装程序调用。</summary>
    public static int Cli(string[] args, TextWriter output)
    {
        static string Line(object value) => JsonSerializer.Serialize(value,
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        string action = args.Length > 1 ? args[1] : null, dir = null;
        if (action == "install")
        {
            output.WriteLine("页面改由中控台来装：在中控台的插件页选「从文件安装」，选模拟器管家的安装包。");
            return 2;
        }
        bool bad = action is not ("remove" or "link");
        for (int i = 2; i < args.Length && !bad; i++)
        {
            if (args[i] == "--dir" && i + 1 < args.Length && args[i + 1].Length > 0) dir = args[++i];
            else bad = true;
        }
        if (bad || action == "link" && dir == null)
        {
            output.WriteLine("用法：EmuWarden.exe console-plugin remove [--dir <中控台插件目录>]（清掉旧版本自己拷进去的页面）");
            return 2;
        }
        try
        {
            // 中控台在页面文件夹里运行这条命令：站在里面就删不掉它，先走开
            if (dir != null) dir = Path.GetFullPath(dir);
            Directory.SetCurrentDirectory(Path.GetTempPath());
            string dataDir = AppPaths.Current.DataDir;
            if (action == "link")
            {
                int port = WebApi.LastPort(dataDir) ?? EmuConfig.Load().WebPort;
                Link(dir, dataDir, port);
                output.WriteLine(Line(new { ok = true, port }));
            }
            else
            {
                var folders = RemoveLegacy(dataDir, dir);
                output.WriteLine(Line(new { ok = true, removed = folders.Count > 0, folders }));
            }
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine(Line(new { ok = false, reason = ex.Message }));
            return 1;
        }
    }
}
