namespace Agent.Planning;

using Agent.Core;
using Agent.Tools;
using Agent.Planning.Goals;
using System.Text.RegularExpressions;

/// <summary>Expected blueprint cells and a bounded report from the same world-state snapshot.</summary>
public sealed record BuildSnapshot(string Name, string Summary,
    IReadOnlyDictionary<Position, string> Cells, Position From, Position To)
{
    public static bool VerificationRequest(string message, string bot) => Regex.IsMatch(message.Trim(),
        $@"^(?:{Regex.Escape(bot)}[,:! ]+)?(?:can you |could you )?(?:please )?(?:verify|check|inspect) (?:the |your |my )?(?:(?:last|current|latest) )?(?:build|structure|blueprint|it)[.!? ]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static BuildSnapshot? Capture(IBuildGoal goal, WorldState state)
    {
        if (goal.Blocks.Count == 0) return null;
        int? Axis(string axis) => int.TryParse(state.Facts.GetValueOrDefault(
            $"build:{goal.Blueprint.Id}:origin:{axis}")?.ToString(), out var value) ? value : null;
        var origin = goal.Origin ?? BuildOrigin.FromNullable(Axis("x"), Axis("y"), Axis("z"));
        if (origin is null) return null;

        var name = goal.Blueprint.Name;
        var cells = new Dictionary<Position, string>();
        var remaining = new List<string>();
        for (int i = 0; i < goal.Blocks.Count; i++)
        {
            var block = goal.Blocks[i];
            var pos = new Position(origin.X + block.X, origin.Y + block.Y, origin.Z + block.Z);
            var expected = block.BlockId.Replace("minecraft:", "");
            if (expected == "torch" && block.Facing is "east" or "west" or "north" or "south") expected = "wall_torch";
            if (!cells.TryAdd(pos, expected)) return null;
            if (state.Facts.GetValueOrDefault(BuildFactKeys.BlockStatus(name, i))?.ToString()
                != BuildFactKeys.BlockStatusPlaced && remaining.Count < 3)
                remaining.Add($"{block.BlockId} at ({pos.X},{pos.Y},{pos.Z})");
        }
        var from = new Position(cells.Keys.Min(p => p.X), cells.Keys.Min(p => p.Y), cells.Keys.Min(p => p.Z));
        var to = new Position(cells.Keys.Max(p => p.X), cells.Keys.Max(p => p.Y), cells.Keys.Max(p => p.Z));
        var report = BuildProgressReport.FromFacts(state, name, goal.Blocks.Count);
        var summary = $"{report}. Origin ({origin.X},{origin.Y},{origin.Z}), extent {to.X-from.X+1}x{to.Y-from.Y+1}x{to.Z-from.Z+1}.";
        if (remaining.Count > 0) summary += " First unconfirmed: " + string.Join(", ", remaining);
        return new(name, summary, cells, from, to);
    }

    public bool FitsQuery => ((long)To.X - From.X + 1) * (To.Y - From.Y + 1) * (To.Z - From.Z + 1) <= 4096;

    public ActionData Query() => new()
    {
        Tool = ActionProtocol.QueryBlocks,
        Arguments = { ["x"] = From.X, ["y"] = From.Y, ["z"] = From.Z,
            ["x2"] = To.X, ["y2"] = To.Y, ["z2"] = To.Z }
    };

    public IReadOnlyList<int> ConfirmedIndices(BlocksQueriedEvent observation)
    {
        if (observation.From != From || observation.To != To) return [];
        var seen = new Dictionary<Position,string>();
        foreach (var b in observation.Blocks) seen[new Position(b.X,b.Y,b.Z)] = b.Name;
        // Use the same ordering as BlueprintExecutor, independent of scan order.
        return Cells.OrderBy(c=>c.Key.Y).ThenBy(c=>c.Key.Z).ThenBy(c=>c.Key.X)
            .Select((cell,index)=>(cell,index))
            .Where(pair=>seen.GetValueOrDefault(pair.cell.Key)==pair.cell.Value)
            .Select(pair=>pair.index).ToArray();
    }

    public string Compare(BlocksQueriedEvent observation)
    {
        var seen = new Dictionary<Position, string>();
        foreach (var block in observation.Blocks)
            seen[new(block.X, block.Y, block.Z)] = block.Name;
        int matches = 0, unknown = 0;
        string? first = null;
        foreach (var (pos, wanted) in Cells)
        {
            if (!seen.TryGetValue(pos, out var actual)) { unknown++; continue; }
            if (actual == wanted) { matches++; continue; }
            first ??= $" At ({pos.X},{pos.Y},{pos.Z}) I expected {wanted} and found {actual}.";
        }
        return $"{Name}: {matches}/{Cells.Count} planned block types match now." +
            (unknown == 0 ? "" : $" {unknown} unobserved.") + first;
    }
}
