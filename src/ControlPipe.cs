using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace EmuWarden;

sealed class ControlRequest
{
    public string op { get; set; }
    public string device { get; set; }
    public int owner_pid { get; set; }
    public string label { get; set; }
    public string request_id { get; set; }
    public string lease { get; set; }
    public string priority { get; set; }
    public string action { get; set; }
    public string token { get; set; }
    public bool start_if_off { get; set; } = true;
    public int wait_seconds { get; set; }
    public bool close { get; set; }
    public bool force { get; set; }
    public bool fresh { get; set; }
}

/// <summary>
/// EmuWarden v2 统一控制面命名管道：支持多并发、OS 级进程验证，以及高优抢占等耗时操作不卡死 UI。
/// </summary>
static class ControlPipe
{
    internal static string PipeName => AppPaths.Current.Scoped("EmuWarden.Control.v2");
    static readonly UTF8Encoding Utf8 = new(false, true);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

    internal static async Task Serve(DeviceManager manager, string name = null, CancellationToken stop = default)
    {
        name ??= PipeName;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(
                    name,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                _ = Task.Run(() => HandleClient(pipe, manager, stop), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                pipe?.Dispose();
                return;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log.Error("控制面监听异常", ex);
                await Task.Delay(500, stop).ConfigureAwait(false);
            }
        }
    }

    static async Task HandleClient(NamedPipeServerStream pipe, DeviceManager manager, CancellationToken stop)
    {
        bool kept = false;
        try
        {
            object response;
            try
            {
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var buf = new byte[16384];
                int total = 0, nl = -1;
                while (total < buf.Length && nl < 0)
                {
                    int got = await pipe.ReadAsync(buf.AsMemory(total), readTimeout.Token).ConfigureAwait(false);
                    if (got == 0) return;
                    nl = Array.IndexOf(buf, (byte)10, total, got);
                    total += got;
                }
                if (nl < 0) throw new InvalidDataException("控制请求过长");
                var req = JsonSerializer.Deserialize<ControlRequest>(Utf8.GetString(buf, 0, nl));
                if (req == null || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid))
                    throw new InvalidDataException("无法确认调用进程");

                var identity = IdentityResolver.FromPid(
                    (int)pid,
                    req.owner_pid,
                    manager.FindExplicitLeasesForLineage,
                    useProcessAsOwner: true);
                if (identity == null)
                    throw new InvalidDataException("调用进程身份校验失败");

                if (req.op != "witness")
                    response = Dispatch(manager, req, identity);
                else if (kept = await Witnesses.TryAccept(pipe, (int)pid, stop).ConfigureAwait(false))
                    return;
                else
                    response = new { ok = false, state = "not_needed", reason = "这个客户端的终端不需要证人" };
            }
            catch (Exception ex)
            {
                response = new { ok = false, state = "error", reason = ex.GetBaseException().Message };
            }

            try
            {
                using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                byte[] outBytes = Utf8.GetBytes(JsonSerializer.Serialize(response) + "\n");
                await pipe.WriteAsync(outBytes, writeTimeout.Token).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }
        finally
        {
            if (!kept) pipe.Dispose();
        }
    }

    internal static object Dispatch(DeviceManager mgr, ControlRequest req, ClientIdentity caller) => req.op switch
    {
        "status" => mgr.Status(req.device),
        "ld_inventory" => LdList(mgr, caller, req.fresh),
        "acquire" => mgr.Acquire(req.device, caller, req.label, req.request_id, req.priority, req.start_if_off, req.wait_seconds),
        "release" => mgr.Release(req.device, req.lease, caller, req.close),
        "heartbeat" => mgr.Heartbeat(req.device, req.lease, caller),
        "power" => mgr.Power(req.device, req.action, caller, req.force),
        "read_begin" => mgr.ReadBegin(req.device, caller, req.label ?? "读屏辅助"),
        "read_end" => mgr.ReadEnd(req.device, req.token),
        "force_release" => ForceRelease(mgr, req.device, caller),
        "human_hold" => HumanHold(mgr, req.device, caller),
        _ => new { ok = false, state = "invalid", reason = "未知控制指令：" + req.op },
    };

    static object LdList(DeviceManager mgr, ClientIdentity caller, bool fresh)
    {
        var answer = mgr.Ld.Query($"控制管道 PID {caller.ClientStamp?.Pid}", fresh);
        if (answer.Error != null) return Reply.Fail("inventory_unavailable", answer.Error);
        return new { ok = true, text = answer.Text };
    }

    static object ForceRelease(DeviceManager mgr, string device, ClientIdentity caller)
    {
        if (string.IsNullOrEmpty(device)) return new { ok = false, state = "invalid", reason = "缺少设备编号" };
        mgr.ForceRelease(device, caller);
        return new { ok = true, state = "released", device };
    }

    static object HumanHold(DeviceManager mgr, string device, ClientIdentity caller)
    {
        if (string.IsNullOrEmpty(device)) return new { ok = false, state = "invalid", reason = "缺少设备编号" };
        return mgr.HoldForUser(device, caller);
    }
}
