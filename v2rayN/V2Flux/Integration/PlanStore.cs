using V2Flux.Core;

namespace V2Flux.Integration;

public sealed class PlanState
{
    public required BridgePlan Plan { get; set; }
    public bool IsAdapted { get; internal set; }
    public ConvertedRules Converted { get; set; } = new([], new ConversionReport());
    public List<string> ServerDomainsOrIps { get; set; } = [];

    /// <summary>
    /// Random per-run Mihomo controller secret. Never persisted or logged.
    /// </summary>
    public string? ControllerSecret { get; set; }

    /// <summary>Controller port baked into this plan's generated Mihomo config.</summary>
    public int ControllerPort { get; set; }

    /// <summary>Fingerprint of the TUN settings used for the running configuration.</summary>
    public string? TunFingerprint { get; set; }

    /// <summary>Routing mode of the running configuration (Global/Rule).</summary>
    public string? Mode { get; set; }

    /// <summary>
    /// Exact adapted Xray JSON generated for this plan. Kept in memory so the UI
    /// can display the configuration that was actually loaded by Xray.
    /// </summary>
    public string? AdaptedXrayJson { get; set; }

    /// <summary>
    /// Exact Mihomo YAML handed to the core (start file, profile hot-switch or
    /// hot-reload). Kept in memory because the on-disk configPre.json becomes
    /// stale after PUT /configs hot-reload.
    /// </summary>
    public string? GeneratedMihomoYaml { get; set; }

    /// <summary>When the promoted pair was confirmed running (both core configs loaded).</summary>
    public DateTimeOffset LoadedAtUtc { get; set; }

    /// <summary>When Mihomo received a newer config via hot-reload, if it happened after start.</summary>
    public DateTimeOffset? MihomoReloadedAtUtc { get; set; }

    /// <summary>True when the running Mihomo received this YAML via hot-reload after start.</summary>
    public bool MihomoHotReloaded { get; set; }

    /// <summary>Remarks of the managed profile that produced this plan (display only).</summary>
    public string? ProfileName { get; set; }

    /// <summary>
    /// Hash of the semantically relevant inputs (rules, mode, TUN, user/global
    /// rules, server domains, source profile). Used to skip a redundant reload
    /// that would otherwise run a profile hot-switch for an identical config.
    /// </summary>
    public string? ConfigSemanticHash { get; set; }
}

public sealed class PlanStore
{
    private sealed record Entry(string MainId, string PreId, PlanState State);

    private Entry? _candidate;
    // Context building happens outside CoreManager's lifecycle gate. A later
    // context may replace the candidate but not the config already being started.
    private Entry? _prepared;
    private PlanState? _running;
    internal object SyncRoot { get; } = new();
    public static PlanStore Instance { get; } = new();

    public void Set(string mainId, string preId, PlanState state)
    {
        lock (SyncRoot) _candidate = new(mainId, preId, state);
    }

    public bool TryGet(string id, out PlanState state)
    {
        lock (SyncRoot)
        {
            state = _candidate?.State!;
            return _candidate != null && (id == _candidate.MainId || id == _candidate.PreId);
        }
    }

    public bool TryGet(int bridgePort, out PlanState state)
    {
        lock (SyncRoot)
        {
            state = _candidate?.State!;
            return state != null && state.Plan.BridgePort == bridgePort;
        }
    }

    internal void MarkPrepared(PlanState state)
    {
        lock (SyncRoot)
        {
            if (_candidate?.State != state) throw new InvalidOperationException("Mihomo candidate changed during generation.");
            _prepared = _candidate;
        }
    }

    internal bool TryPromote(string preId, int bridgePort, out PlanState state)
    {
        lock (SyncRoot)
        {
            state = _prepared?.State!;
            if (_prepared is null || state.Plan.BridgePort != bridgePort ||
                (!string.IsNullOrEmpty(preId) && preId != _prepared.PreId) || !state.IsAdapted || state.ControllerPort <= 0)
            {
                return false;
            }

            InvalidateRunning();
            _running = state;
            if (ReferenceEquals(_candidate, _prepared)) _candidate = null;
            _prepared = null;
            return true;
        }
    }

    internal void DiscardCandidate(string? preId, int bridgePort)
    {
        lock (SyncRoot)
        {
            if (_prepared is null) return;
            var matches = (!string.IsNullOrEmpty(preId) && _prepared.PreId == preId)
                || _prepared.State.Plan.BridgePort == bridgePort;
            if (!matches) return;
            if (ReferenceEquals(_candidate, _prepared)) _candidate = null;
            _prepared = null;
        }
    }

    internal bool TryGetRunning(out PlanState state)
    {
        lock (SyncRoot)
        {
            state = _running!;
            return state != null;
        }
    }

    internal void InvalidateRunning()
    {
        lock (SyncRoot)
        {
            if (_running is not { } state) return;
            state.ControllerSecret = null;
            state.IsAdapted = false;
            _running = null;
        }
    }

    public void Clear()
    {
        lock (SyncRoot)
        {
            InvalidateRunning();
            _candidate = null;
            _prepared = null;
        }
    }
}
