using System.Collections.Concurrent;

namespace WebUI.Blazor.Dashboard.Logging;

/// <summary>
/// Bounded in-memory ring buffer of recent <see cref="DashboardLogEntry"/> records.
/// Used by the dashboard timeline endpoint to surface recent Warning/Information/Error
/// log events without querying rolling files.
///
/// Thread-safe. Cap of 1000 entries; oldest are dropped when full.
/// </summary>
public sealed class LiveLogBuffer
{
    private const int DefaultCapacity = 1000;
    private readonly int _capacity;
    private readonly ConcurrentQueue<DashboardLogEntry> _entries = new();

    public LiveLogBuffer(int capacity = DefaultCapacity)
    {
        _capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    /// <summary>Adds an entry. Drops the oldest if at capacity.</summary>
    public void Add(DashboardLogEntry entry)
    {
        _entries.Enqueue(entry);
        while (_entries.Count > _capacity && _entries.TryDequeue(out _)) { }
    }

    /// <summary>Returns the latest <paramref name="count"/> entries, oldest first
    /// (so the dashboard can auto-scroll to bottom for newest).</summary>
    public IReadOnlyList<DashboardLogEntry> GetLatest(int count = 100)
    {
        var all = _entries.ToArray();
        var take = Math.Min(count, all.Length);
        var result = new DashboardLogEntry[take];
        Array.Copy(all, all.Length - take, result, 0, take);
        // Keep oldest-first — frontend renders oldest→newest and auto-scrolls to bottom
        return result;
    }

    /// <summary>
    /// Returns the latest <paramref name="count"/> entries matching the filters, oldest first.
    /// Filtering runs over the whole buffer so older matches aren't hidden by newer noise.
    /// </summary>
    public IReadOnlyList<DashboardLogEntry> Query(
        int count, string? level = null, string? source = null, string? text = null)
    {
        IEnumerable<DashboardLogEntry> matches = _entries.ToArray();

        if (!string.IsNullOrWhiteSpace(level))
            matches = matches.Where(e => e.Level.Equals(level, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(source))
            matches = matches.Where(e => e.Source.Contains(source, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(text))
            matches = matches.Where(e =>
                e.Message.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                (e.Exception?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false));

        return matches.TakeLast(count).ToList();
    }

    /// <summary>Error/Fatal and Warning totals across the whole buffer.</summary>
    public (int Errors, int Warnings) CountProblems()
    {
        var all = _entries.ToArray();
        return (all.Count(e => e.Level is "Error" or "Fatal"), all.Count(e => e.Level == "Warning"));
    }

    /// <summary>Current number of entries in the buffer.</summary>
    public int Count => _entries.Count;

    /// <summary>Clears all entries.</summary>
    public void Clear()
    {
        while (_entries.TryDequeue(out _)) { }
    }
}
