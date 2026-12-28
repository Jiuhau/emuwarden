using Microsoft.Win32;

namespace EmuWarden;

/// <summary>
/// 测试的总闸：测试程序和隔离实例（paths.json 写了 Instance）要写的地方落在这台机器真在用的位置，就直接报错不写。
/// 正式的管家不受影响。MCP 和安装那边是同一个意思，见 emuwarden_paths.py 的 may_write。
/// </summary>
static class WriteGuard
{
    static readonly Lazy<string[]> Real = new(() => RealPlaces().ToArray());

    internal static IEnumerable<string> Places => Real.Value;

    /// <returns>原样返回，方便直接包在要写的路径外面</returns>
    public static string Check(string path, AppPaths paths = null)
    {
        paths ??= AppPaths.Current;
        if (!Isolation.TestHost && !paths.Isolated) return path;
        if (Real.Value.FirstOrDefault(place => Isolation.Inside(path, place)) is { } hit)
            throw new IsolationException($"测试要写 {path}，这是真实位置（{hit}），没有写");
        if (paths.Sandbox is { } box && !Isolation.Inside(path, box))
            throw new IsolationException($"测试要写 {path}，不在沙盒 {box} 里，没有写");
        return path;
    }

    /// <summary>固定位置，加上本机正式那份实际装在哪、数据放哪、页面拷在哪。只读。</summary>
    static IEnumerable<string> RealPlaces()
    {
        // 系统接口给的目录会跟着 USERPROFILE 变；这个键里存的是展开过的原文，改环境变量影响不到
        string local;
        using (var folders = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders"))
            local = folders?.GetValue("Local AppData") as string ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var name in new[] { "EmuWarden", @"Programs\EmuWarden", "AgentConsole", "emu-update.lock" }) yield return Path.Combine(local, name);
        string exe;
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            exe = (key?.GetValue("EmuWarden") as string)?.Trim().Trim('"');
        if (exe == null || Path.GetDirectoryName(exe) is not { } root) yield break;
        yield return root;
        AppPaths installed;
        try { installed = new AppPaths(root, _ => null, () => [], () => []); }
        catch (Exception) { yield break; }
        yield return Path.GetFullPath(installed.DataDir);
        yield return Path.GetFullPath(installed.LockFile);
        foreach (var page in ConsolePlugin.Folders(installed.DataDir))
            if (Path.GetDirectoryName(page) is { } plugins) yield return plugins;
    }
}
