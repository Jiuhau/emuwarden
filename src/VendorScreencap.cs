using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace EmuWarden;

/// <summary>一条「只截图、结果走标准输出」的简单 adb 命令。</summary>
readonly record struct ScreencapCall(bool Png, bool ShellV2);

/// <summary>某台设备上 `screencap` 原始输出的帧头：照着真命令回过一次的样子原样复用。</summary>
sealed record RawLayout(byte[] Header, int Width, int Height);

/// <summary>
/// 雷电的截图改走厂商接口。
///
/// 为什么：安卓里每跑一次 screencap，雷电虚拟机进程（Ld9BoxHeadless）的私有字节就涨约 2.8 MB 且不释放
/// （2026-12-26 在 ld:3 实测，132 次涨 380 MB）。走 ldopengl64.dll 取帧则前 40 次共涨 25 MB，之后不再涨。
/// 很多脚本直接用 adb 截图，逐个改会漏，所以在网关这一层统一换掉。
///
/// 只认完全匹配的简单形式（`exec-out screencap [-p]`，以及 shell v2 raw 的同样两条）：
/// 带管道、重定向、写文件、别的显示编号、连着别的命令的一律原样放行。
/// 任何一步不行（开关关着、DLL 不在、取不到帧、尺寸或方向对不上、画面纯色）也都原样放行，
/// 而且一定是在还没往客户端写一个字节之前就决定，开始回数据之后不再切换。
/// </summary>
sealed class VendorScreencap : IDisposable
{
    readonly EmuConfig _cfg;
    readonly LdFrames _frames;
    readonly Func<string, CancellationToken, Task<(int W, int H)?>> _displaySize;
    readonly ConcurrentDictionary<string, RawLayout> _layouts = new();
    readonly ConcurrentDictionary<string, Target> _targets = new();
    readonly ConcurrentDictionary<string, DateTime> _complained = new();

    internal Func<DateTime> Now = () => DateTime.Now;
    internal Func<string, (int Index, int Pid)?> FindInstance;
    /// <summary>这个进程还是不是雷电的界面进程。测试替换。</summary>
    internal Func<int, bool> InstanceAlive = Alive;
    /// <summary>隔离实例一律不碰厂商接口。测试替换。</summary>
    internal Func<bool> Isolated = () => AppPaths.Current.Isolated;
    internal TimeSpan TargetCacheFor = TimeSpan.FromSeconds(5);
    internal Action<string> NoteFrame = _ => { };

    sealed record Target(int Index, int Pid, int Width, int Height, DateTime At);

    public VendorScreencap(EmuConfig cfg, LdFrames frames, Func<string, CancellationToken, Task<(int W, int H)?>> displaySize)
    {
        _cfg = cfg;
        _frames = frames;
        _displaySize = displaySize;
    }

    /// <summary>这台能不能走厂商接口：开关开着、是雷电、DLL 在、不是隔离实例。</summary>
    public bool Handles(string deviceKey) =>
        _cfg.LdVendorScreencap && deviceKey != null && deviceKey.StartsWith("ld:", StringComparison.Ordinal)
        && !Isolated() && _frames.Available;

    // ================= 认命令 =================

    static readonly string[] Names = { "screencap", "/system/bin/screencap" };

    /// <summary>
    /// 这条服务请求是不是「只截图并把结果送到标准输出」。
    /// `exec:` 和 shell v2 的 raw 两种收；老的 `shell:`（设备那头会开伪终端，换行会被改写）和 pty 的一律不碰。
    /// </summary>
    public static bool TryParse(string service, out ScreencapCall call)
    {
        call = default;
        if (string.IsNullOrEmpty(service)) return false;
        int colon = service.IndexOf(':');
        if (colon <= 0) return false;
        string head = service[..colon], command = service[(colon + 1)..];

        bool v2;
        if (head.Equals("exec", StringComparison.OrdinalIgnoreCase)) v2 = false;
        else if (head.StartsWith("shell,", StringComparison.OrdinalIgnoreCase))
        {
            var options = head.Split(',').Skip(1).ToList();
            if (!options.Contains("v2") || !options.Contains("raw") || options.Contains("pty")) return false;
            v2 = true;
        }
        else return false;

        var parts = ShellSyntax.Split(command);
        if (parts is not { Count: 1 }) return false;
        var only = parts[0];
        if (only.Redirects.Count > 0 || only.Words.Any(w => w.Dynamic)) return false;
        var words = only.Words.Select(w => w.Text).ToList();
        if (words.Count is 0 or > 2 || !Names.Contains(words[0])) return false;
        if (words.Count == 2 && words[1] != "-p") return false;

        call = new ScreencapCall(words.Count == 2, v2);
        return true;
    }

    // ================= 回一张图 =================

