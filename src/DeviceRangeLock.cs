using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EmuWarden;

/// <summary>Shares the updater interlock: shared byte 0 + an exclusive byte per device.</summary>
internal static class DeviceRangeLock
{
    internal static string LockPath => AppPaths.Current.LockFile;

    [StructLayout(LayoutKind.Sequential)]
    struct Region
    {
        public UIntPtr Internal, InternalHigh;
        public uint Offset, OffsetHigh;
        public IntPtr Event;
    }

    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved,
                                  uint bytesLow, uint bytesHigh, ref Region region);

    static bool TryByte(SafeFileHandle file, uint offset, bool exclusive)
    {
        var region = new Region { Offset = offset };
        // LOCKFILE_FAIL_IMMEDIATELY | LOCKFILE_EXCLUSIVE_LOCK (for the device).
        if (LockFileEx(file, exclusive ? 3u : 1u, 0, 1, 0, ref region)) return true;
        int error = Marshal.GetLastWin32Error();
        if (error == 33) return false; // ERROR_LOCK_VIOLATION
        throw new Win32Exception(error, "无法核对模拟器与自动更新任务的设备锁");
    }

    static uint DeviceByte(string key)
    {
        var parts = key.Split(':');
        if (parts.Length != 2 || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint n) ||
            n > 9999 || n.ToString(CultureInfo.InvariantCulture) != parts[1])
            throw new ArgumentException("模拟器编号无效", nameof(key));
        return parts[0] switch
        {
            "ld" => 2 + n,
            "mumu" => n == 0 ? 1 : 16384 + n,
            _ => throw new ArgumentException("未知模拟器类型", nameof(key))
        };
    }

    internal static IDisposable TryAcquire(string key) => TryAcquire(key, LockPath);

    internal static IDisposable TryAcquire(string key, string path)
    {
        uint offset = DeviceByte(key);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            if (TryByte(file, 0, false) && TryByte(file, offset, true))
                return file; // Closing this handle releases both ranges, including on process exit.
        }
        catch
        {
            file.Dispose();
            throw;
        }
        file.Dispose(); // Also rolls back the shared byte if the device was busy.
        return null;
    }
}
