namespace Agent.Planning;

using Agent.Construction;
using Agent.Core;
using Agent.Planning.Goals;
using System.Text.RegularExpressions;

/// <summary>Translate explicit single-cell steps into one verifiable build.</summary>
public static class ChatConstruction
{
    // Longer numbers in a build step are rejected so later coordinate maths cannot overflow.
    private const int MaxStepDigits = 8;
    public static IntentDraft PreferNamedPrefab(IntentDraft draft, string message, string botName)
    {
        if (draft.Intent is not ("place" or "build")) return draft;
        var match = Regex.Match(message.Trim(),
            $@"^(?:{Regex.Escape(botName)}[,!: ]+)?(?:please +)?(?:build|construct|make) +(?:an? |the )?(?<name>[a-z-]+(?: [a-z-]+)?)" +
            @"(?: blueprint)? +at +\(?(?<x>-?\d{1,8})[, ]+(?<y>-?\d{1,5})[, ]+(?<z>-?\d{1,8})\)?[.!?]*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!match.Success) return draft;
        var name = match.Groups["name"].Value.ToLowerInvariant().Replace(" blueprint", "");
        if (!AliasRegistry.BlueprintAliases.TryGetValue(name, out var id)) return draft;
        var x = int.Parse(match.Groups["x"].Value);
        var y = int.Parse(match.Groups["y"].Value);
        var z = int.Parse(match.Groups["z"].Value);
        return draft with { Intent = "build", Blueprint = id, X = x, Y = y, Z = z,
            Count = null, Item = null, NextSteps = null, Response = $"Starting the {name} at ({x}, {y}, {z})." };
    }

    public static BuildGoal? CreateLayout(PlaceGoalRequest first, IReadOnlyList<string> steps)
    {
        var cells = new Dictionary<Position, string>();
        bool Add(PlaceGoalRequest cell) =>
            cell.X is int x && cell.Y is int y && cell.Z is int z &&
            Regex.IsMatch(cell.Item, "^[a-z0-9_]+$") && cells.TryAdd(new Position(x, y, z), cell.Item);
        if (steps.Count is 0 or > 255 || !Add(first)) return null;
        foreach (var step in steps)
        {
            if (Regex.IsMatch(step, $@"\d{{{MaxStepDigits + 1},}}") || IntentManager.ParseCommandString(step) is not PlaceGoalRequest { Count: 1 } cell || !Add(cell))
                return null;
        }
        if (first.Count != 1 && first.Count != cells.Count) return null;

        var origin = new BuildOrigin(cells.Keys.Min(p => p.X), cells.Keys.Min(p => p.Y),
            cells.Keys.Min(p => p.Z), BuildOriginSource.Explicit);
        var blocks = cells.Select(c => new PlacementBlock(
            c.Key.X - origin.X, c.Key.Y - origin.Y, c.Key.Z - origin.Z, c.Value)).ToArray();
        var blueprint = new Blueprint
        {
            Id = $"custom-{Guid.NewGuid():N}",
            Name = "Custom layout",
            Dimensions = new(blocks.Max(b => b.X) + 1, blocks.Max(b => b.Y) + 1, blocks.Max(b => b.Z) + 1),
            Materials = cells.Values.GroupBy(id => id).Select(g => new MaterialEntry(g.Key, g.Count())).ToArray()
        };
        return new BuildGoal(blueprint, blocks, origin);
    }
}