    /// <summary>
    /// 试着用厂商接口把这次截图回掉。true = 已经完整回包，调用方收尾即可；
    /// false = 一个字节都没写，照常转发给真 adb。
    /// </summary>
    public async Task<bool> TryServeAsync(string deviceKey, ScreencapCall call, Stream client, CancellationToken ct)
    {
        if (!Handles(deviceKey)) return false;
        try
        {
            var target = await TargetAsync(deviceKey, ct).ConfigureAwait(false);
            if (target == null) return false;
            RawLayout layout = null;
            // 原始格式的帧头得先照着真命令回过一次才知道，没学到过这次就放行（顺便学下来）
            if (!call.Png && (!_layouts.TryGetValue(deviceKey, out layout) ||
                              layout.Width != target.Width || layout.Height != target.Height))
                return false;

            var frame = await _frames.CaptureAsync(target.Index, target.Pid, target.Width, target.Height, ct).ConfigureAwait(false);
            if (Uniform(frame.Bgr)) throw new InvalidOperationException("厂商接口给的画面是纯色，拿不准");

            byte[] payload = call.Png ? EncodePng(frame) : EncodeRaw(frame, layout);
            await WriteReplyAsync(client, call, payload, ct).ConfigureAwait(false);
            NoteFrame(deviceKey);
            return true;
        }
        // 只有调用方真的断了才不管；别的失败（包括自己设的时限）一律转回真 adb
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Complain(deviceKey, ex.Message);
            return false;
        }
    }

    async Task<Target> TargetAsync(string deviceKey, CancellationToken ct)
    {
        var now = Now();
        if (_targets.TryGetValue(deviceKey, out var cached) && now - cached.At < TargetCacheFor && InstanceAlive(cached.Pid))
            return cached;

        if ((FindInstance?.Invoke(deviceKey)) is not { } found || found.Pid <= 0 || !InstanceAlive(found.Pid)) return null;
        // 画面尺寸问设备自己：旋转过、或 wm size 改过的，下面会判成「对不上」，这次就放行
        var size = await _displaySize(deviceKey, ct).ConfigureAwait(false);
        if (size is not { } wh || !LdFrameWorker.Fits(wh.W, wh.H)) return null;
        var target = new Target(found.Index, found.Pid, wh.W, wh.H, now);
        _targets[deviceKey] = target;
        return target;
    }

    static bool Alive(int pid) =>
        ProcInfo.NameOf(pid) is { } name && name.Equals("dnplayer.exe", StringComparison.OrdinalIgnoreCase);

    static async Task WriteReplyAsync(Stream client, ScreencapCall call, byte[] payload, CancellationToken ct)
    {
        await client.WriteAsync(Encoding.ASCII.GetBytes("OKAY"), ct).ConfigureAwait(false);
        if (!call.ShellV2)
        {
            await client.WriteAsync(payload, ct).ConfigureAwait(false);   // exec: 直接是裸的标准输出
            await client.FlushAsync(ct).ConfigureAwait(false);
            return;
        }
        // shell v2：[1 字节通道][4 字节长度][内容]，最后一包是 3 号通道的退出码
        var head = new byte[5];
        for (int at = 0; at < payload.Length; at += 65536)
        {
            int size = Math.Min(65536, payload.Length - at);
            head[0] = 1;
            BitConverter.TryWriteBytes(head.AsSpan(1), size);
            await client.WriteAsync(head, ct).ConfigureAwait(false);
            await client.WriteAsync(payload.AsMemory(at, size), ct).ConfigureAwait(false);
        }
        await client.WriteAsync(new byte[] { 3, 1, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        await client.FlushAsync(ct).ConfigureAwait(false);
    }

    void Complain(string deviceKey, string why)
    {
        var now = Now();
        if (_complained.TryGetValue(deviceKey, out var last) && (now - last).TotalMinutes < 5) return;
        _complained[deviceKey] = now;
        Log.Line($"{deviceKey} 这次截图没走雷电接口，已转给真 adb：{why}");
    }

    // ================= 原始格式的帧头 =================

    static readonly Regex Display = new(@"\binit=(\d+)x(\d+)\b");
    static readonly Regex Current = new(@"\bcur=(\d+)x(\d+)\b");

    /// <summary>
    /// 从 `dumpsys window displays` 里读 0 号屏现在多大。
    /// 只认「和出厂尺寸一模一样」的：旋转过（cur 和 init 不同）或 wm size 改过（多一个 base=）都返回 null，
    /// 那种情况下厂商缓冲区是什么朝向不确定，宁可走真 adb。
    /// </summary>
    public static (int W, int H)? ParseDisplaySize(string dump)
    {
        foreach (string line in (dump ?? "").Split('\n'))
        {
            var init = Display.Match(line);
            if (!init.Success) continue;
            if (line.Contains("base=", StringComparison.Ordinal)) return null;
            var cur = Current.Match(line);
            if (!cur.Success) return null;
            int w = int.Parse(init.Groups[1].Value), h = int.Parse(init.Groups[2].Value);
            return int.Parse(cur.Groups[1].Value) == w && int.Parse(cur.Groups[2].Value) == h ? (w, h) : null;
        }
        return null;
    }

    /// <summary>这次放行的原始截图要不要顺便学一下帧头。只从 `exec:` 那条学：shell v2 的回包是分帧的，开头不是帧头。</summary>
    public bool WantsLayout(string deviceKey, ScreencapCall call) => !call.Png && !call.ShellV2 && Handles(deviceKey);

    /// <summary>
    /// 照着真命令回的那一份学帧头：开头 16 字节里是宽、高、像素格式，再加总长度就能定下帧头有多长。
    /// 对不上（格式不认识、长度不符）就不记，下次还是放行。
    /// </summary>
    public void Learn(string deviceKey, byte[] head, int got, long total)
    {
        if (got < 16 || total > int.MaxValue) return;
        int w = BitConverter.ToInt32(head, 0), h = BitConverter.ToInt32(head, 4);
        uint format = BitConverter.ToUInt32(head, 8);
        if (!LdFrameWorker.Fits(w, h) || format is not (1 or 2)) return;
        foreach (int size in new[] { 12, 16 })
            if (total == size + (long)w * h * 4)
            {
                _layouts[deviceKey] = new RawLayout(head[..size], w, h);
                Log.Line($"{deviceKey} 的截图原始帧头已记下（{size} 字节，{w}×{h}），之后的原始截图也走雷电接口");
                return;
            }
    }

    // ================= 拼字节 =================

    /// <summary>画面是不是一整片纯色：后台截图偶尔只拿到黑屏，那就不能当成这次的画面。</summary>
    internal static bool Uniform(byte[] bgr)
    {
        if (bgr.Length < 3) return true;
        int step = 3 * Math.Max(1, bgr.Length / 3 / 20000);   // 隔着取样，大图小图都看两万来个点
        for (int channel = 0; channel < 3; channel++)
        {
            byte low = 255, high = 0;
            for (int i = channel; i < bgr.Length; i += step)
            {
                if (bgr[i] < low) low = bgr[i];
                if (bgr[i] > high) high = bgr[i];
            }
            if (high - low >= 2) return false;
        }
        return true;
    }

    /// <summary>厂商帧（自下而上的 BGR）→ screencap 的原始输出：原样的帧头 + 自上而下的 RGBA 行。</summary>
    internal static byte[] EncodeRaw(LdFrame frame, RawLayout layout)
    {
        int w = frame.Width, h = frame.Height;
        var outp = new byte[layout.Header.Length + w * h * 4];
        layout.Header.CopyTo(outp, 0);
        int at = layout.Header.Length;
        for (int y = 0; y < h; y++)
        {
            int src = (h - 1 - y) * w * 3;
            for (int x = 0; x < w; x++, src += 3, at += 4)
            {
                outp[at] = frame.Bgr[src + 2];
                outp[at + 1] = frame.Bgr[src + 1];
                outp[at + 2] = frame.Bgr[src];
                outp[at + 3] = 255;
            }
        }
        return outp;
    }

    /// <summary>厂商帧 → PNG。和设备上 screencap -p 回的一样是 8 位 RGBA、带 sBIT，内容按行无滤波压缩。</summary>
    internal static byte[] EncodePng(LdFrame frame)
    {
        int w = frame.Width, h = frame.Height;
        var rows = new byte[(1 + w * 4) * h];
        int at = 0;
        for (int y = 0; y < h; y++)
        {
            rows[at++] = 0;   // 不用滤波
            int src = (h - 1 - y) * w * 3;
            for (int x = 0; x < w; x++, src += 3, at += 4)
            {
                rows[at] = frame.Bgr[src + 2];
                rows[at + 1] = frame.Bgr[src + 1];
                rows[at + 2] = frame.Bgr[src];
                rows[at + 3] = 255;
            }
        }

        var deflated = new MemoryStream();
        using (var zip = new ZLibStream(deflated, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(rows);

        var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        BitConverter.TryWriteBytes(ihdr.AsSpan(0), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(w));
        BitConverter.TryWriteBytes(ihdr.AsSpan(4), System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(h));
        ihdr[8] = 8;    // 每通道 8 位
        ihdr[9] = 6;    // RGBA
        Chunk(png, "IHDR"u8, ihdr);
        Chunk(png, "sBIT"u8, new byte[] { 8, 8, 8, 8 });
        byte[] body = deflated.ToArray();
        for (int i = 0; i < body.Length; i += 8192)
            Chunk(png, "IDAT"u8, body.AsSpan(i, Math.Min(8192, body.Length - i)));
        Chunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    static void Chunk(Stream into, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        into.Write(length);
        into.Write(type);
        into.Write(body);
        uint crc = Crc32(Crc32(0xFFFFFFFF, type), body) ^ 0xFFFFFFFF;
        Span<byte> tail = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        into.Write(tail);
    }

    static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    public void Dispose() => _frames.Dispose();
}
