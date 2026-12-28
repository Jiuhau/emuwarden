using System.Runtime.InteropServices;
using System.Text;

namespace EmuWarden;

/// <summary>
/// 取帧工作进程（`EmuWarden.exe --ld-frame-worker &lt;雷电目录&gt;`）。
///
/// 雷电的 ldopengl64.dll 不进管家主进程：它崩了只能带走这个小进程，网关照常。
/// 一行一个请求「index pid 宽 高」，回「OK+4 字节长度+自下而上的 BGR」或「ER+4 字节长度+原因」。
/// 每次都新建、用完就放掉截图实例，不长期占着某一台模拟器；父进程没了标准输入就断，自己跟着退出。
/// 父进程那边见 <see cref="LdFrames"/>。
/// </summary>
static class LdFrameWorker
{
    internal const string Flag = "--ld-frame-worker";
    internal const int MaxSide = 8192;
    internal const long MaxPixels = 4096L * 4096;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate IntPtr CreateInstance(uint index, uint pid);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate IntPtr Capture(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void Release(IntPtr self);

    public static void Run(string[] args)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        var reader = new StreamReader(stdin, Encoding.ASCII);

        CreateInstance create = null;
        string loadError = null;
        try
        {
            string dir = args.FirstOrDefault(a => !a.StartsWith("--")) ?? throw new ArgumentException("没有给雷电目录");
            string dll = Path.Combine(dir, LdFrames.DllName);
            if (!File.Exists(dll)) throw new FileNotFoundException("找不到 " + dll);
            create = Marshal.GetDelegateForFunctionPointer<CreateInstance>(
                NativeLibrary.GetExport(NativeLibrary.Load(dll), "CreateScreenShotInstance"));
        }
        catch (Exception ex) { loadError = "载入雷电截图接口失败：" + ex.Message; }

        byte[] buffer = Array.Empty<byte>();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (loadError != null) throw new InvalidOperationException(loadError);
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 4 || !int.TryParse(parts[0], out int index) || !int.TryParse(parts[1], out int pid)
                    || !int.TryParse(parts[2], out int width) || !int.TryParse(parts[3], out int height))
                    throw new ArgumentException("请求格式不对");
                if (index is < 0 or > 99999 || pid <= 0 || !Fits(width, height))
                    throw new ArgumentException("请求的实例或尺寸超出范围");

                int need = width * height * 3;
                if (buffer.Length < need) buffer = new byte[need];
                Grab(create, index, pid, buffer, need);
                Reply(stdout, "OK"u8, buffer.AsSpan(0, need));
            }
            catch (Exception ex)
            {
                Reply(stdout, "ER"u8, Encoding.UTF8.GetBytes(ex.Message));
            }
        }
    }

    internal static bool Fits(int width, int height) =>
        width is >= 2 and <= MaxSide && height is >= 2 and <= MaxSide && (long)width * height <= MaxPixels;

    static void Grab(CreateInstance create, int index, int pid, byte[] into, int need)
    {
        IntPtr shot = create((uint)index, (uint)pid);
        if (shot == IntPtr.Zero) throw new InvalidOperationException("雷电没有接受这个实例编号和进程号");
        // MSVC x64 虚表：0 是析构，1 是取帧，2 是释放。厂商分配的指针一律由 release 收，自己不释放。
        IntPtr vtable = Marshal.ReadIntPtr(shot);
        var capture = Marshal.GetDelegateForFunctionPointer<Capture>(Marshal.ReadIntPtr(vtable, IntPtr.Size));
        var release = Marshal.GetDelegateForFunctionPointer<Release>(Marshal.ReadIntPtr(vtable, IntPtr.Size * 2));
        try
        {
            IntPtr pixels = capture(shot);
            if (pixels == IntPtr.Zero) throw new InvalidOperationException("雷电没有给出画面");
            Marshal.Copy(pixels, into, 0, need);
        }
        finally { release(shot); }
    }

    static void Reply(Stream stdout, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> body)
    {
        Span<byte> head = stackalloc byte[6];
        tag.CopyTo(head);
        BitConverter.TryWriteBytes(head[2..], body.Length);
        stdout.Write(head);
        stdout.Write(body);
        stdout.Flush();
    }
}
