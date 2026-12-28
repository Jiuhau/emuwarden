using System.Diagnostics;
using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// 认出冒烟测试起的 adb 服务，免得正式的管家把它记成绕过。三样都对上才算：
/// 有一个别的 EmuWarden.exe 正在跑、它的 paths.json 写明是测试实例（Instance 加 TestEmulatorProcess）；
/// 这个 adb 就在它配的假模拟器目录里；听的就是它配的内部端口。测试实例一退，同一个 adb 照样记。
/// </summary>
static class TestInstances
{
    public static bool OwnsAdb(int port, int pid)
    {
        if (ProcInfo.Read(pid, deep: false)?.Path is not { } adb) return false;
        return OwnsAdb(port, adb, Running());
    }

    internal static bool OwnsAdb(int port, string adb, IEnumerable<string> installRoots) => installRoots.Any(root =>
    {
        try
        {
            // 对方的环境变量看不到，只认它自己文件里写的；没写模拟器目录的不算，不去自动找
            var paths = new AppPaths(root, _ => null, () => [], () => []);
            if (paths.TestEmulatorProcess == null) return false;
            bool inside = new[] { paths.LdPlayerDir, paths.MuMuDir }.Any(dir => dir != null &&
                Path.GetFullPath(adb).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + "\\", StringComparison.OrdinalIgnoreCase));
            if (!inside) return false;
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(paths.DataDir, "config.json")));
            return config.RootElement.TryGetProperty("UpstreamPort", out var upstream) && upstream.GetInt32() == port;
        }
        catch (Exception) { return false; }   // 读不懂就当不是，照常记
    });

    static IEnumerable<string> Running()
    {
        var roots = new List<string>();
        foreach (var process in Process.GetProcessesByName("EmuWarden"))
            using (process)
                if (process.Id != Environment.ProcessId && ProcInfo.Read(process.Id, deep: false)?.Path is { } exe)
                    roots.Add(Path.GetDirectoryName(exe));
        return roots;
    }
}
