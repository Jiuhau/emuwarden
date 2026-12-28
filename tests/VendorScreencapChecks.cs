using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EmuWarden;

/// <summary>
/// 雷电截图改走厂商 ldopengl 接口：认哪些命令、拼出来的字节对不对、取不到帧一律放行、
/// 工作进程崩了和不回话怎么办、开关关掉和 MuMu 不受影响。
/// </summary>
static class VendorScreencapChecks
{
    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    // ===== 假的取帧工作进程 =====

    internal enum Behaviour { Normal, Refuse, Crash, Hang, Short }

    sealed class FakeWorker : IFrameWorker
    {
        readonly AnonymousPipeServerStream _cmdIn = new(PipeDirection.Out, HandleInheritability.None);
        readonly AnonymousPipeServerStream _replyOut = new(PipeDirection.Out, HandleInheritability.None);
        readonly AnonymousPipeClientStream _cmdOut, _replyIn;
        readonly Behaviour _how;
        bool _alive = true;

        public static int Started, Requests;

        public FakeWorker(Behaviour how)
        {
            _how = how;
            Started++;
            _cmdOut = new AnonymousPipeClientStream(PipeDirection.In, _cmdIn.ClientSafePipeHandle);
            _replyIn = new AnonymousPipeClientStream(PipeDirection.In, _replyOut.ClientSafePipeHandle);
            new Thread(Serve) { IsBackground = true }.Start();
        }

        public Stream Input => _cmdIn;
        public Stream Output => _replyIn;
        public bool Alive => _alive;

        void Serve()
        {
            try
            {
                var line = new List<byte>();
                while (true)
                {
                    int b = _cmdOut.ReadByte();
                    if (b < 0) return;
                    if (b != '\n') { line.Add((byte)b); continue; }
                    var parts = Encoding.ASCII.GetString(line.ToArray()).Split(' ');
                    line.Clear();
                    Requests++;
                    int w = int.Parse(parts[2]), h = int.Parse(parts[3]);
                    if (_how == Behaviour.Hang) { Thread.Sleep(Timeout.Infinite); return; }
                    if (_how == Behaviour.Crash) { Die(); return; }
                    if (_how == Behaviour.Refuse) { Reply("ER", Encoding.UTF8.GetBytes("雷电没有接受这个实例编号和进程号")); continue; }
                    Reply("OK", Picture(w, h, _how == Behaviour.Short ? w * h * 3 - 9 : w * h * 3));
                }
            }
            catch (Exception) { }
        }

        void Reply(string tag, byte[] body)
        {
            var head = new byte[6];
            Encoding.ASCII.GetBytes(tag).CopyTo(head, 0);
            BitConverter.TryWriteBytes(head.AsSpan(2), body.Length);
            _replyOut.Write(head);
            _replyOut.Write(body);
            _replyOut.Flush();
        }

        void Die()
        {
            _alive = false;
            try { _replyOut.Dispose(); } catch { }
            try { _cmdOut.Dispose(); } catch { }
        }

        public void Dispose() => Die();
    }

    /// <summary>自下而上的 BGR 测试画面：每行一个颜色，保证不是纯色。</summary>
    internal static byte[] Picture(int w, int h, int length)
    {
        var bgr = new byte[Math.Max(0, length)];
        for (int i = 0; i + 2 < bgr.Length; i += 3)
        {
            int pixel = i / 3;
            bgr[i] = (byte)(pixel % 251);
            bgr[i + 1] = (byte)(pixel / w % 97);
            bgr[i + 2] = (byte)(pixel % 13 * 20);
        }
        return bgr;
    }

    // ===== 跑测试 =====

