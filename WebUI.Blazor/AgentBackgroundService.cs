namespace WebUI.Blazor;

using Agent.Construction;
using Agent.Core;
using Agent.Core.Runtime;
using Agent.Planning;
using Agent.Planning.Goals;
using Agent.Tools;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Channels;
using WebUI.Blazor.Dashboard;
using WebUI.Blazor.Options;

/// <summary>
/// Hosted service that owns the agent loop.
/// (see class header in original for phase notes)
///
/// Sprint 18:
///   - SendEmergencyStop(): dispatches {action:"stop"} to Node.js on goal set/cancel to
///     abort in-progress mine/wander loops (fire-and-forget: resolves "leo stop" not working).
///   - DispatchActionsAsync: MinReplanIntervalSeconds (2s) guard prevents replanning at CPU
///     speed under the fire-and-forget tool architecture (resolves 3x/sec replan storm).
///
/// Sprint 25:
///   - P0-D: ConcurrentDictionary&lt;Guid, PendingAction&gt; tracks dispatched action lifecycle.
///     Replaces implicit "dispatched = done" assumption. Timeout sweep catches orphans.
///
/// Sprint 36:
///   - P0-A: TryInterruptOnDamageAsync: ClearAndEnqueueAsync replaces the separate
///     SendEmergencyStop() + ClearAndEnqueue() pattern to ensure stop reaches JS before
///     the queue is cleared and new actions are dispatched.
/// </summary>
public sealed class AgentBackgroundService(
    IWorldAdapter worldAdapter,
    IToolCaller toolCaller,
    ILogger<AgentBackgroundService> logger,
    IPlanner planner,
    IHubContext<AgentHub>? hubContext = null,
    GoalFactory? goalFactory = null,
    IChatInterpreter? chatInterpreter = null,
    string botName = "AgentBot",
    int maxConsecutiveFailures = 3,
    IAgentJournal? journal = null,
    Logging.IChatLogger? chatLogger = null,
    IActivityLog? activityLog = null,
    TimeSpan[]? reconnectDelays = null,
    IReplanGovernor? replanGovernor = null,
    ITimeProvider? timeProvider = null,
    // Sprint 39 P1-C: IntentManager maps IntentDraft → GoalRequest for HandleChatEventAsync.
    IntentManager? intentManager = null,
    // Sprint 39 P1: LLM evaluator for observation-driven replanning.
    ILlmEvaluator? llmEvaluator = null,
    // Sprint 52: ChatHistory for recording bot responses so conversational context
    // flows into the LLM system prompt on subsequent turns.
    ChatHistory? chatHistory = null,
    // Recent places the bot mined, placed, died at, or started a build at, for "where were you last?".
    RecentPlaces? recentPlaces = null,
    // Sprint 54 (TSK-0203): IMemoryGateway for cross-session fact persistence and recall.
    IMemoryGateway? memoryGateway = null,
    // Sprint 52: max concurrent PlaceBlock dispatches per cycle (configurable via appsettings).
    int maxConcurrentPlaceBlock = 8,
    // Sprint 54 (TSK-0199): max character length for chat responses before splitting.
    int chatMaxResponseLength = 500,
    // Sprint 56 (TSK-0286): Safety options with configurable DeniedCommands.
    IOptions<SafetyOptions>? safetyOptions = null,
    // Sprint 58 (TSK-0309): WorldModel for predict-before-dispatch and reconcile-after-completion.
    IWorldModel? worldModel = null) : BackgroundService
{
    // Sprint 1b: default exponential backoff delays
    private static readonly TimeSpan[] DefaultReconnectDelays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
         TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(32)];

    /// <summary>Per-action timeout in seconds. 0 = no timeout.</summary>
    private const int DefaultActionTimeoutSeconds = 30;

    /// <summary>
    /// Sprint 41: Per-tool action timeout overrides (seconds).
    /// PlaceBlock should fail fast — if a block can't be placed within 5 seconds
    /// (pathfinding + reference check + place), something is wrong. Don't wait 30s.
    /// Tools not listed here use <see cref="DefaultActionTimeoutSeconds"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> ToolTimeoutOverrides =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        // Sprint 56 (TSK-0270): increased from 5s to 15s. Pathfinding alone takes
        // 2-5s per block. With sequential adapter queue processing, the total
        // round-trip (dispatch → navigate → place → blockPlaced event → C#) can
        // easily exceed 5s for any block more than a few blocks away from the bot.
        ["place"] = 15,
        // Sprint 54 (TSK-0221): GetStatus used to default to 30s. A timed-out GetStatus
        // blocks the stale-inventory guard, causing the agent to operate on stale inventory
        // for the full 30s. 10s is plenty for a StatusEvent round-trip; if the adapter
        // can't respond in 10s it's probably overwhelmed, and we should proceed anyway.
        ["GetStatus"] = 10,
        ["Status"] = 10,
        ["MoveTo"]     = 10,
        ["Wander"]     = 15,
        // Sprint 44 council: SmeltItem timeout must be longer than JS adapter's SMELT_TIMEOUT_MS (40s)
        ["SmeltItem"]  = 45,
        // Sprint 58 Wave D (TSK-0332): MineBlock defaulted to 30s (DefaultActionTimeoutSeconds).
        // Most mine actions complete in 2-5s. A shorter timeout lets the agent fail faster
        // and retry, avoiding full 30s stalls on blocked/unreachable blocks.
        ["mine"]       = 15,
    };

    /// <summary>
    /// Gets the effective timeout in seconds for a given tool name.
    /// Uses the per-tool override if defined, otherwise falls back to the default.
    /// </summary>
    private static int GetActionTimeoutSeconds(string toolName) =>
        ToolTimeoutOverrides.TryGetValue(toolName, out var t) ? t : DefaultActionTimeoutSeconds;

    /// <summary>
    /// Returns the canonical item ID only when the LLM-provided name resolves exactly to a known item; fuzzy or
    /// unknown names return null so a drop never targets an unintended item.
    /// </summary>
    private static string? ResolveExactItemId(string? rawItem)
    {
        if (string.IsNullOrWhiteSpace(rawItem))
            return null;

        var normalized = rawItem.Trim().Replace(' ', '_');
        var candidates = new[] { normalized, normalized.EndsWith('s') ? normalized[..^1] : normalized };
        foreach (var candidate in candidates)
        {
            var resolved = ChatInterpreter.ResolveItem(candidate);
            if (AliasRegistry.TryResolve(resolved, out var canonical) && canonical == resolved)
                return resolved;
        }

        return null;
    }

    /// <summary>
    /// Minimum flat area (in cells) for a FlatAreaFoundEvent to trigger auto build-origin
    /// assignment. 25 = a 5x5 footprint — the smallest structure the HTN library can build.
    /// </summary>
    private const int MinUsableFlatArea = 25;

    /// <summary>Seconds of inactivity before a stall warning fires.</summary>
    private const int StallWarningSeconds = 10;

    /// <summary>Minimum seconds between consecutive stall warnings for the same goal.</summary>
    private const int StallWarningSuppressSeconds = 30;

    /// <summary>
    /// Sprint 22 P0: health (hearts) below which the agent issues an emergency GetStatus
    /// to assess drowning or critical-damage state. 6 = 3 hearts.
    /// </summary>
    private const int HealthCriticalThreshold = 6;

    /// <summary>
    /// Minimum seconds between successive replans.
    /// Sprint 18: tools dispatch fire-and-forget to Node.js; without this guard the planner
    /// runs at CPU speed (every 50–300 ms) before Node.js executes any action.
    /// </summary>
    private const int MinReplanIntervalSeconds = 2;

    /// <summary>
    /// Sprint 23 P0-A: minimum seconds between successive damage-interrupt triggers.
    /// Prevents queue flooding when the bot takes repeated rapid damage (e.g. drowning, lava).
    /// </summary>
    private const int DamageInterruptCooldownSeconds = 3;

    private const string EmergencyStopActionName = "StopNow";

    /// <summary>
    /// Sprint 23 P1-B: minimum seconds between passive health-critical GetStatus enqueues.
    /// Distinct from <see cref="DamageInterruptCooldownSeconds"/>: this gate applies to the
    /// non-interrupt path (health below threshold without a detected delta event).
    /// </summary>
    private const int HealthCheckCooldownSeconds = 2;

    /// <summary>
    /// Sprint 60 (TSK-0345): Minimum time since the last meaningful event before allowing
    /// replanning. If events (BlockMined, ItemCollected, Status, etc.) arrived within this
    /// window, the previous plan's actions are still being processed — skip replanning
    /// to prevent flooding the adapter with duplicate actions.
    /// </summary>
    private static readonly TimeSpan EventSettleTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Sprint 60 (TSK-0345): Maximum time to wait for in-flight action results before
    /// forcing a replan. Prevents indefinite stall when events are lost.
    /// </summary>
    private static readonly TimeSpan MaxPostDispatchSettle = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Sprint 57 (TSK-0302): Minimum seconds between periodic background inventory syncs.
    /// The agent relies entirely on explicit GetStatus for inventory updates. Without
    /// periodic sync, inventory can silently drift (codesmell #4). This interval
    /// ensures periodic refresh even when no goal triggers a GetStatus.
    /// </summary>
    private static readonly TimeSpan InventorySyncInterval = TimeSpan.FromSeconds(30);

    private readonly TimeSpan[] _reconnectDelays = reconnectDelays ?? DefaultReconnectDelays;

    private readonly ActionQueue _queue = new();
    private readonly WorldStateProjector _projector = new(message => logger.LogDebug("{Message}", message));
    private readonly IAgentJournal? _journal = journal;
    private readonly Logging.IChatLogger? _chatLogger = chatLogger;
    private readonly ChatHistory? _chatHistory = chatHistory;
    private readonly RecentPlaces? _recentPlaces = recentPlaces;
    // Sprint 54 (TSK-0203): memory gateway for cross-session fact persistence.
    private readonly IMemoryGateway? _memoryGateway = memoryGateway;
    // Sprint 58 (TSK-0309): WorldModel for predict-before-dispatch.
    private readonly IWorldModel? _worldModel = worldModel;
    private readonly ITimeProvider _timeProvider = timeProvider ?? SystemTimeProvider.Instance;
    // Sprint 39 P1-C: maps IntentDraft → GoalRequest in HandleChatEventAsync.
    private readonly IntentManager? _intentManager = intentManager;
    // Sprint 39 P1+P2: LLM evaluator for observation-driven replanning.
    private readonly ILlmEvaluator? _llmEvaluator = llmEvaluator;
    // Sprint 52: max concurrent PlaceBlock dispatches per cycle.
    private readonly int _maxConcurrentPlaceBlock = maxConcurrentPlaceBlock;
    // Sprint 54 (TSK-0199): max character length for chat responses before splitting.
    private readonly int _chatMaxResponseLength = chatMaxResponseLength is > 0 and < 240 ? chatMaxResponseLength : 240;

    private readonly Channel<string> _gameErrors =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true });

    // Sprint 1a: chat events written here by ProcessEventsAsync; ChatConsumerAsync reads them
    private readonly Channel<WorldEvent> _chatChannel =
        Channel.CreateUnbounded<WorldEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    private readonly List<ActionData> _pendingActions = [];
    private readonly object _pendingLock = new();

    // Sprint 25 P0-D: action correlation — tracks dispatched actions awaiting adapter result events.
    // Key = correlationId (Guid generated at dispatch time). Value = PendingAction with lifecycle state.
    private readonly ConcurrentDictionary<Guid, PendingAction> _correlatedActions = new();

    // Sprint 42 (TSK-0075): PlaceBlock build context by correlationId.
    // Stores the blueprint ID and block index so the BlockPlacedEvent handler can
    // advance the build checkpoint on confirmed placement (not on fire-and-forget dispatch).
    private const string PlaceBlockToolName = "PlaceBlock";
    private readonly ConcurrentDictionary<Guid, (string BlueprintId, int BlockIndex)> _placeBlockContexts = new();

    // Sprint 38 P3 / Sprint 39 D-S38-04: accumulate ActionOutcomes per dispatch cycle for
    // observation-driven replanning. ConcurrentQueue is safe for concurrent Enqueue from
    // DispatchActionsAsync and Clear from SetGoal/plan generation without an extra lock.
    // Cleared when a new plan is generated or when a new goal is set.
    // Read by ILlmEvaluator (Sprint 39).
    private readonly ConcurrentQueue<ActionOutcome> _cycleOutcomes = new();

    // Sprint 55 (TSK-0155): snapshot of world state before dispatching the current
    // action. Used to compute WorldStateDiff after the action completes, enabling
    // the observe→compare→evaluate replan loop.
    private WorldState? _preDispatchSnapshot;
    // Sprint 58 (TSK-0309): prediction from WorldModel.Predict before dispatch.
    // Used to enrich WorldStateDiff.expectedGained/expectedLost for fire-and-forget
    // tools (MineBlock, PlaceBlock, Wander) whose ActionOutcome.Effects are empty.
    private PredictionState? _preDispatchPrediction;

    private volatile WorldState _worldState = new();
    private IGoal? _currentGoal;
    private Position? _lastDeath, _buildSite;
    private IGoal? _interrupted;
    private bool _awaitingRespawn, _awaitingInventory;
    private DateTimeOffset? _previousDeath;
    private bool _repeatDeath;
    private int _consecutiveFailures;
    // Sprint 57 Wave D: tracks consecutive LLM evaluator non-success results.
    // Escalates to Error + governor stall after 3 consecutive failures
    // (parse failures, provider errors, null responses). Reset on success.
    // Sprint 58 Wave C (TSK-0325): circuit breaker — after 3 consecutive failures,
    // suppress further evaluator calls for a cooldown period instead of resetting
    // to 0 (which created an infinite fail→log→reset→fail cycle).
    private int _consecutiveLlmEvalFailures;
    private DateTimeOffset _llmEvalSuppressUntil = DateTimeOffset.MinValue;
    private static readonly TimeSpan LlmEvalCooldown = TimeSpan.FromSeconds(60);
    private FailureReason? _lastFailureReason;
    private bool _actionDispatchedThisCycle;
    // Sprint 20: inventory sum snapshot for progress-based stagnation detection.
    private int _cycleInventorySnapshot = -1;
    // Sprint 51: count of confirmed block placements in the current cycle.
    private int _blocksPlacedThisCycle;

    // Sprint 60 (TSK-0345): tracks when the last meaningful world event arrived.
    // Used by the replan flood guard to avoid creating new plans while the adapter
    // is still processing the previous plan's actions.
    private DateTimeOffset _lastMeaningfulEventAt = DateTimeOffset.MinValue;

    // Sprint 4a: connection status for SignalR push; D2: "reconnecting" broadcast
    private string _connectionStatus = "disconnected";

    // Sprint 12: tracks the name of the most-recently abandoned goal.
    private string? _lastAbandonedGoalName;

    // Sprint 13: tracks the goal name for which recovery was last attempted.
    private string? _lastRecoveredGoalName;

    // Sprint 15 P1: stall detection — tracks when an action was last dispatched.
    private DateTimeOffset _lastActionDispatchedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStallWarnedAt = DateTimeOffset.MinValue;

    // Sprint 18: minimum replan interval guard — companion to MinReplanIntervalSeconds.
    private DateTimeOffset _lastReplanAt = DateTimeOffset.MinValue;

    // Sprint 23 P0-A: previous health for damage-delta computation.
    // -1 = uninitialized (first HealthEvent after SetGoal or startup sets the baseline without triggering an interrupt).
    private int _previousHealth = -1;
    // Sprint 23 P0-A: rate-limit timestamp for the damage interrupt path.
    private DateTimeOffset _lastDamageInterruptAt = DateTimeOffset.MinValue;
    // Sprint 23 P1-B: rate-limit timestamp for the passive health-critical GetStatus enqueue.
    // Updated both by the passive check and by the damage interrupt path (D-6 resolution).
    private DateTimeOffset _lastHealthStatusEnqueuedAt = DateTimeOffset.MinValue;

    // Sprint 37: tracks consecutive FindFlatArea scans that returned area=0.
    // Reset to 0 whenever a valid flat area (area >= MinUsableFlatArea) is found,
    // or when a new goal is set.
    private int _consecutiveZeroAreaScans;

    // Sprint 54 (TSK-0221): tracks consecutive GetStatus timeouts.
    // After 2 consecutive timeouts, IsInventoryStale is cleared so the agent
    // proceeds instead of blocking indefinitely on an unresponsive adapter.
    private int _consecutiveGetStatusTimeouts;
    private DateTimeOffset _nextAutonomousShelterAt = DateTimeOffset.MinValue;
    private DateTimeOffset _playerPriorityUntil = DateTimeOffset.MinValue;

    // Sprint 54 (TSK-0226): per-block consecutive place timeout counts.
    // Key: blockIndex. After MaxConsecutivePlaceTimeouts, the block is auto-skipped.
    private readonly ConcurrentDictionary<int, int> _blockTimeoutCounts = new();
    private const int MaxConsecutivePlaceTimeouts = 3;

    // Cooldown so repeated empty searches for one block produce a single substitute offer.
    private const int SubstituteOfferCooldownSeconds = 60;
    // Keeps the offer under Minecraft's chat length limit.
    private const int MaxSubstituteOffers = 3;
    private string? _lastSubstituteOfferBlock;
    private DateTimeOffset _lastSubstituteOfferAt = DateTimeOffset.MinValue;

    // Spatial recovery: an empty mine triggers up to this many scans per block before the
    // substitute offer. Any successful mine clears the counts, since that is progress.
    private const int MaxScanRecoveriesPerBlock = 2;
    private const int ScanRecoveryRadius = 64;
    /// <summary>Blocks mined when a gather names coordinates but no count.</summary>
    private const int LocatedGatherDefaultCount = 1;
    private readonly Dictionary<string, int> _scanRecoveryCounts = new(StringComparer.OrdinalIgnoreCase);
    private BlockNotFoundEvent? _pendingScanRecovery;

    // Sprint 40 P0-B: CancellationTokenSource for the active connection, used to
    // force reconnection when a KickedEvent is received (the WebSocket stays alive
    // but the Mineflayer bot is dead). Set by ExecuteAsync, read by ProcessEventsAsync.
    private CancellationTokenSource? _connectionCts;

    public WorldState WorldState => _worldState;
    public IGoal? CurrentGoal => _currentGoal;
    public int ConsecutiveFailures => _consecutiveFailures;

    // ── Public control API ────────────────────────────────────────────────────

    public void Enqueue(ActionData action) => _queue.Enqueue(action);

    public void SetGoal(IGoal goal)
    {
        // Sprint 18 note: SendEmergencyStop() is intentionally NOT called here.
        // SetGoal() is called both by user-goal-change paths AND directly from
        // TryCreateGoalFromChatAsync (new goal without explicit cancel). Calling stop
        // in SetGoal() interferes with integration tests that use adapter.SentActions
        // as a proxy signal. Emergency stop fires from CancelGoal() and
        // TryCompleteCurrentGoalFromWorldUpdate() where it is unambiguously correct.

        var resuming = ReferenceEquals(goal, _interrupted);
        _interrupted = null;
        if (!resuming && goal is IBuildGoal build)
        {
            _buildSite = BuildSnapshot.Capture(build, _worldState)?.From ?? _worldState.Position;
            _recentPlaces?.Record("build site", _buildSite, _timeProvider.UtcNow);
        }
        _currentGoal = goal;
        _currentGoal.FailureReason = null;
        _queue.Clear();
        _consecutiveFailures = 0;
        _lastFailureReason = null;
        // Sprint 12: reset so DispatchActionsAsync can plan immediately.
        _actionDispatchedThisCycle = false;
        // Sprint 12: clear recovery guard — this is a fresh goal, not a retry.
        _lastAbandonedGoalName = null;
        // Sprint 13: clear recovery-rate guard so recovery can run for the new goal.
        _lastRecoveredGoalName = null;
        // Sprint 15 P1: reset stall clock for the new goal.
        _lastActionDispatchedAt = _timeProvider.UtcNow;
        _lastStallWarnedAt = DateTimeOffset.MinValue;
        // Sprint 18: reset replan timer so the first plan fires without waiting.
        _lastReplanAt = DateTimeOffset.MinValue;
        // Sprint 19: reset governor for the new goal.
        replanGovernor?.Reset();
        // Sprint 20: reset inventory snapshot so the first cycle measures from scratch.
        _cycleInventorySnapshot = -1;
        // Sprint 21 P0-A: mark inventory as potentially stale so GenericGatherGoal.IsComplete
        // won't false-complete on stale inventory (e.g. after admin /clear). Cleared by
        // WorldStateProjector.ApplyStatus when a fresh StatusEvent arrives via GetStatus.
        // Sprint 60 Wave D (TSK-0302): also clear the timestamp-based freshness tracker.
        _worldState = _worldState.With(b => b
            .SetInventoryStale(true)
            .SetLastFreshInventoryAt(null));
        // Sprint 23 P0-A/P1-B: reset health-damage tracking for new goal.
        // D-7 resolution: -1 forces re-initialization on the first HealthEvent so we never
        // compute a spurious damage delta from stale inter-goal state.
        _previousHealth = -1;
        _lastDamageInterruptAt = DateTimeOffset.MinValue;
        _lastHealthStatusEnqueuedAt = DateTimeOffset.MinValue;
        lock (_pendingLock) _pendingActions.Clear();
        // Sprint 25 P0-D: clear correlation tracking for new goal.
        _correlatedActions.Clear();
        _placeBlockContexts.Clear();
        // TSK-0125: clear per-block status facts for the new build target.
        // Old build facts (from a previous goal) are also cleaned up here
        // by their blueprint ID prefix when CancelGoal was called.
        if (!resuming) ClearBuildFacts(goal);
        // Sprint 39 D-S38-01: clear cycle outcomes so the ILlmEvaluator only sees outcomes
        // from the active goal, not carry-over from a previous one.
        _cycleOutcomes.Clear();
        // Sprint 37: reset zero-area scan counter for new goal.
        _consecutiveZeroAreaScans = 0;
        // Sprint 54 (TSK-0221): reset GetStatus timeout gate.
        _consecutiveGetStatusTimeouts = 0;
        // Sprint 54 (TSK-0226): reset per-block timeout counters for new goal.
        _blockTimeoutCounts.Clear();
        // TSK-0021: report task-relevant inventory instead of generic top-5 summary.
        var taskInv = SummarizeTaskRelevantInventory(goal);
        logger.LogInformation("[goal] set: {Goal} — {Description} | inventory: [{Inventory}] pos=({PosX},{PosY},{PosZ})",
            goal.Name, goal.Description, taskInv,
            _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
        _journal?.Log(new JournalEntry(
            _timeProvider.UtcNow, JournalEntryType.GoalSet, goal.Name,
            new Dictionary<string, object?> { ["description"] = goal.Description }));
        // Sprint 4b: push goal change to dashboard
        _ = PushGoalToDashboardAsync();
    }

    public void CancelGoal()
    {
        _interrupted = null;
        // Sprint 18: abort in-progress Node.js action immediately on cancel.
        SendEmergencyStop(interruptNavigation: true);

        if (_currentGoal is not null)
            logger.LogInformation("[goal] cancelled: {Goal} | pending actions: {PendingCount}",
                _currentGoal.Name, _queue.Count);
        var previousGoalName = _currentGoal?.Name;
        // TSK-0125 fix: capture build goal before nulling so ClearBuildFacts
        // can use Blueprint.Name (not the goal suffix slug) for fact key prefix matching.
        var previousBuildGoal = _currentGoal as IBuildGoal;
        _currentGoal = null;
        _journal?.Log(new JournalEntry(
            _timeProvider.UtcNow, JournalEntryType.GoalCancel, previousGoalName ?? "unknown"));
        _consecutiveFailures = 0;
        _lastRecoveredGoalName = null; // Sprint 13: reset recovery rate-limiter
        // Sprint 19: reset governor on cancel.
        replanGovernor?.Reset();
        _queue.Clear();
        lock (_pendingLock) _pendingActions.Clear();
        // Sprint 25 P0-D: clear correlation tracking on cancel.
        _correlatedActions.Clear();
        _placeBlockContexts.Clear();
        // TSK-0125: clear per-block status facts for cancelled build.
        if (previousBuildGoal is not null)
            ClearBuildFacts(previousBuildGoal.Blueprint.Name);
        else if (previousGoalName?.StartsWith("Build:") == true)
            ClearBuildFacts(previousGoalName["Build:".Length..]);
        // Sprint 4b: push goal clear to dashboard
        _ = PushGoalToDashboardAsync();
    }

    private volatile bool _shutdownRequested;

    /// <summary>
    /// Cancels the current goal and asks the adapter to leave the world and exit, without
    /// reconnecting afterwards. Returns true when the adapter was told to exit.
    /// The caller stops the host.
    /// </summary>
    public async Task<bool> PrepareShutdownAsync(CancellationToken cancellationToken = default)
    {
        _shutdownRequested = true;
        logger.LogInformation("Shutdown requested: cancelling the goal and closing the adapter.");
        CancelGoal();
        try
        {
            return await worldAdapter.ShutdownAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not ask the adapter to exit: {Message}", ex.Message);
            return false;
        }
    }

    public void SetBuildOrigin(string blueprintId, int x, int y, int z)
    {
        _worldState = _worldState.With(b =>
        {
            b.SetFact($"build:{blueprintId}:origin:x", x.ToString(), FactSource.Observed);
            b.SetFact($"build:{blueprintId}:origin:y", y.ToString(), FactSource.Observed);
            b.SetFact($"build:{blueprintId}:origin:z", z.ToString(), FactSource.Observed);
        });
        logger.LogInformation("Build origin set for '{Blueprint}': ({X},{Y},{Z})", blueprintId, x, y, z);
    }

    public IReadOnlyList<ActionData> GetPendingActions()
    {
        lock (_pendingLock)
            return [.. _pendingActions];
    }

    /// <summary>
    /// Returns the next action in the queue (the one that will be dispatched next),
    /// or null if the queue is empty. Used by the status endpoint to show live
    /// current action in the dashboard.
    /// </summary>
    public ActionData? GetCurrentAction() => _queue.Peek();

    // Sprint 56 (TSK-0277 / TSK-0286): Denied commands are configurable via
    // Agent:Safety:DeniedCommands in appsettings.json (SafetyOptions).
    // The static default below is used when no IOptions<SafetyOptions> is injected.
    // This is a hard safety layer — LLM hallucination must never escalate privileges
    // or destroy server state through the command intent path.
    private static readonly HashSet<string> DefaultDeniedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "/op", "/deop", "/kill", "/ban", "/ban-ip", "/pardon", "/pardon-ip",
        "/stop", "/save-off", "/save-on", "/save-all",
        "/reload", "/publish",
        "/whitelist", "/debug", "/difficulty", "/gamerule",
        "/setworldspawn", "/setblock", "/fill", "/clone", "/summon",
        "/gamemode", "/defaultgamemode", "/seed",
        "/kick", "/list", "/me", "/tell", "/msg", "/w", "/teammsg", "/tm",
        "/datapack", "/forceload", "/locate", "/loot", "/particle",
        "/place", "/playsound", "/recipe", "/return", "/ride",
        "/schedule", "/scoreboard", "/setidletimeout", "/spawnpoint",
        "/spectate", "/spreadplayers", "/stopsound", "/tag", "/team",
        "/teammsg", "/teleport", "/tellraw", "/tickingarea", "/title",
        "/tm", "/trigger", "/w", "/warden_spawn_tracker", "/weather",
        "/worldborder", "/execute",
        // /give stays allowed: creative-mode provisioning depends on it.
        "/clear", "/effect", "/data", "/enchant", "/attribute", "/item", "/experience",
    };

    /// <summary>
    /// Effective denied commands set. Always includes the built-in
    /// <see cref="DefaultDeniedCommands"/> as a safety floor. The user-configured
    /// set from <see cref="SafetyOptions"/> is merged (union) on top — it can add
    /// more denied commands but never removes the built-in defaults.
    /// Sprint 58 Wave C (TSK-0324): changed from XOR-replace to union-merge to
    /// prevent accidentally removing protections like /ban, /stop, /execute.
    /// </summary>
    private HashSet<string> DeniedCommands
    {
        get
        {
            if (safetyOptions?.Value?.DeniedCommands is { Count: > 0 } configured)
            {
                var merged = new HashSet<string>(DefaultDeniedCommands, StringComparer.OrdinalIgnoreCase);
                foreach (var cmd in configured)
                    merged.Add(cmd);
                return merged;
            }
            return DefaultDeniedCommands;
        }
    }

    /// <summary>
    /// Commands exempted from the denylist while the bot is in creative mode.
    /// Sourced entirely from <c>Agent:Safety:CreativeAllowedCommands</c>; nothing is exempted by default.
    /// </summary>
    private IReadOnlySet<string> CreativeAllowedCommands =>
        safetyOptions?.Value?.CreativeAllowedCommands ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // ── BackgroundService ─────────────────────────────────────────────────────

    private const int MaxConnectionAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("AgentBackgroundService starting (ExecuteAsync entry).");

        for (int attempt = 0; attempt < MaxConnectionAttempts; attempt++)
        {
            if (stoppingToken.IsCancellationRequested || _shutdownRequested) return;

            if (attempt > 0)
            {
                var delay = attempt - 1 < _reconnectDelays.Length
                    ? _reconnectDelays[attempt - 1] : TimeSpan.FromSeconds(64);
                _connectionStatus = "reconnecting";
                _ = PushStatusToDashboardAsync(stoppingToken);
                logger.LogWarning("Reconnecting (attempt {N}/{Max}) in {Delay}ms...",
                    attempt + 1, MaxConnectionAttempts, (int)delay.TotalMilliseconds);
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { return; }
                if (_shutdownRequested) return;
            }

            logger.LogInformation("AgentBackgroundService starting (attempt {N})...", attempt + 1);

            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _connectionCts = connectionCts;
            try
            {
                await worldAdapter.ConnectAsync(connectionCts.Token);
                _connectionStatus = "connected";
                logger.LogInformation("World adapter connected.");
                LogBuildIdentity(logger);
                _journal?.Log(new JournalEntry(
                    _timeProvider.UtcNow, JournalEntryType.AgentStarted, "Agent connected"));

                // Sprint 54 (TSK-0203): load cross-session facts from MemorySmith wiki
                // into chat history so the LLM recalls passwords, locations, and player
                // preferences from previous sessions.
                if (_memoryGateway is not null && _chatHistory is not null)
                {
                    await LoadSessionFactsAsync(connectionCts.Token);
                }

                // Announce presence in Minecraft chat so players know the bot is online.
                _queue.Enqueue(new ActionData
                {
                    Tool = "Chat",
                    Arguments = { ["message"] = $"{botName} has connected to the server." }
                });

                await Task.WhenAll(
                    MonitorAndCancelOnFaultAsync(ProcessEventsAsync(connectionCts.Token), connectionCts),
                    DispatchActionsAsync(connectionCts.Token),
                    ChatConsumerAsync(connectionCts.Token),
                    InventorySyncLoopAsync(connectionCts.Token));

                return; // clean exit
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // external stop — don't retry
            }
            catch (Exception ex) when (_shutdownRequested)
            {
                logger.LogInformation("Adapter connection closed during shutdown: {Message}", ex.Message);
                return;
            }
            // Sprint 51 (TSK-0139): Unwrap AggregateException from Task.WhenAll
            // so individual inner exceptions are visible in logs instead of masked.
            catch (AggregateException aex)
            {
                foreach (var inner in aex.InnerExceptions)
                    logger.LogError(inner, "Connection attempt {N} failed (inner).", attempt + 1);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Connection attempt {N} failed.", attempt + 1);
            }
            finally
            {
                connectionCts.Cancel();
                try { await worldAdapter.DisconnectAsync(CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning(ex, "Best-effort disconnect cleanup failed."); }
            }
        }

        _connectionStatus = "disconnected";
        _ = PushStatusToDashboardAsync(stoppingToken);
        _journal?.Log(new JournalEntry(
            _timeProvider.UtcNow, JournalEntryType.AgentStopped,
            $"Max reconnect attempts ({MaxConnectionAttempts}) exhausted"));
        logger.LogError("AgentBackgroundService: max reconnect attempts ({Max}) exhausted. Shutting down.",
            MaxConnectionAttempts);
    }

    private async Task MonitorAndCancelOnFaultAsync(Task task, CancellationTokenSource cts)
    {
        try { await task; }
        catch (OperationCanceledException) { throw; }
        // Sprint 51 (TSK-0141): log before rethrow — never silently cancel.
        catch (Exception ex) { logger.LogError(ex, "MonitorAndCancelOnFaultAsync: monitored task faulted"); cts.Cancel(); throw; }
        cts.Cancel();
    }

    // ── Event processing ──────────────────────────────────────────────────────

    private async Task ProcessEventsAsync(CancellationToken ct)
    {
        await foreach (var worldEvent in worldAdapter.ReceiveEventsAsync(ct))
        {
            // Sprint 51 Wave B+: MoveEvent fires ~10x/second and floods logs.
            // Log at Trace so it's available when needed but invisible by default.
            // All other events remain at Debug for observability.
            if (worldEvent is MoveEvent)
                logger.LogTrace("World event: {Type}", worldEvent.GetType().Name);
            else
                logger.LogDebug("World event: {Type}", worldEvent.GetType().Name);
            _worldState = _projector.Apply(_worldState, worldEvent);

            // Sprint 60 (TSK-0345): Track last meaningful event time for replan flood guard.
            // Meaningful events = events that indicate the adapter is processing the plan.
            // MoveEvent is excluded (fires ~10x/sec and would prevent replanning indefinitely).
            if (worldEvent is not MoveEvent)
                _lastMeaningfulEventAt = _timeProvider.UtcNow;

            // Sprint 23 P0-A: real-time damage interrupt.
            // Detect health drops by comparing against _previousHealth (set at end of each event).
            // On drop: synthesize DamageTakenEvent, apply to projector (stores facts), and attempt
            // interrupt if the active goal's DamageInterruptThresholdHp allows it.
            //
            // Sprint 23 P1-B: passive health-critical check with rate-limit guard (replaces the
            // Sprint 22 P0 unbounded GetStatus enqueue). Fires when health is below threshold
            // but no damage delta was detected (e.g. first StatusEvent after respawn shows low HP).
            var currentHealthNow = _worldState.Health;
            if (_previousHealth > 0 && currentHealthNow > 0 && currentHealthNow < _previousHealth)
            {
                // Health dropped — synthesize DamageTakenEvent for fact storage and interrupt.
                var delta = currentHealthNow - _previousHealth; // negative
                var damageTaken = new DamageTakenEvent(
                    PreviousHealth: _previousHealth,
                    Health: currentHealthNow,
                    Delta: delta,
                    Food: _worldState.Food,
                    Timestamp: _timeProvider.UtcNow);
                _worldState = _projector.Apply(_worldState, damageTaken);
                await TryInterruptOnDamageAsync(damageTaken, ct);
            }
            else if (currentHealthNow is > 0 and < HealthCriticalThreshold && _currentGoal is not null)
            {
                // Passive check: health below critical threshold without a detected drop.
                // Sprint 23 P1-B: rate-limit to avoid flooding the queue during continuous low-health.
                var elapsedPassive = _timeProvider.UtcNow - _lastHealthStatusEnqueuedAt;
                if (elapsedPassive.TotalSeconds >= HealthCheckCooldownSeconds)
                {
                    logger.LogInformation(
                        "[health] below critical threshold ({Health}/20) — queuing GetStatus (passive check)",
                        currentHealthNow);
                    _queue.Enqueue(new ActionData { Tool = "GetStatus" });
                    _lastHealthStatusEnqueuedAt = _timeProvider.UtcNow;
                }
            }

            // Update previous-health baseline for delta computation on the next event.
            // D-7 resolution: guard currentHealthNow > 0 so a death event (hp=0) does not
            // become the baseline — it would make a respawn look like +20 HP gain, never damage.
            if (currentHealthNow > 0)
                _previousHealth = currentHealthNow;

            switch (worldEvent)
            {
                case SpawnEvent:
                    _awaitingInventory = _awaitingRespawn;
                    _awaitingRespawn = false;
                    // Socket errors from the previous session cannot describe a new action.
                    var discarded = 0;
                    while (_gameErrors.Reader.TryRead(out _)) discarded++;
                    if (discarded > 0)
                        logger.LogInformation("[spawn] discarded {Count} prior session errors", discarded);
                    _consecutiveFailures = 0;
                    _lastFailureReason = null;
                    logger.LogInformation("Bot spawned at {Pos}", _worldState.Position);
                    break;

                case StatusEvent:
                    // Sprint 25 P0-D: GetStatus/Status result received.
                    CompleteCorrelatedActionByTool("GetStatus");
                    CompleteCorrelatedActionByTool("Status");
                    // Sprint 54 (TSK-0221): reset timeout gate on successful GetStatus.
                    _consecutiveGetStatusTimeouts = 0;
                    // Sprint 56: log game mode and inventory for diagnostics.
                    if (_awaitingInventory && !_worldState.IsInventoryStale && _lastDeath is { } death)
                    {
                        _awaitingInventory = false;
                        var message = $"I died at ({death.X},{death.Y},{death.Z}). Gear up before recovering drops. Say 'get your stuff' to try.";
                        if (_interrupted is { } retry && _currentGoal is null && !_repeatDeath)
                        {
                            SetGoal(retry);
                            message += $" Resuming {retry.Name}.";
                        }
                        else if (_interrupted is not null) message += " Repeated deaths. Say 'resume' when safe.";
                        EnqueueReply(botName, message);
                    }
                    var invCount = _worldState.Inventory.Sum(kv => kv.Value);
                    logger.LogDebug(
                        "[status] received: gameMode={GameMode} creative={IsCreative} " +
                        "inventoryItems={InvCount} inventoryStale={IsStale} pos=({X},{Y},{Z})",
                        _worldState.GameMode ?? "unknown",
                        _worldState.IsCreativeMode,
                        invCount,
                        _worldState.IsInventoryStale,
                        _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                    break;

                case BlockMinedEvent e:
                    var itemKey = e.Block.Contains(':') ? e.Block.Split(':')[1] : e.Block;
                    _recentPlaces?.Record($"mined {itemKey}", e.BlockPosition, e.Timestamp);
                    // Sprint 40 P0-B: include BOTH bot position and block target position
                    logger.LogInformation(
                        "Mined {Count} {Block} " +
                        "bot=({PosX},{PosY},{PosZ}) block=({BX},{BY},{BZ})",
                        e.Count, itemKey,
                        e.Pos.X, e.Pos.Y, e.Pos.Z,
                        e.BlockPosition.X, e.BlockPosition.Y, e.BlockPosition.Z);
                    // Real progress resets the scan budget for every block.
                    _scanRecoveryCounts.Clear();
                    break;

                case MineCompleteEvent:
                    CompleteCorrelatedActionByTool("MineBlock");
                    break;

                case CraftCompleteEvent e:
                    logger.LogInformation("Crafted {Count}x {Item}", e.Count, e.Item);
                    CompleteCorrelatedActionByTool("CraftItem");
                    break;

                case SmeltCompleteEvent e:
                    logger.LogInformation("Smelted {Count}x {Input} -> {Output}", e.Count, e.Input, e.Result);
                    CompleteCorrelatedActionByTool("SmeltItem");
                    break;

                case KickedEvent ke:
                    logger.LogCritical(
                        "[kick] BOT KICKED from server! reason='{Reason}' — forcing reconnection. " +
                        "pos=({PosX},{PosY},{PosZ}) goal='{Goal}'",
                        ke.Reason,
                        _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z,
                        _currentGoal?.Name ?? "none");
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.AgentStopped, "Kicked",
                        new Dictionary<string, object?> { ["reason"] = ke.Reason }));
                    // Cancel the connection CTS to force a full reconnection cycle.
                    // The WebSocket between C# and Node.js is still alive after a kick,
                    // but the Mineflayer bot is dead. Without this, the C# side keeps
                    // trying to dispatch actions to a dead bot indefinitely.
                    try { _connectionCts?.Cancel(); }
                    catch (ObjectDisposedException) { /* connection already disposed */ }
                    break;

                case ChatEvent:
                    // Sprint 1a: offload to ChatConsumerAsync — LLM call never blocks event loop
                    _chatChannel.Writer.TryWrite(worldEvent);
                    break;

                case FlatAreaFoundEvent ffa when ffa.Area >= MinUsableFlatArea:
                    _consecutiveZeroAreaScans = 0;
                    SetBuildOrigin(BuildFactKeys.AutoBlueprintId, ffa.X, ffa.Y, ffa.Z);
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.Observation, "FlatAreaFound",
                        new Dictionary<string, object?>
                        {
                            ["x"] = ffa.X,
                            ["y"] = ffa.Y,
                            ["z"] = ffa.Z,
                            ["area"] = ffa.Area,
                        }));
                    logger.LogInformation(
                        "[findFlatArea] auto-set build origin ({X},{Y},{Z}) area={Area}",
                        ffa.X, ffa.Y, ffa.Z, ffa.Area);
                    CompleteCorrelatedActionByTool("FindFlatArea");
                    break;

                case FlatAreaFoundEvent ffa:
                    _consecutiveZeroAreaScans++;
                    if (_consecutiveZeroAreaScans >= 2 && ffa.Area == 0)
                    {
                        // Sprint 37: after 2 consecutive scans with area=0, use bot's current
                        // position as fallback build origin. This prevents the scanner from
                        // expanding radius to find far-away locations when the bot can just
                        // build where it's standing.
                        var pos = _worldState.Position;
                        SetBuildOrigin(BuildFactKeys.AutoBlueprintId, pos.X, pos.Y, pos.Z);
                        logger.LogWarning(
                            "[findFlatArea] 2 consecutive zero-area scans — falling back to bot position " +
                            "({X},{Y},{Z}) area=0 (fallback)",
                            pos.X, pos.Y, pos.Z);
                        _journal?.Log(new JournalEntry(
                            _timeProvider.UtcNow, JournalEntryType.Observation, "FlatAreaFoundFallback",
                            new Dictionary<string, object?>
                            {
                                ["x"] = pos.X,
                                ["y"] = pos.Y,
                                ["z"] = pos.Z,
                                ["area"] = 0,
                            }));
                    }
                    else
                    {
                        logger.LogInformation(
                            "[findFlatArea] scan area={Area} below minimum {Min} — auto-origin not updated (consecutiveZero={Count})",
                            ffa.Area, MinUsableFlatArea, _consecutiveZeroAreaScans);
                    }
                    CompleteCorrelatedActionByTool("FindFlatArea");
                    break;

                // Sprint 25 P0-D: result events that signal action completion.
                case MoveEvent:
                    CompleteCorrelatedActionByTool("MoveTo");
                    break;

                // Sprint 41: BlockPlacedEvent from Node.js — complete the PlaceBlock
                // correlation. Without this, PlaceBlock stays Dispatched until the 30s
                // sweep timeout, causing every subsequent PlaceBlock to queue behind the
                // stale timeout (2 blocks per minute max).
                //
                // Sprint 42 (TSK-0075): Advance the build checkpoint only on confirmed
                // BlockPlacedEvent, not on fire-and-forget dispatch success. Previously the
                // checkpoint was set when the tool dispatched (which always "succeeds" since
                // it's fire-and-forget), causing failed placements to be skipped permanently.
                case BlockPlacedEvent bpe:
                    logger.LogInformation("[place] CONFIRMED: {Block} placed @ ({X},{Y},{Z})",
                        bpe.Block, bpe.X, bpe.Y, bpe.Z);
                    _recentPlaces?.Record($"placed {bpe.Block}", new Position(bpe.X, bpe.Y, bpe.Z), bpe.Timestamp);
                    _blocksPlacedThisCycle++;
                    // Sprint 58 (TSK-0317): increment PlaceBlockGoal.Dispatched on confirmed
                    // placement rather than pre-marking all as dispatched during decompose.
                    // Sprint 58 Wave D (TSK-0330): use Interlocked.Increment for
                    // thread safety between event processing and dispatch tasks.
                    var activeGoal = _currentGoal is TaskSequenceGoal sequenceGoal ? sequenceGoal.CurrentStep : _currentGoal;
                    if (activeGoal is PlaceBlockGoal placement && placement.Item == bpe.Block
                        && (placement.X is null || placement.X == bpe.X)
                        && (placement.Y is null || placement.Y == bpe.Y)
                        && (placement.Z is null || placement.Z == bpe.Z))
                        placement.IncrementDispatched();
                    // TSK-0128: use event's CorrelationId for direct context lookup.
                    // TSK-0125: SetBlockStatus writes per-block status instead of linear checkpoint.
                    AdvanceBuildCheckpoint("place", bpe.CorrelationId);
                    CompleteCorrelatedActionByTool("place");
                    LogBuildProgress();
                    break;

                // Sprint 43 (P0-4): terrain collision — complete correlation so tool loop
                // continues, but do NOT advance build checkpoint. The position is still
                // occupied by terrain; the planner retries it on the next cycle.
                //
                // Sprint 51: bot-position skip — when the skip target equals the bot's
                // current position, the bot is standing exactly where the block goes.
                // Advance the checkpoint anyway so the next block (at a different position)
                // can be placed. The skipped block will be retried on the next replan once
                // the bot has moved. Without this, the first block of a blueprint at the
                // origin creates an infinite skip loop.
                case BlockPlaceSkippedEvent bps:
                    // Sprint 54 (TSK-0225): handle bridge sentinel "?" for missing existingBlock.
                    var existingBlock = bps.ExistingBlock == "?" ? "" : bps.ExistingBlock;
                    var skipReason = bps.X == _worldState.Position.X
                        && bps.Y == _worldState.Position.Y
                        && bps.Z == _worldState.Position.Z
                        ? "botPosition"
                        : string.IsNullOrEmpty(existingBlock) ? "noReference" : $"occupiedBy_{existingBlock}";
                    logger.LogWarning(
                        "[place] SKIPPED at ({X},{Y},{Z}) — {Reason} (trying to place {Block}, existing={ExistingBlock})",
                        bps.X, bps.Y, bps.Z, skipReason, bps.Block, bps.ExistingBlock);
                    // TSK-0125: write per-block "skipped" status via the first matching context.
                    // Sprint 54 (TSK-0218): also store skip reason as world fact.
                    MarkSkippedBlock(skipReason);
                    if (bps.CorrelationId is { } skipCorrelation)
                        CompleteCorrelatedActionById(skipCorrelation);
                    else
                        CompleteCorrelatedActionByTool(PlaceBlockToolName);
                    break;

                case WanderCompleteEvent:
                    CompleteCorrelatedActionByTool("Wander");
                    break;

                case WanderFailedEvent:
                    FailCorrelatedActionByTool("Wander");
                    break;

                // Sprint 40 P0-C: mine action aborted by stop signal.
                case MineAbortedEvent me:
                    logger.LogWarning(
                        "[mine] ABORTED: {Mined}/{Target} {Block} — stop signal received" +
                        " pos=({PosX},{PosY},{PosZ})",
                        me.Mined, me.TargetCount, me.Block,
                        _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                    // Transition the correlated MineBlock action — the abort is a terminal
                    // state for the current mine operation. The planner will replan if more
                    // blocks are still needed.
                    CompleteCorrelatedActionByTool("MineBlock");
                    break;

                // Sprint 40 P0-C: emergency stop acknowledged by the adapter.
                case StopCompleteEvent:
                    logger.LogDebug("[stop] adapter acknowledged emergency stop");
                    break;

                // Sprint 55 (TSK-0165): action lifecycle telemetry events.
                case ActionStartedEvent ase:
                    logger.LogDebug(
                        "[telemetry] action started: {Action} correlationId={CorrelationId}",
                        ase.Action, ase.CorrelationId?[..Math.Min(8, ase.CorrelationId?.Length ?? 0)]);
                    break;

                case ActionProgressEvent ape:
                    logger.LogDebug(
                        "[telemetry] action progress: {Action} {Completed}/{Target} ({Percent}%)",
                        ape.Action, ape.Completed, ape.TargetCount, ape.PercentComplete);
                    break;

                // Sprint 55 (TSK-0165): action terminal states with structured reason codes.
                case ActionFailedEvent afe:
                    logger.LogWarning(
                        "[telemetry] action FAILED: {Action} reason={ReasonCode} detail={Detail} correlationId={CorrelationId}",
                        afe.Action, afe.ReasonCode, afe.Detail,
                        afe.CorrelationId?[..Math.Min(8, afe.CorrelationId?.Length ?? 0)]);
                    // Complete the correlated action — terminal failure state.
                    if (!string.IsNullOrWhiteSpace(afe.CorrelationId)
                        && Guid.TryParse(afe.CorrelationId, out var afCorrId))
                        CompleteCorrelatedActionById(afCorrId);
                    else
                        CompleteCorrelatedActionByTool(afe.Action);
                    break;

                case ActionCompletedEvent ace:
                    logger.LogDebug(
                        "[telemetry] action completed: {Action} correlationId={CorrelationId}",
                        ace.Action,
                        ace.CorrelationId?[..Math.Min(8, ace.CorrelationId?.Length ?? 0)]);
                    // Sprint 56 (TSK-0270): complete the correlated action.
                    // Most actions also send a domain-specific event (blockPlaced,
                    // moveComplete, etc.) that already completes the correlation.
                    // This is a safety net for:
                    //   1. Actions whose domain event was lost/delayed (prevents 30s timeout).
                    //   2. Actions that ONLY send actionCompleted (e.g., chat).
                    // CompleteCorrelatedActionByTool/ById are idempotent — they only
                    // transition Dispatched→Completed, so double-completion is safe.
                    if (!string.IsNullOrWhiteSpace(ace.CorrelationId)
                        && Guid.TryParse(ace.CorrelationId, out var acCorrId))
                        CompleteCorrelatedActionById(acCorrId);
                    else
                        CompleteCorrelatedActionByTool(ace.Action);
                    break;

                // Sprint 55 Wave B: environment query results.
                case BlocksQueriedEvent bqe:
                    logger.LogInformation(
                        "[query] blocksQueried: {Count} blocks from ({FromX},{FromY},{FromZ}) to ({ToX},{ToY},{ToZ})",
                        bqe.Blocks.Count, bqe.From.X, bqe.From.Y, bqe.From.Z,
                        bqe.To.X, bqe.To.Y, bqe.To.Z);
                    CompleteCorrelatedActionByTool(ActionProtocol.QueryBlocks);
                    if (_pendingBuildCheck is { } check && bqe.From == check.Build.From && bqe.To == check.Build.To)
                    {
                        _pendingBuildCheck = null;
                        if (_timeProvider.UtcNow <= check.Deadline)
                        {
                            var result = check.Build.Compare(bqe);
                            _lastBuildScan = (check.Build, result, _timeProvider.UtcNow);
                            _queue.Enqueue(ActionFactory.Create("Chat", ("message", result)));
                            logger.LogInformation("[query] {BuildComparison}", result);
                        }
                    }
                    if (_pendingBlockReply is { } reply && bqe.From == reply.Target && bqe.To == reply.Target)
                    {
                        _pendingBlockReply = null;
                        if (_timeProvider.UtcNow <= reply.Deadline)
                        {
                            var pos = reply.Target;
                            var location = $"({pos.X}, {pos.Y}, {pos.Z})";
                            var message = bqe.Blocks.FirstOrDefault() is { } block
                                ? $"The block at {location} is {block.Name}."
                                : $"I couldn't observe the block at {location}.";
                            _queue.Enqueue(ActionFactory.Create("Chat", ("message", message)));
                        }
                    }
                    break;

                case AreaScannedEvent ase:
                    {
                        var summary = AreaScanRenderer.Summarize(ase.Center, ase.RadiusX, ase.RadiusY, ase.RadiusZ, ase.Blocks, ase.Items);
                        var grid = AreaScanRenderer.Render(ase.Center, ase.RadiusX, ase.RadiusY, ase.RadiusZ, ase.Blocks, ase.Items);
                        _lastAreaScan = (summary, grid, _timeProvider.UtcNow, ase.Center, ase.Blocks, ase.Items);
                        logger.LogInformation("[scan] areaScanned rx={Rx} ry={Ry} rz={Rz} blocks={Count} items={Items}\n{Grid}",
                            ase.RadiusX, ase.RadiusY, ase.RadiusZ, ase.Blocks.Count, ase.Items.Count, grid);
                        CompleteCorrelatedActionByTool(ActionProtocol.ScanArea);
                        if (_pendingScanReply is { } scanReply)
                        {
                            _pendingScanReply = null;
                            if (_timeProvider.UtcNow <= scanReply.Deadline)
                            {
                                var scanAnswer = AreaScanRenderer.Reply(ase.Center, ase.Items);
                                EnqueueReply(botName, scanAnswer);
                                _chatHistory?.Record(botName, scanAnswer, scanReply.Username);
                            }
                        }
                        break;
                    }

                case ItemDroppedEvent ide:
                    logger.LogInformation("[drop] dropped {Count} {Item} at ({X},{Y},{Z})",
                        ide.Count, ide.Item, ide.Position.X, ide.Position.Y, ide.Position.Z);
                    CompleteCorrelatedActionByTool(ActionProtocol.DropItem);
                    break;

                case EntitiesQueriedEvent eqe:
                    logger.LogInformation(
                        "[query] entitiesQueried: {Count} entities within {Radius} blocks (filter={Filter})",
                        eqe.Entities.Count, eqe.Radius, eqe.EntityTypeFilter ?? "none");
                    CompleteCorrelatedActionByTool(ActionProtocol.QueryEntities);
                    break;

                case BlocksScannedEvent bse:
                    logger.LogInformation(
                        "[scan] blocksScanned: {Block} radius={Radius} found={Count} harvestable={Harvestable}",
                        bse.Block, bse.Radius, bse.Blocks.Count, bse.Blocks.Count(b => b.Harvestable));
                    CompleteCorrelatedActionByTool(ActionProtocol.ScanBlocks);
                    MineScannedBlockOrOffer(bse);
                    break;

                // Sprint 55 Wave B: passive entity observation — threat detection.
                // Sprint 55 Wave C: expanded to all mobs with hostility flag.
                case EntityObservedEvent eoe:
                    {
                        var hostiles = eoe.Entities.Where(e => e.Hostile).ToList();
                        if (logger.IsEnabled(LogLevel.Debug))
                        {
                            var allStr = string.Join(", ", eoe.Entities.Select(e => $"{e.Name}@{e.Distance:F0}blk"));
                            logger.LogDebug("[entity] {Count} entities observed near ({BotX},{BotY},{BotZ}): {Entities}",
                                eoe.Entities.Count, eoe.BotPosition.X, eoe.BotPosition.Y, eoe.BotPosition.Z, allStr);
                        }

                        // Sprint 55: store entity summaries for LLM prompt inclusion
                        var summary = SpatialContext.Describe(eoe);
                        var hostileSummary = hostiles.Count > 0
                            ? SpatialContext.Describe(eoe with { Entities = hostiles.AsReadOnly() })
                            : "none";

                        var facts = new Dictionary<string, object?>(_worldState.Facts)
                        {
                            ["nearbyHostiles"] = hostileSummary,
                            ["nearbyHostilesUpdatedAt"] = _timeProvider.UtcNow.ToString("O"),
                            ["nearbyEntities"] = summary,
                            ["nearbyEntitiesUpdatedAt"] = _timeProvider.UtcNow.ToString("O"),
                            ["nearbyEntitiesRaw"] = System.Text.Json.JsonSerializer.Serialize(
                                eoe.Entities.Select(e => new
                                {
                                    e.Name, e.Type, e.Hostile,
                                    e.X, e.Y, e.Z, e.Distance,
                                    Health = e.Health,
                                    Username = e.Username
                                })),
                        };
                        _worldState = _worldState with { Facts = facts };
                    }
                    break;

                // Sprint 55 Wave C: passive block observation — block below feet changed.
                case BlockBelowChangedEvent bbce:
                    logger.LogDebug(
                        "[block] below changed to {Name} at ({X},{Y},{Z})",
                        bbce.Name, bbce.X, bbce.Y, bbce.Z);
                    var blockFacts = new Dictionary<string, object?>(_worldState.Facts)
                    {
                        ["blockBelow"] = bbce.Name,
                        ["blockBelowType"] = bbce.Type,
                        ["blockBelowAt"] = $"{bbce.X},{bbce.Y},{bbce.Z}",
                        ["blockBelowUpdatedAt"] = _timeProvider.UtcNow.ToString("O"),
                    };
                    _worldState = _worldState with { Facts = blockFacts };
                    break;

                case BlockMineSkippedEvent bms:
                    logger.LogInformation(
                        "[mine] skipped {Block} at ({X},{Y},{Z}): {Reason}",
                        bms.Block, bms.Pos.X, bms.Pos.Y, bms.Pos.Z, bms.Reason);
                    break;

                // Sprint 40 P0-B: reachable block query result.
                case ReachableBlockFoundEvent:
                    CompleteCorrelatedActionByTool("FindReachableBlock");
                    break;

                // Keep the objective and build checkpoint, discard the old execution plan.
                case DeathEvent de:
                    _lastDeath = de.Pos;
                    _recentPlaces?.Record("died", de.Pos, de.Timestamp);
                    _repeatDeath = _previousDeath is { } previous && _timeProvider.UtcNow - previous < TimeSpan.FromMinutes(2);
                    _previousDeath = _timeProvider.UtcNow;
                    _interrupted = _currentGoal is not null && !IsIdleOrWanderGoal(_currentGoal) ? _currentGoal : null;
                    _awaitingRespawn = true;
                    _awaitingInventory = false;
                    _queue.Clear();
                    _placeBlockContexts.Clear();
                    logger.LogWarning("[death] bot died at ({X},{Y},{Z}) — " +
                        "cancelling goal '{Goal}', clearing queue and stale inventory",
                        de.Pos.X, de.Pos.Y, de.Pos.Z,
                        _currentGoal?.Name ?? "(none)");
                    _worldState = _worldState with { IsInventoryStale = true, LastFreshInventoryAt = null };
                    lock (_pendingLock) _pendingActions.Clear();
                    _correlatedActions.Clear();
                    _currentGoal = null;
                    _consecutiveFailures = 0;
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.GoalCancel,
                        $"death at ({de.Pos.X},{de.Pos.Y},{de.Pos.Z})"));
                    break;

                // Sprint 41 (E-3): log unhandled events so missing handlers are visible.
                // TryRouteAsError only handles BlockNotFoundEvent and ErrorEvent — all other
                // unhandled types must be logged for post-hoc debugging.
                // Events that are handled purely by WorldStateProjector (no correlation/completion
                // needed) should be logged at Debug, not Warning, to avoid false positives.
                default:
                    logger.LogDebug(
                        "Event type {Type} has no handler in ProcessEventsAsync switch " +
                        "(handled by projector or ignored): {@Event}",
                        worldEvent.GetType().Name, worldEvent);
                    TryRouteAsError(worldEvent);
                    break;
            }

            TryCompleteCurrentGoalFromWorldUpdate();
            _ = PushStatusToDashboardAsync(CancellationToken.None);
        }
    }

    // ── Damage interrupt — Sprint 23 P0-A ────────────────────────────────────

    /// <summary>
    /// Attempts to trigger a real-time damage interrupt when the bot's health drops.
    ///
    /// Logic:
    /// 1. No active goal → skip (nothing to interrupt).
    /// 2. Goal's <see cref="IGoal.DamageInterruptThresholdHp"/> == 0 → suppress (combat mode).
    /// 3. Goal's threshold (or system default <see cref="HealthCriticalThreshold"/>) not exceeded → skip.
    /// 4. Rate-limit check: only fire once per <see cref="DamageInterruptCooldownSeconds"/>.
    /// 5. Interrupt: send emergency stop to Node.js + atomically clear queue + enqueue GetStatus.
    ///
    /// B-3 resolution: <see cref="ActionQueue.ClearAndEnqueue"/> is atomic via an internal lock.
    /// B-4 resolution: structured LogWarning on trigger, LogDebug on suppression.
    /// D-6 resolution: both <c>_lastDamageInterruptAt</c> and <c>_lastHealthStatusEnqueuedAt</c>
    ///   are updated so the passive health-check gate does not fire immediately after an interrupt.
    /// </summary>
    private async Task TryInterruptOnDamageAsync(DamageTakenEvent damage, CancellationToken ct = default)
    {
        if (_currentGoal is null) return;

        // B-2 resolution: use threshold from goal (null = system default, 0 = combat/never).
        var threshold = _currentGoal.DamageInterruptThresholdHp ?? HealthCriticalThreshold;
        if (threshold == 0)
        {
            logger.LogDebug(
                "[damage] goal '{Goal}' has DamageInterruptThresholdHp=0 (combat mode) — interrupt suppressed",
                _currentGoal.Name);
            return;
        }

        var damageMagnitude = Math.Abs(damage.Delta);
        if (damageMagnitude < threshold)
        {
            logger.LogDebug(
                "[damage] health drop magnitude {Magnitude} below threshold {Threshold} — interrupt not triggered",
                damageMagnitude, threshold);
            return;
        }

        // Rate-limit: suppress if an interrupt already fired within DamageInterruptCooldownSeconds.
        var elapsed = _timeProvider.UtcNow - _lastDamageInterruptAt;
        if (elapsed.TotalSeconds < DamageInterruptCooldownSeconds)
        {
            logger.LogDebug(
                "[damage] INTERRUPT suppressed by rate limit: prev={PrevHp} curr={CurrHp} delta={Delta} timeSinceLast={Elapsed:F1}s limitSeconds={Limit}",
                damage.PreviousHealth, damage.Health, damage.Delta,
                elapsed.TotalSeconds, DamageInterruptCooldownSeconds);
            return;
        }

        // Trigger interrupt — B-4 logging: structured warning with full context.
        var queueDepthBeforeClear = _queue.Count;
        logger.LogWarning(
            "[damage] INTERRUPT triggered: prev={PrevHp} curr={CurrHp} delta={Delta} goal='{Goal}' threshold={Threshold} queueDepthBeforeClear={QueueDepth}",
            damage.PreviousHealth, damage.Health, damage.Delta,
            _currentGoal.Name, threshold, queueDepthBeforeClear);

        // Sprint 36 P0-A: ClearAndEnqueueAsync sends stop BEFORE clearing the queue.
        // Previously SendEmergencyStop() was fire-and-forget — the JS adapter could receive
        // new GetStatus actions before the stop, leaving the old mine/wander loop running.
        // ClearAndEnqueueAsync awaits the stop callback before the lock-protected
        // clear+enqueue, ensuring JS receives the stop before any new actions are dispatched.
        // Sprint 60 (TSK-0359): onStopError callback replaces silent exception discard.
        await _queue.ClearAndEnqueueAsync(
            new ActionData { Tool = "GetStatus" },
            () => worldAdapter.SendActionAsync(
                new ActionData { Tool = EmergencyStopActionName, Arguments = { ["interruptNavigation"] = true } }, CancellationToken.None),
            onStopError: ex => logger.LogWarning(ex,
                "[damage] ClearAndEnqueueAsync stop callback failed during damage interrupt"));
        _lastDamageInterruptAt = _timeProvider.UtcNow;
        _lastHealthStatusEnqueuedAt = _timeProvider.UtcNow; // D-6: sync passive check gate

        _journal?.Log(new JournalEntry(
            _timeProvider.UtcNow, JournalEntryType.ActionFailed, "DamageInterrupt",
            new Dictionary<string, object?>
            {
                ["previousHealth"] = damage.PreviousHealth,
                ["health"]         = damage.Health,
                ["delta"]          = damage.Delta,
                ["goal"]           = _currentGoal.Name,
                ["threshold"]      = threshold,
            }));
    }

    // ── Chat consumer — Sprint 1a ─────────────────────────────────────────────

    private async Task ChatConsumerAsync(CancellationToken ct)
    {
        await foreach (var chatEvent in _chatChannel.Reader.ReadAllAsync(ct))
        {
            try
            {
                await HandleChatEventAsync(chatEvent, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing chat event in consumer.");
            }
        }
    }

    /// <summary>
    /// Sprint 57 (TSK-0302): Periodic background inventory sync.
    /// Runs every <see cref="InventorySyncInterval"/> seconds. Enqueues a GetStatus
    /// when inventory is stale, even during active goals (Sprint 58 Wave C TSK-0321:
    /// goal precondition checks and the LLM evaluator need fresh inventory to make
    /// correct decisions; the previous idle-only guard let drift accumulate silently).
    ///
    /// Sprint 60 Wave E (TSK-0301): Uses <see cref="WorldState.IsInventoryFresh"/>
    /// timestamp model instead of the <see cref="WorldState.IsInventoryStale"/> boolean
    /// flag. The boolean flag is cleared after the first StatusEvent and never set
    /// again during active goals, so the sync loop silently stopped refreshing during
    /// long-running goals. The timestamp model ensures periodic refresh (every 60s
    /// by default) even when the stale flag is false.
    /// </summary>
    private async Task InventorySyncLoopAsync(CancellationToken ct)
    {
        // Initial delay: don't sync immediately — wait for the first spawn StatusEvent
        // which already includes a full inventory snapshot (TSK-0301).
        await Task.Delay(InventorySyncInterval, ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Sprint 60 Wave E (TSK-0301): use IsInventoryFresh() timestamp model
                // instead of IsInventoryStale boolean. IsInventoryStale is only set to
                // true by SetGoal and cleared after the first StatusEvent, so the old
                // guard never fired during active goals. IsInventoryFresh() returns true
                // when LastFreshInventoryAt is within the configured maxAge (default 60s),
                // ensuring periodic refresh during long-running goals.
                if (!_worldState.IsInventoryFresh())
                {
                    _queue.Enqueue(new ActionData { Tool = "GetStatus" });
                    logger.LogDebug("[inventory] periodic background sync enqueued (inventory not fresh — last refresh was {Age:F0}s ago)",
                        _worldState.LastFreshInventoryAt is not null
                            ? (DateTimeOffset.UtcNow - _worldState.LastFreshInventoryAt.Value).TotalSeconds
                            : double.PositiveInfinity);
                }

                await Task.Delay(InventorySyncInterval, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[inventory] periodic sync loop error: {Message}", ex.Message);
            }
        }
    }

    // Sprint 39 P1-C: HandleChatEventAsync now consumes IntentDraft? (was ChatInterpretation).
    // null = not addressed. Intent is a string field; goal creation routes through IntentManager.
    private BuildSnapshot? _lastCompletedBuild;
    private (BuildSnapshot Build, string Result, DateTimeOffset At)? _lastBuildScan;
    private (BuildSnapshot Build, DateTimeOffset Deadline)? _pendingBuildCheck;
    private (Position Target, DateTimeOffset Deadline)? _pendingBlockReply;
    private (string Summary, string Grid, DateTimeOffset At, Position Center, IReadOnlyList<AreaBlock> Blocks, IReadOnlyList<AreaItem> Items)? _lastAreaScan;
    private static readonly TimeSpan LocatedBlockScanMaxAge = TimeSpan.FromMinutes(5);
    // A player-requested scan answers in chat once its result arrives, within this window.
    private (string Username, DateTimeOffset Deadline)? _pendingScanReply;
    private static readonly TimeSpan ScanReplyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Prefers the block a recent area scan actually saw at the named coordinates over the LLM's item guess.
    /// Falls back to the requested item when no fresh scan covers that cell.
    /// </summary>
    private string ResolveLocatedBlockName(string requestedItem, int x, int y, int z)
    {
        if (_lastAreaScan is not { } scan) return requestedItem;
        if (_timeProvider.UtcNow - scan.At > LocatedBlockScanMaxAge) return requestedItem;

        var observed = scan.Blocks.FirstOrDefault(b => b.X == x && b.Y == y && b.Z == z);
        if (observed is null || string.IsNullOrWhiteSpace(observed.Name)) return requestedItem;

        if (!string.Equals(observed.Name, requestedItem, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "[intent] located gather requested {Requested} but scan saw {Observed} at ({X},{Y},{Z}); mining the observed block.",
                requestedItem, observed.Name, x, y, z);
        }
        return observed.Name;
    }

    private async Task HandleChatEventAsync(WorldEvent worldEvent, CancellationToken ct)
    {
        if (chatInterpreter is null) return;
        if (worldEvent is not ChatEvent chat) return;

        // Player diagnostics are useful context, but are not commands to execute.
        if (chat.Message.StartsWith("[DEBUG]", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("[player feedback] <{Username}> {Message}", chat.Username, chat.Message);
            _chatLogger?.LogInbound(chat.Username, chat.Message);
            _chatHistory?.Record(chat.Username, chat.Message);
            return;
        }

        // Sprint 54: filter Minecraft server commands (/give, /summon, /tp, etc.)
        // from intent parsing. These are recorded in chat history for LLM context
        // but should never be interpreted as player commands to the agent.
        if (chat.Message.StartsWith('/'))
        {
            logger.LogDebug("[chat] <{Username}> server command (skipped): {Message}",
                chat.Username, chat.Message);
            _chatLogger?.LogInbound(chat.Username, chat.Message);
            _chatHistory?.Record(chat.Username, chat.Message);
            return;
        }

        logger.LogInformation("[chat] <{Username}> {Message}", chat.Username, chat.Message);
        _ = PushChatToDashboardAsync("player", chat.Username, chat.Message);
        _chatLogger?.LogInbound(chat.Username, chat.Message);

        using var thinkingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var thinkingTask = EnqueueThinkingIfSlowAsync(thinkingCts.Token);

        var building = _currentGoal as IBuildGoal;
        var snapshot = building is null ? _lastCompletedBuild : BuildSnapshot.Capture(building, _worldState);
        var chatState = _worldState.With(b =>
        {
            b.SetFact("currentGoal", _currentGoal?.Name ?? "idle", FactSource.Observed);
            if (_lastDeath is { } d)
            {
                b.SetFact("lastDeath", $"Last death: ({d.X},{d.Y},{d.Z}). Drops unconfirmed. Consider gearing up before retrieval.", FactSource.Observed);

            }

            if (chat.Equipment is not null) b.SetFact("equipment", chat.Equipment, FactSource.Observed);
            if (chat.Conditions is not null) b.SetFact("conditions", chat.Conditions, FactSource.Observed);
            if (snapshot is not null)
                b.SetFact("chatBuild", (building is null ? "Last completed " : "Active ") + snapshot.Summary, FactSource.Observed);
            if (_lastBuildScan is { } scan && ReferenceEquals(snapshot, scan.Build))
                b.SetFact("buildScan", $"{scan.At:HH:mm:ss} UTC: {scan.Result}", FactSource.Observed);
            if (_lastFailureReason is { } failure)
                b.SetFact("lastFailure", failure.ToString(), FactSource.Observed);
            if (_lastAreaScan is { } area)
                b.SetFact("areaScan", $"{area.At:HH:mm:ss} UTC: {area.Summary}\n{area.Grid}", FactSource.Observed);
        });
        if (_lastDeath is not null) chatState.Facts["deathSite"] = _lastDeath;
        if (_buildSite is not null) chatState.Facts["buildSite"] = _buildSite;
        var intent = await chatInterpreter.InterpretAsync(
            chat.Username, chat.Message, botName, chat.OnlinePlayers,
            chatState.Position, chat.PlayerPos, chatState, ct);

        await thinkingCts.CancelAsync();
        try { await thinkingTask.ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Slow-chat notification was cancelled with the request.");
        }

        // Sprint 11: log the resolved intent for visibility
        if (intent is not null)
            logger.LogInformation("[chat] <{Username}> -> {Intent}",
                chat.Username, intent.Intent);

        if (intent is null)
        {
            logger.LogDebug("[chat] not-addressed from <{Username}>: '{Snippet}'",
                chat.Username, chat.Message[..Math.Min(40, chat.Message.Length)]);
            return;
        }

        // Sprint 12: IMPORTANT — save the response BEFORE the switch.
        var pendingResponse = !string.IsNullOrEmpty(intent.Response)
            ? intent.Response : null;

        if (intent.Intent == "verify_build")
        {
            intent = intent with { Intent = "conversation", NextSteps = null };
            if (snapshot is null) pendingResponse = "I don't have a build with a known location to check yet.";
            else if (!snapshot.FitsQuery) pendingResponse = "This build exceeds my 4096-cell scan limit.";
            else
            {
                _pendingBuildCheck = (snapshot, _timeProvider.UtcNow.AddSeconds(15));
                _queue.Enqueue(snapshot.Query());
                pendingResponse = $"Checking {snapshot.Name} against its blueprint.";
            }
        }

        if (intent.Item == "follow_player" && chat.PlayerPos is null)
        {
            intent = intent with { Intent = "conversation" };
            pendingResponse = "I can't see where you are. Come closer and ask me again.";
        }

        if (Agent.Memory.SessionFacts.TryParse(chat.Message, botName, out var key, out var value))
        {
            intent = intent with { Intent = "remember", NextSteps = null };
            pendingResponse = "I couldn't save that to the wiki.";
            if (_memoryGateway is not null)
            {
                try
                {
                    await Agent.Memory.SessionFacts.SaveAsync(_memoryGateway, key, value, ct);
                    _chatHistory?.Remember($"{key} is {value}");
                    pendingResponse = $"Saved to the wiki: {key} is {value}.";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[memory] failed to store fact");
                }
            }
        }
        else if (intent.Intent.Equals("remember", StringComparison.OrdinalIgnoreCase))
            pendingResponse = $"Try: {botName}, remember that camp is near the river.";

        // A query mentioned in nextSteps is a request for an observation, not an
        // observation result. Dispatch it before replying and avoid repeating an
        // unverified environmental claim from the LLM response.
        var directQuery = ChatContext.BlockQuestion.Match(chat.Message);
        var queryStep = intent.NextSteps?.FirstOrDefault(step =>
            step.Contains("queryblocks", StringComparison.OrdinalIgnoreCase) ||
            step.Contains("query blocks", StringComparison.OrdinalIgnoreCase));
        if (directQuery.Success && intent.Intent != "remember")
            queryStep = directQuery.Value;
        if (queryStep is not null)
        {
            var queryCoordinates = System.Text.RegularExpressions.Regex.Match(
                queryStep, @"(?<!\d)(?<x>-?\d{1,8})\s*[,) ]\s*(?<y>-?\d{1,5})\s*[,) ]\s*(?<z>-?\d{1,8})(?!\d)");
            var queryPosition = queryCoordinates.Success
                ? new Position(
                    int.Parse(queryCoordinates.Groups["x"].Value),
                    int.Parse(queryCoordinates.Groups["y"].Value),
                    int.Parse(queryCoordinates.Groups["z"].Value))
                : _worldState.Position;
            _pendingBlockReply = (queryPosition, _timeProvider.UtcNow.AddSeconds(15));
            _queue.Enqueue(new ActionData
            {
                Tool = ActionProtocol.QueryBlocks,
                Arguments =
                {
                    ["x"] = queryPosition.X,
                    ["y"] = queryPosition.Y,
                    ["z"] = queryPosition.Z,
                }
            });
            pendingResponse = "I will check that location and report what I find.";
            logger.LogInformation(
                "[query] dispatched QueryBlocks from chat nextSteps at ({X},{Y},{Z})",
                queryPosition.X, queryPosition.Y, queryPosition.Z);
        }

        if (intent.Intent.Equals("scan_area", StringComparison.OrdinalIgnoreCase))
        {
            _queue.Enqueue(ActionFactory.Create("ScanArea", ("rx", ScanAreaTool.DefaultHorizontalRadius),
                ("ry", ScanAreaTool.DefaultVerticalRadius), ("rz", ScanAreaTool.DefaultHorizontalRadius)));
            _pendingScanReply = (chat.Username, _timeProvider.UtcNow.Add(ScanReplyTimeout));
            pendingResponse = "Scanning around me now.";
            logger.LogInformation("[scan] dispatched ScanArea from chat");
        }

        if (intent.Intent.Equals("drop_item", StringComparison.OrdinalIgnoreCase))
        {
            var dropCount = intent.Count is > 0 ? intent.Count.Value : 1;
            var dropItem = ResolveExactItemId(intent.Item);
            if (dropItem is null)
            {
                pendingResponse = $"I don't know an item called {intent.Item ?? "that"}. Which item should I drop?";
                logger.LogInformation("[drop] rejected unknown item from chat item={Item}", intent.Item);
            }
            else
            {
                _queue.Enqueue(ActionFactory.Create("DropItem", ("item", dropItem), ("count", dropCount)));
                pendingResponse = $"Dropping {dropCount} {dropItem}.";
                logger.LogInformation("[drop] dispatched DropItem from chat item={Item} count={Count}", dropItem, dropCount);
            }
        }

        if (intent.Intent.Equals("pick_up_item", StringComparison.OrdinalIgnoreCase))
        {
            _queue.Enqueue(ActionFactory.Create("PickUpItem", ("radius", PickUpItemTool.DefaultRadius)));
            pendingResponse = "Picking up the nearby items.";
            logger.LogInformation("[drop] dispatched PickUpItem from chat radius={Radius}", PickUpItemTool.DefaultRadius);
        }

        chatInterpreter.RecordBotSpoke();

        // Sprint 52: record the bot's response in chat history so the LLM
        // maintains conversational context across turns.
        if (pendingResponse is not null)
            _chatHistory?.Record(botName, pendingResponse, chat.Username);

        if (intent.Intent is "cancel" or "navigate" or "take_shelter" or "survive_night" or "patrol"
            or "gather" or "build" or "craft" or "place" or "smelt")
            _playerPriorityUntil = _timeProvider.UtcNow.AddSeconds(90);

        switch (intent.Intent.ToLowerInvariant())
        {
            case "cancel":
                CancelGoal();
                break;

            case "remember":
                break;

            case "command":
                // Sprint 56 (TSK-0277 / TSK-0287): deny list for LLM-dispatched server commands.
                // Blocks destructive/admin commands when AllowDestructiveCommands is false.
                // When AllowDestructiveCommands is true (explicit opt-in), denied commands
                // pass through with a warning log.
                if (intent.Item is not null && intent.Item.StartsWith('/'))
                {
                    var isCreativeAllowed = _worldState.IsCreativeMode && CommandPolicy.IsCreativeAllowed(intent.Item, CreativeAllowedCommands);
                    var isDenied = CommandPolicy.IsDenied(intent.Item, DeniedCommands) && !isCreativeAllowed;
                    var allowDestructive = safetyOptions?.Value?.AllowDestructiveCommands ?? false;

                    if (isDenied && !allowDestructive)
                    {
                        logger.LogWarning(
                            "[command] BLOCKED denied command '{Cmd}' from intent (goal={Goal}, AllowDestructiveCommands=false)",
                            intent.Item, _currentGoal?.Name ?? "none");
                        // Sprint 57 Wave D: enqueue the LLM's response so the player knows
                        // the command was refused, rather than receiving silence.
                        // Falls back to a terse explanation if no LLM response was generated.
                        var blockedMsg = pendingResponse ?? "Command was blocked by safety policy.";
                        _queue.Enqueue(new ActionData
                        {
                            Tool = "Chat",
                            Arguments = { ["message"] = blockedMsg }
                        });
                        _ = PushChatToDashboardAsync("bot", botName, blockedMsg);
                        if (pendingResponse is not null)
                            _chatHistory?.Record(botName, pendingResponse, chat.Username);
                        else
                            _chatHistory?.Record(botName, blockedMsg, chat.Username);
                        break;
                    }

                    if (isDenied)
                    {
                        logger.LogWarning(
                            "[command] ALLOWED denied command '{Cmd}' (AllowDestructiveCommands=true, goal={Goal})",
                            intent.Item, _currentGoal?.Name ?? "none");
                    }

                    logger.LogWarning(
                        "[command] dispatching '{Cmd}' (goal={Goal})",
                        intent.Item, _currentGoal?.Name ?? "none");

                    if (pendingResponse is not null)
                        logger.LogInformation("[chat] bot: {Response}", pendingResponse);
                    _queue.Enqueue(new ActionData
                    {
                        Tool = "Chat",
                        Arguments = { ["message"] = intent.Item }
                    });
                    _ = PushChatToDashboardAsync("bot", botName, intent.Item);
                    if (pendingResponse is not null)
                        _chatHistory?.Record(botName, pendingResponse, chat.Username);
                }
                else
                {
                    logger.LogWarning("[command] missing item or no leading slash: '{Item}'", intent.Item);
                }
                break;

            case "status" or "help":
                _worldState = _worldState.With(b =>
                    b.SetFact("currentGoal", _currentGoal?.Name ?? "idle", FactSource.Observed));
                if (pendingResponse is not null)
                    logger.LogInformation("[chat] bot: {Response}", pendingResponse);
                break;

            case "continue" or "resume":
                if (_interrupted is { } paused && _currentGoal is null)
                {
                    SetGoal(paused);
                    pendingResponse = $"Resuming {paused.Name}.";
                    break;
                }
                // Sprint 40 P0-B: Continue/resume intent — rehydrate stalled execution.
                // Clears the governor stall, refreshes inventory, and forces a replan.
                if (_currentGoal is not null)
                {
                    logger.LogInformation(
                        "[continue] rehydrating goal '{Goal}' — clearing governor stall, queueing GetStatus",
                        _currentGoal.Name);
                    replanGovernor?.Reset();
                    _lastReplanAt = DateTimeOffset.MinValue; // force immediate replan
                    _consecutiveFailures = 0;
                    _lastFailureReason = null;
                    _queue.Enqueue(new ActionData { Tool = "GetStatus" });
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.GoalSet, _currentGoal.Name,
                        new Dictionary<string, object?> { ["action"] = "continue" }));
                }
                else
                {
                    logger.LogInformation("[continue] no active goal to continue");
                }
                if (pendingResponse is not null)
                    logger.LogInformation("[chat] bot: {Response}", pendingResponse);
                break;

            case "survive_night" or "gather" or "build" or "craft" or "smelt" or "place":
                if (pendingResponse is not null)
                    logger.LogInformation("[chat] bot: {Response}", pendingResponse);
                if (_intentManager is not null)
                {
                    // Sprint 41: log intent draft fields so failures are visible in logs
                    logger.LogDebug(
                        "[intent] {Intent} draft: item={Item}, blueprint={Blueprint}, " +
                        "count={Count}, x={X}, y={Y}, z={Z}, confidence={Confidence}",
                        intent.Intent, intent.Item, intent.Blueprint,
                        intent.Count, intent.X, intent.Y, intent.Z, intent.Confidence);

                    // A gather that names a location must mine that location. Count-based
                    // goals complete from inventory already held and never move Leo.
                    if (intent.Intent == "gather" && intent.Item is not null
                        && intent.X is { } lx && intent.Y is { } ly && intent.Z is { } lz)
                    {
                        var locatedCount = intent.Count ?? LocatedGatherDefaultCount;
                        var locatedBlock = ResolveLocatedBlockName(intent.Item, lx, ly, lz);
                        logger.LogInformation(
                            "[intent] gather {Item} at ({X},{Y},{Z}) — mining the named location (count={Count}).",
                            locatedBlock, lx, ly, lz, locatedCount);
                        _queue.Enqueue(ActionFactory.Create("MineBlock",
                            ("block", locatedBlock), ("count", locatedCount), ("x", lx), ("y", ly), ("z", lz)));
                        break;
                    }

                    var goalRequest = _intentManager.BuildGoalRequest(intent);
                    if (goalRequest is not null)
                    {
                        logger.LogInformation(
                            "[intent] {Intent} -> goal request: {GoalName}",
                            intent.Intent, goalRequest.GoalName);

                        if (goalRequest is PlaceGoalRequest first && intent.NextSteps is { Count: > 0 } cells
                            && cells.All(step => step.StartsWith("place ", StringComparison.OrdinalIgnoreCase)))
                        {
                            var layout = ChatConstruction.CreateLayout(first, cells);
                            if (layout is null)
                                pendingResponse = "I need a distinct location for each block. What layout should I use?";
                            else
                                SetGoal(layout);
                            break;
                        }

                        // Sprint 54 (TSK-0205): multi-step chaining via nextSteps.
                        // When the LLM returns subsequent commands, create a
                        // TaskSequenceGoal that executes them in order.
                        if (intent.NextSteps is { Count: > 0 } && goalFactory is not null)
                        {
                            var allSteps = new List<IGoal>();
                            var firstGoal = await goalFactory.CreateAsync(
                                goalRequest.GoalName, goalRequest.Parameters, ct);
                            if (firstGoal is not null)
                                allSteps.Add(firstGoal);

                            foreach (var stepCmd in intent.NextSteps.Take(
                                TaskSequenceGoal.MaxSteps - 1))
                            {
                                var stepRequest = IntentManager.ParseCommandString(stepCmd);
                                if (stepRequest is null)
                                    logger.LogWarning("[chain] skipping step that could not be parsed: '{Step}'", stepCmd);
                                else
                                {
                                    var stepGoal = await goalFactory.CreateAsync(
                                        stepRequest.GoalName, stepRequest.Parameters, ct);
                                    if (stepGoal is not null)
                                        allSteps.Add(stepGoal);
                                }
                            }

                            if (allSteps.Count > 1)
                            {
                                var sequence = new TaskSequenceGoal(allSteps);
                                logger.LogInformation(
                                    "[intent] created sequence: {Count} steps [{Steps}]",
                                    allSteps.Count,
                                    string.Join(" → ", allSteps.Select(g => g.Name)));
                                SetGoal(sequence);
                            }
                            else if (allSteps.Count == 1)
                            {
                                SetGoal(allSteps[0]);
                            }
                        }
                        else
                        {
                            await TryCreateGoalFromChatAsync(goalRequest, ct);
                        }
                    }
                    else
                    {
                        logger.LogWarning(
                            "[intent] {Intent} could not create goal request — " +
                            "insufficient fields. item={Item}, blueprint={Blueprint}, " +
                            "count={Count}, x={X}, y={Y}, z={Z}",
                            intent.Intent, intent.Item, intent.Blueprint,
                            intent.Count, intent.X, intent.Y, intent.Z);
                    }
                }
                break;

            case "consume" or "equip_armor":
                if (_currentGoal is not null) CancelGoal();
                EnqueueReply(botName, pendingResponse ?? (intent.Intent == "consume"
                    ? "I'll check my food." : "I'll equip my best available armor."));
                pendingResponse = null;
                _queue.Enqueue(ActionFactory.Create(intent.Intent == "consume" ? "Consume" : "EquipArmor"));
                break;

            case "take_shelter":
                if (_currentGoal is not null) CancelGoal();
                EnqueueReply(botName, pendingResponse ?? "I'll find or make shelter here.");
                pendingResponse = null;
                _queue.Enqueue(ActionFactory.Create("BuildShelter", ("digRefuge", true)));
                break;

            case "patrol":
                if (_currentGoal is not null) CancelGoal();
                _queue.Enqueue(ActionFactory.Create("Wander", ("patrol", true), ("radius", 8)));
                break;

            case "navigate":
                if (intent.X is null && intent.Y is null && intent.Z is null &&
                    chat.PlayerPos is null && (intent.Item is null || intent.Item == "follow_player"))
                {
                    EnqueueReply(botName, "I can't see your position. Come closer so I can reach you.");
                    break;
                }
                if (pendingResponse is not null)
                    logger.LogInformation("[chat] bot: {Response}", pendingResponse);

                // Sprint 43 (P0-3): Selective CancelGoal — only stop if there's an active
                // conflicting goal (gather, build, craft). Don't stop for idle or wander.
                // The old unconditional CancelGoal fired SendEmergencyStop(), which cleared
                // the adapter queue and aborted pathfinder, then the MoveTo was enqueued
                // into the now-empty queue — wasting time and confusing the bot.
                if (_currentGoal is not null && !IsIdleOrWanderGoal(_currentGoal))
                {
                    CancelGoal();
                }
                else if (_currentGoal is not null)
                {
                    // Idle/wander goal — just clear the queue without emergency stop
                    _queue.Clear();
                    lock (_pendingLock) _pendingActions.Clear();
                    _correlatedActions.Clear();
                    _placeBlockContexts.Clear();
                }

                if (pendingResponse is not null)
                {
                    EnqueueReply(botName, pendingResponse);
                    pendingResponse = null;
                }

                // Sprint 55 Wave C: multi-step navigation via nextSteps.
                // Parse each nextStep that looks like a relative move command
                // (e.g. "move 10 blocks east") and enqueue absolute MoveTo actions.
                var moveActions = new List<ActionData>();

                if (intent.Item == "follow_player" && chat.PlayerPos is { } targetPlayer)
                {
                    moveActions.Add(ActionFactory.Create("MoveTo", ("x", targetPlayer.X), ("y", targetPlayer.Y),
                        ("z", targetPlayer.Z), ("followPlayer", chat.Username), ("playerCommand", true)));
                }
                else if (intent.X is { } nx && intent.Y is { } ny && intent.Z is { } nz)
                {
                    moveActions.Add(new ActionData
                    {
                        Tool = "MoveTo",
                        Arguments = { ["x"] = nx, ["y"] = ny, ["z"] = nz }
                    });
                }
                // Sprint 55 Wave C (TSK-0256): entity-targeted navigation fallback.
                // When navigate intent has no coords but item names an entity type,
                // find the nearest matching observed entity and navigate to it.
                else if (!string.IsNullOrWhiteSpace(intent.Item)
                    && _worldState.Facts.TryGetValue("nearbyEntitiesRaw", out var ner)
                    && ner is string nerJson)
                {
                    try
                    {
                        var observed = System.Text.Json.JsonSerializer
                            .Deserialize<ObservedEntityDto[]>(nerJson);
                        var match = observed?
                            .Where(e => string.Equals(e.Name, intent.Item,
                                StringComparison.OrdinalIgnoreCase))
                            .MinBy(e => e.Distance);
                        if (match is not null)
                        {
                            logger.LogInformation(
                                "[navigate] entity-targeted: {Entity} at ({X},{Y},{Z}) " +
                                "distance={Dist:F0}blk",
                                match.Name, match.X, match.Y, match.Z, match.Distance);
                            moveActions.Add(new ActionData
                            {
                                Tool = "MoveTo",
                                Arguments =
                                {
                                    ["x"] = match.X,
                                    ["y"] = match.Y,
                                    ["z"] = match.Z,
                                }
                            });
                        }
                    }
                    catch (Exception ex) { logger.LogWarning(ex, "Failed to parse named location from chat; falling through to player pos."); }
                }

                // Fallback: navigate to player position ("come here" pattern)
                if (moveActions.Count == 0 && chat.PlayerPos is { } playerPos)
                {
                    moveActions.Add(new ActionData
                    {
                        Tool = "MoveTo",
                        Arguments =
                        {
                            ["x"] = playerPos.X,
                            ["y"] = playerPos.Y,
                            ["z"] = playerPos.Z,
                            ["meetPlayer"] = chat.Username,
                        }
                    });
                }

                // Parse nextSteps for additional relative moves
                if (intent.NextSteps is { Count: > 0 })
                {
                    var currentPos = _worldState.Position;
                    foreach (var step in intent.NextSteps)
                    {
                        var nextPos = ParseRelativeMove(step, currentPos);
                        if (nextPos is not null)
                        {
                            moveActions.Add(new ActionData
                            {
                                Tool = "MoveTo",
                                Arguments = { ["x"] = nextPos.X, ["y"] = nextPos.Y, ["z"] = nextPos.Z }
                            });
                            currentPos = nextPos; // chain: next step from this step's target
                        }
                    }
                }

                // Enqueue all moves (they will execute sequentially)
                foreach (var action in moveActions)
                {
                    // playerCommand routes the adapter through the 24-hop player-following
                    // navigator, which cannot cross long distances. Only player-relative
                    // and death-site moves need it; plain coordinates use goto().
                    var isDeathSite = intent.Item == "deathSite";
                    if (isDeathSite) action.Arguments["recoverDrops"] = true;
                    if (isDeathSite || action.Arguments.ContainsKey("meetPlayer"))
                        action.Arguments["playerCommand"] = true;
                    _queue.Enqueue(action);
                }

                if (moveActions.Count > 1)
                {
                    logger.LogInformation(
                        "[navigate] enqueued {Count} sequential moves", moveActions.Count);
                }
                break;

            case "conversation":
                logger.LogInformation("[chat] conversational response for <{Username}>: '{Response}'",
                    chat.Username, pendingResponse?.Length > 80 ? pendingResponse[..80] : pendingResponse);
                break;
            case "clarify":
                // Low-confidence — bot sends the clarification question (in pendingResponse)
                break;
        }

        if (pendingResponse is not null) EnqueueReply(botName, pendingResponse);
    }

    private void ReplacePendingPlan(IEnumerable<ActionData> actions)
    {
        lock (_pendingLock)
        {
            _queue.DiscardPlan(_pendingActions);
            _pendingActions.Clear();
            _pendingActions.AddRange(actions);
            _queue.EnqueueAll(_pendingActions);
        }
    }

    private void EnqueueReply(string botName, string response)
    {
        // A slash at the beginning of any chunk must stay conversational.
        foreach (var chunk in SplitResponse(response, _chatMaxResponseLength))
        {
            var message = chunk.TrimStart().StartsWith('/') ? "Command text: " + chunk : chunk;
            _queue.Enqueue(ActionFactory.Create("Chat", ("message", message)));
            _ = PushChatToDashboardAsync("bot", botName, message);
        }
    }

    private void TryCompleteCurrentGoalFromWorldUpdate()
    {
        if (_currentGoal is null) return;
        if (!_currentGoal.IsComplete(_worldState)) return;

        // Sprint 56 (TSK-0274): TaskSequenceGoal may report complete when the current
        // step finishes but more steps remain. Advance instead of nullifying.
        if (_currentGoal is TaskSequenceGoal seq)
        {
            if (seq.TryAdvance())
            {
                logger.LogInformation(
                    "[sequence] advanced via event to step {Step}/{Total}: {Goal}",
                    seq.CurrentStepIndex + 1, seq.TotalSteps, seq.Name);
                // Sprint 57 Wave D: use shared reset so event-path advancement
                // doesn't leave stale failure counters or governor state.
                ResetForNextSequenceStep(seq);
                _ = PushGoalToDashboardAsync();
                return;
            }
            // No more steps — fall through to full completion below.
        }

        // Sprint 37: diagnostic logging for premature goal completion via event path.
        // Sprint 40 P0-B: include position for debugging.
        if (_currentGoal is IItemSpecGoal isg)
            logger.LogInformation(
                "[goal] event-completed: {Goal} (gameMode={GameMode}, stale={Stale}, " +
                "inventory=[{Inventory}], target={Target}) pos=({PosX},{PosY},{PosZ})",
                _currentGoal.Name, _worldState.GameMode, _worldState.IsInventoryStale,
                SummarizeTaskRelevantInventory(_currentGoal), isg.TargetCount,
                _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);

        if (_currentGoal is IBuildGoal finishedBuild)
            _lastCompletedBuild = BuildSnapshot.Capture(finishedBuild, _worldState);
        logger.LogInformation("[goal] completed: {Goal} | inventory: [{Inventory}]",
            _currentGoal.Name, SummarizeTaskRelevantInventory(_currentGoal));
        _currentGoal = null;
        _consecutiveFailures = 0;
        _lastFailureReason = null;
        // Sprint 15 P1 (Sprint 13 D3): clear recovery rate-limiter so the next run
        // of the same goal can trigger recovery fresh if it fails again.
        _lastRecoveredGoalName = null;
        ReplacePendingPlan([]);
        // Sprint 25 P0-D: clear correlation tracking on goal completion.
        _correlatedActions.Clear();
        _placeBlockContexts.Clear();
        // Sprint 18: emit stop so Node.js also aborts the in-progress mine action.
        SendEmergencyStop();
        _ = PushGoalToDashboardAsync();
    }

    // Sprint 39 P1-C: accepts GoalRequest (was ChatInterpretation) — caller resolves via IntentManager.
    private async Task TryCreateGoalFromChatAsync(GoalRequest goalRequest, CancellationToken ct)
    {
        if (goalFactory is null) return;

        try
        {
            var goal = await goalFactory.CreateAsync(goalRequest.GoalName, goalRequest.Parameters, ct);
            if (goal is not null)
            {
                SetGoal(goal);
                logger.LogInformation("Chat created goal: {Goal}", goal.Name);
            }
            else
            {
                logger.LogWarning("Chat goal '{Name}' could not be created.", goalRequest.GoalName);
                _queue.Enqueue(new ActionData
                {
                    Tool = "Chat",
                    Arguments = { ["message"] = "Sorry, I don't know how to do that yet." }
                });
                chatInterpreter?.RecordBotSpoke();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error creating goal from chat: {Name}", goalRequest.GoalName);
        }
    }

    /// <summary>
    /// Tells the player what an empty search found: blocked built-structure logs and
    /// harvestable substitutes. The player decides whether to accept a substitute.
    /// </summary>
    private void OfferSubstitutes(BlockNotFoundEvent bnf)
    {
        var hasAlternatives = bnf.Alternatives is { Count: > 0 };
        if (!hasAlternatives && bnf.StructureBlocked == 0) return;

        var now = _timeProvider.UtcNow;
        var isRepeat = string.Equals(_lastSubstituteOfferBlock, bnf.Block, StringComparison.OrdinalIgnoreCase)
            && (now - _lastSubstituteOfferAt).TotalSeconds < SubstituteOfferCooldownSeconds;
        if (isRepeat) return;
        _lastSubstituteOfferBlock = bnf.Block;
        _lastSubstituteOfferAt = now;

        var message = $"No {bnf.Block} within search range.";
        if (bnf.StructureBlocked > 0)
            message += $" {bnf.StructureBlocked} in built structures, which I'm leaving alone.";
        message += hasAlternatives
            ? $" Usable substitutes nearby: {string.Join(", ", bnf.Alternatives!.OrderByDescending(kv => kv.Value).Take(MaxSubstituteOffers).Select(kv => $"{kv.Key} x{kv.Value}"))}. Tell me which to gather instead (e.g. \"gather 16 <name>\") or bring me {bnf.Block}."
            : $" No substitutes nearby. Bring me {bnf.Block} or tell me where to find it.";
        _queue.Enqueue(ActionFactory.Create("Chat", ("message", message)));
    }

    /// <summary>
    /// Queues a spatial scan around the bot before the substitute offer, so a nearby block
    /// that the deterministic search missed can still be mined by explicit position.
    /// Returns false when the per-block scan budget is spent.
    /// </summary>
    private bool TryScheduleScanRecovery(BlockNotFoundEvent bnf)
    {
        var used = _scanRecoveryCounts.GetValueOrDefault(bnf.Block);
        if (used >= MaxScanRecoveriesPerBlock) return false;

        _scanRecoveryCounts[bnf.Block] = used + 1;
        _pendingScanRecovery = bnf;
        logger.LogInformation("[scan] No {Block} found by search; scanning nearby ({Attempt}/{Max}).",
            bnf.Block, used + 1, MaxScanRecoveriesPerBlock);
        _queue.Enqueue(ActionFactory.Create("ScanBlocks",
            ("block", bnf.Block), ("radius", ScanRecoveryRadius)));
        return true;
    }

    /// <summary>
    /// Mines the first harvestable block from a scan that answers a pending miss.
    /// Offers substitutes when the scan found nothing harvestable.
    /// </summary>
    private void MineScannedBlockOrOffer(BlocksScannedEvent bse)
    {
        if (_pendingScanRecovery is not { } pending
            || !string.Equals(pending.Block, bse.Block, StringComparison.OrdinalIgnoreCase))
            return;
        _pendingScanRecovery = null;

        var target = bse.Blocks.FirstOrDefault(b => b.Harvestable);
        if (target is null)
        {
            logger.LogInformation("[scan] {Block}: {Count} found nearby, none harvestable.",
                bse.Block, bse.Blocks.Count);
            OfferSubstitutes(pending);
            return;
        }

        logger.LogInformation("[scan] Mining {Block} at ({X},{Y},{Z}) from scan.",
            target.Name, target.X, target.Y, target.Z);
        _queue.Enqueue(ActionFactory.Create("MineBlock",
            ("block", bse.Block), ("count", 1), ("x", target.X), ("y", target.Y), ("z", target.Z)));
    }

    private void TryRouteAsError(WorldEvent worldEvent)
    {
        string? errMsg = null;
        if (worldEvent is BlockNotFoundEvent bnf && bnf.MinedCount == 0)
        {
            errMsg = $"blockNotFound:{bnf.Block}";
            logger.LogWarning("No {Block} found in range — will count as failure.", bnf.Block);
            // TSK-0021: track per-block failure count for progressive wander radius.
            var countKey = $"event:BlockNotFound:Count:{bnf.Block}";
            // Sprint 56 (TSK-0276): Robust read — handle both string and int storage.
            // HtnTaskLibrary reads as string and int.TryParses, so store as string.
            var prevCount = _worldState.Facts.TryGetValue(countKey, out var pc)
                && int.TryParse(pc?.ToString(), out var pci)
                ? pci : 0;
            _worldState = _worldState.With(b =>
                b.SetFact(countKey, (prevCount + 1).ToString(), FactSource.Observed));
            if (!TryScheduleScanRecovery(bnf)) OfferSubstitutes(bnf);
        }
        else if (worldEvent is ErrorEvent err)
        {
            // Sprint 41: include position/block context in the log line when available.
            var posContext = err.X.HasValue
                ? $" at ({err.X},{err.Y},{err.Z})"
                : "";
            var blockContext = err.Block ?? err.Material ?? err.Item;
            var detail = blockContext is not null
                ? $" block={blockContext}{posContext}"
                : posContext;
            errMsg = $"{err.Action}:{err.Message}{detail}";
            logger.LogWarning(
                "Game error [{Action}]: {Message}{Detail}",
                err.Action, err.Message, detail);
        }
        if (errMsg is not null)
        {
            _gameErrors.Writer.TryWrite(errMsg);
            // TSK-0549: a survival place failure for a material the bot does not hold will
            // repeat forever if the cell stays planned. Skip it before the correlated action fails.
            if (worldEvent is ErrorEvent missingEv
                && missingEv.Action.Equals("place", StringComparison.OrdinalIgnoreCase)
                && missingEv.Message.Contains("not in inventory", StringComparison.OrdinalIgnoreCase)
                && !_worldState.IsCreativeMode)
            {
                MarkSkippedBlock("missingMaterial");
            }
            // Sprint 25 P0-D: error events indicate action failure — find and transition.
            // Sprint 36: map Node.js wire action names to C# tool names for proper
            // correlation. Node.js sends lowercase action names (e.g. "mine", "move")
            // while the C# tool registry uses PascalCase (e.g. "MineBlock", "MoveTo").
            if (worldEvent is BlockNotFoundEvent)
                FailCorrelatedActionByTool("MineBlock");
            else if (worldEvent is ErrorEvent errEv)
                FailCorrelatedActionByTool(MapNodeActionToToolName(errEv.Action));
        }
    }

    /// <summary>
    /// Maps Node.js wire-protocol action names to C# tool names for action correlation.
    /// Node.js sends lowercase action names in error events (e.g. "mine", "move"),
    /// but the C# tool registry and PendingAction store PascalCase names (e.g. "MineBlock", "MoveTo").
    /// </summary>
    private static string MapNodeActionToToolName(string nodeAction) => nodeAction.ToLowerInvariant() switch
    {
        "mine"               => "MineBlock",
        "move"               => "MoveTo",
        "place"              => "PlaceBlock",
        "wander"             => "Wander",
        "chat"               => "Chat",
        "findflatarea"       => "FindFlatArea",
        "findreachableblock" => "FindReachableBlock",
        "craft"              => "CraftItem",
        "smelt"              => "SmeltItem",
        "getstatus"          => "GetStatus",
        "status"             => "GetStatus",
        _                    => nodeAction, // fallback: pass through unchanged
    };

    // ── Action dispatch ────────────────────────────────────────────────────────

    private async Task DispatchActionsAsync(CancellationToken ct)
    {
        var maxFailures = maxConsecutiveFailures;
        var planContext = new Dictionary<string, object?>();

        while (!ct.IsCancellationRequested)
        {
            if (_currentGoal is null && _queue.IsEmpty && !_actionDispatchedThisCycle &&
                _timeProvider.UtcNow >= _playerPriorityUntil && _timeProvider.UtcNow >= _nextAutonomousShelterAt &&
                ShelterDecision.ShouldSecure(_worldState))
            {
                _nextAutonomousShelterAt = _timeProvider.UtcNow.AddMinutes(2);
                logger.LogInformation("[shelter] Starting autonomous safety goal");
                SetGoal(new SurviveNightGoal());
            }
            if (_queue.IsEmpty && _currentGoal is not null && !_actionDispatchedThisCycle)
            {
                // Intermediate placement snapshots spend dirt before the roof seals.
                // Let the current job finish before deciding to gather or build again.
                if ((_currentGoal is SurviveNightGoal &&
                    (PendingCountOfTool("BuildShelter") > 0 || PendingCountOfTool("MineBlock") > 0)) ||
                    (_currentGoal is CraftItemGoal or IItemSpecGoal &&
                    (PendingCountOfTool("CraftItem") > 0 || PendingCountOfTool("MineBlock") > 0 ||
                     PendingCountOfTool("SmeltItem") > 0)))
                {
                    SweepTimedOutActions();
                    await Task.Delay(100, ct);
                    continue;
                }

                // Sprint 22 D-1: staleness debug log at IsComplete call site.
                // Fires only when stale (SetGoal → before first GetStatus arrives),
                // so this is infrequent and won't flood logs during normal operation.
                if (_worldState.IsInventoryStale)
                    logger.LogDebug(
                        "[goal] {Goal}: IsComplete deferred — inventory stale (awaiting GetStatus)",
                        _currentGoal.Name);

             if (_currentGoal.IsComplete(_worldState))
                {
                    // Sprint 37: diagnostic logging for gather goal completion — log game mode,
                    // stale flag, and actual inventory so we can debug why goals complete early.
                    if (_currentGoal is IItemSpecGoal && _worldState.IsInventoryStale)
                        logger.LogWarning(
                            "[goal] {Goal} completed while inventory STALE (gameMode={GameMode}, " +
                            "inventory=[{Inventory}]) — may be premature",
                            _currentGoal.Name, _worldState.GameMode,
                            SummarizeTaskRelevantInventory(_currentGoal));
                    else if (_currentGoal is IItemSpecGoal itemGoal2)
                        logger.LogInformation(
                            "[goal] {Goal} completed (gameMode={GameMode}, stale={Stale}, " +
                            "inventory=[{Inventory}], target={Target})",
                            _currentGoal.Name, _worldState.GameMode, _worldState.IsInventoryStale,
                            SummarizeTaskRelevantInventory(_currentGoal), itemGoal2.TargetCount);

                    if (_currentGoal is IBuildGoal finishedBuild)
                        _lastCompletedBuild = BuildSnapshot.Capture(finishedBuild, _worldState);
                    logger.LogInformation("[goal] completed: {Goal} | inventory: [{Inventory}]",
                        _currentGoal.Name, SummarizeTaskRelevantInventory(_currentGoal));

                    // Sprint 54 (TSK-0205): multi-step sequence advancement.
                    // When a step in a TaskSequenceGoal completes, advance to the next step.
                    if (TryAdvanceSequence())
                    {
                        logger.LogInformation(
                            "[sequence] advanced to step {Step}/{Total}: {Goal}",
                            ((TaskSequenceGoal)_currentGoal!).CurrentStepIndex + 1,
                            ((TaskSequenceGoal)_currentGoal!).TotalSteps,
                            _currentGoal!.Name);
                        planContext.Clear();
                        lock (_pendingLock) _pendingActions.Clear();
                        continue;
                    }

                    _currentGoal = null; _consecutiveFailures = 0; planContext.Clear();
                    lock (_pendingLock) _pendingActions.Clear();
                    continue;
                }
                if (_currentGoal.HasFailed(_worldState) || _consecutiveFailures >= maxFailures)
                {
                    var reason = _currentGoal.HasFailed(_worldState)
                        ? _lastFailureReason?.ToString() ?? FailureReason.Unknown.ToString()
                        : (_lastFailureReason ?? FailureReason.ConsecutiveFailures).ToString();
                    _currentGoal.FailureReason = reason;
                    _lastAbandonedGoalName = _currentGoal.Name;

                    // Sprint 54 (TSK-0205): if a sequence step fails, report which step
                    // and stop the entire sequence (don't continue to next step).
                    if (_currentGoal is TaskSequenceGoal seq)
                    {
                        logger.LogWarning(
                            "[sequence] step {Step}/{Total} failed: {Goal} (reason={Reason})",
                            seq.CurrentStepIndex + 1, seq.TotalSteps, seq.CurrentStep.Name, reason);
                    }

                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.ReplanTriggered, _currentGoal.Name));
                    logger.LogWarning("[goal] failed: {Goal} (failures={FailureCount}, reason={Reason}) | inventory: [{Inventory}]",
                        _currentGoal.Name, _consecutiveFailures, reason, SummarizeTaskRelevantInventory(_currentGoal));
                    _currentGoal = null; _consecutiveFailures = 0; _lastFailureReason = null;
                    planContext.Clear();
                    lock (_pendingLock) _pendingActions.Clear();
                    continue;
                }

                // Sprint 21 P0-B: pre-plan governor check. When already STALLED, skip PlanAsync
                // entirely and wait 10s before rechecking. Previously PlanAsync was called every
                // 2s even during STALL (governor only checked *after* the plan was created), which
                // wasted planner CPU and produced misleading plan-sequence log lines.
                //
                // Sprint 40 P0-B: TryAutoRecover checks the 60s recovery timeout so the
                // governor can exit STALLED state even in the pre-plan check path. Previously
                // only Evaluate() could auto-recover, but it was never called during the
                // pre-plan stall check — causing the agent to stall indefinitely.
                if (replanGovernor?.IsStalled == true)
                {
                    // Try auto-recovery based on elapsed timeout
                    if (replanGovernor.TryAutoRecover())
                    {
                        logger.LogInformation(
                            "[governor] auto-recovered from STALLED after timeout — allowing replan");
                    }
                    else
                    {
                        _lastReplanAt = _timeProvider.UtcNow;
                        logger.LogDebug(
                            "[governor] STALLED — skipping PlanAsync, waiting 10s before retry check");
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                        continue;
                    }
                }

                // Sprint 40 P0-B / Sprint 57 P0: stale-inventory pre-plan guard.
                // When inventory is stale for an inventory-dependent goal (IItemSpecGoal),
                // enqueue a GetStatus to refresh inventory BEFORE planning.
                //
                // Sprint 57 fix: previously this guard only enqueued GetStatus and
                // continued — but the next loop iteration fell through to plan generation
                // because GetStatus was "pending" (the stale+no-pending check didn't
                // match). The guard now has TWO branches:
                //   1. No GetStatus pending → enqueue one, then wait.
                //   2. GetStatus is pending → keep waiting until stale clears or timeout.
                //
                // This ensures inventory is actually fresh before ANY plan is generated,
                // preventing the "plan generated with empty inventory → all actions fail"
                // pattern that has plagued gather and build goals for multiple sprints.
                //
                // Sprint 60 Wave E (TSK-0301): also check <see cref="WorldState.IsInventoryFresh"/>
                // timestamp model alongside the boolean <see cref="WorldState.IsInventoryStale"/>.
                // The boolean flag is only set by SetGoal and cleared after the first StatusEvent,
                // so it never fires during active goals. The timestamp model catches drift during
                // long-running goals where inventory hasn't been refreshed in >60s.
                if (_currentGoal is IItemSpecGoal && (_worldState.IsInventoryStale || !_worldState.IsInventoryFresh()))
                {
                    if (!HasPendingActionOfTool("GetStatus") && !HasPendingActionOfTool("Status"))
                    {
                        var age = _worldState.LastFreshInventoryAt is not null
                            ? $"{(DateTimeOffset.UtcNow - _worldState.LastFreshInventoryAt.Value).TotalSeconds:F0}s"
                            : "never";
                        logger.LogInformation(
                            "[goal] {Goal}: inventory stale (stale={Stale}, freshAge={Age}) — deferring plan, queueing GetStatus | " +
                            "inventory: [{Inventory}] pos=({PosX},{PosY},{PosZ})",
                            _currentGoal.Name, _worldState.IsInventoryStale, age,
                            SummarizeTaskRelevantInventory(_currentGoal),
                            _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                        _queue.Enqueue(new ActionData { Tool = "GetStatus" });
                    }
                    else
                    {
                        // Sprint 57: GetStatus is in-flight — wait for it to complete.
                        // Log at Debug level to avoid flood (fires every cycle while waiting).
                        logger.LogDebug(
                            "[goal] {Goal}: inventory not fresh (stale={Stale}) — waiting for GetStatus to complete",
                            _currentGoal.Name, _worldState.IsInventoryStale);
                    }

                    // IMPORTANT: Do NOT fall through to plan generation while inventory
                    // is stale or not fresh. Continue looping until StatusEvent clears.
                    await Task.Delay(50, ct);
                    continue;
                }

                // Sprint 18: minimum replan interval — prevents replanning storm under the
                // fire-and-forget architecture where tools return in <1 ms after sending to Node.js.
                // Without this, the planner runs ~3x/second; with it, at most once per 2 seconds.
                if ((_timeProvider.UtcNow - _lastReplanAt) < TimeSpan.FromSeconds(MinReplanIntervalSeconds))
                {
                    await Task.Delay(50, ct);
                    continue;
                }

                // Sprint 60 (TSK-0345): Event-driven replan flood guard.
                // If meaningful events arrived within EventSettleTimeout, the previous plan's
                // actions are still being processed by the adapter — wait for events to settle
                // before creating a new plan. This prevents flooding the adapter with duplicate
                // actions (e.g., creating a new build plan every 2s while the bot is still placing
                // blocks from the previous plan). Falls through after MaxPostDispatchSettle to
                // prevent indefinite stall when events are lost.
                var timeSinceLastEvent = _timeProvider.UtcNow - _lastMeaningfulEventAt;
                if (timeSinceLastEvent < EventSettleTimeout)
                {
                    var timeSinceLastReplan = _timeProvider.UtcNow - _lastReplanAt;
                    if (timeSinceLastReplan < MaxPostDispatchSettle)
                    {
                        logger.LogTrace(
                            "[replan] deferring — events arriving ({Elapsed:F0}ms ago), " +
                            "waiting for settle (timeout={MaxSettleSec}s)",
                            timeSinceLastEvent.TotalMilliseconds,
                            MaxPostDispatchSettle.TotalSeconds);
                        await Task.Delay(100, ct);
                        continue;
                    }
                    logger.LogDebug(
                        "[replan] forcing replan after {Elapsed:F0}s settle timeout — " +
                        "events still arriving but MaxPostDispatchSettle elapsed",
                        MaxPostDispatchSettle.TotalSeconds);
                }

                try
                {
                    var planningGoal = CreatePlanningGoal(_currentGoal, _worldState);
                    var plan = await planner.PlanAsync(planningGoal, _worldState, ct);

                    // Sprint 52 diagnostic: raw action dump to trace MoveTo source (TSK-0121).
                    // DecomposeBuild creative path claims no MoveTo, but plan summary shows one.
                    // This log captures the EXACT actions from the planner before any processing.
                    var rawActions = string.Join(",", plan.Actions.Take(5).Select(a => a.Tool));
                    var totalActions = plan.Actions.Count;
                    logger.LogDebug(
                        "[plan-raw] {Goal}: {N} total actions, first 5: [{Actions}] | planner={Planner}",
                        _currentGoal.Name, totalActions, rawActions,
                        planner.GetType().Name);

                    // Sprint 19: governor evaluates plan fingerprint before enqueueing.
                    // Fingerprint = goal key + action type sequence (excludes parameters
                    // since Wander coordinates change each cycle).
                    var actionSequence = string.Join(",", plan.Actions.Select(a => a.Tool));
                    var fingerprint = $"{_currentGoal.Name}:{actionSequence}";
                    var waitingForDawn = planningGoal is SurviveNightGoal &&
                        string.Equals(_worldState.Facts.GetValueOrDefault("inShelter")?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
                    if (replanGovernor is not null && !waitingForDawn)
                    {
                        var verdict = replanGovernor.Evaluate(fingerprint);
                        if (verdict == ReplanVerdict.Stalled)
                        {
                            _lastReplanAt = _timeProvider.UtcNow;
                            var stallDelaySec = (int)replanGovernor.CurrentStallDelay.TotalSeconds;
                            logger.LogWarning(
                                "[governor] STALLED: goal '{Goal}' — plan repeated with no inventory change (Σ={InvSum}). Auto-retry in {RetrySec}s.",
                                _currentGoal.Name, _worldState.Inventory.Values.Sum(), stallDelaySec);

                            // Sprint 54: enhanced stall message with goal-specific detail.
                            var stallDetail = BuildStallDetail();
                            _queue.Enqueue(new ActionData
                            {
                                Tool = "Chat",
                                Arguments =
                                {
                                    ["message"] =
                                        $"I'm stuck on {_currentGoal.Name} — {stallDetail} " +
                                        $"Waiting {stallDelaySec}s before retrying."
                                }
                            });

                            // Sprint 54: LLM replanning — when stalled, ask the LLM to
                            // analyze the state and suggest remediation steps.
                            _ = TryLlmReplanOnStallAsync(ct);

                            continue;
                        }
                    }

                    foreach (var planAction in plan.Actions)
                        foreach (var kv in planContext)
                            planAction.Context.TryAdd(kv.Key, kv.Value);
                    ReplacePendingPlan(plan.Actions);
                    _actionDispatchedThisCycle = false;
                    _blocksPlacedThisCycle = 0;
                    _cycleOutcomes.Clear();
                    _lastReplanAt = _timeProvider.UtcNow; // Sprint 18: record plan time
                    // Sprint 19: log action sequence for tracing plan structure
                    // TSK-0019: RLE-compress consecutive repeated actions (e.g. PlaceBlock×63)
                    var displaySequence = RleCompressActions(plan.Actions.Select(a => a.Tool));
                    logger.LogInformation(
                        "[plan] {Goal}: {ActionCount} actions [{ActionSequence}] | " +
                        "inventory: [{Inventory}] pos=({PosX},{PosY},{PosZ})",
                        _currentGoal.Name, plan.Actions.Count, displaySequence,
                        SummarizeTaskRelevantInventory(_currentGoal),
                        _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.PlanCreated, _currentGoal.Name,
                        new Dictionary<string, object?> { ["actionCount"] = plan.Actions.Count }));
                }
                catch (Exception ex)
                {
                    if (_currentGoal is not null)
                        _currentGoal.FailureReason = FailureReason.NoValidActions.ToString();
                    logger.LogWarning(ex, "Planning failed for goal '{Goal}'.", _currentGoal?.Name);
                    _currentGoal = null;
                    _lastFailureReason = null;
                }
            }

            var action = _queue.Dequeue();
            if (action is not null)
            {
                // Sprint 36: skip dispatching a MineBlock action when there is already
                // one in-flight (Dispatched state). Under fire-and-forget dispatch, the
                // C# planner replans every 2s and re-pushes the same MineBlock actions,
                // flooding the Node.js command queue faster than the bot can dig.
                // This prevents redundant commands while still allowing the in-flight
                // action to report progress via blockMined events.
                if (IsFireAndForgetTool(action.Tool) && PendingCountOfTool(action.Tool) >= MaxConcurrentForTool(action.Tool))
                {
                    // Sprint 52: reduce "skipped - already in-flight" log spam.
                    // PlaceBlock is dispatched ~200 times per cycle; only the first
                    // one actually flies. Log at Trace so it's invisible by default.
                    logger.LogTrace("[dispatch] {Tool} skipped — already in-flight", action.Tool);
                    continue;
                }

                _actionDispatchedThisCycle = true;
                // Sprint 15 P1: record dispatch time for stall detection
                _lastActionDispatchedAt = _timeProvider.UtcNow;
                lock (_pendingLock)
                {
                    _pendingActions.RemoveAll(pending => ReferenceEquals(pending, action));
                }
                Guid correlationId = Guid.Empty;
                try
                {
                    // Sprint 51 (Wave B): merge only context keys that are declared in the
                    // target tool's InputSchema properties. This prevents schema validation
                    // failures from undeclared properties (audit finding: the old code copied
                    // ALL non-internal context into Arguments, which could cause
                    // ToolDispatcher.ValidateAgainstSchema to reject valid dispatches).
                    // Internal keys (prefixed with underscore or correlationId) are excluded.
                    // ToolResult.Data from previous actions is already fed back into planContext
                    // (line 1520), so context carry works end-to-end: SearchMemory writes
                    // nearestX/Y/Z → planContext → action.Context → Arguments (here) → MoveTo.
                    var schemaProps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (toolCaller is ToolDispatcher dispatcher)
                    {
                        var tool = dispatcher.Get(action.Tool);
                        if (tool?.InputSchema.ValueKind == JsonValueKind.Object)
                        {
                            var schema = tool.InputSchema;
                            if (schema.TryGetProperty("properties", out var props))
                            {
                                foreach (var prop in props.EnumerateObject())
                                    schemaProps.Add(prop.Name);
                            }
                        }
                    }
                    foreach (var kv in action.Context)
                    {
                        if (kv.Key.StartsWith('_') ||
                            kv.Key.Equals("correlationId", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (schemaProps.Contains(kv.Key))
                            action.Arguments.TryAdd(kv.Key, kv.Value);
                    }
                    // Sprint 60 (TSK-0322): Use SerializeToElement instead of
                    // serialize→parse round-trip to preserve numeric type fidelity.
                    var argsElement = JsonSerializer.SerializeToElement(action.Arguments);

                    var actionTimeoutSec = GetActionTimeoutSeconds(action.Tool);
                    using var timeoutCts = new CancellationTokenSource(
                        TimeSpan.FromSeconds(actionTimeoutSec));
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                        ct, timeoutCts.Token);

                    // Sprint 25 P0-D: generate correlationId for action lifecycle tracking.
                    correlationId = Guid.NewGuid();
                    action.Context["correlationId"] = correlationId.ToString();
                    var pending = new PendingAction(correlationId, action.Tool,
                        _timeProvider.UtcNow, ActionLifecycle.Dispatched);
                    _correlatedActions[correlationId] = pending;

                    // Sprint 42 (TSK-0075): store PlaceBlock build context for checkpoint advancement
                    // on confirmed BlockPlacedEvent, not on fire-and-forget dispatch success.
                    if (action.Tool == "place"
                        && action.Context.TryGetValue(
                            BuildFactKeys.PlaceBlockProgressBlueprintId, out var bpId)
                        && action.Context.TryGetValue(
                            BuildFactKeys.PlaceBlockProgressBlockIndex, out var bpIdx)
                        && bpId is not null && bpIdx is not null
                        && int.TryParse(bpIdx.ToString(), out var parsedIdx))
                    {
                        _placeBlockContexts[correlationId] = (bpId.ToString()!, parsedIdx);
                    }

                    // Sprint 19: log args at Debug level (file only) for diagnostics
                    logger.LogDebug("[dispatch] {Tool} args: {Args} correlationId={CorrelationId}",
                        action.Tool, argsElement.ToString(), correlationId);
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.ActionDispatched, action.Tool,
                        new Dictionary<string, object?> { ["correlationId"] = correlationId.ToString() }));
                    var sw = Stopwatch.StartNew();
                    // Sprint 37 P0-B: use CallWithOutcomeAsync to get structured ActionOutcome.
                    // Sprint 38 P2: use _currentGoal?.Id (default Guid.Empty) for ActionOutcome tracking.
                    // Sprint 55 (TSK-0155): snapshot world state before dispatch for diff computation.
                    _preDispatchSnapshot = _worldState;
                    // Sprint 58 (TSK-0309): predict expected outcome before dispatch.
                    // Enriches WorldStateDiff with rule-based expectations for
                    // fire-and-forget tools (MineBlock, PlaceBlock, Wander) whose
                    // ActionOutcome.Effects are never populated.
                    _preDispatchPrediction = _worldModel?.Predict(action.Tool, action.Arguments);
                    var (result, outcome) = await toolCaller.CallWithOutcomeAsync(
                        _currentGoal?.Id ?? Guid.Empty, action.Tool, argsElement, linkedCts.Token);
                    sw.Stop();
                    // Sprint 37 P0-B: log structured outcome. Replaces the per-path ActionCompleted /
                    // ActionFailed journal entries below (now removed).
                    // Sprint 37 P2-B / Sprint 38 P3: accumulate outcomes per dispatch cycle for
                    // observation-driven replanning: Plan → Execute → ActionOutcome → LLM Evaluate → Replan?
                    _journal?.LogOutcome(outcome);
                    _cycleOutcomes.Enqueue(outcome);
                    // Sprint 60 (TSK-0348): Apply ActionOutcome effects to WorldModel belief state.
                    // Keeps the belief state in sync with actual action results even for
                    // fire-and-forget tools whose follow-up events may not arrive immediately.
                    _worldModel?.ApplyOutcome(outcome);
                    // Sprint 39 P1: observation-driven replanning — evaluate accumulated outcomes after each dispatch.
                    if (_llmEvaluator is not null && _currentGoal is not null)
                    {
                        // Sprint 59 Wave B (TSK-0325): pre-call circuit-breaker guard.
                        // Skip evaluator calls during the cooldown period to break the
                        // infinite fail→log→reset→fail cycle when the LLM is unavailable.
                        if (_timeProvider.UtcNow < _llmEvalSuppressUntil)
                        {
                            logger.LogDebug(
                                "[evaluator] suppressed — {Remaining:F0}s remaining in cooldown",
                                (_llmEvalSuppressUntil - _timeProvider.UtcNow).TotalSeconds);
                        }
                        else
                        {
                        // Sprint 55 (TSK-0155): capture currentGoal in a local to prevent NRE
                        // from concurrent mutation during the async gap (e.g., DeathEvent,
                        // planning failure, or goal cancellation setting _currentGoal=null
                        // while EvaluateAsync is awaiting the LLM).
                        var evaluatingGoal = _currentGoal;
                        var evalSnapshot = _cycleOutcomes.ToArray();
                        // Sprint 55 (TSK-0155): compute WorldStateDiff for expected-vs-actual comparison.
                        var diff = ComputeWorldStateDiff(_preDispatchSnapshot, _worldState, outcome, _preDispatchPrediction);
                        EvaluationResult evalResult;
                        try
                        {
                            evalResult = await _llmEvaluator.EvaluateAsync(
                                evaluatingGoal, evalSnapshot, _worldState, ct, diff: diff);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception evalEx)
                        {
                            logger.LogWarning(evalEx,
                                "[evaluator] threw during EvaluateAsync — skipping replan for goal {Goal}",
                                evaluatingGoal.Name);
                            evalResult = new EvaluationResult(false, $"error: {evalEx.Message}");
                        }
                        if (evalResult.ShouldReplan && ReferenceEquals(evaluatingGoal, _currentGoal))
                        {
                            // This is the agent loop itself. Finish recording this outcome,
                            // then plan again without discarding unrelated player requests.
                            ReplacePendingPlan([]);
                            _cycleOutcomes.Clear();
                            _lastReplanAt = DateTimeOffset.MinValue;
                            logger.LogInformation("[evaluator] replanning {Goal}: {Suggestion}",
                                evaluatingGoal.Name, evalResult.Suggestion);
                        }

                        // Sprint 57 Wave D / Sprint 58 Wave C (TSK-0325): track consecutive
                        // LLM evaluator non-success results with circuit-breaker cooldown.
                        // A parse failure, provider error, or null response returns
                        // IsSuccess=false, ShouldReplan=false — indistinguishable
                        // at this call site from a genuine "continue" verdict.
                        // After 3 consecutive failures, suppress evaluator calls for
                        // LlmEvalCooldown (5 min) to break the infinite fail-loop.
                        if (!evalResult.IsSuccess)
                        {
                            // Skip counting if we're in cooldown — prevents the
                            // infinite fail→log→reset→fail cycle (TSK-0325).
                            if (_timeProvider.UtcNow >= _llmEvalSuppressUntil)
                            {
                                _consecutiveLlmEvalFailures++;
                                if (_consecutiveLlmEvalFailures >= 3)
                                {
                                    _llmEvalSuppressUntil = _timeProvider.UtcNow + LlmEvalCooldown;
                                    logger.LogError(
                                        "[evaluator] {Count} consecutive non-success results for goal {Goal} " +
                                        "(last reason: {Reason}) — suppressing evaluator for {CooldownSec}s",
                                        _consecutiveLlmEvalFailures, evaluatingGoal.Name, evalResult.FailureReason,
                                        (int)LlmEvalCooldown.TotalSeconds);
                                }
                                else
                                {
                                    logger.LogWarning(
                                        "[evaluator] non-success result ({Count}/3) for goal {Goal}: {Reason}",
                                        _consecutiveLlmEvalFailures, evaluatingGoal.Name, evalResult.FailureReason);
                                }
                            }
                        }
                        else
                        {
                            _consecutiveLlmEvalFailures = 0;
                            _llmEvalSuppressUntil = DateTimeOffset.MinValue;
                        }
                        } // end else (cooldown guard — TSK-0325)
                    }
                    if (result.Success)
                    {
                        // Sprint 19: elevated to Info with timing for runtime visibility
                        // Sprint 40 P0-B: include bot position for debugging
                        // Sprint 51: for PlaceBlock, include material + target coords
                        if (action.Tool == "place")
                        {
                            var mat = action.Arguments.TryGetValue("material", out var m) && m is string ms ? ms : "?";
                            var tx = action.Arguments.TryGetValue("x", out var ax) ? ax : null;
                            var ty = action.Arguments.TryGetValue("y", out var ay) ? ay : null;
                            var tz = action.Arguments.TryGetValue("z", out var az) ? az : null;
                            logger.LogInformation(
                                "[action] PlaceBlock {Material} → ({Tx},{Ty},{Tz}) ({ElapsedMs}ms) bot=({PosX},{PosY},{PosZ})",
                                mat, tx, ty, tz, sw.ElapsedMilliseconds,
                                _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                        }
                        else
                        {
                            logger.Log(
                                action.Tool == "GetStatus" ? LogLevel.Debug : LogLevel.Information,
                                "[action] {Tool} OK ({ElapsedMs}ms) pos=({PosX},{PosY},{PosZ})",
                                action.Tool, sw.ElapsedMilliseconds,
                                _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                        }

                        // Sprint 36: log outbound chat to disk (opt-out).
                        if (action.Tool.Equals("Chat", StringComparison.OrdinalIgnoreCase)
                            && action.Arguments.TryGetValue("message", out var msg)
                            && msg is not null)
                        {
                            _chatLogger?.LogOutbound(botName, msg.ToString() ?? string.Empty, correlationId.ToString());
                        }
                        // Sprint 37 P0-B: ActionCompleted journal entry moved to _journal?.LogOutcome(outcome) above.
                        // Sprint 25 P0-D: For fire-and-forget tools, CallAsync success means
                        // "dispatched to adapter" not "done". PendingAction stays in Dispatched
                        // state until a result event arrives in ProcessEventsAsync.
                        // Non-fire-and-forget tools (Chat, SearchMemory, GetPage, CreatePage)
                        // complete synchronously, so transition them immediately.
                        if (!IsFireAndForgetTool(action.Tool))
                            TransitionCorrelatedAction(correlationId, ActionLifecycle.Completed);
                        if (IsProgressSignalTool(action.Tool))
                        {
                            _consecutiveFailures = 0;
                            _lastFailureReason = null;
                            // Sprint 20: RecordProgress() moved to cycle-settle below.
                            // Per-tool calls caused 0ms fire-and-forget tools to mask stagnation.
                        }
                        if (result.Data is not null)
                            foreach (var kv in result.Data)
                                planContext[kv.Key] = kv.Value;

                        // Sprint 42 (TSK-0075): Checkpoint advancement moved to
                        // BlockPlacedEvent handler — only advance on confirmed placement.
                    }
                    else
                    {
                        logger.LogWarning(
                            "[action] {Tool} FAIL ({ElapsedMs}ms): {Message} pos=({PosX},{PosY},{PosZ})",
                            action.Tool, sw.ElapsedMilliseconds, result.Message,
                            _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                        // Sprint 37 P0-B: ActionFailed journal entry moved to _journal?.LogOutcome(outcome) above.
                        if (!IsNonGoalFailureAction(action.Tool))
                        {
                            _consecutiveFailures++;
                            _lastFailureReason ??= MapErrorToFailureReason(result.Message);
                        }
                        // Sprint 25 P0-D: tool returned failure result — transition immediately.
                        TransitionCorrelatedAction(correlationId, ActionLifecycle.Failed);
                    }
                }
                catch (OperationCanceledException oce)
                    when (!ct.IsCancellationRequested)
                {
                    var timedOutSec = GetActionTimeoutSeconds(action.Tool);
                    logger.LogWarning(oce,
                        "Tool {Tool} timed out after {Seconds}s (failure {N}/{Max})",
                        action.Tool, timedOutSec,
                        _consecutiveFailures + 1, maxConsecutiveFailures);
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.ActionFailed, action.Tool,
                        new Dictionary<string, object?> { ["error"] = "timed out" }));
                    if (!IsNonGoalFailureAction(action.Tool))
                    {
                        _consecutiveFailures++;
                        _lastFailureReason = FailureReason.ToolTimeout;
                    }
                    // Sprint 25 P0-D: timeout — transition to TimedOut.
                    TransitionCorrelatedAction(correlationId, ActionLifecycle.TimedOut);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Exception dispatching tool {Tool}", action.Tool);
                    _journal?.Log(new JournalEntry(
                        _timeProvider.UtcNow, JournalEntryType.ActionFailed, action.Tool,
                        new Dictionary<string, object?> { ["error"] = ex.Message }));
                    if (!IsNonGoalFailureAction(action.Tool))
                    {
                        _consecutiveFailures++;
                        _lastFailureReason ??= FailureReason.Unknown;
                    }
                    // Sprint 25 P0-D: exception — transition to Failed.
                    TransitionCorrelatedAction(correlationId, ActionLifecycle.Failed);
                }
            }
            else
            {
                if (_actionDispatchedThisCycle)
                {
                    // Sprint 51: log blocks placed this cycle before resetting
                    if (_blocksPlacedThisCycle > 0)
                    {
                        logger.LogInformation("[build] cycle complete: {Count} blocks placed | " +
                            "remaining: {Remaining} | pos=({PosX},{PosY},{PosZ})",
                            _blocksPlacedThisCycle, _queue.Count,
                            _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                        _blocksPlacedThisCycle = 0;
                    }
                    // Sprint 60 (TSK-0345): Short settle delay to let Minecraft adapter events
                    // (blockPlaced, playerCollect) arrive before the next plan cycle.
                    // The primary flood guard is the EventSettleTimeout check in the plan block
                    // above — this is just a brief pause to batch events before progress check.
                    await Task.Delay(200, ct);
                    _actionDispatchedThisCycle = false;
                    // Sprint 20: compare inventory sum before/after cycle to detect real game progress.
                    // blockMined events have up to 300ms to arrive before this check.
                    var currentInventorySum = _worldState.Inventory.Values.Sum();
                    if (_cycleInventorySnapshot >= 0 && currentInventorySum != _cycleInventorySnapshot)
                    {
                        replanGovernor?.RecordProgress();
                        logger.LogInformation(
                            "[governor] progress detected — inventory Σ {Before}→{After} " +
                            "(stagnation counter reset) pos=({PosX},{PosY},{PosZ})",
                            _cycleInventorySnapshot, currentInventorySum,
                            _worldState.Position.X, _worldState.Position.Y, _worldState.Position.Z);
                    }
                    _cycleInventorySnapshot = currentInventorySum;
                    if (_gameErrors.Reader.TryRead(out var errMsg))
                    {
                        _consecutiveFailures++;
                        _lastFailureReason ??= MapErrorToFailureReason(errMsg);
                        logger.LogWarning("Game error after cycle (failures={N}/{Max}): {Error}",
                            _consecutiveFailures, maxFailures, errMsg);

                        var isImmediateRecovery =
                            errMsg.StartsWith("blockNotFound:", StringComparison.OrdinalIgnoreCase) ||
                            (errMsg.Contains("recipe", StringComparison.OrdinalIgnoreCase) &&
                             errMsg.Contains("missing", StringComparison.OrdinalIgnoreCase));

                        // Sprint 52: In creative mode, skip recovery for inventory errors.
                        // The adapter handles creative inventory — gathering is unnecessary
                        // and causes the bot to wander hundreds of blocks looking for raw
                        // materials (e.g. sand for glass_pane) that may not exist nearby.
                        var isInventoryError = errMsg.Contains("not in inventory", StringComparison.OrdinalIgnoreCase);
                        if (isInventoryError && _worldState.IsCreativeMode)
                        {
                            logger.LogInformation(
                                "[recovery] skipping for '{Error}' — bot is in creative mode, adapter handles inventory",
                                errMsg);
                        }
                        else if (_currentGoal is not SurviveNightGoal && (_consecutiveFailures >= 2 || isImmediateRecovery))
                        {
                            await TryRecoverFromGameErrorAsync(errMsg, ct);
                        }
                    }

                    // Sprint 15 P1: stall detection
                    if (_currentGoal is not null)
                    {
                        var stalledFor = _timeProvider.UtcNow - _lastActionDispatchedAt;
                        if (stalledFor.TotalSeconds > StallWarningSeconds &&
                            (_timeProvider.UtcNow - _lastStallWarnedAt).TotalSeconds > StallWarningSuppressSeconds)
                        {
                            _lastStallWarnedAt = _timeProvider.UtcNow;
                            logger.LogWarning(
                                "[stall] No action dispatched in {Elapsed:N0}s with active goal '{Goal}' — agent may be stuck.",
                                (int)stalledFor.TotalSeconds, _currentGoal.Name);
                        }
                    }

                    // Sprint 25 P0-D: sweep for timed-out PendingActions.
                    // Any PendingAction in Dispatched state older than DefaultActionTimeoutSeconds
                    // is transitioned to TimedOut. This catches orphaned actions when the adapter
                    // crashes or events are lost.
                    SweepTimedOutActions();
                }
                else
                {
                    // Sprint 51 (TSK-0143): terminal recovery — when the agent is idling
                    // without a goal, log a warning so operators know the bot isn't stuck
                    // or crashed. Do NOT auto-restart the failed goal (would create a loop).
                    // The _lastAbandonedGoalName guard prevents repeating the same warning
                    // every 50ms — only logs on goal→idle transition.
                    if (_currentGoal is null && _lastAbandonedGoalName is not null)
                    {
                        logger.LogWarning(
                            "[terminal] agent idling — last abandoned goal was '{Goal}'. " +
                            "Waiting for chat command or REST API goal assignment.",
                            _lastAbandonedGoalName);
                        _lastAbandonedGoalName = null; // reset to avoid log spam on every 50ms cycle
                    }
                    await Task.Delay(50, ct);
                }
            }
        }
    }

    private static IGoal CreatePlanningGoal(IGoal goal, WorldState state)
    {
        if (goal is IItemSpecGoal itemGoal)
        {
            var currentCount = itemGoal.Spec.RequiresSmelting
                ? state.Inventory.GetValueOrDefault(itemGoal.Spec.ItemId)
                : itemGoal.Spec.SourceBlocks.Sum(block =>
                    state.Inventory.GetValueOrDefault(block.Contains(':')
                        ? block[(block.IndexOf(':') + 1)..]
                        : block));
            var remainingCount = Math.Max(0, itemGoal.TargetCount - currentCount);
            return new GenericGatherGoal(itemGoal.Spec, remainingCount);
        }

        if (goal is CraftItemGoal craftGoal)
        {
            var currentCount = state.Inventory.GetValueOrDefault(craftGoal.ItemId);
            return new CraftItemGoal(craftGoal.ItemId, Math.Max(0, craftGoal.Count - currentCount));
        }

        return goal;
    }


    // ── Sprint 25 P0-D: Action correlation helpers ────────────────────────────

    /// <summary>
    /// Transitions a correlated action to a new lifecycle state.
    /// No-op if the correlationId is not found (idempotent).
    /// </summary>
    private void TransitionCorrelatedAction(Guid correlationId, ActionLifecycle newState)
    {
        // BLK-1 fix (Sprint 25 council): CAS loop for atomic read-modify-write.
        // ProcessEventsAsync and DispatchActionsAsync run concurrently, so a naive
        // TryGetValue + indexed assignment is a race. TryUpdate atomically replaces the
        // value only if it matches the comparison value (record value-equality).
        while (_correlatedActions.TryGetValue(correlationId, out var current))
        {
            var updated = current.WithState(newState);
            if (_correlatedActions.TryUpdate(correlationId, updated, current))
            {
                logger.LogDebug("[correlation] {Tool} {Id} -> {State}",
                    current.ToolName, correlationId.ToString()[..8], newState);
                RecordActionResult(updated, correlationId);
                return;
            }
            // Another thread updated first — spin and retry with the fresh value.
        }
        // Key not present — no-op (action already removed by goal reset or cancel).
    }

    // A tool call only says the command was sent; this records what actually happened.
    private void RecordActionResult(PendingAction action, Guid correlationId)
    {
        if (action.State == ActionLifecycle.Completed && ActivityKinds.IsRoutinePoll(action.ToolName)) return;
        var elapsedMs = (long)(_timeProvider.UtcNow - action.DispatchedAt).TotalMilliseconds;
        activityLog?.Record(ActivityKinds.Action, $"{action.ToolName} {action.State} after {elapsedMs} ms",
            new { tool = action.ToolName, state = action.State.ToString(), elapsedMs, correlationId });
    }

    /// <summary>
    /// Sprint 42 (TSK-0075): Advances the build checkpoint when a BlockPlacedEvent confirms
    /// that a block was actually placed. Looks up the stored PlaceBlock build context by
    /// correlationId or by scanning Dispatched actions.
    /// Previously checkpoint was advanced at dispatch time (fire-and-forget "success"),
    /// which caused failed placements to be skipped permanently.
    ///
    /// TSK-0128: Accepts optional correlationId from the event. When provided, looks up
    /// _placeBlockContexts directly by that key — this handles late events where the
    /// correlated action was already swept to TimedOut but the context entry remains.
    /// When not provided (legacy), falls back to scanning for first Dispatched action.
    /// </summary>
    private void AdvanceBuildCheckpoint(string toolName, Guid? correlationId = null)
    {
        // TSK-0125: delegate to SetBlockStatus for per-block tracking
        if (correlationId.HasValue && _placeBlockContexts.TryGetValue(correlationId.Value, out var directCtx))
        {
            SetBlockStatus(directCtx.BlueprintId, directCtx.BlockIndex, BuildFactKeys.BlockStatusPlaced);
            // Sprint 54 (TSK-0226): reset timeout counter on successful placement.
            _blockTimeoutCounts.TryRemove(directCtx.BlockIndex, out _);
            return;
        }

        // Legacy: scan for first Dispatched action
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase))
            {
                if (_placeBlockContexts.TryGetValue(kv.Key, out var ctx))
                {
                    SetBlockStatus(ctx.BlueprintId, ctx.BlockIndex, BuildFactKeys.BlockStatusPlaced);
                    // Sprint 54 (TSK-0226): reset timeout counter on successful placement.
                    _blockTimeoutCounts.TryRemove(ctx.BlockIndex, out _);
                }
                return;
            }
        }
    }

    /// <summary>
    /// TSK-0125: Writes a per-block status fact for build progress tracking.
    /// Replaces the linear checkpoint (build:{blueprint}:progress:index) with
    /// individual block status facts (build:{blueprint}:block:{N}:status).
    /// Each block is independently tracked — a timeout on block 51 no longer
    /// prevents blocks 52-215 from being confirmed.
    /// </summary>
    private void SetBlockStatus(string blueprintId, int blockIndex, string status)
    {
        var key = BuildFactKeys.BlockStatus(blueprintId, blockIndex);
        _worldState = _worldState.With(b => b.SetFact(key, status, FactSource.Observed));
        logger.LogDebug(
            "[build] block {Blueprint} #{Index} → {Status}",
            blueprintId, blockIndex, status);
    }

    /// <summary>
    /// TSK-0125: Removes all per-block status facts for a blueprint.
    /// Called on SetGoal (new build replaces old) and CancelGoal.
    /// </summary>
    private void ClearBuildFacts(string blueprintId)
    {
        var prefix = BuildFactKeys.BlockStatusPrefix(blueprintId);
        _worldState = _worldState.With(b => b.ClearFactsByPrefix(prefix));
        // Also clear the legacy progress index and total fact
        _worldState = _worldState.With(b => b.ClearFactsByPrefix($"build:{blueprintId}:progress:"));
        _worldState = _worldState.With(b => b.ClearFactsByPrefix($"build:{blueprintId}:total"));
        logger.LogDebug("[build] cleared facts for blueprint '{Blueprint}'", blueprintId);
    }

    /// <summary>
    /// TSK-0125: Extracts the blueprint ID from a BuildGoal and clears its facts.
    /// TSK-0125 fix: uses Blueprint.Name (e.g. "Small Survival House") for fact key
    /// prefix matching, not the goal suffix (e.g. "small-house"). The goal name uses
    /// blueprint.Id (slug) while fact keys use blueprint.Name (display name).
    /// </summary>
    private void ClearBuildFacts(IGoal goal)
    {
        if (goal is IBuildGoal bg)
            ClearBuildFacts(bg.Blueprint.Name);
        else if (goal.Name.StartsWith("Build:"))
            ClearBuildFacts(goal.Name["Build:".Length..]);
    }

    /// <summary>
    /// TSK-0125: Marks the first matching PlaceBlock context as "skipped" for
    /// per-block tracking. Called from the BlockPlaceSkippedEvent handler.
    ///
    /// Sprint 54 (TSK-0218): Now also stores the skip reason as a world fact
    /// so BuildStallDetail() and LlmEvaluatorImpl can report WHY blocks were skipped.
    /// </summary>
    private void MarkSkippedBlock(string? skipReason = null)
    {
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(PlaceBlockToolName, StringComparison.OrdinalIgnoreCase))
            {
                if (_placeBlockContexts.TryGetValue(kv.Key, out var ctx))
                {
                    SetBlockStatus(ctx.BlueprintId, ctx.BlockIndex, BuildFactKeys.BlockStatusSkipped);
                    // Sprint 54: store skip reason for LLM-aware replanning
                    if (!string.IsNullOrEmpty(skipReason))
                    {
                        var reasonKey = BuildFactKeys.SkipReason(ctx.BlueprintId, ctx.BlockIndex);
                        _worldState = _worldState.With(b => b.SetFact(reasonKey, skipReason, FactSource.Observed));
                    }
                    // Sprint 54 (TSK-0226): reset timeout counter when explicitly skipped.
                    _blockTimeoutCounts.TryRemove(ctx.BlockIndex, out _);
                }
                return;
            }
        }
    }

    /// <summary>
    /// TSK-0125: Logs a structured build progress summary when blocks are placed.
    /// Rate-limited: only logs when _blocksPlacedThisCycle > 0 and a build goal is active.
    /// </summary>
    private void LogBuildProgress()
    {
        if (_currentGoal is not IBuildGoal build) return;
        var report = BuildProgressReport.FromFacts(_worldState, build.Blueprint.Name, build.Blocks.Count);
        if (report.PlacedCount > 0 || report.SkippedCount > 0)
        {
            logger.LogInformation(
                "[build] {Report}",
                report.ToString());
        }
    }

    /// <summary>
    /// Finds the most recent PendingAction in Dispatched state matching the given tool name
    /// and transitions it to Completed. Used by ProcessEventsAsync when a result event arrives.
    /// </summary>
    private void CompleteCorrelatedActionByTool(string toolName)
    {
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase))
            {
                TransitionCorrelatedAction(kv.Key, ActionLifecycle.Completed);
                return; // only transition the first match
            }
        }
    }

    /// <summary>
    /// Sprint 55 (TSK-0165): transitions a correlated action to Completed by its
    /// correlationId. More precise than <see cref="CompleteCorrelatedActionByTool"/>
    /// when the adapter explicitly reports a terminal state for a specific action.
    /// Falls back to tool-name matching if the ID is not found.
    /// </summary>
    private void CompleteCorrelatedActionById(Guid correlationId)
    {
        if (_correlatedActions.TryGetValue(correlationId, out var entry)
            && entry.State == ActionLifecycle.Dispatched)
        {
            TransitionCorrelatedAction(correlationId, ActionLifecycle.Completed);
        }
    }

    /// <summary>
    /// Returns true when there is at least one PendingAction in Dispatched state
    /// matching the given tool name. Used by the dispatch loop to skip redundant
    /// <summary>
    /// Maximum number of concurrently in-flight actions allowed per tool type.
    /// PlaceBlock benefits from batching (adapter queues sequentially), while
    /// MineBlock/GetStatus should stay at 1 to avoid flooding the adapter.
    /// Sprint 52: increased PlaceBlock from 1 → configurable (default 8) for faster builds.
    /// </summary>
    private int MaxConcurrentForTool(string toolName) => toolName switch
    {
        // Placement is a physical action whose result must be verified before
        // another placement is dispatched; batching creates duplicate geometry
        // when the adapter or world update is delayed.
        "place" => 1,
        _ => 1,
    };

    /// <summary>
    /// Counts actions of the given tool name currently in Dispatched state.
    /// </summary>
    private int PendingCountOfTool(string toolName)
    {
        var count = 0;
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Returns true if at least one action of the given tool name is in Dispatched state.
    /// </summary>
    private bool HasPendingActionOfTool(string toolName)
    {
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Finds the most recent PendingAction in Dispatched state matching the given tool name
    /// and transitions it to Failed.
    /// </summary>
    private void FailCorrelatedActionByTool(string toolName)
    {
        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State == ActionLifecycle.Dispatched &&
                kv.Value.ToolName.Equals(toolName, StringComparison.OrdinalIgnoreCase))
            {
                TransitionCorrelatedAction(kv.Key, ActionLifecycle.Failed);
                return;
            }
        }
    }

    /// <summary>
    /// Sweeps all PendingActions in Dispatched state that have exceeded the action timeout.
    /// Transitions them to TimedOut and logs a warning. Called from the idle branch of
    /// DispatchActionsAsync to catch orphaned actions when the adapter crashes or events are lost.
    ///
    /// Sprint 44 (P1-2): Also cleans up <see cref="_placeBlockContexts"/> entries whose
    /// correlationId no longer exists in <see cref="_correlatedActions"/> (timed out or
    /// manually removed). Prevents stale context entries from leaking across goals.
    /// </summary>
    private void SweepTimedOutActions()
    {
        // Sprint 44 (P1-2): collect stale correlationIds that are no longer tracked
        var staleContextIds = new List<Guid>();

        foreach (var kv in _correlatedActions)
        {
            if (kv.Value.State != ActionLifecycle.Dispatched) continue;

            var toolTimeoutSec = GetActionTimeoutSeconds(kv.Value.ToolName);
            var cutoff = kv.Value.DispatchedAt.AddSeconds(toolTimeoutSec);
            if (_timeProvider.UtcNow >= cutoff)
            {
                var timedOut = kv.Value.WithState(ActionLifecycle.TimedOut);
                // BLK-1 fix: use TryUpdate so a concurrent result-event transition
                // (Dispatched → Completed) wins over the sweep (Dispatched → TimedOut).
                if (_correlatedActions.TryUpdate(kv.Key, timedOut, kv.Value))
                {
                    RecordActionResult(timedOut, kv.Key);
                    logger.LogWarning(
                        "[correlation] {Tool} {Id} TIMED OUT after {Elapsed}s — no result event received",
                        kv.Value.ToolName, kv.Key.ToString()[..8],
                        (_timeProvider.UtcNow - kv.Value.DispatchedAt).TotalSeconds);

                    // Sprint 54 (TSK-0221): track consecutive GetStatus timeouts.
                    // After 2 consecutive failures, clear IsInventoryStale so the
                    // agent proceeds instead of blocking indefinitely on the adapter.
                    if (kv.Value.ToolName.Equals("GetStatus", StringComparison.OrdinalIgnoreCase))
                    {
                        _consecutiveGetStatusTimeouts++;
                        if (_consecutiveGetStatusTimeouts >= 2 && _worldState.IsInventoryStale)
                        {
                            logger.LogWarning(
                                "[correlation] GetStatus timed out {Count} consecutive times — " +
                                "clearing IsInventoryStale to prevent indefinite blocking",
                                _consecutiveGetStatusTimeouts);
                            _worldState = _worldState.With(b => b.SetInventoryStale(false));
                            _consecutiveGetStatusTimeouts = 0;
                        }
                    }

                    // Sprint 54 (TSK-0226): auto-skip blocks after N consecutive timeouts.
                    // Prevents the planner from retrying the same unreachable block forever.
                    if (kv.Value.ToolName.Equals(PlaceBlockToolName, StringComparison.OrdinalIgnoreCase)
                        && _placeBlockContexts.TryGetValue(kv.Key, out var placeCtx))
                    {
                        var blockIdx = placeCtx.BlockIndex;
                        var count = _blockTimeoutCounts.AddOrUpdate(blockIdx, 1, (_, c) => c + 1);
                        if (count >= MaxConsecutivePlaceTimeouts)
                        {
                            var bpName = _currentGoal is IBuildGoal bg ? bg.Blueprint.Name : placeCtx.BlueprintId;
                            logger.LogWarning(
                                "[build] auto-skipping block {Blueprint} #{Index} after {Count} consecutive timeouts",
                                bpName, blockIdx, count);
                            SetBlockStatus(placeCtx.BlueprintId, blockIdx, BuildFactKeys.BlockStatusSkipped);
                            var reasonKey = BuildFactKeys.SkipReason(placeCtx.BlueprintId, blockIdx);
                            _worldState = _worldState.With(b => b.SetFact(reasonKey, "autoSkip_timeout", FactSource.Inferred));
                            _blockTimeoutCounts.TryRemove(blockIdx, out _);
                        }
                    }

                    // TSK-0128: do NOT remove _placeBlockContexts for timed-out PlaceBlock.
                    // Late BlockPlacedEvents arrive 5-15s after dispatch and need the
                    // context entry for (blueprintId, blockIndex) correlation.
                    // The context entry will be cleaned up by the orphan sweep below
                    // after the correlated action is fully removed from _correlatedActions.
                    if (kv.Value.ToolName != "place")
                        staleContextIds.Add(kv.Key);
                }
                // If TryUpdate returns false, another thread already transitioned the action
                // (e.g., result event arrived just before the sweep) — that's correct behavior.
            }
        }

        // Sprint 44 (P1-2): remove stale PlaceBlock contexts no longer in _correlatedActions
        if (staleContextIds.Count > 0)
        {
            foreach (var id in staleContextIds)
            {
                if (_placeBlockContexts.TryRemove(id, out var ctx))
                {
                    logger.LogDebug(
                        "[place] cleaned up stale context for {Blueprint} block {Index} (timed out)",
                        ctx.BlueprintId, ctx.BlockIndex);
                }
            }
        }

        // Sprint 44 (P1-2): also sweep _placeBlockContexts entries whose correlationId
        // no longer exists in _correlatedActions at all (e.g. cleared by CancelGoal/SetGoal
        // but the context dictionary was missed). This is a safety net for edge cases.
        // Sprint 44 council fix: require the entry to exist for at least 1 second before
        // treating it as orphaned. This prevents a race where a newly-dispatched PlaceBlock
        // creates a _placeBlockContexts entry whose correlationId hasn't yet appeared in
        // _correlatedActions (between the Keys snapshot and ContainsKey check).
        var orphanCutoff = _timeProvider.UtcNow.AddSeconds(-1);
        var orphanedIds = _placeBlockContexts
            .Where(kv => !_correlatedActions.ContainsKey(kv.Key))
            .Select(kv => kv.Key)
            .ToList();
        if (orphanedIds.Count > 0)
        {
            foreach (var id in orphanedIds)
            {
                // Only remove if the context entry looks genuinely old by checking
                // whether the correlated action was dispatched long enough ago.
                if (_correlatedActions.TryGetValue(id, out var pending))
                {
                    if (pending.DispatchedAt > orphanCutoff)
                        continue; // too recent — skip
                }
                if (_placeBlockContexts.TryRemove(id, out var ctx))
                {
                    logger.LogDebug(
                        "[place] cleaned up orphaned context for {Blueprint} block {Index} (no correlated action)",
                        ctx.BlueprintId, ctx.BlockIndex);
                }
            }
        }
    }

    /// <summary>
    /// Returns true for tools that dispatch fire-and-forget to the Node.js adapter
    /// and receive their result asynchronously via world events.
    /// False for tools that complete synchronously within CallAsync (Chat, SearchMemory, etc.).
    /// </summary>
    private static bool IsFireAndForgetTool(string toolName) =>
        toolName.Equals("MoveTo", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("BuildShelter", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("MineBlock", StringComparison.OrdinalIgnoreCase)
        || toolName == "place"
        || toolName.Equals("GetStatus", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("Status", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("Wander", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("CraftItem", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("SmeltItem", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("FindFlatArea", StringComparison.OrdinalIgnoreCase)
        // Sprint 40 P0-B: reachable block query is fire-and-forget (result arrives via event).
        || toolName.Equals("FindReachableBlock", StringComparison.OrdinalIgnoreCase);

    // ── Inventory summary (Sprint 19) ────────────────────────────────────────

    /// <summary>
    /// Returns a concise inventory summary string for log messages.
    /// Shows the top <paramref name="maxItems"/> items by count.
    /// </summary>
    private string SummarizeInventory(int maxItems = 5)
    {
        if (_worldState.Inventory.Count == 0) return "empty";
        return string.Join(", ", _worldState.Inventory
            .OrderByDescending(kv => kv.Value)
            .Take(maxItems)
            .Select(kv => $"{kv.Value}x {kv.Key}"));
    }

    /// <summary>
    /// Parses a relative movement command like "move 10 blocks east", "move 5 north",
    /// "go 3 west", or "walk 8 south" into an absolute <see cref="Position"/>.
    /// Returns null for unrecognized commands or directions.
    /// </summary>
    private static Position? ParseRelativeMove(string command, Position currentPos)
    {
        var trimmed = command.Trim().ToLowerInvariant();
        // Patterns: "move N blocks east/north/south/west", "go N east", "walk N north"
        var match = System.Text.RegularExpressions.Regex.Match(trimmed,
            @"^(?:move|go|walk|step)\s+(?:(?<count>\d+)\s+)?(?:blocks?\s+)?(?<dir>east|west|north|south|up|down)$");
        if (!match.Success)
            return null;

        var dir = match.Groups["dir"].Value;
        var count = match.Groups["count"].Success ? int.Parse(match.Groups["count"].Value) : 1;

        var (dx, dy, dz) = dir switch
        {
            "east"  => (count, 0, 0),
            "west"  => (-count, 0, 0),
            "north" => (0, 0, -count),
            "south" => (0, 0, count),
            "up"    => (0, count, 0),
            "down"  => (0, -count, 0),
            _ => (0, 0, 0),
        };

        return new Position(currentPos.X + dx, currentPos.Y + dy, currentPos.Z + dz);
    }

    // ── Plan display RLE (TSK-0019) ───────────────────────────────────────────

    /// <summary>
    /// Compresses consecutive repeated action names into "ActionName×N" format
    /// for compact plan display. E.g. "PlaceBlock → PlaceBlock → PlaceBlock"
    /// becomes "PlaceBlock×3".
    /// </summary>
    private static string RleCompressActions(IEnumerable<string> tools)
    {
        var sb = new System.Text.StringBuilder();
        string? current = null;
        int count = 0;
        foreach (var tool in tools)
        {
            if (tool == current)
            {
                count++;
            }
            else
            {
                if (current is not null)
                {
                    if (sb.Length > 0) sb.Append(" → ");
                    sb.Append(current);
                    if (count > 1) sb.Append('×').Append(count);
                }
                current = tool;
                count = 1;
            }
        }
        if (current is not null)
        {
            if (sb.Length > 0) sb.Append(" → ");
            sb.Append(current);
            if (count > 1) sb.Append('×').Append(count);
        }
        return sb.ToString();
    }

    // ── Task-relevant inventory summary (TSK-0021) ────────────────────────────

    /// <summary>
    /// Returns an inventory summary focused on items relevant to the current goal.
    /// For BuildGoal: shows how many of each blueprint material are already in inventory.
    /// For GenericGatherGoal: shows current count of the target item.
    /// For CraftItemGoal: shows the item being crafted and its prerequisites.
    /// Fallback: uses the generic <see cref="SummarizeInventory"/>.
    /// </summary>
    private string SummarizeTaskRelevantInventory(IGoal goal)
    {
        if (goal is IBuildGoal bg)
        {
            var parts = new List<string>();
            foreach (var mat in bg.Blueprint.Materials.OrderByDescending(m => m.Quantity))
            {
                var have = _worldState.Inventory.GetValueOrDefault(mat.Block);
                parts.Add($"{mat.Block}: {have}/{mat.Quantity}");
            }
            return parts.Count > 0 ? string.Join(", ", parts) : "empty";
        }

        if (goal is IItemSpecGoal itemGoal)
        {
            var spec = itemGoal.Spec;
            var total = 0;
            foreach (var block in spec.SourceBlocks)
            {
                var colonIdx = block.IndexOf(':');
                var key = colonIdx >= 0 ? block[(colonIdx + 1)..] : block;
                total += _worldState.Inventory.GetValueOrDefault(key);
            }
            return $"{spec.ItemId}: {total}/{itemGoal.TargetCount}";
        }

        if (goal is CraftItemGoal ciGoal)
        {
            var have = _worldState.Inventory.GetValueOrDefault(ciGoal.ItemId);
            return $"{ciGoal.ItemId}: {have}/{ciGoal.Count}";
        }

        return _worldState.Inventory.Count == 0 ? "empty" : SummarizeInventory();
    }

    private static bool IsNonGoalFailureAction(string toolName) =>
        string.Equals(toolName, "Chat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Sprint 43 (P0-3): Returns true when the current goal is idle/wander — safe to
    /// navigate away from without an emergency stop. Goals like gather, build, and craft
    /// have work in progress that would be lost if the queue is cleared without stop.
    /// </summary>

    // ── Build identity (Sprint 52) ────────────────────────────────────────────

    /// <summary>
    /// Logs the build timestamp and git hash baked into the assembly at compile time.
    /// Provides definitive proof of which binary is running — critical for diagnosing
    /// stale-DLL issues where an old cached build persists despite clean/rebuild.
    /// </summary>
    private static void LogBuildIdentity(ILogger logger)
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var attrs = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), inherit: false);
            string? ts = null, hash = null;
            foreach (var a in attrs)
            {
                if (a is System.Reflection.AssemblyMetadataAttribute ma)
                {
                    if (ma.Key == "BuildTimestamp") ts = ma.Value;
                    if (ma.Key == "GitHash") hash = ma.Value;
                }
            }
            logger.LogInformation("[build] BuildTimestamp={Timestamp} GitHash={GitHash}",
                ts ?? "unknown", hash ?? "unknown");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[build] BuildTimestamp=unknown (reflection failed)");
        }
    }

    private static bool IsIdleOrWanderGoal(IGoal? goal)
    {
        if (goal is null) return true;
        var name = goal.Name;
        return name.StartsWith("Idle", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Wander", StringComparison.OrdinalIgnoreCase);
    }

    private async Task LoadSessionFactsAsync(CancellationToken ct)
    {
        try
        {
            var facts = await Agent.Memory.SessionFacts.LoadAsync(_memoryGateway!, ct);
            foreach (var fact in facts)
                _chatHistory?.Remember(fact);
            logger.LogInformation("[memory] loaded {Count} session facts into chat context", facts.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[memory] failed to load session facts");
        }
    }

    /// <summary>
    /// Sprint 18: resolves "leo stop" not stopping Node.js and goal completion not aborting
    /// in-progress mine loops.
    ///
    /// Sprint 54 (TSK-0205): TryAdvanceSequence for multi-step chaining follows.
    /// </summary>

    // ── Enhanced stall diagnostics (Sprint 54) ──────────────────────────────

    /// <summary>
    /// Builds a human-readable detail string about what the current goal is
    /// stuck on. For build goals, reports placed/total blocks, recent
    /// timeouts with block indices, and skip reasons from world facts.
    /// For other goals, reports general state.
    ///
    /// Sprint 54 (TSK-0219): enriched with per-block skip reasons and timeout indices
    /// so the chat message gives actionable detail instead of just correlation GUIDs.
    /// </summary>

    // ── Sprint 55 (TSK-0155): WorldStateDiff computation ───────────────────

    /// <summary>
    /// Computes the delta between pre-dispatch and post-dispatch world state.
    /// Feeds into the observe→compare→evaluate replan loop so the LLM can
    /// reason about mismatches between planned expectations and observed reality.
    /// </summary>
    private WorldStateDiff ComputeWorldStateDiff(
        WorldState? preSnapshot, WorldState postState, ActionOutcome outcome,
        PredictionState? prediction = null)
    {
        if (preSnapshot is null) return WorldStateDiff.Empty;

        // Inventory delta: what changed?
        var actualDelta = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (item, postCount) in postState.Inventory)
        {
            var preCount = preSnapshot.Inventory.GetValueOrDefault(item);
            var delta = postCount - preCount;
            if (delta != 0)
                actualDelta[item] = delta;
        }
        foreach (var (item, preCount) in preSnapshot.Inventory)
        {
            if (!postState.Inventory.ContainsKey(item))
                actualDelta[item] = -preCount;
        }

        // Position check
        var posMismatch = Math.Abs(preSnapshot.Position.X - postState.Position.X) > 3 ||
                          Math.Abs(preSnapshot.Position.Y - postState.Position.Y) > 2 ||
                          Math.Abs(preSnapshot.Position.Z - postState.Position.Z) > 3;

        // Health check
        var healthDelta = postState.Health - preSnapshot.Health;

        // Sprint 58 (TSK-0309): Build expected inventory changes from outcome effects first,
        // then fall back to WorldModel.Predict for fire-and-forget tools (MineBlock, PlaceBlock,
        // Wander) whose ActionOutcome.Effects are never populated.
        var expectedGained = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var expectedLost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        // Primary: use structured effects from the action outcome.
        foreach (var effect in outcome.Effects)
        {
            if (effect.Item is null) continue;
            switch (effect.Type)
            {
                case "ItemCollected":
                case "ItemCrafted":
                    expectedGained[effect.Item] = expectedGained.GetValueOrDefault(effect.Item) + (effect.Count ?? 1);
                    break;
                case "ItemConsumed":
                    expectedLost[effect.Item] = expectedLost.GetValueOrDefault(effect.Item) + (effect.Count ?? 1);
                    break;
            }
        }

        // Fallback: use WorldModel.Predict when outcome.Effects is empty (fire-and-forget tools).
        if (expectedGained.Count == 0 && expectedLost.Count == 0 && prediction is not null)
        {
            // Compute expected delta from pre-snapshot inventory vs predicted inventory.
            foreach (var (item, predictedCount) in prediction.PredictedInventory)
            {
                var preCount = preSnapshot.Inventory.GetValueOrDefault(item);
                var delta = predictedCount - preCount;
                if (delta > 0)
                    expectedGained[item] = expectedGained.GetValueOrDefault(item) + delta;
                else if (delta < 0)
                    expectedLost[item] = expectedLost.GetValueOrDefault(item) - delta;
            }
        }

        return new WorldStateDiff(
            InventoryGained: expectedGained.Count > 0 ? expectedGained : null,
            InventoryLost: expectedLost.Count > 0 ? expectedLost : null,
            ActualInventoryDelta: actualDelta.Count > 0 ? actualDelta : null,
            ExpectedPosition: posMismatch ? preSnapshot.Position : null,
            ActualPosition: posMismatch ? postState.Position : null,
            HealthDelta: healthDelta);
    }

    private string BuildStallDetail()
    {
        if (_currentGoal is IBuildGoal buildGoal)
        {
            var blueprint = buildGoal.Blueprint;
            var totalBlocks = buildGoal.Blocks.Count;
            var placedBlocks = 0;
            var skippedBlocks = 0;
            for (int i = 0; i < totalBlocks; i++)
            {
                var key = BuildFactKeys.BlockStatus(blueprint.Name, i);
                if (_worldState.Facts.TryGetValue(key, out var sv))
                {
                    var s = sv?.ToString();
                    if (s == BuildFactKeys.BlockStatusPlaced) placedBlocks++;
                    else if (s == BuildFactKeys.BlockStatusSkipped) skippedBlocks++;
                }
            }

            // Find timeout block indices from correlated actions.
            // Sprint 54 (TSK-0224): exclude blocks already confirmed as "placed"
            // in world facts. The sweep races with BlockPlacedEvent — a timeout
            // may be followed by a late event that sets status to "placed".
            // Only count timeouts for blocks still in pending/in-progress state.
            var timedOutIndices = new List<int>();
            foreach (var kv in _correlatedActions)
            {
                if (kv.Value.ToolName == PlaceBlockToolName && kv.Value.State == ActionLifecycle.TimedOut)
                {
                    if (_placeBlockContexts.TryGetValue(kv.Key, out var ctx))
                    {
                        // Skip if this block is already confirmed placed (late event beat the sweep)
                        var statusKey = BuildFactKeys.BlockStatus(blueprint.Name, ctx.BlockIndex);
                        if (_worldState.Facts.TryGetValue(statusKey, out var sv)
                            && sv?.ToString() == BuildFactKeys.BlockStatusPlaced)
                            continue;
                        timedOutIndices.Add(ctx.BlockIndex);
                    }
                }
            }
            var timeoutNote = timedOutIndices.Count > 0
                ? $" {timedOutIndices.Count} timed out (blocks: {string.Join(", ", timedOutIndices.OrderBy(x => x).Take(5))}{(timedOutIndices.Count > 5 ? "…" : "")})."
                : "";

            // Sprint 54: collect unique skip reasons from world facts
            var skipReasons = new HashSet<string>();
            for (int i = 0; i < totalBlocks; i++)
            {
                var reasonKey = BuildFactKeys.SkipReason(blueprint.Name, i);
                if (_worldState.Facts.TryGetValue(reasonKey, out var rv) && rv?.ToString() is string reason && reason.Length > 0)
                    skipReasons.Add(reason);
            }
            var skipNote = skipReasons.Count > 0
                ? $" Skip reasons: {string.Join(", ", skipReasons)}."
                : "";

            return $"no progress. {placedBlocks}/{totalBlocks} placed, {skippedBlocks} skipped.{timeoutNote}{skipNote}";
        }

        return "no progress detected.";
    }

    /// <summary>
    /// When stalled, asks the LLM to analyze the current world state and
    /// suggest remediation. If the LLM recommends replanning, acts on its
    /// suggestion: clears stale actions, logs the recommendation, and sends
    /// the suggestion to chat so the player sees what's happening.
    ///
    /// Sprint 54 (TSK-0220): Now acts on the LLM's recommendation instead
    /// of just logging it. When replan=true, logs the suggestion and sends it
    /// to chat. The outer loop will pick up the replan on the next cycle.
    /// </summary>
    private async Task TryLlmReplanOnStallAsync(CancellationToken ct)
    {
        if (_llmEvaluator is null) return;

        // Sprint 59 Wave B (TSK-0325): respect evaluator cooldown.
        // When the evaluator is suppressed due to consecutive failures,
        // skip the LLM call — the stall will be handled by the governor's
        // deterministic backoff instead.
        if (_timeProvider.UtcNow < _llmEvalSuppressUntil)
        {
            logger.LogDebug(
                "[llm-replan] suppressed during evaluator cooldown — {Remaining:F0}s remaining",
                (_llmEvalSuppressUntil - _timeProvider.UtcNow).TotalSeconds);
            return;
        }

        try
        {
            var outcomes = _cycleOutcomes.ToArray();
            // Sprint 60 Wave D (TSK-0243): use directive-based evaluation.
            // The governor has already declared a stall — that IS the failure signal.
            // Fire-and-forget tools like PlaceBlock always report success at dispatch;
            // their real failures (timeouts, skips) are in _correlatedActions, not outcomes.
            var directive = await _llmEvaluator.EvaluateWithDirectiveAsync(
                _currentGoal!, outcomes, _worldState, ct, forceEvaluate: true, diff: null);

            switch (directive)
            {
                case EvaluationDirective.Recover r:
                    logger.LogInformation(
                        "[llm-replan] Recover for '{Goal}': {Reason}. Suggestion: {Suggestion}",
                        _currentGoal!.Name, r.Reason, r.Suggestion);

                    // Send the LLM's suggestion to chat so the player knows
                    // what remediation is being attempted.
                    if (!string.IsNullOrEmpty(r.Suggestion))
                    {
                        _queue.Enqueue(new ActionData
                        {
                            Tool = "Chat",
                            Arguments = { ["message"] = $"[LLM] {r.Suggestion}" }
                        });
                    }

                    // Clear the action queue so the outer loop replans fresh
                    // instead of retrying the same stale actions.
                    _queue.Clear();
                    break;

                case EvaluationDirective.Stop s:
                    logger.LogWarning(
                        "[llm-replan] Stop for '{Goal}': {Reason}. Abandoning goal.",
                        _currentGoal!.Name, s.Reason);
                    _currentGoal = null;
                    _queue.Clear();
                    break;

                case EvaluationDirective.AdvanceSequence:
                    logger.LogInformation(
                        "[llm-replan] AdvanceSequence for '{Goal}' — advancing to next step.",
                        _currentGoal!.Name);
                    if (_currentGoal is TaskSequenceGoal seq)
                    {
                        _queue.Clear();
                        // The outer loop will re-evaluate and advance the sequence
                        // via TryAdvanceSequence on next iteration.
                    }
                    break;

                case EvaluationDirective.CreateFollowUp f:
                    logger.LogInformation(
                        "[llm-replan] CreateFollowUp for '{Goal}': {FollowUpGoal} — {Reason}",
                        _currentGoal!.Name, f.FollowUpGoal, f.Reason);
                    // Record the follow-up goal as a fact so the outer loop can
                    // create it after the current goal completes.
                    _worldState = _worldState.With(b =>
                        b.SetFact("goal:followup", f.FollowUpGoal, FactSource.LlmDirective));
                    break;

                case EvaluationDirective.ScheduleWake w:
                    logger.LogInformation(
                        "[llm-replan] ScheduleWake for '{Goal}': {Delay:F0}s — {Reason}",
                        _currentGoal!.Name, w.Delay.TotalSeconds, w.Reason);
                    // Schedule wake is a no-op in the current loop; the stall timer
                    // will naturally retry. The directive signals intent for future
                    // timer-based wakeup support.
                    break;

                case EvaluationDirective.Continue:
                default:
                    // No replan needed — continue executing current plan.
                    logger.LogDebug(
                        "[llm-replan] Continue for '{Goal}' — no action needed.",
                        _currentGoal?.Name ?? "(null)");
                    break;
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[llm-replan] failed: {Message}", ex.Message);
        }
    }

    // ── Multi-step sequence advancement (TSK-0205) ────────────────────────────

    /// <summary>
    /// If the current goal is a <see cref="TaskSequenceGoal"/> and the active step
    /// has just completed, advances to the next step. Resets the queue, governor,
    /// and failure counters so the next step starts fresh.
    /// Returns true if the sequence was advanced, false otherwise.
    /// </summary>
    private bool TryAdvanceSequence()
    {
        if (_currentGoal is not TaskSequenceGoal seq)
            return false;

        // Check if the current step is actually complete (safety guard).
        // The caller should have already verified this, but double-check.
        if (!seq.CurrentStep.IsComplete(_worldState))
            return false;

        if (!seq.TryAdvance())
        {
            // No more steps — sequence is fully complete.
            logger.LogInformation(
                "[sequence] all {Total} steps completed", seq.TotalSteps);
            return false;
        }

        // Sprint 57 Wave D: use shared reset extracted from this method.
        ResetForNextSequenceStep(seq);

        // Announce the next step in chat
        var nextStep = seq.CurrentStep;
        _queue.Enqueue(new ActionData
        {
            Tool = "Chat",
            Arguments =
            {
                ["message"] = $"Step {seq.CurrentStepIndex + 1}/{seq.TotalSteps}: " +
                              $"{nextStep.Description}"
            }
        });

        return true;
    }

    /// <summary>
    /// Sprint 57 Wave D: shared reset called from both sequence advancement paths
    /// (dispatch loop via <see cref="TryAdvanceSequence"/> and event path via
    /// <see cref="TryCompleteCurrentGoalFromWorldUpdate"/>). Resets all mutable
    /// tracking fields so the next sequence step starts clean.
    /// </summary>
    private void ResetForNextSequenceStep(TaskSequenceGoal seq)
    {
        _consecutiveFailures = 0;
        _lastFailureReason = null;
        _lastAbandonedGoalName = null;
        _lastRecoveredGoalName = null;
        _lastActionDispatchedAt = _timeProvider.UtcNow;
        _lastStallWarnedAt = DateTimeOffset.MinValue;
        _lastReplanAt = DateTimeOffset.MinValue;
        replanGovernor?.Reset();
        _cycleInventorySnapshot = -1;
        _correlatedActions.Clear();
        _placeBlockContexts.Clear();
        _cycleOutcomes.Clear();
        _consecutiveZeroAreaScans = 0;
        _queue.Clear();
        lock (_pendingLock) _pendingActions.Clear();
    }

    /// <summary>
    /// Sprint 18: resolves "leo stop" not stopping Node.js and goal completion not aborting
    /// in-progress mine loops.
    /// </summary>
    private void SendEmergencyStop(bool interruptNavigation = false)
    {
        try
        {
            _ = worldAdapter.SendActionAsync(
                new ActionData { Tool = EmergencyStopActionName, Arguments = { ["interruptNavigation"] = interruptNavigation } }, CancellationToken.None);
            logger.LogInformation("[stop] emergency stop dispatched to adapter via {Action}", EmergencyStopActionName);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[stop] failed to dispatch emergency stop (adapter may not be connected): {Error}", ex.Message);
        }
    }

    // ── Thinking indicator ─────────────────────────────────────────────────────
    // Sprint 34: increased delay to 5s to avoid sending chat indicators for
    // fast-path pattern matches and to prevent server anti-spam kicks
    // (multiplayer.disconnect.chat_validation_failed). Only one indicator per
    // interpretation cycle.

    private static readonly string[] _thinkingMessages =
        ["Hmm...", "...", "Let me think...", "*thinks*"];

    private async Task EnqueueThinkingIfSlowAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var msg = _thinkingMessages[Random.Shared.Next(_thinkingMessages.Length)];
            _queue.Enqueue(new ActionData { Tool = "Chat", Arguments = { ["message"] = msg } });
            logger.LogInformation("[chat] thinking indicator sent ('{Msg}') — LLM response pending >5s", msg);
        }
        catch (OperationCanceledException) { /* fast path — thinking not needed */ }
    }

    // ── SignalR dashboard push — Sprint 4a ─────────────────────────────────

    private async Task PushStatusToDashboardAsync(CancellationToken ct)
    {
        if (hubContext is null) return;
        try
        {
            var inv = _worldState.Inventory ?? new Dictionary<string, int>();

            // Sprint 55 Wave C: parse structured entity data for dashboard.
            IReadOnlyList<ObservedEntityDto>? entities = null;
            if (_worldState.Facts.TryGetValue("nearbyEntitiesRaw", out var raw) && raw is string rawJson)
            {
                try
                {
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<ObservedEntityDto[]>(rawJson);
                    if (parsed is { Length: > 0 })
                        entities = parsed;
                }
                catch (Exception ex) { logger.LogWarning(ex, "Failed to parse nearbyEntitiesRaw for dashboard status."); }
            }

            // Sprint 55 Wave C: block below feet.
            string? blockBelow = _worldState.Facts.TryGetValue("blockBelow", out var bb) && bb is string bbs
                ? bbs : null;

            var next = _queue.Peek();

            var update = new AgentStatusUpdate(
                Status: _connectionStatus == "reconnecting" ? "reconnecting"
                    : _currentGoal is not null ? "active" : "idle",
                Goal: _currentGoal?.Name,
                GoalDescription: _currentGoal?.Description,
                Health: _worldState.Health,
                Food: _worldState.Food,
                X: _worldState.Position.X,
                Y: _worldState.Position.Y,
                Z: _worldState.Position.Z,
                QueuedActions: _queue.Count,
                ConsecutiveFailures: _consecutiveFailures,
                Inventory: inv,
                NearbyEntities: entities,
                BlockBelow: blockBelow,
                CurrentAction: next is null
                    ? null
                    : new CurrentActionDto(next.Tool, new Dictionary<string, object?>(next.Arguments)),
                Uncertainty: _worldModel?.Uncertainty ?? 0.0
            );
            await hubContext.Clients.Group("dashboard").SendAsync(DashboardHubEvents.SnapshotUpdated, update, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SignalR status push failed (best-effort).");
        }
    }

    private async Task PushChatToDashboardAsync(string type, string? who, string text)
    {
        if (hubContext is null) return;
        try
        {
            await hubContext.Clients.Group("dashboard")
                .SendAsync("ChatMessage", new { type, who, text });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SignalR chat push failed (best-effort).");
        }
    }

    private async Task PushGoalToDashboardAsync()
    {
        if (hubContext is null) return;
        try
        {
            await hubContext.Clients.Group("dashboard").SendAsync("GoalUpdate", new
            {
                goal = _currentGoal?.Name,
                description = _currentGoal?.Description
            });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SignalR goal push failed (best-effort).");
        }
    }

    // ── Failure reason mapping ─────────────────────────────────────────────

    private static FailureReason MapErrorToFailureReason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
            return FailureReason.Unknown;

        if (error.StartsWith("blockNotFound:", StringComparison.OrdinalIgnoreCase))
            return FailureReason.TargetUnreachable;

        if (error.Contains("inventory full", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("inventory is full", StringComparison.OrdinalIgnoreCase))
            return FailureReason.InventoryFull;

        if (error.Contains("recipe", StringComparison.OrdinalIgnoreCase) &&
            (error.Contains("missing", StringComparison.OrdinalIgnoreCase) ||
             error.Contains("unknown", StringComparison.OrdinalIgnoreCase) ||
             error.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            return FailureReason.RecipeMissing;

        if (error.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("cannot reach", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("obstructed", StringComparison.OrdinalIgnoreCase))
            return FailureReason.TargetUnreachable;

        if (error.Contains("found within", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("No ", StringComparison.OrdinalIgnoreCase))
            return FailureReason.TargetUnreachable;

        return FailureReason.Unknown;
    }

    private static bool IsProgressSignalTool(string toolName) =>
        toolName.Equals("MineBlock", StringComparison.OrdinalIgnoreCase)
        || toolName == "place"
        || toolName.Equals("CraftItem", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("SmeltItem", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Asks the LLM interpreter to suggest an alternative goal when the agent has hit
    /// a game error it cannot self-resolve.
    /// </summary>
    private async Task TryRecoverFromGameErrorAsync(string errMsg, CancellationToken ct)
    {
        if (chatInterpreter is null || _currentGoal is null) return;

        if (string.Equals(_currentGoal.Name, _lastRecoveredGoalName, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug(
                "[recovery] already attempted recovery for '{Goal}' — skipping duplicate LLM call",
                _currentGoal.Name);
            return;
        }
        _lastRecoveredGoalName = _currentGoal.Name;

        _journal?.Log(new JournalEntry(
            _timeProvider.UtcNow, JournalEntryType.ErrorRecovery, errMsg,
            new Dictionary<string, object?> { ["goal"] = _currentGoal.Name }));

        try
        {
            // Sprint 51: fast-path recovery for "not in inventory" errors.
            // When PlaceBlock fails because a material is missing, create a gather
            // goal for that material directly instead of waiting for the LLM.
            // Pattern: "place:<material> not in inventory"
            // Sprint 51 Wave B+ fix: skip gather recovery in creative mode — the
            // adapter's creative inventory fallback handles block provisioning.
            // Without this guard the bot wanders hundreds of blocks looking for
            // raw materials (e.g. sand for glass_pane) that don't exist nearby.
            if (TryExtractMissingMaterial(errMsg, out var missingBlock))
            {
                if (_worldState.IsCreativeMode)
                {
                    logger.LogDebug(
                        "[recovery] skipping gather for '{Material}' — bot is in creative mode, " +
                        "adapter handles inventory",
                        missingBlock);
                    return;
                }
                var gatherGoalName = $"Gather:{missingBlock}";
                // Guard: don't re-attempt the same abandoned or current goal
                if (!GoalNamesMatch(gatherGoalName, _lastAbandonedGoalName) &&
                    !GoalNamesMatch(gatherGoalName, _currentGoal?.Name))
                {
                    logger.LogInformation(
                        "[recovery] direct gather for missing material: {Material} → {Goal}",
                        missingBlock, gatherGoalName);
                    var gatherRequest = new GatherGoalRequest(missingBlock, Count: 1);
                    await TryCreateGoalFromChatAsync(gatherRequest, ct);
                    return;
                }
            }

            // Sprint 19: refactored to use shared SummarizeInventory helper
            // _currentGoal is guaranteed non-null by the guard at the top of this method.
            var invSummary = SummarizeTaskRelevantInventory(_currentGoal!);

            var prompt =
                $"recover from runtime error while executing goal {_currentGoal!.Name}: {errMsg}. " +
                $"Bot inventory: {invSummary}. " +
                "Available actions: gather, navigate, status, craft, smelt. " +
                "If gather target is unavailable, choose an alternative gather goal or navigate action. " +
                "If recipe is missing, check whether a crafting table or raw material is needed first.";

            // Sprint 39 P1-C: InterpretAsync now returns IntentDraft?; use IntentManager for goal mapping.
            var intent = await chatInterpreter.InterpretAsync(
                username: "system",
                message: prompt,
                botName: botName,
                onlinePlayers: 1,
                botPosition: _worldState.Position,
                playerPosition: _worldState.Position,
                state: _worldState,
                ct: ct);

            if (intent is not null
                && intent.Intent is "gather" or "craft" or "build"
                && _intentManager is not null)
            {
                var goalRequest = _intentManager.BuildGoalRequest(intent);
                if (goalRequest is not null)
                {
                    if (GoalNamesMatch(goalRequest.GoalName, _currentGoal?.Name))
                    {
                        logger.LogDebug(
                            "[recovery] LLM suggested current goal '{Goal}' — no change needed",
                            goalRequest.GoalName);
                        return;
                    }
                    if (GoalNamesMatch(goalRequest.GoalName, _lastAbandonedGoalName))
                    {
                        logger.LogWarning(
                            "[recovery] LLM suggested '{Goal}' — same item as recently abandoned; skipping to break loop",
                            goalRequest.GoalName);
                        return;
                    }

                    logger.LogInformation("Recovery interpreter suggested goal: {Goal}", goalRequest.GoalName);
                    await TryCreateGoalFromChatAsync(goalRequest, ct);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Recovery interpreter failed for error: {Error}", errMsg);
        }
    }

    /// <summary>Compares two goal name strings by their item-ID suffix (everything after ':').</summary>
    private static bool GoalNamesMatch(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        var itemA = a.Contains(':') ? a[(a.IndexOf(':') + 1)..] : a;
        var itemB = b.Contains(':') ? b[(b.IndexOf(':') + 1)..] : b;
        return string.Equals(itemA, itemB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Sprint 51: Extracts a missing material name from a "not in inventory" error.
    /// Pattern: "place:cobblestone not in inventory block=cobblestone at (...)"
    /// Returns true and sets <paramref name="block"/> if extraction succeeds.
    /// </summary>
    private static bool TryExtractMissingMaterial(string errMsg, out string block)
    {
        block = string.Empty;
        if (string.IsNullOrEmpty(errMsg)) return false;
        if (!errMsg.Contains("not in inventory", StringComparison.OrdinalIgnoreCase)) return false;

        // Try "block=<name>" pattern first
        var blockMatch = System.Text.RegularExpressions.Regex.Match(
            errMsg, @"block=(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (blockMatch.Success)
        {
            block = blockMatch.Groups[1].Value.Trim();
            return !string.IsNullOrEmpty(block);
        }

        // Fallback: try "<action>:<material>" pattern (e.g., "place:cobblestone")
        var actionMatch = System.Text.RegularExpressions.Regex.Match(
            errMsg, @"^(?:place|mine):(\S+)\s", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (actionMatch.Success)
        {
            block = actionMatch.Groups[1].Value.Trim();
            return !string.IsNullOrEmpty(block);
        }

        return false;
    }

    // Sprint 25 P0-D: log abandoned PendingActions on shutdown.
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("AgentBackgroundService stopping (StopAsync entry).");

        var abandoned = _correlatedActions.Values
            .Where(pa => pa.State == ActionLifecycle.Dispatched)
            .ToList();
        if (abandoned.Count > 0)
        {
            logger.LogWarning(
                "[shutdown] {Count} PendingAction(s) still in Dispatched state at shutdown:",
                abandoned.Count);
            foreach (var pa in abandoned)
            {
                logger.LogWarning(
                    "[shutdown]   {Tool} {Id} dispatched at {DispatchedAt} — abandoned",
                    pa.ToolName, pa.CorrelationId.ToString()[..8], pa.DispatchedAt);
            }
        }
        await base.StopAsync(cancellationToken);
    }

    // ── Response splitting (TSK-0199) ────────────────────────────────────────────

    /// <summary>
    /// Splits a long chat response into chunks of at most <paramref name="maxLength"/>
    /// characters, breaking at sentence boundaries where possible.
    /// If splitting is disabled (maxLength &lt;= 0), returns the original as a single chunk.
    /// If a single sentence exceeds maxLength, it is hard-truncated at maxLength with "...".
    /// </summary>
    internal static IReadOnlyList<string> SplitResponse(string response, int maxLength)
    {
        if (maxLength <= 0 || response.Length <= maxLength)
            return [response];

        var result = new List<string>();
        var remaining = response.AsSpan();

        while (remaining.Length > 0)
        {
            if (remaining.Length <= maxLength)
            {
                result.Add(remaining.ToString());
                break;
            }

            // Try to find a sentence boundary before maxLength
            var chunk = remaining[..maxLength];
            var splitAt = -1;

            // Prefer ". " (period + space), then "! ", "? ", then ".  " (period + 2 spaces)
            foreach (var sep in new[] { ". ", "! ", "? ", ".  ", "\n" })
            {
                var lastBoundary = chunk.LastIndexOf(sep.AsSpan(), StringComparison.Ordinal);
                if (lastBoundary > 0)
                {
                    // Include the separator in the chunk
                    splitAt = lastBoundary + sep.Length;
                    break;
                }
            }

            // Also try mid-sentence comma + space as a softer break
            if (splitAt < 0)
            {
                var lastComma = chunk.LastIndexOf(", ".AsSpan(), StringComparison.Ordinal);
                if (lastComma > 0)
                    splitAt = lastComma + 2;
            }

            if (splitAt <= 0)
            {
                // No sentence boundary found — hard truncate at maxLength with ellipsis
                result.Add(remaining[..maxLength].ToString());
                remaining = remaining[maxLength..];
            }
            else
            {
                result.Add(remaining[..splitAt].ToString());
                remaining = remaining[splitAt..];
            }
        }

        return result;
    }
}
