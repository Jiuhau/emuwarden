using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EmuWarden;

/// <summary>占位会自己放手、认不出目标的写入、事件落盘、绕过只记不拦。全用假数据，不碰模拟器。</summary>
static class LockAuditChecks
{
    const AccessClass Write = AccessClass.ForegroundWrite, Read = AccessClass.ReadOnly;

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    sealed class NoLock : IDisposable { public void Dispose() { } }

    static ClientIdentity Id(string name, int pid, ActorKind kind = ActorKind.Codex) => new()
    {
        Kind = kind, ActorKey = "k:" + pid, DisplayName = name,
        OwnerStamp = new(pid, 1000 + pid), AiClientStamp = new(pid, 1000 + pid), ClientStamp = new(pid + 1, 1001 + pid),
    };

    static TargetResolver.EmuWindow Win(string kind, int index, int pid) => new()
        { Kind = kind, Index = index, Name = $"{kind} {index}", Hwnd = 0x3000 + pid, Pid = pid, Proc = kind == "ld" ? "dnplayer.exe" : "MuMuNxDevice.exe" };

    static readonly ClientIdentity A = Id("甲", 61000), B = Id("乙", 62000);

    /// <summary>一台管家：可以拨的时钟、可以杀的进程、关机只记账。</summary>
    sealed class Bench
    {
        public DateTime Now = new(2026, 12, 24, 15, 0, 0);
        public readonly HashSet<int> Dead = new();
        public readonly List<string> Closed = new();
        public readonly DeviceManager Mgr;

        public Bench(EmuConfig cfg = null, params TargetResolver.EmuWindow[] wins)
        {
            var list = (wins.Length == 0 ? new[] { Win("ld", 0, 63000) } : wins).ToList();
            Mgr = new DeviceManager(cfg ?? new EmuConfig { EnableGateway = false }, new TargetResolver())
            {
                Now = () => Now,
                WindowsOverride = () => list,
                ProcessesOverride = () => new(),
                LockDevice = _ => new NoLock(),
                StampOf = pid => Dead.Contains(pid) ? new(pid, 7) : new(pid, 1000 + pid),
                PowerStopHandler = (k, _, _) => { Closed.Add(k); list.RemoveAll(w => TargetResolver.KeyOf(w) == k); return null; },
                PowerStartHandler = (_, _) => null,
            };
        }

        public bool Use(ClientIdentity who, AccessClass access = Write, string device = "ld:0")
        {
            var r = Mgr.AuthorizeAdb(who, device, access, "操作屏幕");
            if (r.Allowed) Mgr.EndAdbCall(device, access, r.LeaseToken, "操作屏幕");
            return r.Allowed;
        }

        /// <summary>巡检一遍占用。不走 TickMaintenance：假时钟一拨就是几分钟，会被它当成系统时间跳变而重新起算。</summary>
        public void Sweep() => Mgr.SnapshotForUi();

        public ForegroundHolder Holder => Mgr.SnapshotForUi().First().State.Foreground;
        public List<AuditRecord> Saved => ReadFile(Mgr.Audit.FilePath).Where(r => r.At.LocalDateTime >= new DateTime(2026, 12, 24)).ToList();
        public JsonElement Status(string device = null) => JsonSerializer.SerializeToElement(Mgr.Status(device));
    }

    static List<AuditRecord> ReadFile(string path)
    {
        var rows = new List<AuditRecord>();
        if (File.Exists(path))
            foreach (string line in File.ReadAllLines(path))
                try { rows.Add(JsonSerializer.Deserialize<AuditRecord>(line)); } catch (JsonException) { }
        return rows;
    }

    static void WaitFor(Func<bool> done, string what) => Assert(SpinWait.SpinUntil(done, 5000), what);

    public static void Run(Action<string, Action> test)
    {
        Holding(test);
        Gateway(test);
        Records(test);
        Bypass(test);
    }

    // ================= 占位 =================

