using V2FlashL.Core;

namespace V2FlashL.Integration;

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
