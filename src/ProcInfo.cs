using System.Runtime.InteropServices;
using System.Text;
using static EmuWarden.Native;

namespace EmuWarden;

/// <summary>一个进程的快照：名字、父进程、命令行、当前目录。读不到的字段为 null。</summary>
sealed class ProcInfo
{
    public int Pid;
    public int ParentPid;
    public long CreateTime;
    public string Path;
    public string Name = "";
    public string CmdLine;
    public string Cwd;

    public override string ToString() => $"{Name}({Pid})";

    /// <param name="deep">顺带读当前目录（要读对方内存，权限不够就跳过）。</param>
    public static ProcInfo Read(int pid, bool deep)
    {
        if (pid <= 4) return null;
        IntPtr h = IntPtr.Zero;
        bool canRead = false;
        if (deep)
        {
            h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
            canRead = h != IntPtr.Zero;
        }
        if (h == IntPtr.Zero) h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var p = new ProcInfo { Pid = pid };
            var sb = new StringBuilder(1024);
            int sz = sb.Capacity;
            if (QueryFullProcessImageName(h, 0, sb, ref sz))
            {
                p.Path = sb.ToString();
                p.Name = System.IO.Path.GetFileName(p.Path);
            }
            GetProcessTimes(h, out p.CreateTime, out _, out _, out _);

            var pbi = new PROCESS_BASIC_INFORMATION();
            IntPtr peb = IntPtr.Zero;
            if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0)
            {
                p.ParentPid = (int)pbi.InheritedFromUniqueProcessId;
                peb = pbi.PebBaseAddress;
            }
            p.CmdLine = QueryCmdLine(h);
            if (canRead && peb != IntPtr.Zero && IntPtr.Size == 8)
            {
                try
                {
                    // 32 位进程（雷电自带的 adb 就是）要读它自己的 32 位 PEB，64 位那份里的目录不对
                    IntPtr peb32 = Wow64Peb(h);
                    p.Cwd = peb32 != IntPtr.Zero ? ReadCwd32(h, peb32) : ReadCwd(h, peb);
                }
                catch { }
            }
            return p;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>只要名字（最便宜）。</summary>
    public static string NameOf(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int sz = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref sz) ? System.IO.Path.GetFileName(sb.ToString()) : null;
        }
        finally { CloseHandle(h); }
    }

    /// <summary>私有字节（不是工作集）。读不到返回 0。</summary>
    public static long PrivateBytesOf(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return 0;
        try
        {
            int size = Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>();
            return GetProcessMemoryInfo(h, out var c, size) ? (long)c.PrivateUsage : 0;
        }
        catch (Exception) { return 0; }
        finally { CloseHandle(h); }
    }

    public static string CmdLineOf(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try { return QueryCmdLine(h); }
        finally { CloseHandle(h); }
    }

    static string QueryCmdLine(IntPtr h)
    {
        int len = 4096;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                int st = NtQueryInformationProcess(h, 60 /* ProcessCommandLineInformation */, buf, len, out int ret);
                if (st == 0)
                {
                    int l = (ushort)Marshal.ReadInt16(buf);
                    IntPtr s = Marshal.ReadIntPtr(buf, IntPtr.Size);
                    return l == 0 || s == IntPtr.Zero ? "" : Marshal.PtrToStringUni(s, l / 2);
                }
                uint ust = unchecked((uint)st);
                if (ust == 0xC0000004 || ust == 0x80000005 || ust == 0xC0000023)
                {
                    len = Math.Max(ret + 16, len * 2);
                    continue;
                }
                return null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        return null;
    }

    // x64 下 PEB+0x20 = ProcessParameters；ProcessParameters+0x38 = CurrentDirectory.DosPath(UNICODE_STRING)
    static string ReadCwd(IntPtr h, IntPtr peb)
    {
        IntPtr pp = ReadPtr(h, peb + 0x20);
        if (pp == IntPtr.Zero) return null;
        var head = ReadBytes(h, pp + 0x38, 16);
        if (head == null) return null;
        int len = BitConverter.ToUInt16(head, 0);
        IntPtr buf = (IntPtr)BitConverter.ToInt64(head, 8);
        if (len == 0 || len > 4096 || buf == IntPtr.Zero) return null;
        var s = ReadBytes(h, buf, len);
        return s == null ? null : Encoding.Unicode.GetString(s).TrimEnd('\\');
    }

    static IntPtr Wow64Peb(IntPtr h)
    {
        IntPtr buf = Marshal.AllocHGlobal(8);
        try
        {
            Marshal.WriteInt64(buf, 0);
            return NtQueryInformationProcess(h, 26 /* ProcessWow64Information */, buf, 8, out _) == 0
                ? Marshal.ReadIntPtr(buf) : IntPtr.Zero;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // PEB32+0x10 = ProcessParameters；参数块+0x24 = CurrentDirectory.DosPath(UNICODE_STRING32)
    static string ReadCwd32(IntPtr h, IntPtr peb32)
    {
        var b = ReadBytes(h, peb32 + 0x10, 4);
        if (b == null) return null;
        IntPtr pp = (IntPtr)BitConverter.ToUInt32(b, 0);
        if (pp == IntPtr.Zero) return null;
        var head = ReadBytes(h, pp + 0x24, 8);
        if (head == null) return null;
        int len = BitConverter.ToUInt16(head, 0);
        IntPtr buf = (IntPtr)BitConverter.ToUInt32(head, 4);
        if (len == 0 || len > 4096 || buf == IntPtr.Zero) return null;
        var s = ReadBytes(h, buf, len);
        return s == null ? null : Encoding.Unicode.GetString(s).TrimEnd('\\');
    }

    /// <summary>
    /// 读进程环境里的 HERDR_PANE_ID（从 Herdr 面板里起的进程都继承它，父进程退了也还在），读不到返回 null。
    /// x64：ProcessParameters+0x80 = Environment，+0x3F0 = EnvironmentSize；WOW64：参数块32 +0x48 / +0x290。
    /// </summary>
    public static string HerdrPane(int pid)
    {
        if (pid <= 4 || IntPtr.Size != 8) return null;
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            IntPtr env; long size;
            IntPtr peb32 = Wow64Peb(h);
            if (peb32 != IntPtr.Zero)
            {
                var b = ReadBytes(h, peb32 + 0x10, 4);
                if (b == null) return null;
                IntPtr pp = (IntPtr)BitConverter.ToUInt32(b, 0);
                var e = ReadBytes(h, pp + 0x48, 4); var z = ReadBytes(h, pp + 0x290, 4);
                if (e == null || z == null) return null;
                env = (IntPtr)BitConverter.ToUInt32(e, 0); size = BitConverter.ToUInt32(z, 0);
            }
            else
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0) return null;
                IntPtr pp = ReadPtr(h, pbi.PebBaseAddress + 0x20);
                if (pp == IntPtr.Zero) return null;
                env = ReadPtr(h, pp + 0x80);
                var z = ReadBytes(h, pp + 0x3F0, 8);
                if (z == null) return null;
                size = BitConverter.ToInt64(z, 0);
            }
            if (env == IntPtr.Zero || size <= 0) return null;
            var block = ReadBytes(h, env, (int)Math.Min(size, 256 * 1024));
            return block == null ? null : FindVar(Encoding.Unicode.GetString(block), "HERDR_PANE_ID");
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    internal static string FindVar(string block, string name)
    {
        foreach (var line in block.Split('\0'))
            if (line.Length > name.Length && line[name.Length] == '=' && line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                var v = line[(name.Length + 1)..].Trim();
                return v.Length is > 0 and <= 64 ? v : null;
            }
        return null;
    }

    /// <summary>进程链上第一个带 HERDR_PANE_ID 的（从操作进程自己往上找）。</summary>
    public static string HerdrPaneOf(IEnumerable<ProcInfo> chain)
    {
        foreach (var p in chain)
        {
            var pane = HerdrPane(p.Pid);
            if (pane != null) return pane;
        }
        return null;
    }

    static IntPtr ReadPtr(IntPtr h, IntPtr addr)
    {
        var b = ReadBytes(h, addr, 8);
        return b == null ? IntPtr.Zero : (IntPtr)BitConverter.ToInt64(b, 0);
    }

    static byte[] ReadBytes(IntPtr h, IntPtr addr, int n)
    {
        var b = new byte[n];
        return ReadProcessMemory(h, addr, b, (IntPtr)n, out IntPtr got) && (long)got == n ? b : null;
    }

    /// <summary>
    /// 从 pid 往上走父进程链（含自己）。父进程比子进程晚创建说明 PID 被复用了，就此打住。
    /// </summary>
    public static List<ProcInfo> Chain(ProcInfo start, int maxDepth = 16)
    {
        var list = new List<ProcInfo>();
        var cur = start;
        var seen = new HashSet<int>();
        while (cur != null && list.Count < maxDepth && seen.Add(cur.Pid))
        {
            list.Add(cur);
            if (cur.ParentPid <= 4) break;
            var parent = Read(cur.ParentPid, deep: false);
            if (parent == null) break;
            if (cur.CreateTime != 0 && parent.CreateTime > cur.CreateTime) break;
            cur = parent;
        }
        return list;
    }
}