    static void Holding(Action<string, Action> test)
    {
        test("无感占位闲满 10 分钟自动放开：别人能接手，之后倒计时 60 秒再关机", () =>
        {
            var b = new Bench();
            Assert(b.Use(A), "空闲自动占位");
            b.Now = b.Now.AddSeconds(590);
            Assert(!b.Use(B) && b.Holder != null, "没到点别人还得等");
            b.Now = b.Now.AddSeconds(15);
            b.Sweep();
            Assert(b.Holder == null, "到点要放开");

            // 乙那次被拦也算有人在用，先把它耗掉再看倒计时
            b = new Bench();
            b.Use(A);
            b.Now = b.Now.AddSeconds(601);
            b.Sweep();
            b.Mgr.SweepIdle();
            Assert(b.Closed.Count == 0, "刚放开不能马上关，要留倒计时");
            Assert(b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == b.Now.AddSeconds(60), "倒计时 60 秒");
            b.Now = b.Now.AddSeconds(61);
            b.Mgr.SweepIdle();
            WaitFor(() => b.Closed.Count == 1, "倒计时到了照常关机");

            b = new Bench();
            b.Use(A);
            b.Now = b.Now.AddSeconds(601);
            b.Sweep();
            Assert(b.Use(B), "放开后别人直接能用");
        });

        test("不管为什么放开都先走 60 秒倒计时：持有者退出、主动释放、强制释放、心跳超时，倒计时里能取消", () =>
        {
            foreach (string how in new[] { "退出", "释放", "强制", "心跳", "取消" })
            {
                var b = new Bench();
                if (how == "心跳") b.Mgr.Acquire("ld:0", A, "长任务", "req-beat", "normal", false, 0);
                else b.Use(A);
                Assert(b.Holder != null, how + "：先占上");
                b.Mgr.SweepIdle();             // 先让巡检见过这台
                b.Now = b.Now.AddMinutes(8);   // 早过了 5 分钟；占着时不关
                b.Mgr.SweepIdle();
                Assert(b.Closed.Count == 0, how + "：占着不关");
                if (how is "退出" or "取消") b.Dead.Add(A.OwnerStamp.Pid);
                if (how == "释放") b.Mgr.Release("ld:0", null, A, false);
                if (how == "强制") b.Mgr.ForceRelease("ld:0");
                b.Sweep();
                Assert(b.Holder == null, how + "：应已放开");
                b.Mgr.SweepIdle();
                Assert(b.Closed.Count == 0 && b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == b.Now.AddSeconds(60), how + "：先倒计时 60 秒");
                if (how == "取消") b.Mgr.CancelAutoClose("ld:0");
                b.Now = b.Now.AddSeconds(61);
                b.Mgr.SweepIdle();
                if (how == "取消") { Thread.Sleep(50); Assert(b.Closed.Count == 0, "取消了就不关"); }
                else WaitFor(() => b.Closed.Count == 1, how + "：倒计时到了关");
            }
        });

        test("维护任务放开设备锁时早已闲过 5 分钟：同样先走 60 秒倒计时，能取消", () =>
        {
            foreach (bool cancel in new[] { false, true })
            {
                var b = new Bench();
                bool busy = true;
                b.Mgr.LockDevice = _ => busy ? null : new NoLock();
                b.Mgr.SweepIdle();
                b.Now = b.Now.AddMinutes(20);
                b.Mgr.SweepIdle();
                Assert(b.Closed.Count == 0 && b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == null, "维护时不关也不倒计时");
                busy = false;
                b.Now = b.Now.AddSeconds(5);
                b.Mgr.SweepIdle();
                Thread.Sleep(50);
                Assert(b.Closed.Count == 0 && b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == b.Now.AddSeconds(60), "放开后先倒计时 60 秒");
                if (cancel) b.Mgr.CancelAutoClose("ld:0");
                b.Now = b.Now.AddSeconds(59);
                b.Mgr.SweepIdle();
                b.Now = b.Now.AddSeconds(2);
                b.Mgr.SweepIdle();
                if (cancel) { Thread.Sleep(50); Assert(b.Closed.Count == 0, "取消了就不关"); }
                else WaitFor(() => b.Closed.Count == 1, "倒计时到了照常关，不重新起算");
            }
        });

        test("暂停门禁再恢复、关掉自动关机再打开：早已闲过 5 分钟的先走 60 秒倒计时，能取消", () =>
        {
            foreach (string how in new[] { "暂停", "自动关机" })
            foreach (bool cancel in new[] { false, true })
            {
                var cfg = new EmuConfig { EnableGateway = false };
                var b = new Bench(cfg);
                void Suspend(bool on) { if (how == "暂停") b.Mgr.Paused = on; else cfg.AutoClose = !on; }
                b.Mgr.SweepIdle();
                Suspend(true);
                b.Now = b.Now.AddMinutes(20);
                b.Mgr.SweepIdle();
                Assert(b.Closed.Count == 0 && b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == null, how + "：停着时不关也不倒计时");
                Suspend(false);
                b.Now = b.Now.AddSeconds(5);
                b.Mgr.SweepIdle();
                Thread.Sleep(50);
                Assert(b.Closed.Count == 0 && b.Mgr.SnapshotForUi().Single().State.AutoCloseDeadline == b.Now.AddSeconds(60), how + "：恢复后先倒计时 60 秒");
                if (cancel) b.Mgr.CancelAutoClose("ld:0");
                b.Now = b.Now.AddSeconds(59);
                b.Mgr.SweepIdle();
                b.Now = b.Now.AddSeconds(2);
                b.Mgr.SweepIdle();
                if (cancel) { Thread.Sleep(50); Assert(b.Closed.Count == 0, how + "：取消了就不关"); }
                else WaitFor(() => b.Closed.Count == 1, how + "：倒计时到了照常关，不重新起算");
            }
        });

        test("占位不该放的时候不放：有命令在跑、持有者自己在长时间只读、显式领用、配成 0", () =>
        {
            var b = new Bench();
            var running = b.Mgr.AuthorizeAdb(A, "ld:0", Write, "执行命令");
            b.Now = b.Now.AddMinutes(30);
            b.Sweep();
            Assert(b.Holder != null, "命令还在跑");
            b.Mgr.EndAdbCall("ld:0", Write, running.LeaseToken, "执行命令");
            b.Now = b.Now.AddMinutes(9);
            b.Sweep();
            Assert(b.Holder != null, "从命令结束开始算");

            var log = b.Mgr.AuthorizeAdb(A, "ld:0", Read, "读日志");
            b.Now = b.Now.AddMinutes(30);
            b.Sweep();
            Assert(b.Holder != null, "持有者自己的只读命令也是在跑");
            b.Mgr.EndAdbCall("ld:0", Read, log.LeaseToken, "读日志");
            b.Sweep();
            Assert(b.Holder != null, "只读结束后重新起算");
            b.Mgr.AuthorizeAdb(B, "ld:0", Read, "读日志");   // 别人的只读不算持有者在用
            b.Now = b.Now.AddMinutes(11);
            b.Sweep();
            Assert(b.Holder == null, "再闲 10 分钟就放");

            b = new Bench();
            b.Mgr.Acquire("ld:0", A, "长任务", "req-long", "normal", false, 0);
            string token = b.Holder.Token;
            for (int i = 0; i < 40; i++)
            {
                b.Now = b.Now.AddSeconds(30);
                b.Mgr.Heartbeat("ld:0", token, A);
                b.Sweep();
            }
            Assert(b.Holder?.Token == token, "显式领用只看心跳，不看闲了多久");

            b = new Bench(new EmuConfig { EnableGateway = false, ImplicitHoldIdleSeconds = 0 });
            b.Use(A);
            b.Now = b.Now.AddHours(3);
            b.Sweep();
            Assert(b.Holder != null, "配成 0 就不自动放");
        });

        test("读屏途中工具被杀或结束没送到：标记收掉，不再挡关机", () =>
        {
            foreach (bool killed in new[] { true, false })
            {
                var b = new Bench();
                b.Mgr.ReadBegin("ld:0", A);
                b.Now = b.Now.AddSeconds(100);
                b.Sweep();
                Assert(JsonSerializer.Serialize(b.Mgr.Power("ld:0", "stop", B, false)).Contains("busy"), "读屏进行中不能关");
                if (killed) b.Dead.Add(A.ClientStamp.Pid);
                else b.Now = b.Now.AddSeconds(DeviceManager.ReadToolMaxSeconds);
                b.Sweep();
                Assert(b.Mgr.SnapshotForUi().Single().LiveReaders.Count == 0, killed ? "进程没了要收" : "超过读屏最长时间要收");
            }
        });
    }