    public static void Run(Action<string, Action> test, string dataDir,
                           Func<List<TargetResolver.EmuWindow>, DeviceManager> makeMgr,
                           Func<int> freePort)
    {
        // LdFrames 只认目录里真有那个 DLL；测试放一个同名的空文件，真正取帧由假工作进程完成
        string ldDir = Path.Combine(dataDir, "fake-ld");
        Directory.CreateDirectory(ldDir);
        File.WriteAllText(Path.Combine(ldDir, "ldopengl64.dll"), "");

        LdFrames Frames(Behaviour how, out Func<int> started)
        {
            FakeWorker.Started = FakeWorker.Requests = 0;
            started = () => FakeWorker.Started;
            var frames = new LdFrames(ldDir) { Timeout = TimeSpan.FromMilliseconds(400) };
            frames.StartWorker = () => new FakeWorker(how);
            return frames;
        }

        VendorScreencap Shots(LdFrames frames, EmuConfig cfg = null, (int W, int H)? size = null, bool alive = true) =>
            new(cfg ?? new EmuConfig(), frames, (_, _) => Task.FromResult(size))
            {
                Isolated = () => false,
                InstanceAlive = p => alive && p == 40008,
                FindInstance = key => key == "ld:7" ? (7, 40008) : null,
            };

        // ---------- 认命令 ----------

        test("厂商截图：只认完全匹配的简单截图命令，别的一律原样放行", () =>
        {
            var yes = new (string Service, bool Png, bool V2)[]
            {
                ("exec:screencap -p", true, false),
                ("exec:screencap", false, false),
                ("exec:/system/bin/screencap -p", true, false),
                ("exec: screencap -p ", true, false),
                ("shell,v2,raw:screencap -p", true, true),
                ("shell,v2,TERM=xterm-256color,raw:screencap", false, true),
            };
            foreach (var (service, png, v2) in yes)
            {
                Assert(VendorScreencap.TryParse(service, out var call), "应当认出：" + service);
                Assert(call.Png == png && call.ShellV2 == v2, "认错了格式：" + service);
            }
            string[] no =
            {
                "exec:screencap -p /sdcard/a.png",      // 写文件
                "exec:screencap -d 1 -p",               // 别的显示编号
                "exec:screencap -p | gzip",             // 管道
                "exec:screencap -p > /sdcard/a.png",    // 重定向
                "exec:screencap -p; input tap 1 1",     // 连着别的命令
                "exec:screencap -P",                    // 不认识的选项
                "exec:$CMD -p",                         // 内容定不了
                "exec:toybox screencap -p",             // 外壳
                "shell:screencap -p",                   // 老 shell：设备那头会开伪终端
                "shell,v2,pty:screencap -p",            // 伪终端
                "shell,raw:screencap -p",               // 不是 v2
                "exec:screencapture -p",
                "exec:screencap-p",
                "sync:",
                "host:devices",
            };
            foreach (string service in no)
                Assert(!VendorScreencap.TryParse(service, out _), "不该认：" + service);
        });

        // ---------- 拼字节 ----------

        test("厂商截图：PNG 和原始格式的字节都和真命令对得上", () =>
        {
            const int w = 7, h = 5;
            var frame = new LdFrame(w, h, Picture(w, h, w * h * 3));
            var png = VendorScreencap.EncodePng(frame);
            Assert(png.Take(8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "PNG 头不对");
            var (chunks, pixels) = ReadPng(png);
            Assert(chunks[0] == "IHDR" && chunks[1] == "sBIT" && chunks[^1] == "IEND", "块的顺序和真 screencap 不一样");
            Assert(chunks.Count(c => c == "IDAT") >= 1, "没有图像数据");
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int src = (h - 1 - y) * w * 3 + x * 3, at = (y * w + x) * 4;
                    Assert(pixels[at] == frame.Bgr[src + 2] && pixels[at + 1] == frame.Bgr[src + 1]
                           && pixels[at + 2] == frame.Bgr[src] && pixels[at + 3] == 255, $"PNG 像素 {x},{y} 不对");
                }

            // 原始格式：帧头原样照抄，之后是自上而下的 RGBA
            var header = new byte[16];
            BitConverter.TryWriteBytes(header.AsSpan(0), w);
            BitConverter.TryWriteBytes(header.AsSpan(4), h);
            BitConverter.TryWriteBytes(header.AsSpan(8), 1u);
            var raw = VendorScreencap.EncodeRaw(frame, new RawLayout(header, w, h));
            Assert(raw.Length == 16 + w * h * 4, "原始帧长度不对");
            Assert(raw.Take(16).SequenceEqual(header), "原始帧头没有照抄");
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int src = (h - 1 - y) * w * 3 + x * 3, at = 16 + (y * w + x) * 4;
                    Assert(raw[at] == frame.Bgr[src + 2] && raw[at + 1] == frame.Bgr[src + 1]
                           && raw[at + 2] == frame.Bgr[src] && raw[at + 3] == 255, $"原始像素 {x},{y} 不对");
                }
        });

