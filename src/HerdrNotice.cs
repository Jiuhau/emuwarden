using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>一条通知的下场。</summary>
enum NoticeResult
{
    /// <summary>确实送到了。</summary>
    Sent,
    /// <summary>压根没发出去（等不到空输入框、认不出窗口），可以过一会儿再试。</summary>
    NotSent,
    /// <summary>发了，但命令报错，不知道对方收没收到：不能再发，会重复。</summary>
    Unknown,
}

/// <summary>
/// 往 Herdr 里的 AI 窗口发一句话（herdr agent prompt，等于替它按了回车）。
/// 输入框里有没发出去的字就不发，免得和用户的草稿混在一起提交；认不出输入框也不发。
/// </summary>
static class HerdrNotice
{
    /// <summary>测试替换：跑一条 herdr 命令，返回退出码和输出。</summary>
    internal static Func<string[], (int Code, string Output)> Run = RunHerdr;
    internal static int RetryMs = 1000;

    /// <summary>送到返回 true。没发出去和发了没结果都返回 false，分得清的用 <see cref="SendResult"/>。</summary>
    public static bool Send(string pane, string message, Func<bool> needed) =>
        SendResult(pane, message, needed) == NoticeResult.Sent;

    /// <summary>发一条，说清是送到了、没发出去，还是发了不知道结果。输入框不空就隔一会儿再看，直到 needed 变成 false。</summary>
    public static NoticeResult SendResult(string pane, string message, Func<bool> needed)
    {
        if (string.IsNullOrEmpty(pane) || string.IsNullOrEmpty(message)) return NoticeResult.NotSent;
        string why = "认不出是哪个窗口";
        while (needed())
        {
            if (HerdrNames.RealPane(pane) is { } id)
            {
                var (code, screen) = Run(["pane", "read", id, "--source", "visible", "--format", "ansi"]);
                if (code != 0) why = "读不到窗口内容";
                else if (!InputIsEmpty(screen)) why = "输入框里有没发出去的字，或认不出输入框";
                else
                {
                    var (sent, output) = Run(["agent", "prompt", id, message]);
                    // 出错时不知道对方收没收到，不重发
                    Log.Line(sent == 0 ? $"通知 {id}：已送到" : $"[出错] 通知 {id} 没送成：{output?.Trim()}");
                    return sent == 0 ? NoticeResult.Sent : NoticeResult.Unknown;
                }
            }
            Thread.Sleep(RetryMs);
        }
        Log.Line($"通知 {pane}：没送，{why}");
        return NoticeResult.NotSent;
    }

    static readonly Regex Dim = new(@"\x1b\[(?:[01];)?2m.*?(?=\x1b\[0?m|$)");      // 灰色的是输入框自带的示例，不是用户打的字
    static readonly Regex Ansi = new(@"\x1b\[[0-9;?]*[A-Za-z]");
    static readonly Regex InputLine = new(@"^(?:│\s*)?[❯›>](?=\s|$)(.*?)│?$");

    /// <summary>屏幕最下面那个输入框是不是空的：提示符后面没有字，下一行是空行或边框。</summary>
    internal static bool InputIsEmpty(string screen)
    {
        if (string.IsNullOrWhiteSpace(screen)) return false;
        var raw = screen.TrimEnd().Split('\n').TakeLast(12).ToArray();
        var lines = raw.Select(l => Ansi.Replace(l, "").Trim()).ToArray();
        int i = Array.FindLastIndex(lines, l => InputLine.IsMatch(l));
        if (i < 0) return false;
        var typed = InputLine.Match(Ansi.Replace(Dim.Replace(raw[i].TrimEnd('\r'), ""), "").Trim());
        return typed.Success && string.IsNullOrWhiteSpace(typed.Groups[1].Value) &&
               (i + 1 >= lines.Length || lines[i + 1].Trim('│', ' ') is "" or ['─' or '╰', ..]);
    }

    static (int, string) RunHerdr(string[] args)
    {
        if (HerdrNames.Exe() is not { } exe) return (-1, "没装 Herdr");
        try
        {
            Isolation.CheckProgram(exe);
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return (-1, "超时"); }
            return (p.ExitCode, output.Result + error.Result);
        }
        catch (Exception e) { return (-1, e.Message); }
    }
}
