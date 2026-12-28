using EmuWarden;

static class DeviceRangeLockChecks
{
    public static void Run()
    {
        string file = Path.Combine(Path.GetTempPath(), $"emuwarden-{Guid.NewGuid():N}.lock");
        try
        {
            using var updater = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            updater.Lock(0, 1); // Legacy maintenance takes byte 0 exclusively.
            try
            {
                using var blocked = DeviceRangeLock.TryAcquire("ld:0", file);
                if (blocked != null) throw new Exception("设备占用绕过全局锁");
            }
            finally { updater.Unlock(0, 1); }

            updater.Lock(2, 1); // Existing ld0 updater uses byte 2.
            try
            {
                using var busy = DeviceRangeLock.TryAcquire("ld:0", file);
                if (busy != null) throw new Exception("同台重复占用");
                using var free = DeviceRangeLock.TryAcquire("mumu:0", file);
                if (free == null) throw new Exception("独立设备被误拦");
            }
            finally { updater.Unlock(2, 1); }

            using var available = DeviceRangeLock.TryAcquire("ld:0", file);
            if (available == null) throw new Exception("上次未完整释放");
        }
        finally { File.Delete(file); }
    }
}