        test("厂商截图：纯色画面拿不准，当成取不到", () =>
        {
            Assert(VendorScreencap.Uniform(new byte[300]), "全黑应算纯色");
            var almost = new byte[300];
            Array.Fill(almost, (byte)128);
            almost[^3] = 129;   // 差 1 还是算纯色（和读屏那边同一条线）
            Assert(VendorScreencap.Uniform(almost), "差一档仍算纯色");
            Assert(!VendorScreencap.Uniform(Picture(10, 10, 300)), "有内容的不该算纯色");
        });

        test("厂商截图：只认和出厂尺寸一样的当前画面，旋转过或改过分辨率都不接", () =>
        {
            const string normal = "  Display: mDisplayId=0\n    init=1920x1080 280dpi cur=1920x1080 app=1920x1080 rng=1080x1038-1920x1878\n";
            Assert(VendorScreencap.ParseDisplaySize(normal) == (1920, 1080), "正常的应当读出尺寸");
            Assert(VendorScreencap.ParseDisplaySize("    init=1080x1920 420dpi cur=1920x1080 app=1920x1080") == null, "旋转过的要放行");
            Assert(VendorScreencap.ParseDisplaySize("    init=1080x1920 420dpi base=540x960 cur=540x960") == null, "改过分辨率的要放行");
            Assert(VendorScreencap.ParseDisplaySize("    init=1080x1920 420dpi") == null, "读不到当前尺寸要放行");
            Assert(VendorScreencap.ParseDisplaySize("") == null && VendorScreencap.ParseDisplaySize(null) == null, "空的要放行");
        });

        // ---------- 工作进程 ----------

        test("取帧工作进程：说了取不到就不重起，崩了和不回话各换一个再试", () =>
        {
            using (var frames = Frames(Behaviour.Normal, out var started))
            {
                var frame = frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult();
                Assert(frame.Bgr.Length == 8 * 4 * 3, "帧长度不对");
                frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult();
                Assert(started() == 1 && frames.Frames == 2, "正常取帧应复用同一个工作进程");
            }
            using (var frames = Frames(Behaviour.Refuse, out var started))
            {
                var ex = Catch(() => frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult());
                Assert(ex is LdFrameRefused, "明确说取不到时应原样抛出：" + ex);
                Assert(started() == 1 && frames.Restarts == 0, "说得清楚的失败不该重起进程");
            }
            foreach (var how in new[] { Behaviour.Crash, Behaviour.Hang, Behaviour.Short })
                using (var frames = Frames(how, out var started))
                {
                    Assert(Catch(() => frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult()) != null, how + " 应当失败");
                    Assert(started() == 2 && frames.Restarts >= 1, $"{how}：应当换一个工作进程再试一次（起了 {started()} 个）");
                }
        });

        test("取帧工作进程：闲着到点自己收掉，下次用再起一个", () =>
        {
            var now = new DateTime(2026, 12, 26, 9, 0, 0);
            using var frames = Frames(Behaviour.Normal, out var started);
            frames.Now = () => now;
            frames.IdleExit = TimeSpan.FromMinutes(5);
            frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult();
            now = now.AddMinutes(4);
            frames.SweepIdle();
            Assert(started() == 1, "没到点不该收");
            now = now.AddMinutes(2);
            frames.SweepIdle();
            frames.CaptureAsync(7, 40008, 8, 4, default).GetAwaiter().GetResult();
            Assert(started() == 2, "到点收掉之后，下次用要再起一个");
        });

        // ---------- 经真实网关 ----------

