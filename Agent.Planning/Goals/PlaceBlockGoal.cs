namespace Agent.Planning.Goals;

using Agent.Core;
using System.Threading;

/// <summary>
/// Places one or more blocks at authoritative world coordinates.
/// Created when the LLM returns intent="place" — distinct from "build" which
/// requires a blueprint and handles full structure construction.
///
/// Does NOT implement IItemSpecGoal — that would cause GatherGoalDecomposer
/// to hijack it and decompose into [CraftItem, GetStatus, MineBlock] instead
/// of [PlaceBlock]. The PlaceBlockGoalDecomposer must be registered BEFORE
/// GatherGoalDecomposer in the decomposer registry.
///
/// Sprint 54: initial implementation.
/// Sprint 58 Wave D (TSK-0330): _dispatched uses Interlocked for thread safety
/// between DispatchActionsAsync (read) and ProcessEventsAsync (write).
/// </summary>
public sealed class PlaceBlockGoal : IGoal
{
    private readonly string _item;
    private readonly int _count;
    private readonly int? _x;
    private readonly int? _y;
    private readonly int? _z;
    private int _dispatched;

    public PlaceBlockGoal(string item, int count = 1, int? x = null, int? y = null, int? z = null)
    {
        _item = item;
        _count = Math.Max(1, count);
        _x = x;
        _y = y;
        _z = z;
        Id = Guid.NewGuid();
    }

    public Guid Id { get; }
    public string Name => $"PlaceBlock:{_item}";
    public string Description => _x is not null
        ? $"Place {_count}x {_item} at ({_x},{_y},{_z})"
        : $"Place {_count}x {_item} in front";
    public string[] Phases => ["place"];
    public string? FailureReason { get; set; }

    /// <summary>Item being placed (e.g. "cobblestone", "torch").</summary>
    public string Item => _item;

    /// <summary>Number of blocks to place.</summary>
    public int Count => _count;

    /// <summary>Target X coordinate, or null when the caller did not specify one.</summary>
    public int? X => _x;

    /// <summary>Target Y coordinate, or null when the caller did not specify one.</summary>
    public int? Y => _y;

    /// <summary>Target Z coordinate, or null when the caller did not specify one.</summary>
    public int? Z => _z;

    /// <summary>
    /// Called by AgentBackgroundService.ProcessEventsAsync on confirmed BlockPlacedEvent.
    /// Uses Interlocked.Increment for thread safety — the write happens on the event
    /// processing task while the read (via IsComplete) happens on the dispatch task.
    /// Sprint 58 Wave D (TSK-0330): was a plain int field with no synchronization.
    /// </summary>
    public int Dispatched
    {
        get => Volatile.Read(ref _dispatched);
        set => _dispatched = value; // only used by decomposer pre-Sprint 58; kept for tests
    }

    /// <summary>
    /// Thread-safe increment for use from ProcessEventsAsync.
    /// </summary>
    public int IncrementDispatched() => Interlocked.Increment(ref _dispatched);

    public bool IsComplete(WorldState state)
    {
        // Complete when all blocks have been dispatched as place actions.
        // Sprint 58 Wave D (TSK-0330): use Volatile.Read for thread safety.
        return Volatile.Read(ref _dispatched) >= _count;
    }

    public bool HasFailed(WorldState state)
    {
        // The adapter can supply creative items just before placing.
        if (state.IsCreativeMode || IsComplete(state)) return false;
        var have = state.Inventory.GetValueOrDefault(_item);
        return have <= 0 && !state.IsInventoryStale;
    }
}
