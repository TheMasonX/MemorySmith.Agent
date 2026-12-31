using System.Text.Json;
using Agent.Core;

namespace WebUI.Blazor.Logging;

public sealed record ActivityEntry(
    long Id, DateTimeOffset TimestampUtc, string Kind, string Summary, JsonElement? Data);

/// <summary>
/// Keeps recent activity in memory and appends it to daily JSON-lines files, so history
/// survives a restart.
/// </summary>
public sealed class ActivityLog : IActivityLog
{
    public const int MaxEntries = 2000;
    public const int MaxQueryLimit = 500;
    private const int RetainedDays = 14;
    private const string FilePrefix = "activity-";
    private const string FilePattern = FilePrefix + "*.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly Queue<ActivityEntry> _entries = new();
    private readonly string? _directory;
    private readonly ILogger<ActivityLog>? _logger;
    private long _lastId;

    /// <param name="directory">Where to persist entries; null keeps them in memory only.</param>
    public ActivityLog(string? directory = null, ILogger<ActivityLog>? logger = null)
    {
        _directory = directory;
        _logger = logger;
        if (directory is not null) Restore(directory);
    }

    public long LatestId { get { lock (_gate) return _lastId; } }

    public void Record(string kind, string summary, object? data = null)
    {
        JsonElement? detail = null;
        try
        {
            if (data is not null) detail = JsonSerializer.SerializeToElement(data, Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            _logger?.LogWarning(ex, "[activity] could not serialize {Kind} detail", kind);
        }

        lock (_gate)
        {
            var entry = new ActivityEntry(++_lastId, DateTimeOffset.UtcNow, kind, summary, detail);
            Add(entry);
            Persist(entry);
        }
    }

    public ActivityEntry? Get(long id)
    {
        lock (_gate) return _entries.FirstOrDefault(e => e.Id == id);
    }

    /// <summary>
    /// Entries in chronological order: the newest <paramref name="limit"/>, or with
    /// <paramref name="after"/>, the next ones following that id.
    /// </summary>
    public IReadOnlyList<ActivityEntry> Query(
        string? kind = null, string? text = null, long? after = null, int limit = 100)
    {
        limit = Math.Clamp(limit, 1, MaxQueryLimit);
        ActivityEntry[] snapshot;
        lock (_gate) snapshot = [.. _entries];

        var matches = snapshot.Where(e =>
            (after is null || e.Id > after)
            && (string.IsNullOrEmpty(kind)
                || e.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)
                || e.Kind.StartsWith(kind + ".", StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(text)
                || e.Summary.Contains(text, StringComparison.OrdinalIgnoreCase)
                || (e.Data?.GetRawText().Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)));

        return after is null ? [.. matches.TakeLast(limit)] : [.. matches.Take(limit)];
    }

    private void Add(ActivityEntry entry)
    {
        _entries.Enqueue(entry);
        if (_entries.Count > MaxEntries) _entries.Dequeue();
    }

    private void Persist(ActivityEntry entry)
    {
        if (_directory is null) return;
        try
        {
            Directory.CreateDirectory(_directory);
            var file = Path.Combine(_directory, $"{FilePrefix}{entry.TimestampUtc:yyyy-MM-dd}.jsonl");
            File.AppendAllText(file, JsonSerializer.Serialize(entry, Json) + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "[activity] could not write to {Directory}", _directory);
        }
    }

    private void Restore(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var files = Directory.GetFiles(directory, FilePattern).Order().ToList();
            var cutoff = DateTime.UtcNow.AddDays(-RetainedDays);
            foreach (var old in files.Where(f => File.GetLastWriteTimeUtc(f) < cutoff))
                File.Delete(old);

            var unreadable = 0;
            foreach (var line in files.Where(File.Exists).SelectMany(File.ReadLines))
            {
                try
                {
                    if (JsonSerializer.Deserialize<ActivityEntry>(line, Json) is not { } entry) continue;
                    Add(entry);
                    _lastId = Math.Max(_lastId, entry.Id);
                }
                catch (JsonException) { unreadable++; }
            }
            if (unreadable > 0)
                _logger?.LogWarning("[activity] skipped {Count} unreadable line(s)", unreadable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "[activity] could not restore history from {Directory}", directory);
        }
    }
}
