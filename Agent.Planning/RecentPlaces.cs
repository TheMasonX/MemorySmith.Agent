namespace Agent.Planning;

using Agent.Core;
using System.Text;

/// <summary>A notable thing the bot did at a position (for example "mined oak_log").</summary>
public sealed record PlaceVisit(string Label, Position Position, DateTimeOffset Timestamp);

/// <summary>
/// Thread-safe, bounded log of where the bot recently did something notable, so
/// the player can ask "where were you last?" and the prompt always has recent locations.
/// </summary>
public sealed class RecentPlaces(int capacity = RecentPlaces.DefaultCapacity)
{
    public const int DefaultCapacity = 12;

    // Repeated visits with the same label this close merge into one entry, so mining a
    // whole tree does not fill the list with every log.
    public const int CoalesceRadiusBlocks = 8;

    private readonly object _lock = new();
    private readonly List<PlaceVisit> _visits = [];
    private readonly int _capacity = Math.Max(1, capacity);

    public void Record(string label, Position position, DateTimeOffset timestamp)
    {
        lock (_lock)
        {
            var last = _visits.Count > 0 ? _visits[^1] : null;
            if (last is not null && last.Label == label && ChebyshevDistance(last.Position, position) <= CoalesceRadiusBlocks)
                _visits[^1] = new PlaceVisit(label, position, timestamp);
            else
                _visits.Add(new PlaceVisit(label, position, timestamp));

            if (_visits.Count > _capacity) _visits.RemoveAt(0);
        }
    }

    /// <summary>Most recent visits first.</summary>
    public IReadOnlyList<PlaceVisit> Recent(int count)
    {
        lock (_lock)
            return _visits.AsEnumerable().Reverse().Take(Math.Max(0, count)).ToArray();
    }

    /// <summary>Formats the newest visits for the prompt, or null when nothing has been recorded.</summary>
    public string? FormatForPrompt(int count, DateTimeOffset now)
    {
        var visits = Recent(count);
        if (visits.Count == 0) return null;

        var sb = new StringBuilder("Recent places, newest first:");
        foreach (var visit in visits)
            sb.Append("\n- ").Append(Format(visit, now));
        return sb.ToString();
    }

    public static string Format(PlaceVisit visit, DateTimeOffset now) =>
        $"{visit.Label} at {visit.Position.X} {visit.Position.Y} {visit.Position.Z}, {RecallFormat.Ago(now - visit.Timestamp)}";

    private static int ChebyshevDistance(Position a, Position b) =>
        Math.Max(Math.Abs(a.X - b.X), Math.Max(Math.Abs(a.Y - b.Y), Math.Abs(a.Z - b.Z)));
}

/// <summary>Shared wording for how long ago something happened, used by chat recall.</summary>
internal static class RecallFormat
{
    public static string Ago(TimeSpan age)
    {
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age < TimeSpan.FromMinutes(1)) return "just now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes} min ago";
        return $"{(int)age.TotalHours} h ago";
    }
}
