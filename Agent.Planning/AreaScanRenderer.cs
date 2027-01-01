using Agent.Core;
using System.Text;

namespace Agent.Planning;

/// <summary>Renders a cube scan as layered ASCII with a legend, and summarizes it in one chat line.</summary>
public static class AreaScanRenderer
{
    private const char AirSymbol = '.';
    private const char BotSymbol = '@';
    private const int SummaryKinds = 6;
    private const string SymbolPool = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>
    /// Full grid for the agent log. Layers run top (highest y) to bottom. Rows run north (-Z) to south (+Z),
    /// columns west (-X) to east (+X).
    /// </summary>
    public static string Render(Position center, int radius, IReadOnlyList<AreaBlock> blocks)
    {
        var symbols = AssignSymbols(blocks);
        var sb = new StringBuilder();
        foreach (var (y, rows) in Layers(center, radius, blocks, symbols))
        {
            sb.Append("y=").Append(y).AppendLine(y == center.Y ? " (your level)" : "");
            foreach (var row in rows)
                sb.AppendLine(row);
        }
        sb.Append(LegendText(symbols));
        return sb.ToString();
    }

    /// <summary>Chat-sized messages: summary, one line per layer, then the legend.</summary>
    public static IReadOnlyList<string> ChatMessages(Position center, int radius, IReadOnlyList<AreaBlock> blocks)
    {
        var symbols = AssignSymbols(blocks);
        var messages = new List<string> { Summarize(center, radius, blocks) };
        messages.AddRange(Layers(center, radius, blocks, symbols)
            .Select(layer => $"y={layer.Y}: {string.Join(" / ", layer.Rows)}"));
        messages.Add(LegendText(symbols));
        return messages;
    }

    private static List<(int Y, string[] Rows)> Layers(
        Position center, int radius, IReadOnlyList<AreaBlock> blocks, Dictionary<string, char> symbols)
    {
        var cells = blocks.ToDictionary(b => (b.X, b.Y, b.Z), b => b.Name);
        var layers = new List<(int Y, string[] Rows)>();
        for (var dy = radius; dy >= -radius; dy--)
        {
            var rows = new string[2 * radius + 1];
            for (var dz = -radius; dz <= radius; dz++)
            {
                var row = new StringBuilder(2 * radius + 1);
                for (var dx = -radius; dx <= radius; dx++)
                {
                    if (dx == 0 && dy == 0 && dz == 0)
                        row.Append(BotSymbol);
                    else
                        row.Append(cells.TryGetValue((center.X + dx, center.Y + dy, center.Z + dz), out var name)
                            ? symbols[name]
                            : AirSymbol);
                }
                rows[dz + radius] = row.ToString();
            }
            layers.Add((center.Y + dy, rows));
        }
        return layers;
    }

    private static string LegendText(Dictionary<string, char> symbols)
    {
        var sb = new StringBuilder($"Legend: {BotSymbol} you, {AirSymbol} air");
        foreach (var (name, symbol) in symbols.OrderBy(pair => pair.Value))
            sb.Append($", {symbol} {name}");
        return sb.Append(". Top rows north (-Z), columns west to east (+X).").ToString();
    }

    /// <summary>One line for chat: the most common block kinds with their nearest position.</summary>
    public static string Summarize(Position center, int radius, IReadOnlyList<AreaBlock> blocks)
    {
        var size = 2 * radius + 1;
        if (blocks.Count == 0)
            return $"I scanned the {size}x{size}x{size} area around me and found only air.";

        var kinds = blocks.GroupBy(b => b.Name)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(SummaryKinds)
            .Select(g =>
            {
                var nearest = g.OrderBy(b => SquaredDistance(center, b)).First();
                var distance = Math.Sqrt(SquaredDistance(center, nearest));
                return $"{g.Count()} {g.Key} (nearest {distance:0.#} away at {nearest.X}, {nearest.Y}, {nearest.Z})";
            });
        return $"Around me ({size}x{size}x{size}): {string.Join("; ", kinds)}.";
    }

    private static Dictionary<string, char> AssignSymbols(IReadOnlyList<AreaBlock> blocks)
    {
        var used = new HashSet<char> { AirSymbol, BotSymbol };
        var symbols = new Dictionary<string, char>(StringComparer.Ordinal);
        var names = blocks.GroupBy(b => b.Name)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key);
        var nextFallback = 0;
        foreach (var name in names)
        {
            var preferred = char.ToUpperInvariant(name[0]);
            if (SymbolPool.Contains(preferred) && used.Add(preferred))
            {
                symbols[name] = preferred;
                continue;
            }
            while (nextFallback < SymbolPool.Length && used.Contains(SymbolPool[nextFallback]))
                nextFallback++;
            var fallback = nextFallback < SymbolPool.Length ? SymbolPool[nextFallback] : '?';
            used.Add(fallback);
            symbols[name] = fallback;
        }
        return symbols;
    }

    private static long SquaredDistance(Position center, AreaBlock block)
    {
        long dx = block.X - center.X, dy = block.Y - center.Y, dz = block.Z - center.Z;
        return dx * dx + dy * dy + dz * dz;
    }
}
