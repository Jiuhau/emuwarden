// 冒烟测试用的假程序，按自己的文件名扮演不同角色。不碰任何真模拟器。
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

string self = Environment.ProcessPath!;
string dir = Path.GetDirectoryName(self)!;
string role = Path.GetFileNameWithoutExtension(self).ToLowerInvariant();
const int Index = 37;                       // 故意用靠后的序号，端口和常见实例不撞
const int Lifetime = 600_000;               // 测试出意外时自己退出，不留孤儿

switch (role)
{
    case "emutest-player":                  // 扮演雷电实例进程
        Thread.Sleep(Lifetime);
        return 0;

    case "ldconsole":
    {
        string player = Path.Combine(dir, "emutest-player.exe");
        Process[] Running() => Process.GetProcessesByName("emutest-player")
            .Where(p => { try { return string.Equals(p.MainModule?.FileName, player, StringComparison.OrdinalIgnoreCase); } catch { return false; } })
            .ToArray();
        if (args is ["list2"])
        {
            var p = Running().FirstOrDefault();
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.WriteLine($"{Index},假模拟器,0,0,{(p == null ? 0 : 1)},{p?.Id ?? -1},{p?.Id ?? -1},1280,720,240");
        }
        else if (args.FirstOrDefault() == "launch" && Running().Length == 0)
            // 经 shell 启动：不继承调用方的输出管道，调用方不用等它退出
            Process.Start(new ProcessStartInfo(player, $"index={Index}") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        else if (args.FirstOrDefault() == "quit")
            foreach (var p in Running()) p.Kill();
        return 0;
    }

    case "mumu-cli":
        if (args.FirstOrDefault() == "info") Console.WriteLine("{}");
        return 0;

    case "emutest-a":                       // 扮演两个不同的 AI 客户端：run <程序> <参数...>
    case "emutest-b":
    {
        var child = new ProcessStartInfo(args[1]) { UseShellExecute = false };
        foreach (var a in args.Skip(2)) child.ArgumentList.Add(a);
        using var proc = Process.Start(child)!;
        proc.WaitForExit();
        return proc.ExitCode;
    }

    case "adb":
    case "emutest-server":
        return Adb();

    default:
        return 2;
}

int Adb()
{
    var rest = args.ToList();
    int port = 0;
    if (rest.Count > 1 && rest[0] == "-P") { port = int.Parse(rest[1]); rest.RemoveRange(0, 2); }
    if (rest.Count > 1 && rest[0] == "-s") rest.RemoveRange(0, 2);
    if (rest is ["start-server"])
    {
        // 听端口的换个名字：正在用的管家每 30 秒找一遍名字带 adb 的服务，旧版认不出这是测试的，会记成绕过
        string server = Path.Combine(dir, "emutest-server.exe");
        Process.Start(new ProcessStartInfo(server, $"-P {port} fork-server") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        return 0;
    }
    if (rest is ["fork-server"]) { Serve(port); return 0; }
    if (rest.FirstOrDefault() == "connect") Console.WriteLine("connected");
    else if (rest.Contains("sys.boot_completed")) Console.WriteLine("1");
    return 0;
}

// 够用就好的 adb 服务：版本、设备清单、切换设备、shell。
static void Serve(int port)
{
    var listener = new TcpListener(IPAddress.Loopback, port);
    listener.Start();
    _ = Task.Delay(Lifetime).ContinueWith(_ => Environment.Exit(0));
    while (true)
    {
        var client = listener.AcceptTcpClient();
        _ = Task.Run(() =>
        {
            using (client)
            {
                try
                {
                    var s = client.GetStream();
                    void Send(string text) => s.Write(Encoding.UTF8.GetBytes(text));
                    string Read()
                    {
                        var head = new byte[4];
                        s.ReadExactly(head);
                        var body = new byte[Convert.ToInt32(Encoding.ASCII.GetString(head), 16)];
                        s.ReadExactly(body);
                        return Encoding.UTF8.GetString(body);
                    }
                    void Packet(string body) => Send("OKAY" + Encoding.UTF8.GetByteCount(body).ToString("x4") + body);

                    string service = Read();
                    if (service == "host:version") Packet("0029");
                    else if (service == "host:kill") { Send("OKAY"); Environment.Exit(0); }
                    else if (service.StartsWith("host:devices")) Packet("127.0.0.2:5629\tdevice\n");
                    else if (service.StartsWith("host:transport"))
                    {
                        Send("OKAY");
                        string command = Read();
                        Send("OKAY");
                        Send("fake: " + command + "\n");
                    }
                    else Send("FAIL0007unknown");
                }
                catch (Exception) { }
            }
        });
    }
}