    // ================= 网关 =================

    /// <summary>真的开一个网关：假上游、临时端口，来连的一律当成 caller。</summary>
    static void WithGateway(Bench b, EmuConfig cfg, FakeAdb upstream, Func<ClientIdentity> caller, Action<Func<string[], string>> body)
    {
        cfg.EnableGateway = true;
        cfg.UpstreamPort = upstream.Port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        cfg.GatewayPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var gateway = new AdbGateway(cfg, b.Mgr) { IdentifyClient = _ => caller(), ClientCheckMs = 50, StartUpstreamServer = () => { } };
        gateway.Start();
        Assert(gateway.IsListening, "网关没起来：" + gateway.LastError);

        // 依次发几条服务，回最后一条的结果；FAIL 带上原因
        body(services =>
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, cfg.GatewayPort);
            var stream = client.GetStream();
            stream.ReadTimeout = 5000;
            string status = null;
            foreach (string service in services)
            {
                AdbProtocol.WritePacketAsync(stream, service, default).GetAwaiter().GetResult();
                status = AdbProtocol.ReadStatusAsync(stream, default).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                if (status == "FAIL") return "FAIL " + AdbProtocol.ReadPacketAsync(stream, default).GetAwaiter().GetResult();
            }
            return status;
        });
    }

    static void Gateway(Action<string, Action> test)
    {
        test("adb -t 编号、不带设备号：和 -s 走同一套判断，认不出目标的写入拒绝", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg, Win("ld", 0, 63000), Win("ld", 1, 63001));
            b.Mgr.Listens = [new(0x0200007f, 5555, 63000), new(0x0200007f, 5557, 63001)];
            using var up = new FakeAdb(obeysKill: false)
            {
                Devices = "127.0.0.2:5555 device product:x transport_id:3\n127.0.0.2:5557 device product:x transport_id:4\nR58M12345 device usb:1-1 transport_id:9\n",
            };
            Assert(b.Use(A, device: "ld:0"), "甲先占住 ld:0");
            WithGateway(b, cfg, up, () => B, send =>
            {
                const string tap = "shell:input tap 1 2";
                string r = send(["host:transport-id:3", tap]);
                Assert(r.StartsWith("FAIL") && r.Contains("甲"), "-t 指到甲占着的那台要拦：" + r);
                Assert(send(["host:transport-id:3", "shell:ls"]) == "OKAY", "-t 只读照放");
                Assert(send(["host:transport-id:4", tap]) == "OKAY", "-t 指到空闲的那台放行");
                WaitFor(() => b.Mgr.SnapshotForUi().Single(s => s.State.DeviceKey == "ld:1").State.Foreground?.InFlight == 0, "要记到乙名下");
                Assert(send(["host:transport-id:9", tap]) == "OKAY", "真机不管");

                foreach (string target in new[] { "host:transport-id:77", "host:transport-any", "host:tport:any" })
                {
                    if (target == "host:tport:any") continue;   // 应答多 8 个字节，走的是同一处判断
                    r = send([target, tap]);
                    Assert(r.StartsWith("FAIL") && r.Contains("-s <设备号>"), $"{target} 认不出是哪台，写入要拒绝：{r}");
                    Assert(send([target, "shell:getprop"]) == "OKAY", target + " 只读照放");
                }
                lock (up.Requests) Assert(up.Requests.Count(x => x == tap) == 2, "拒绝的没有发给上游");

                up.Devices = "127.0.0.2:5555 device transport_id:3\n";
                r = send(["host:transport-any", tap]);
                Assert(r.Contains("甲"), "只连着一台时就是那台：" + r);
            });
            var blocked = b.Saved.Where(x => x.Kind == AuditLog.Block && x.Who == "乙").ToList();
            Assert(blocked.Any(x => x.Device == "ld:0" && x.Text.Contains("甲 占用中")) && blocked.Any(x => x.Device == "?"), "拦截要落盘");
        });

        test("adb disconnect 按写入管：别人占着的断不开并说明是谁，空闲的照断；不写地址等于全断，说不清是哪台就拒绝；重连上游不受影响", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg, Win("ld", 0, 63000), Win("ld", 1, 63001));
            b.Mgr.Listens = [new(0x0200007f, 5555, 63000), new(0x0200007f, 5557, 63001)];
            using var up = new FakeAdb(obeysKill: false) { Devices = "127.0.0.2:5555 device transport_id:3\n127.0.0.2:5557 device transport_id:4\n" };
            Assert(b.Use(A, device: "ld:0"), "甲先占住 ld:0");
            WithGateway(b, cfg, up, () => B, send =>
            {
                foreach (string address in new[] { "127.0.0.2:5555", "127.0.0.2" })
                {
                    string r = send(["host:disconnect:" + address]);
                    Assert(r.StartsWith("FAIL") && r.Contains("由 甲 占用"), address + " 要拦并说明占用方：" + r);
                }
                string all = send(["host:disconnect:"]);
                Assert(all.StartsWith("FAIL") && all.Contains("adb disconnect <设备号>"), "全断会断到甲：" + all);
                up.Devices = "192.0.2.10:5555 device transport_id:8\n";
                Assert(send(["host:disconnect:"]) == "OKAY", "全断只断到局域网真机时不管");
                Assert(send(["host:disconnect:127.0.0.2:5557"]) == "OKAY", "空闲的照断");
                Assert(send(["host:disconnect:192.0.2.10:5555"]) == "OKAY", "局域网真机不管");
                Assert(send(["host:connect:127.0.0.2:5555"]) == "OKAY", "connect 不受影响");
                lock (up.Requests) Assert(up.Requests.Count(x => x.StartsWith("host:disconnect")) == 3, "拦下的没有发给上游");
            });
            Assert(b.Saved.Any(x => x.Kind == AuditLog.Block && x.Device == "ld:0" && x.Text.StartsWith("断开设备")), "拦截要落盘");
            WithGateway(b, cfg, up, () => A, send => Assert(send(["host:disconnect:127.0.0.2:5555"]) == "OKAY", "占着的人自己可以断"));
        });

        test("adb disconnect：维护锁被占着也放行，不占位；用户持续接管时也不拦；别人占着才拦", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg);
            b.Mgr.Listens = [new(0x0200007f, 5555, 63000)];
            b.Mgr.LockDevice = _ => null;   // 调用方自己拿着维护锁，管家这边就拿不到
            using var up = new FakeAdb(obeysKill: false) { Devices = "127.0.0.2:5555 offline transport_id:3\n" };
            WithGateway(b, cfg, up, () => B, send =>
            {
                Assert(send(["host:disconnect:127.0.0.2:5555"]) == "OKAY", "维护锁不拦断开");
                Assert(send(["host:disconnect:"]) == "OKAY", "全断也一样");
                Assert(send(["host:transport:127.0.0.2:5555", "shell:input tap 1 2"]).Contains("维护锁"), "别的写入照旧看维护锁");
                b.Mgr.LockDevice = _ => new NoLock();
                Assert(send(["host:disconnect:127.0.0.2:5555"]) == "OKAY" && b.Holder == null, "空闲时断一下不占位");
                Assert(b.Mgr.ToggleHumanHold("ld:0") && send(["host:disconnect:127.0.0.2:5555"]) == "OKAY", "用户持续接管时断开也放行");
                b.Mgr.ToggleHumanHold("ld:0");
                Assert(b.Use(A), "别人马上能用");
                Assert(send(["host:disconnect:127.0.0.2:5555"]).Contains("由 甲 占用"), "甲占着就拦");
            });
        });

        test("不写地址的 disconnect 只数开着的：关了机还残留 offline 的 MuMu 不算一台", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg, Win("mumu", 0, 63000));
            b.Mgr.MuMuQuery = () => (0, """{"0":{"index":"0","adb_port":16384},"1":{"index":"1","adb_port":16416}}""");
            using var up = new FakeAdb(obeysKill: false) { Devices = "127.0.0.1:16384 device transport_id:3\n127.0.0.1:16416 offline transport_id:4\n" };
            WithGateway(b, cfg, up, () => B, send =>
            {
                Assert(send(["host:disconnect:"]) == "OKAY", "只开着一台，不该说认不出是哪台");
                Assert(b.Use(A, device: "mumu:0"), "甲占上");
                Assert(send(["host:disconnect:"]).Contains("由 甲 占用"), "开着的那台有人占就拦");
            });
        });

        test("没有模拟器在跑时，不带设备号的命令照常直通", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg);
            b.Mgr.WindowsOverride = () => new();
            using var up = new FakeAdb(obeysKill: false);
            WithGateway(b, cfg, up, () => B, send => Assert(send(["host:transport-any", "shell:input tap 1 2"]) == "OKAY", "真机用法不受影响"));
        });

        test("上游卡着不回、发起的进程已经没了：断开并归还在途计数", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg);
            using var up = new FakeAdb(obeysKill: false) { HangOn = "shell:" };
            WithGateway(b, cfg, up, () => A, send =>
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, cfg.GatewayPort);
                var stream = client.GetStream();
                AdbProtocol.WritePacketAsync(stream, "host:transport-any", default).GetAwaiter().GetResult();
                AdbProtocol.ReadStatusAsync(stream, default).GetAwaiter().GetResult();
                AdbProtocol.WritePacketAsync(stream, "shell:input tap 1 2", default).GetAwaiter().GetResult();
                WaitFor(() => b.Holder?.InFlight == 1, "命令在途");
                Thread.Sleep(200);
                Assert(b.Holder.InFlight == 1, "进程还在就一直算在途");
                b.Dead.Add(A.ClientStamp.Pid);
                WaitFor(() => b.Holder?.InFlight == 0, "进程没了要归还");
            });
        });

        test("开通道照常放行不占位，记下是谁开的哪条，十分钟内同一条只记一次", () =>
        {
            var cfg = new EmuConfig();
            var b = new Bench(cfg);
            using var up = new FakeAdb(obeysKill: false);
            WithGateway(b, cfg, up, () => Id("通道测试", 64000), send =>
            {
                for (int i = 0; i < 3; i++) Assert(send(["host:transport-any", "tcp:27042"]) == "OKAY", "放行");
                Assert(send(["host:forward:tcp:7777;localabstract:x"]) == "OKAY", "转发放行");
            });
            Assert(b.Holder == null, "不占位");
            List<AuditRecord> Rows() => b.Saved.Where(r => r.Who == "通道测试").ToList();
            Assert(Rows().Count == 2 && Rows().All(r => r.Kind == AuditLog.Channel && r.Device == "ld:0"), $"应有两条：{Rows().Count}");
            Assert(Rows().Any(r => r.Text == "端口转发 tcp:7777 → localabstract:x"), "转发的两头");
            b.Mgr.Audit.Tick(b.Now.AddMinutes(11));
            Assert(Rows().Last() is { Text: "tcp:27042", Repeat: 2 }, "到点补记次数");
            Assert(!b.Mgr.Audit.Recent(200).Any(r => r.Kind == AuditLog.Channel), "日常流水不占状态里的位置");
        });
    }

    // ================= 事件记录 =================

    static string TempDir(string name)
    {
        string dir = Path.Combine(Log.DataDir, "audit-" + name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void Records(Action<string, Action> test)
    {
        test("事件文件：同样的事合并计数，过大换文件只留几个，重启后读得回来，写坏的行跳过", () =>
        {
            var at = new DateTime(2026, 12, 24, 10, 0, 0);
            string dir = TempDir("file");
            var log = new AuditLog(dir);
            for (int i = 0; i < 5; i++) log.Add(AuditLog.Block, "ld:0", "甲", "点屏幕：乙 占用中", at.AddSeconds(i), TimeSpan.FromMinutes(1));
            log.Add(AuditLog.Block, "ld:1", "甲", "点屏幕：乙 占用中", at, TimeSpan.FromMinutes(1));
            Assert(ReadFile(log.FilePath).Count == 2 && log.Recent(10, "ld:0").Single().Repeat == 4, "一分钟内只记一行，次数看得到");
            log.Tick(at.AddSeconds(61));
            var rows = ReadFile(log.FilePath);
            Assert(rows.Count == 3 && rows[2] is { Repeat: 4, Device: "ld:0" }, "到点补记次数");
            log.Add(AuditLog.Block, "ld:0", "甲", "点屏幕：乙 占用中", at.AddSeconds(62), TimeSpan.FromMinutes(1));
            Assert(ReadFile(log.FilePath).Count == 4, "过了合并时间重新记");
            log.Add(AuditLog.Hold, "ld:0", "甲", "自动占位", at);
            Assert(!log.Recent(10).Any(r => r.Kind == AuditLog.Hold), "占用流水只进文件");
            string raw = File.ReadAllText(log.FilePath);
            Assert(raw.Contains("占用中") && !raw.Contains("\\u"), "文件里直接看得懂中文");

            File.AppendAllText(log.FilePath, "{\"at\":\"2026-12-24T1");
            var again = new AuditLog(dir);
            Assert(again.Recent(10).Count > 0 && again.Recent(1)[0].Device == "ld:0", "重启后还在");

            string small = TempDir("roll");
            var rolling = new AuditLog(small) { MaxBytes = 300, KeepFiles = 2 };
            for (int i = 0; i < 40; i++) { rolling.Add(AuditLog.Force, "ld:0", "甲", "第 " + i, at); Thread.Sleep(2); }
            Assert(Directory.GetFiles(small, "events-*.jsonl").Length == 2 && new FileInfo(rolling.FilePath).Length < 600, "换文件并删旧的");
            Assert(ReadFile(rolling.FilePath).Last().Text == "第 39", "最新的在当前文件");
        });

        test("事件文件换不了名（被别的程序开着）：接着写当前文件不丢，放开后再换", () =>
        {
            var at = new DateTime(2026, 12, 24, 10, 0, 0);
            string dir = TempDir("busy");
            var log = new AuditLog(dir) { MaxBytes = 200 };
            log.Add(AuditLog.Force, "ld:0", "甲", "第 0", at);
            log.Add(AuditLog.Force, "ld:0", "甲", new string('长', 100), at);
            using (new FileStream(log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                for (int i = 1; i <= 5; i++) log.Add(AuditLog.Force, "ld:0", "甲", "第 " + i, at);
            Assert(Directory.GetFiles(dir, "events-*.jsonl").Length == 0 && ReadFile(log.FilePath).Count == 7, "都写进当前文件");
            log.Add(AuditLog.Force, "ld:0", "甲", "第 6", at);
            Assert(ReadFile(Directory.GetFiles(dir, "events-*.jsonl").Single()).Count == 7 && ReadFile(log.FilePath).Single().Text == "第 6", "放开后换文件");
        });

        test("管家没在运行的时段：下次启动记一条，第一次用不记", () =>
        {
            var at = new DateTime(2026, 12, 24, 10, 0, 0);
            string dir = TempDir("gap");
            var log = new AuditLog(dir);
            log.Started(at, at.AddDays(-1));
            Assert(log.Recent(5).Count == 0, "第一次启动没有上次");
            log.Tick(at.AddMinutes(5));      // 之后被强杀，没来得及说再见
            log = new AuditLog(dir);
            log.Started(at.AddMinutes(95), at.AddMinutes(60));
            string text = log.Recent(5).Single(r => r.Kind == AuditLog.Gap).Text;
            Assert(text.Contains("10:05:00") && text.Contains("11:35:00") && text.Contains("1 小时 30 分钟") && text.Contains("11:00 才开机"), text);
            log.Stopped(at.AddMinutes(96));
            log = new AuditLog(dir);
            log.Started(at.AddMinutes(96).AddSeconds(10), at);
            Assert(log.Recent(5)[0].Text.Contains("10 秒") && !log.Recent(5)[0].Text.Contains("开机"), log.Recent(5)[0].Text);
        });

        test("占用、拦截、释放都落盘，释放写明原因；只读不逐条记", () =>
        {
            var b = new Bench();
            ClientIdentity a = Id("流水甲", 65000), c = Id("流水乙", 65100);
            b.Use(a);
            b.Use(c);
            b.Use(c, Read);
            b.Mgr.Release("ld:0", null, a, false);
            b.Use(c);
            b.Dead.Add(65100);
            b.Sweep();
            b.Use(a);
            b.Now = b.Now.AddMinutes(11);
            b.Sweep();
            string all = string.Join("\n", b.Saved.Where(r => r.Who.StartsWith("流水")).Select(r => $"{r.Kind} {r.Who} {r.Text}"));
            string want = """
                hold 流水甲 自动占位（操作屏幕）
                block 流水乙 操作屏幕：流水甲 占用中
                release 流水甲 主动释放
                hold 流水乙 自动占位（操作屏幕）
                release 流水乙 窗口或进程已退出
                hold 流水甲 自动占位（操作屏幕）
                release 流水甲 10 分钟没有命令，自动放开
                """.ReplaceLineEndings("\n");
            Assert(all == want, "实际：\n" + all);
        });

        test("强制关机和强制释放照旧能做，写清谁对谁做的、当时谁在用", () =>
        {
            var b = new Bench();
            ClientIdentity owner = Id("在用的", 66000), boss = Id("强关的", 66100);
            b.Use(owner);
            b.Mgr.ReadBegin("ld:0", Id("读屏的", 66200));
            Assert(JsonSerializer.Serialize(b.Mgr.Power("ld:0", "stop", boss, false)).Contains("busy"), "不强制照旧不让关");
            b.Mgr.Power("ld:0", "stop", boss, true);
            Assert(b.Closed.SequenceEqual(["ld:0"]), "强制照旧能关");
            var force = b.Saved.Last(r => r.Kind == AuditLog.Force);
            Assert(force.Who == "强关的" && force.Text == "强制关机；当时：在用的 占用中（操作屏幕）、读屏的 在读屏辅助", force.Text);
            Assert(b.Saved.Last(r => r.Kind == AuditLog.Release).Text == "被 强关的 强制关机", "释放原因");

            b = new Bench();
            b.Use(owner);
            b.Mgr.ForceRelease("ld:0", boss);
            force = b.Saved.Last(r => r.Kind == AuditLog.Force);
            Assert(force.Who == "强关的" && force.Text.Contains("强制释放；当时：在用的 占用中"), force.Text);
            b.Mgr.ForceRelease("ld:0");
            Assert(b.Saved.Last(r => r.Kind == AuditLog.Force) is { Who: "你（托盘）" } tray && tray.Text.Contains("没人在用"), "用户自己点托盘也分得清");

            b = new Bench();
            b.Mgr.LockDevice = _ => null;
            b.Mgr.Power("ld:0", "stop", boss, false);
            Assert(b.Saved.Last(r => r.Kind == AuditLog.Force).Text == "关机；当时：维护任务占着设备锁", "关机不看维护锁，至少留底");

            b = new Bench();
            var updater = Id("更新", 66300, ActorKind.Script);
            b.Use(owner);
            b.Mgr.Acquire("ld:0", updater, "游戏更新", "req-1", "update", false, 0);
            b.Now = b.Now.AddSeconds(31);
            b.Mgr.Acquire("ld:0", updater, "游戏更新", "req-1", "update", false, 0);
            force = b.Saved.Last(r => r.Kind == AuditLog.Force);
            Assert(force.Who == "游戏更新" && force.Text.Contains("30 秒后强行接手；当时：在用的 占用中"), force.Text);
        });

        test("你在用的时候，管道和命令行来的关机重启带强制也拒绝；托盘上点的不受限制", () =>
        {
            ClientIdentity boss = Id("强关的", 66500), owner = Id("在用的", 66600);
            JsonElement Pipe(Bench b, string op, string action = null, bool force = false, ClientIdentity who = null) => JsonSerializer.SerializeToElement(
                ControlPipe.Dispatch(b.Mgr, new ControlRequest { op = op, device = "ld:0", action = action, force = force }, who ?? boss));
            string State(JsonElement r) => r.GetProperty("state").GetString();
            void Touch(Bench b)
            {
                b.Mgr.WindowOfOverride = _ => Win("ld", 0, 63000);
                b.Mgr.InScreenArea = (_, _, _) => true;
                b.Mgr.OnHumanInput(1, new Native.POINT(1, 1), false);
            }

            foreach (string action in new[] { "stop", "restart" })
            foreach (bool hold in new[] { true, false })
            {
                var b = new Bench();
                b.Use(boss);   // 自己占着也一样
                if (hold) b.Mgr.ToggleHumanHold("ld:0"); else Touch(b);
                foreach (var who in new[] { boss, owner, Id("手动命令行", 66700, ActorKind.Manual) })
                foreach (bool force in new[] { true, false })
                {
                    var r = Pipe(b, "power", action, force, who);
                    string reason = r.GetProperty("reason").GetString();
                    Assert(!r.GetProperty("ok").GetBoolean() && State(r) == "busy" && reason.Contains(hold ? "用户正在持续接管" : "用户刚在") && reason.Contains("强制也不行") == force, r.ToString());
                }
                Assert(b.Closed.Count == 0 && b.Holder != null, "没关，占用也没动");
                Assert(b.Saved.Any(r => r.Kind == AuditLog.Block && r.Who == "强关的" && r.Text.StartsWith("强制") && r.Text.Contains(hold ? "你在持续接管" : "你刚在画面里操作过")), "被拦的强制要落盘");
                if (hold) b.Mgr.ToggleHumanHold("ld:0"); else b.Now = b.Now.AddSeconds(31);
                Assert(State(Pipe(b, "power", "stop", true)) == "stopped" && b.Closed.Count == 1, "你用完了就能关");
            }

            // 别的 AI 占着、有后台只读：强制照旧能关，当场关不倒计时
            var ai = new Bench();
            ai.Use(owner);
            ai.Mgr.ReadBegin("ld:0", owner);
            Assert(State(Pipe(ai, "power", "stop")) == "busy" && State(Pipe(ai, "power", "stop", true)) == "stopped" && ai.Closed.Count == 1, "强制能关别的 AI 的");
            Assert(ai.Saved.Last(r => r.Kind == AuditLog.Force) is { Who: "强关的" } f && f.Text.Contains("在用的 占用中"), "并留记录");
            ai = new Bench();
            ai.Use(owner);
            Assert(JsonSerializer.Serialize(ai.Mgr.Release("ld:0", null, owner, true)).Contains("\"closed\"") && ai.Closed.Count == 1, "带关机的释放也是当场关");

            // 托盘：你自己点的，谁在用都关
            foreach (string busy in new[] { "接管", "操作过", "占用", "只读" })
            {
                var b = new Bench();
                if (busy == "接管") b.Mgr.ToggleHumanHold("ld:0");
                if (busy == "操作过") Touch(b);
                if (busy == "占用") b.Use(owner);
                if (busy == "只读") b.Mgr.ReadBegin("ld:0", owner);
                int before = b.Saved.Count(r => r.Kind == AuditLog.Force);
                b.Mgr.Power("ld:0", "stop", null, false);
                Assert(b.Closed.Count == 1, busy + "：托盘关机不受限");
                Assert(b.Saved.Count(r => r.Kind == AuditLog.Force) - before == (busy is "占用" or "只读" ? 1 : 0), busy + "：关掉别人正用着的才留底");
            }
        });

        test("持续接管只有你能解除：管道能开不能关，强制释放不动接管和操作后的等待", () =>
        {
            var b = new Bench();
            ClientIdentity ai = Id("想解除的", 66800), owner = Id("在用的", 66900);
            JsonElement Pipe(string op) => JsonSerializer.SerializeToElement(ControlPipe.Dispatch(b.Mgr, new ControlRequest { op = op, device = "ld:0" }, ai));
            DeviceState Now() => b.Mgr.SnapshotForUi().Single().State;

            Assert(Pipe("human_hold").GetProperty("human_hold").GetBoolean() && Now().HumanHold, "开启不限制");
            var refused = Pipe("human_hold");
            Assert(!refused.GetProperty("ok").GetBoolean() && refused.GetProperty("state").GetString() == "user_only" && Now().HumanHold, refused.ToString());
            Assert(b.Saved.Last() is { Kind: AuditLog.Block, Who: "想解除的" } r && r.Text.StartsWith("解除持续接管"), "被拒的解除要落盘");
            Pipe("force_release");
            Assert(Now().HumanHold, "强制释放不能顺带解除接管");
            Assert(!b.Mgr.ToggleHumanHold("ld:0") && !Now().HumanHold, "你自己点气泡能解除");

            b.Use(owner);
            b.Mgr.WindowOfOverride = _ => Win("ld", 0, 63000);
            b.Mgr.InScreenArea = (_, _, _) => true;
            b.Mgr.OnHumanInput(1, new Native.POINT(1, 1), false);
            Pipe("force_release");
            Assert(Now().Foreground == null && b.Mgr.SnapshotForUi().Single().HumanPauseSeconds == 30, "放掉别人的占用，等待时间照旧");
            Assert(!b.Use(ai), "等待期内照旧不能写");
            b.Mgr.ForceRelease("ld:0");
            Assert(b.Mgr.SnapshotForUi().Single().HumanPauseSeconds == 0 && b.Use(ai), "你自己点托盘的强制释放连等待一起清");
        });

        test("状态里能看到最近的拦截和绕过；占用流水不在里面，旧字段不变", () =>
        {
            var b = new Bench();
            ClientIdentity a = Id("状态甲", 67000), c = Id("状态乙", 67100);
            b.Use(a);
            b.Use(c);
            b.Use(c);
            var row = b.Status().GetProperty("recent_events")[0];
            Assert(row.GetProperty("kind").GetString() == "block" && row.GetProperty("kind_label").GetString() == "拦截" &&
                row.GetProperty("device").GetString() == "ld:0" && row.GetProperty("who").GetString() == "状态乙" &&
                row.GetProperty("text").GetString() == "操作屏幕：状态甲 占用中" && row.GetProperty("repeat").GetInt32() == 1 &&
                row.TryGetProperty("at", out _), row.ToString());
            Assert(b.Status().GetProperty("recent_events").GetArrayLength() <= 20, "最多 20 条");
            Assert(b.Status("ld:9").GetProperty("recent_events").GetArrayLength() == 0, "按设备筛");
            Assert(b.Status().GetProperty("api_version").GetInt32() == 1, "只加字段");
        });
    }

    // ================= 绕过 =================

    static void Bypass(Action<string, Action> test)
    {
        static ProcInfo P(int pid, string name, string cmd = null, string path = null) =>
            new() { Pid = pid, CreateTime = 1000 + pid, Name = name, CmdLine = cmd ?? name, Path = path };

        test("模拟器自己的服务进程不受管；命令行工具谁启动算谁", () =>
        {
            foreach (string self in new[] { "dnplayer.exe", "Ld9BoxHeadless.exe", "Ld9BoxSVC.exe", "MuMuNxDevice.exe", "MuMuNxHeadless.exe", "MuMuNxMain.exe", "MuMuNxService.exe", "MuMuPlayer.exe" })
                Assert(Classifier.IsEmulatorSelf(self), self);
            foreach (string tool in new[] { "mumu-cli.exe", "MuMuManager.exe", "ldconsole.exe", "dnconsole.exe", "ld.exe", "adb.exe", "NemuShell.exe", null, "" })
                Assert(!Classifier.IsEmulatorSelf(tool), tool);

            var claude = P(68003, "claude.exe");
            var viaTool = IdentityResolver.FromChain([P(68000, "adb.exe"), P(68001, "mumu-cli.exe"), P(68002, "bash.exe", "bash -c x"), claude]);
            Assert(viaTool is { IsInternal: false, Kind: ActorKind.Claude }, "AI 用 mumu-cli 带出来的 adb 要算 AI 的");
            var own = IdentityResolver.FromChain([P(68000, "adb.exe"), P(68001, "MuMuNxDevice.exe"), P(68002, "mumu-cli.exe"), claude]);
            Assert(own.IsInternal, "模拟器自己连 adb 照旧不管，哪怕它是 AI 开的");
        });

        test("厂商命令行：装包、开应用、带 adb 的记下动作和谁；查询不记；开关机并进开关机记录", () =>
        {
            var b = new Bench();
            var procs = new Dictionary<int, ProcInfo>();
            var who = Id("命令行甲", 69000);
            var watch = new BypassWatch(new EmuConfig(), b.Mgr, () => [])
            {
                NameOf = pid => procs.GetValueOrDefault(pid)?.Name, ReadProcess = pid => procs.GetValueOrDefault(pid),
                Identify = pid => pid == 9999 ? new ClientIdentity { IsInternal = true } : who,
            };
            int next = 9000;
            string Seen(string name, string args, int pid = 0, string path = null)
            {
                int before = b.Saved.Count;
                pid = pid == 0 ? next++ : pid;
                procs[pid] = P(pid, name, $"{name} {args}", path);
                watch.OnNewProcess(pid);
                return string.Join(";", b.Saved.Skip(before).Select(r => $"{r.Kind} {r.Device} {r.Who} {r.Text}"));
            }
            foreach (var (name, args, want) in new[]
            {
                ("ldconsole.exe", "installapp --index 3 --filename C:\\secret\\a.apk", "bypass ld:3 命令行甲 用 ldconsole 安装应用"),
                ("dnconsole.exe", "runapp --index 0 --packagename com.example.puzzle", "bypass ld:0 命令行甲 用 dnconsole 启动 puzzle"),
                ("ldconsole.exe", "adb --index 0 --command \"shell input tap 1 2\"", "bypass ld:0 命令行甲 用 ldconsole 点击 (1,2)"),
                ("ldconsole.exe", "adb --index 0 --command \"push C:\\secret\\a.txt /sdcard/\"", "bypass ld:0 命令行甲 用 ldconsole adb push"),
                ("mumu-cli.exe", "control --vmindex 0 app launch --package com.example.puzzle", "bypass mumu:0 命令行甲 用 mumu-cli 启动应用"),
                ("ldconsole.exe", "list2", ""), ("mumu-cli.exe", "info --vmindex all", ""),
                ("mumu-cli.exe", "--version", ""), ("mumu-cli.exe", "--vmindex 0 info", ""), ("mumu-cli.exe", "adb -v 0", ""),
                ("mumu-cli.exe", "adb -v 0 -c \"shell input tap 1 2\"", "bypass mumu:0 命令行甲 用 mumu-cli 点击 (1,2)"),
                ("ldconsole.exe", "adb --index 0 --command \"shell getprop\"", ""),
                ("ld.exe", "-o a.out main.o", ""), ("notepad.exe", "a.txt", ""),
            })
                Assert(Seen(name, args) == want, $"{name} {args}：{Seen(name, args)}");
            Assert(Seen("ldconsole.exe", "installapp --index 0", pid: 9999) == "", "管家自己跑的不记");

            // 开关机：看到命令行只先记住是谁，巡检确认真的开了才记
            var wins = new List<TargetResolver.EmuWindow>();
            b.Mgr.WindowsOverride = () => wins;
            b.Mgr.SweepIdle();
            Assert(Seen("ldconsole.exe", "launch --index 5") == "", "开机不另记一条");
            wins.Add(Win("ld", 5, 69500));
            b.Mgr.SweepIdle();
            Assert(b.Saved.Last() is { Kind: AuditLog.ExternalPower, Device: "ld:5", Who: "命令行甲", Text: "开机" }, "开关机落盘带上是谁");
            Assert(b.Status().GetProperty("external_power")[0].GetProperty("who").GetString() == "命令行甲", "状态里也有");
            wins.Clear();
            b.Now = b.Now.AddMinutes(5);
            b.Mgr.SweepIdle();
            b.Mgr.SweepIdle();
            Assert(b.Saved.Last() is { Kind: AuditLog.ExternalPower, Who: "没看到是谁", Text: "关机" }, "没看到命令行时如实写");
        });

        test("直连内部端口和模拟器端口、另起的 adb 服务：记一次，管家和模拟器自己的不记", () =>
        {
            using var other = new FakeAdb(obeysKill: false);
            var cfg = new EmuConfig();
            var b = new Bench(cfg);
            const uint ld = 0x0200007f, lo = 0x0100007f;
            b.Mgr.Listens = [new(lo, 15037, 100), new(0, 5555, 63000), new(0, 5554, 63000), new(lo, 5037, Environment.ProcessId),
                             new(lo, other.Port, 200), new(lo, 16384, 300)];
            var names = new Dictionary<int, string>
                { [100] = "adb.exe", [200] = "adb.exe", [300] = "MuMuNxHeadless.exe", [400] = "python.exe", [500] = "MuMuNxDevice.exe", [600] = "adb.exe", [63000] = "Ld9BoxHeadless.exe" };
            var watch = new BypassWatch(cfg, b.Mgr, () => [])
            {
                NameOf = pid => names.GetValueOrDefault(pid),
                Identify = pid => pid == 600 ? new ClientIdentity { IsInternal = true } : Id("直连" + pid, 70000 + pid),
            };
            watch.Ports.NameOf = watch.NameOf;
            watch.Ports.CmdLineOf = _ => "adb";
            int before = b.Saved.Count;
            List<string> New() => b.Saved.Skip(before).Select(r => $"{r.Kind} {r.Device} {r.Who} {r.Text}").ToList();

            ConnRow[] rows =
            [
                new(ld, 5555, 100),                       // 上游 adb 服务连模拟器：本来就该这样
                new(lo, 15037, Environment.ProcessId),    // 网关自己
                new(lo, 15037, 600),                      // 管家起的 adb
                new(ld, 5555, 500),                       // 模拟器自己
                new(ld, 5554, 400),                       // 模拟器的别的端口
                new(lo, 8080, 400),
                new(lo, 15037, 400), new(ld, 5555, 400),
            ];
            watch.OnConnections(rows);
            watch.OnConnections(rows);
            var got = New();
            Assert(got.SequenceEqual(new[]
            {
                "bypass - 直连400 直接连了管家的内部 adb 端口 15037（python.exe）",
                "bypass ld:0 直连400 直接连了模拟器的 adb 端口 5555（python.exe）",
            }), string.Join("\n", got));

            before = b.Saved.Count;
            watch.ScanServers();
            watch.ScanServers();
            got = New();
            Assert(got.SequenceEqual(new[] { $"bypass - 直连200 端口 {other.Port} 上另有 adb 服务，连它的命令不经过管家" }), string.Join("\n", got));
            lock (other.Requests) Assert(other.Requests.Count == 1, "认出来之后不再反复去问");
        });
    }
}
