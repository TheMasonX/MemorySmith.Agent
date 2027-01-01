namespace Agent.Planning;

using Agent.Core;
using System.Text;

/// <summary>
/// Context the model can request on demand with intent=context and item=topic. The always-on prompt
/// lists the topic names, so the model knows more context exists even when nothing was injected.
/// </summary>
public static class ContextTopics
{
    public const string Inventory = "inventory";
    public const string Position = "position";
    public const string Nearby = "nearby";
    public const string LastScan = "last_scan";
    public const string Survival = "survival";
    public const string BuildCheckpoint = "build_checkpoint";
    public const string Conditions = "conditions";
    public const string Tools = "tools";
    public const string Chat = "chat";
    public const string Places = "places";

    public sealed record Inputs(
        WorldState State,
        Position Origin,
        Position? Player,
        IReadOnlyList<ITool>? Tools,
        string? Timeline,
        string? Places);

    private static readonly IReadOnlyDictionary<string, Func<Inputs, string>> Renderers =
        new Dictionary<string, Func<Inputs, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [Inventory] = RenderInventory,
            [Position] = RenderPosition,
            [Nearby] = i => $"Nearby entities: {Fact(i, "nearbyEntities")}. Hostiles: {Fact(i, "nearbyHostiles")}. Standing on: {Fact(i, "blockBelow")}.",
            [LastScan] = i => Fact(i, "areaScan", "No live area scan yet."),
            [Survival] = i => SurvivalStatus.Describe(i.State),
            [BuildCheckpoint] = i => Fact(i, "chatBuild", "No build checkpoint.") + " Last scan: " + Fact(i, "buildScan", "none"),
            [Conditions] = RenderConditions,
            [Tools] = RenderTools,
            [Chat] = i => string.IsNullOrWhiteSpace(i.Timeline) ? "No recent chat." : i.Timeline!,
            [Places] = i => string.IsNullOrWhiteSpace(i.Places) ? "No recent places." : i.Places!,
        };

    public static IReadOnlyList<string> Names { get; } = Renderers.Keys.ToList();

    public static string Menu => string.Join(", ", Names);

    /// <summary>Returns the rendered topic, or false when the model asked for a topic that does not exist.</summary>
    public static bool TryRender(string topic, Inputs inputs, out string text)
    {
        var key = topic.Trim().Replace(' ', '_').Replace('-', '_');
        if (Renderers.TryGetValue(key, out var render))
        {
            text = render(inputs);
            return true;
        }
        text = string.Empty;
        return false;
    }

    private static string Fact(Inputs i, string key, string fallback = "unobserved") =>
        i.State.Facts.GetValueOrDefault(key)?.ToString() is { Length: > 0 } value ? value : fallback;

    private static string RenderInventory(Inputs i)
    {
        var items = i.State.Inventory.Where(p => p.Value > 0).OrderByDescending(p => p.Value)
            .Select(p => $"{p.Key}:{p.Value}").ToList();
        var carried = items.Count == 0 ? "empty" : string.Join(", ", items);
        return $"Inventory: {carried}. Equipment: {Fact(i, "equipment", "unknown")}.";
    }

    private static string RenderPosition(Inputs i)
    {
        var text = new StringBuilder($"You are at ({i.Origin.X},{i.Origin.Y},{i.Origin.Z}). North is -Z, east is +X.");
        if (i.Player is not null)
            text.Append($" Speaker at ({i.Player.X},{i.Player.Y},{i.Player.Z}), {SpatialContext.Bearing(i.Origin, i.Player)} of you.");
        return text.ToString();
    }

    private static string RenderConditions(Inputs i)
    {
        var parts = new[] { "conditions", "lastDeath", "lastFailure" }
            .Select(key => i.State.Facts.GetValueOrDefault(key)?.ToString())
            .Where(value => !string.IsNullOrWhiteSpace(value));
        var text = string.Join(" ", parts);
        return text.Length == 0 ? "No notable conditions." : text;
    }

    private static string RenderTools(Inputs i) =>
        i.Tools is null || i.Tools.Count == 0
            ? "No tools registered."
            : string.Join("\n", i.Tools.DistinctBy(t => t.Name).Select(t => $"{t.Name}: {t.Description}"));
}
