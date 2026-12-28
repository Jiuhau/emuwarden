namespace EmuWarden;

/// <summary>进程时间戳（PID + 创建时间），防 PID 复用误认。</summary>
sealed record ProcessStamp(int Pid, long Birth)
{
    internal static ProcessStamp Of(int pid)
    {
        if (pid <= 4) return null;
        var proc = ProcInfo.Read(pid, deep: false);
        return proc?.CreateTime > 0 ? new(pid, proc.CreateTime) : null;
    }

    internal static bool IsAlive(ProcessStamp p, Func<int, ProcessStamp> probe = null)
    {
        if (p == null || p.Pid <= 4) return false;
        var now = (probe ?? Of)(p.Pid);
        if (now != null) return now == p;
        // 权限受限时进程可能仍活着，不能当已退出
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(p.Pid);
            return !proc.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}

/// <summary>进程链名下的一份显式领用。一个进程可以同时领多台。</summary>
/// <param name="HolderToken">这台占用者身上记的凭证：领了一台的进程顺手占下的另一台，记的是领的那台的。</param>
sealed record ExplicitLease(string DeviceKey, string Token, string HolderToken, string Label, bool IsUpdate, ProcessStamp Owner);

/// <summary>
/// 统一身份凭证。
/// 解析优先级：显式租约凭证 > Herdr 窗口 > 独立脚本 > 内部进程 > 手动/未知。
/// </summary>
sealed class ClientIdentity
{
    public ActorKind Kind { get; init; }
    public string ActorKey { get; init; }
    public string DisplayName { get; init; }
    public string Pane { get; init; }
    public string Place { get; init; }
    public string ViaScript { get; init; }
    public long ScriptBirth { get; init; }
    public ProcessStamp ClientStamp { get; init; }
    public ProcessStamp OwnerStamp { get; init; }
    public ProcessStamp AiClientStamp { get; init; }
    public string ExplicitLeaseToken { get; init; }
    public bool IsUpdatePriority { get; init; }
    public bool IsInternal { get; init; }
    public ProcessStamp[] Lineage { get; init; } = Array.Empty<ProcessStamp>();
    public string ChainText { get; init; }
    /// <summary>进程链名下的全部领用；上面的凭证字段取其中一份。</summary>
    public ExplicitLease[] Leases { get; init; } = Array.Empty<ExplicitLease>();
    /// <summary>不看领用时认出的客户端类型。</summary>
    public ActorKind ChainKind { get; init; }

    public bool Holds(string token) =>
        token == ExplicitLeaseToken || Leases.Any(l => l.Token == token || l.HolderToken == token);

    /// <summary>操作某台时用那台的领用（名称、优先级、所有者）；没领这台就保持原样。</summary>
    public ClientIdentity For(string deviceKey)
    {
        var lease = Leases.FirstOrDefault(l => l.DeviceKey == deviceKey);
        return lease == null || lease.Token == ExplicitLeaseToken ? this : With(lease);
    }

    public ClientIdentity With(ExplicitLease lease) => new()
    {
        Kind = lease.IsUpdate ? ActorKind.Script : ChainKind,
        ActorKey = "lease:" + lease.Token,
        DisplayName = lease.Label,
        Pane = Pane,
        Place = Place,
        ViaScript = ViaScript,
        ScriptBirth = ScriptBirth,
        ClientStamp = ClientStamp,
        OwnerStamp = lease.Owner,
        AiClientStamp = AiClientStamp,
        ExplicitLeaseToken = lease.Token,
        IsUpdatePriority = lease.IsUpdate,
        Lineage = Lineage,
        ChainText = ChainText,
        Leases = Leases,
        ChainKind = ChainKind,
    };

    public Color Color => Theme.Of(Kind);

    public string FormatWho()
    {
        if (ExplicitLeaseToken != null && !string.IsNullOrWhiteSpace(DisplayName))
        {
            string win = HerdrNames.Get(Pane);
            return win != null ? $"「{win}」{DisplayName}" : DisplayName;
        }
        string paneName = HerdrNames.Get(Pane);
        if (paneName != null)
        {
            if (IsAiKind(Kind)) return $"{KindDisplay(Kind)}「{paneName}」";
            return Kind == ActorKind.Script && ViaScript != null
                ? $"「{paneName}」的脚本 {ViaScript}"
                : $"「{paneName}」{DisplayName}";
        }
        if (Kind == ActorKind.Claude && AiClientStamp != null &&
            ClaudeSessions.Get(AiClientStamp.Pid) is { UserNamed: true, Name: { Length: > 0 } cname })
            return $"Claude「{cname}」";
        return !string.IsNullOrEmpty(Place) ? $"{DisplayName}（{Place}）" : DisplayName;
    }

    public static bool IsAiKind(ActorKind k) =>
        k is ActorKind.Claude or ActorKind.Codex or ActorKind.Dsh or ActorKind.Agy or ActorKind.Kimi or ActorKind.Remote;

    public static string KindDisplay(ActorKind k) => k switch
    {
        ActorKind.Claude => "Claude",
        ActorKind.Codex => "Codex",
        ActorKind.Dsh => "dsh",
        ActorKind.Agy => "agy",
        ActorKind.Kimi => "Kimi",
        ActorKind.Remote => "Mac 远程(SSH)",
        _ => "AI",
    };
}

static class IdentityResolver
{
    static readonly int SelfPid = Environment.ProcessId;

    static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "svchost.exe", "services.exe", "wininit.exe", "winlogon.exe",
        "taskeng.exe", "taskhostw.exe", "conhost.exe", "windowsterminal.exe", "herdr.exe",
    };

