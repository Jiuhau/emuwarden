using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace EmuWarden;

/// <summary>
/// 模拟器页的数据：把管家自己的 status 交给自带的 mcp\console_view.py，它加上设备清单和后台任务整理成页面字段。
/// 读取失败时返回同样形状的数据并写明原因，页面照常显示。
/// </summary>
static class ConsoleView
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(13);   // 中控台转发最多等 15 秒

    public static Func<CancellationToken, Task<string>> Installed(string installRoot, Func<object> status)
    {
        string python = Path.Combine(installRoot, "python-env", "Scripts", "python.exe");
        string script = Path.Combine(installRoot, "mcp", "console_view.py");
        return stop => File.Exists(python) && File.Exists(script)
            ? Read(python, new[] { "-B", script }, status, Timeout, stop)
            : Task.FromResult(Failed($"找不到 EmuWarden 的读取程序（预期位置：{installRoot}）"));
    }

    internal static async Task<string> Read(string program, string[] args, Func<object> status, TimeSpan limit,
                                            CancellationToken stop)
    {
        try
        {
            string input = JsonSerializer.Serialize(status());
            var utf8 = new UTF8Encoding(false);
            var info = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = utf8,
                StandardOutputEncoding = utf8,
                StandardErrorEncoding = utf8,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            info.Environment["PYTHONUTF8"] = "1";
            info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

            using var process = Process.Start(info);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(limit);
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var error = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                string line = LastLine(await output.ConfigureAwait(false));
                if (line != null)
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object) return line;
                    }
                    catch (JsonException) { }
                return Failed(Clip(LastLine(await error.ConfigureAwait(false))) ?? "EmuWarden 状态接口没有返回可读结果");
            }
            catch (OperationCanceledException)
            {
                return Failed("读取 EmuWarden 状态超时");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception) { }
            }
        }
        catch (Exception ex)
        {
            return Failed("启动 EmuWarden 读取程序失败：" + Clip(ex.Message));
        }
    }

    static string LastLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);

    static string Clip(string text) => text == null ? null : text.Length <= 200 ? text : text[..200];

    static string Failed(string message) => JsonSerializer.Serialize(new
    {
        ok = false,
        at = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
        error = message,
        serviceOk = false,
        serviceError = message,
        schedulerOk = false,
        schedulerError = "",
        summary = new { total = 0, running = 0, held = 0, busy = 0, paused = 0, draining = 0, queued = 0, unknown = 0 },
        devices = Array.Empty<object>(),
    });
}