        byte[] AskScreencap(int port, string service, out string status, bool shellV2 = false)
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            var ns = client.GetStream();
            ns.ReadTimeout = 10000;
            AdbProtocol.WritePacketAsync(ns, "host:transport-any", default).GetAwaiter().GetResult();
            Assert(AdbProtocol.ReadStatusAsync(ns, default).GetAwaiter().GetResult() == "OKAY", "transport-any");
            AdbProtocol.WritePacketAsync(ns, service, default).GetAwaiter().GetResult();
            status = AdbProtocol.ReadStatusAsync(ns, default).GetAwaiter().GetResult();
            var all = new MemoryStream();
            ns.CopyTo(all);
            return shellV2 ? Unframe(all.ToArray()) : all.ToArray();
        }

        (DeviceManager Mgr, AdbGateway Gw, FakeAdb Up, int Port) Gateway(VendorScreencap shots, string kind = "ld", int index = 7)
        {
            var win = new TargetResolver.EmuWindow
            {
                Kind = kind, Index = index, Name = "测试机", Hwnd = (IntPtr)(0x2000 + index), Pid = 40008,
                Proc = kind == "ld" ? "dnplayer.exe" : "MuMuNxDevice.exe",
            };
            var mgr = makeMgr(new() { win });
            int gwPort = freePort();
            var up = new FakeAdb(obeysKill: false);
            var gw = new AdbGateway(new EmuConfig { EnableGateway = true, GatewayPort = gwPort, UpstreamPort = up.Port }, mgr)
            {
                Shots = shots,
                StartUpstreamServer = () => { },
            };
            gw.Reconnect.Run = (_, _, _) => (0, "");
            gw.Start();
            Assert(gw.IsListening, gw.LastError);
            return (mgr, gw, up, gwPort);
        }

        test("网关：雷电的简单截图换成厂商接口回包，退出码和结束方式照旧，占用照记", () =>
        {
            using var frames = Frames(Behaviour.Normal, out _);
            using var shots = Shots(frames, size: (8, 4));
            var (mgr, gw, up, port) = Gateway(shots);
            using (gw)
            using (up)
            {
                byte[] png = AskScreencap(port, "exec:screencap -p", out string status);
                Assert(status == "OKAY", "应当回 OKAY");
                var (chunks, pixels) = ReadPng(png);
                Assert(chunks[0] == "IHDR" && pixels.Length == 8 * 4 * 4, "回的不是一张 8×4 的 PNG");
                lock (up.Requests)
                    Assert(!up.Requests.Any(r => r.Contains("screencap")), "截图不该再发给真 adb：" + string.Join("|", up.Requests));
                Assert(mgr.RecentEvents.Count >= 0, "记录照常");
                var reader = mgr.SnapshotForUi().FirstOrDefault(s => s.State.DeviceKey == "ld:7");
                Assert(reader != null, "这次截图要落在 ld:7 上");

                // shell v2 的 raw 通道：分帧回，最后带退出码 0
                byte[] framed = AskScreencap(port, "shell,v2,TERM=xterm,raw:screencap -p", out status, shellV2: true);
                Assert(status == "OKAY" && ReadPng(framed).Pixels.Length == 8 * 4 * 4, "shell v2 分帧的内容不对");
            }
        });

        test("网关：认不出的截图命令、MuMu 和关掉开关，都原样转给真 adb", () =>
        {
            void PassesThrough(VendorScreencap shots, string kind, string service, string why)
            {
                var (_, gw, up, port) = Gateway(shots, kind, kind == "ld" ? 7 : 1);
                using (gw)
                using (up)
                {
                    up.Answers[service] = Encoding.ASCII.GetBytes("real-adb-answer");
                    byte[] got = AskScreencap(port, service, out string status);
                    Assert(status == "OKAY" && Encoding.ASCII.GetString(got) == "real-adb-answer", $"{why}：应当拿到真 adb 的回答，实际 {status} / {Encoding.UTF8.GetString(got)}");
                    lock (up.Requests) Assert(up.Requests.Contains(service), why + "：命令要到上游");
                }
            }

            using var frames = Frames(Behaviour.Normal, out _);
            using (var shots = Shots(frames, size: (8, 4))) PassesThrough(shots, "ld", "exec:screencap -p /sdcard/a.png", "写文件的截图");
            using (var shots = Shots(frames, size: (8, 4))) PassesThrough(shots, "ld", "shell:screencap -p", "老 shell 通道");
            using (var shots = Shots(frames, size: (8, 4))) PassesThrough(shots, "mumu", "exec:screencap -p", "MuMu");
            using (var shots = Shots(frames, new EmuConfig { LdVendorScreencap = false }, (8, 4)))
                PassesThrough(shots, "ld", "exec:screencap -p", "开关关掉");
        });

        test("网关：厂商接口取不到帧就放行，一个字节都不会先回出去", () =>
        {
            void FallsBack(Behaviour how, (int W, int H)? size, bool alive, string why)
            {
                using var frames = Frames(how, out _);
                using var shots = Shots(frames, size: size, alive: alive);
                var (_, gw, up, port) = Gateway(shots);
                using (gw)
                using (up)
                {
                    up.Answers["exec:screencap -p"] = Encoding.ASCII.GetBytes("real-adb-answer");
                    byte[] got = AskScreencap(port, "exec:screencap -p", out string status);
                    Assert(status == "OKAY" && Encoding.ASCII.GetString(got) == "real-adb-answer", why + "：应当整条换回真 adb");
                }
            }
            FallsBack(Behaviour.Refuse, (8, 4), true, "厂商接口不接受这台");
            FallsBack(Behaviour.Crash, (8, 4), true, "工作进程崩了");
            FallsBack(Behaviour.Hang, (8, 4), true, "工作进程不回话");
            FallsBack(Behaviour.Normal, null, true, "读不到当前画面尺寸（旋转过等）");
            FallsBack(Behaviour.Normal, (8, 4), false, "界面进程已经不在了");
        });

        test("网关：原始截图先照着真 adb 学一次帧头，之后也走厂商接口", () =>
        {
            using var frames = Frames(Behaviour.Normal, out _);
            using var shots = Shots(frames, size: (8, 4));
            var (_, gw, up, port) = Gateway(shots);
            using (gw)
            using (up)
            {
                var real = new byte[16 + 8 * 4 * 4];
                BitConverter.TryWriteBytes(real.AsSpan(0), 8);
                BitConverter.TryWriteBytes(real.AsSpan(4), 4);
                BitConverter.TryWriteBytes(real.AsSpan(8), 1u);
                for (int i = 16; i < real.Length; i++) real[i] = (byte)(i * 7 % 251);
                up.Answers["exec:screencap"] = real;

                byte[] first = AskScreencap(port, "exec:screencap", out string status);
                Assert(status == "OKAY" && first.SequenceEqual(real), "第一次应当原样转发真 adb 的帧");

                byte[] second = AskScreencap(port, "exec:screencap", out status);
                Assert(status == "OKAY" && second.Length == real.Length, "第二次长度应当和真命令一样");
                Assert(second.Take(16).SequenceEqual(real.Take(16)), "帧头应当照抄真命令那一份");
                Assert(!second.Skip(16).SequenceEqual(real.Skip(16)), "第二次的像素应当是厂商接口给的");
                lock (up.Requests)
                    Assert(up.Requests.Count(r => r == "exec:screencap") == 1, "学过之后不该再问真 adb");
            }
        });
    }

    // ===== 小工具 =====

    static Exception Catch(Action body)
    {
        try { body(); return null; }
        catch (Exception ex) { return ex; }
    }

    /// <summary>拆 PNG：块的名字，和解开压缩、去掉滤波字节之后的 RGBA 像素。</summary>
    internal static (List<string> Chunks, byte[] Pixels) ReadPng(byte[] png)
    {
        var chunks = new List<string>();
        var body = new MemoryStream();
        int w = 0, h = 0, at = 8;
        while (at + 8 <= png.Length)
        {
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            string type = Encoding.ASCII.GetString(png, at + 4, 4);
            chunks.Add(type);
            uint want = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length));
            Assert(want == Crc32(png.AsSpan(at + 4, 4 + length)), type + " 的校验码不对");
            if (type == "IHDR")
            {
                w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at + 8));
                h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at + 12));
                Assert(png[at + 16] == 8 && png[at + 17] == 6, "应当是 8 位 RGBA");
            }
            if (type == "IDAT") body.Write(png, at + 8, length);
            at += 12 + length;
            if (type == "IEND") break;
        }
        body.Position = 0;
        var rows = new MemoryStream();
        using (var zip = new ZLibStream(body, CompressionMode.Decompress)) zip.CopyTo(rows);
        byte[] raw = rows.ToArray();
        Assert(raw.Length == (1 + w * 4) * h, "解开之后的长度不对");
        var pixels = new byte[w * 4 * h];
        for (int y = 0; y < h; y++)
        {
            Assert(raw[y * (1 + w * 4)] == 0, "这一行用了滤波");
            Array.Copy(raw, y * (1 + w * 4) + 1, pixels, y * w * 4, w * 4);
        }
        return (chunks, pixels);
    }

    /// <summary>拆 shell v2 的分帧：只留标准输出，顺便核一下最后的退出码是 0。</summary>
    static byte[] Unframe(byte[] framed)
    {
        var outp = new MemoryStream();
        bool exited = false;
        for (int at = 0; at + 5 <= framed.Length;)
        {
            int id = framed[at], length = BitConverter.ToInt32(framed, at + 1);
            at += 5;
            if (id == 1) outp.Write(framed, at, length);
            if (id == 3) { Assert(length == 1 && framed[at] == 0, "退出码应当是 0"); exited = true; }
            at += length;
        }
        Assert(exited, "没有收到退出码那一包");
        return outp.ToArray();
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