    internal static bool IsSharedHost(string name) => SharedHosts.Contains(name ?? "");

    /// <summary>从客户端 PID（例如连接 5037 网关或命名管道的进程）解析完整身份。</summary>
    public static ClientIdentity FromPid(
        int clientPid,
        int explicitOwnerPid = 0,
        Func<ProcessStamp[], ExplicitLease[]> findExplicitLeases = null,
        bool useProcessAsOwner = false)
    {
        var first = ProcInfo.Read(clientPid, deep: true);
        if (first == null || first.CreateTime <= 0) return null;
        var chain = ProcInfo.Chain(first, 48);
        return FromChain(chain, explicitOwnerPid, findExplicitLeases, useProcessAsOwner);
    }

    public static ClientIdentity FromChain(
        List<ProcInfo> chain,
        int explicitOwnerPid = 0,
        Func<ProcessStamp[], ExplicitLease[]> findExplicitLeases = null,
        bool useProcessAsOwner = false)
    {
        if (chain == null || chain.Count == 0) return null;
        // 派活宿主代起的终端先接回它的 AI 客户端下面，之后和原生子进程一样判断
        chain = Witnesses.Reattach(chain);
        var first = chain[0];
        var lineage = chain.Where(p => p.CreateTime > 0).Select(p => new ProcessStamp(p.Pid, p.CreateTime)).ToArray();

        bool isSelf = chain.Exists(p => p.Pid == SelfPid);
        bool isEmuSelf = chain.Exists(p => Classifier.IsEmulatorSelf(p.Name));
        if (isSelf || isEmuSelf)
        {
            return new ClientIdentity
            {
                Kind = ActorKind.Other,
                ActorKey = isSelf ? "internal:emuwarden" : "internal:emulator",
                DisplayName = isSelf ? "EmuWarden" : "模拟器自身",
                ClientStamp = new(first.Pid, first.CreateTime),
                OwnerStamp = new(first.Pid, first.CreateTime),
                IsInternal = true,
                Lineage = lineage,
                ChainText = string.Join(" ← ", chain.Select(p => p.ToString())),
            };
        }

        // 1. 尝试识别最上层 AI/脚本
        var actor = Classifier.Identify(chain);
        long scriptBirth = actor.Via == null ? 0 : chain.FirstOrDefault(p =>
            p.CmdLine?.Contains(actor.Via, StringComparison.OrdinalIgnoreCase) == true)?.CreateTime ?? 0;
        string pane = HerdrNames.PaneOf(chain);
        string cwd = first.Cwd ?? (chain.Count > 1 ? ProcInfo.Read(chain[1].Pid, deep: true)?.Cwd : null);
        string place = Classifier.ShortPlace(cwd);
        var aiProc = ClientIdentity.IsAiKind(actor.Kind) && actor.Pid > 0 ? chain.FirstOrDefault(p => p.Pid == actor.Pid) : null;
        var aiStamp = aiProc?.CreateTime > 0 ? new ProcessStamp(aiProc.Pid, aiProc.CreateTime) : null;

        // 确定所有者进程：如果调用方显式指定了 owner_pid，核验在进程链内且不越过公共宿主和 AI 进程
        var host = explicitOwnerPid == 0 ? first : chain.FirstOrDefault(p => p.Pid == explicitOwnerPid);
        if (host != null && host != first)
        {
            int hostIdx = chain.FindIndex(p => p.Pid == host.Pid);
            int aiIdx = aiProc != null ? chain.FindIndex(p => p.Pid == aiProc.Pid) : -1;
            if (SharedHosts.Contains(host.Name ?? "") || (aiIdx >= 0 && hostIdx > aiIdx))
                host = null;
        }
        if (host == null) return null;

        // 2. 检查是否匹配已登记的显式租约凭证（进程链中包含 OwnerStamp）
        // 即使进程链上游是 Claude/Codex 窗口，只要持有了显式租约凭证（尤其是高优更新任务），凭证身份优先！
        var leases = findExplicitLeases?.Invoke(lineage);
        if (leases is { Length: > 0 })
        {
            return new ClientIdentity
            {
                ChainKind = actor.Kind,
                Pane = pane,
                Place = place,
                ViaScript = actor.Via,
                ScriptBirth = scriptBirth,
                ClientStamp = new(first.Pid, first.CreateTime),
                AiClientStamp = aiStamp,
                Lineage = lineage,
                ChainText = string.Join(" ← ", chain.Select(p => p.ToString())),
                Leases = leases,
            }.With(leases[0]);
        }

        // 3. 按 Herdr 面板 / AI 客户端 / 独立脚本确定唯一 ActorKey
        string key = actor.Key;
        if (pane != null && ClientIdentity.IsAiKind(actor.Kind))
        {
            // 同一个 Herdr 面板里的同一个 AI 客户端共享面板身份，避免重连/子 shell 重复记名
            key = $"{actor.Kind.ToString().ToLowerInvariant()}:pane:{pane}";
        }

        var hostStamp = new ProcessStamp(host.Pid, host.CreateTime);
        return new ClientIdentity
        {
            Kind = actor.Kind,
            ChainKind = actor.Kind,
            ActorKey = key,
            DisplayName = actor.Name,
            Pane = pane,
            Place = place,
            ViaScript = actor.Via,
            ScriptBirth = scriptBirth,
            ClientStamp = new(first.Pid, first.CreateTime),
            OwnerStamp = useProcessAsOwner ? hostStamp : (aiStamp ?? hostStamp),
            AiClientStamp = aiStamp,
            Lineage = lineage,
            ChainText = string.Join(" ← ", chain.Select(p => p.ToString())),
        };
    }
}
