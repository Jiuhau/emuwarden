using System.Text;

namespace EmuWarden;

/// <summary>操作记录：每天一个文件，留 14 天。</summary>
static class Log
{
    public static readonly string DataDir = PickDataDir();
    public static readonly string Dir = Path.Combine(DataDir, "logs");
    static readonly object Lock = new();

    static string PickDataDir()
    {
        // 测试设 EMUWARDEN_DATA_DIR 指到临时目录，免得往正式日志、claims.json 里写假操作
        string d = AppPaths.Current.DataDir;
        Directory.CreateDirectory(d);
        return d;
    }

    public static void Error(string what, Exception ex) => Line("[出错] " + what + ": " + ex.GetType().Name + " " + ex.Message);

    public static void Line(string text, DateTime? at = null)
    {
        var t = at ?? DateTime.Now;
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, $"{t:yyyy-MM-dd}.log"), $"{t:HH:mm:ss.fff}  {text}\n", Encoding.UTF8);
            }
        }
        catch { }
    }

    public static void Cleanup(int keepDays = 14)
    {
        try
        {
            foreach (var f in Directory.GetFiles(Dir, "*.log"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-keepDays)) File.Delete(f);
        }
        catch { }
    }
}
