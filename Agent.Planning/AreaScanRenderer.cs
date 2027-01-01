using Agent.Core;
using System.Text;

namespace Agent.Planning;

/// <summary>
/// Renders a box scan as layered ASCII with a legend, and summarizes it in one chat line. Extents are per axis;
/// a scan with <c>rx</c>, <c>ry</c>, <c>rz</c> covers (2rx+1) by (2ry+1) by (2rz+1) blocks around the center.
/// </summary>
public static class AreaScanRenderer
{
    private const char AirSymbol = '.';
    private const char BotSymbol = '@';
    private const char ItemSymbol = '*';
    private const int SummaryKinds = 6;
    private const string SymbolPool = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>
    /// Full grid for the agent log. Layers run top (highest y) to bottom. Rows run north (-Z) to south (+Z),
    /// columns west (-X) to east (+X). Dropped items show as <c>*</c> and are listed in the legend.
    /// </summary>
    public static string Render(Position center, int rx, int ry, int rz, IReadOnlyList<AreaBlock> blocks, IReadOnlyList<AreaItem> items)
    {
        var symbols = AssignSymbols(blocks);
        var sb = new StringBuilder();
        foreach (var (y, rows) in Layers(center, rx, ry, rz, blocks, items, symbols))
        {
            sb.Append("y=").Append(y).AppendLine(y == center.Y ? " (your level)" : "");
            foreach (var row in rows)
                sb.AppendLine(row);
        }
        sb.Append(LegendText(symbols, items));
        return sb.ToString();
    }

    private static List<(int Y, string[] Rows)> Layers(
        Position center, int rx, int ry, int rz,
        IReadOnlyList<AreaBlock> blocks, IReadOnlyList<AreaItem> items, Dictionary<string, char> symbols)
    {
        var cells = blocks.ToDictionary(b => (b.X, b.Y, b.Z), b => b.Name);
        var itemCells = items.Select(i => (i.X, i.Y, i.Z)).ToHashSet();
        var layers = new List<(int Y, string[] Rows)>();
        for (var dy = ry; dy >= -ry; dy--)
        {
            var rows = new string[2 * rz + 1];
            for (var dz = -rz; dz <= rz; dz++)
            {
                var row = new StringBuilder(2 * rx + 1);
                for (var dx = -rx; dx <= rx; dx++)
                {
                    var cell = (center.X + dx, center.Y + dy, center.Z + dz);
                    if (dx == 0 && dy == 0 && dz == 0)
                        row.Append(BotSymbol);
                    else if (itemCells.Contains(cell))
                        row.Append(ItemSymbol);
                    else
                        row.Append(cells.TryGetValue(cell, out var name) ? symbols[name] : AirSymbol);
                }
                rows[dz + rz] = row.ToString();
            }
            layers.Add((center.Y + dy, rows));
        }
        return layers;
    }

    private static string LegendText(Dictionary<string, char> symbols, IReadOnlyList<AreaItem> items)
    {
        var sb = new StringBuilder($"Legend: {BotSymbol} you, {AirSymbol} air");
        foreach (var (name, symbol) in symbols.OrderBy(pair => pair.Value))
            sb.Append($", {symbol} {name}");
        if (items.Count > 0)
            sb.Append($", {ItemSymbol} dropped item");
        return sb.Append(". Top rows north (-Z), columns west to east (+X).").ToString();
    }

    /// <summary>One line for chat: the box size, the most common block kinds, and any dropped items.</summary>
    public static string Summarize(Position center, int rx, int ry, int rz, IReadOnlyList<AreaBlock> blocks, IReadOnlyList<AreaItem> items)
    {
        var size = $"{2 * rx + 1}x{2 * ry + 1}x{2 * rz + 1}";
        var itemText = items.Count == 0
            ? string.Empty
            : " Dropped items: " + string.Join(", ", items
                .GroupBy(i => i.Name)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Sum(i => i.Count)} {g.Key}"))
              + ".";
        if (blocks.Count == 0)
            return $"I scanned the {size} area around me and found only air.{itemText}";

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
        return $"Around me ({size}): {string.Join("; ", kinds)}.{itemText}";
    }

    /// <summary>The short in-game answer after a scan: each dropped item kind with its nearest position.</summary>
    public static string Reply(Position center, IReadOnlyList<AreaItem> items)
    {
        if (items.Count == 0)
            return "I don't see any dropped items in range of my scan.";

        var groups = items.GroupBy(i => i.Name)
            .Select(g =>
            {
                var nearest = g.OrderBy(i => SquaredDistance(center, i)).First();
                var distance = Math.Sqrt(SquaredDistance(center, nearest));
                return (Name: g.Key, Count: g.Sum(i => i.Count), Nearest: nearest, Distance: distance);
            })
            .OrderBy(g => g.Distance)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .Select(g => $"{g.Count} {g.Name} at ({g.Nearest.X}, {g.Nearest.Y}, {g.Nearest.Z}), {g.Distance:0.#} blocks away");
        return "I can see dropped items: " + string.Join("; ", groups) + ".";
    }

    private static long SquaredDistance(Position center, AreaItem item)
    {
        var dx = (long)item.X - center.X;
        var dy = (long)item.Y - center.Y;
        var dz = (long)item.Z - center.Z;
        return dx * dx + dy * dy + dz * dz;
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
