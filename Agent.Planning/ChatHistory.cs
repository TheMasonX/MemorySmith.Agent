// ──────────────────────────────────────────────────────────────────────────────
// Sprint 4b — Chat History Context Window
//
// Maintains a rolling buffer of the last N chat turns (player -> bot responses)
// so the LLM has conversational context when interpreting a new message.
// ──────────────────────────────────────────────────────────────────────────────

namespace Agent.Planning;

/// <summary>
/// A single turn in the conversation: who said what.
/// The <c>Speaker</c> is either a player username or the bot's name.
/// </summary>
public sealed record ChatTurn(string Speaker, string Message, DateTimeOffset Timestamp, string? Listener = null);

/// <summary>
/// Thread-safe, bounded rolling buffer of recent chat turns.
/// Thread safety: implemented via <see cref="Volatile.Read"/> /
/// <see cref="Volatile.Write"/> / <see cref="Interlocked.CompareExchange"/>.
/// The backing field must NOT be declared <c>volatile</c> — passing a volatile
/// field by reference (as ref T) strips the volatile semantics and causes
/// CS0420. <c>Volatile.Read</c> and <c>Interlocked.CompareExchange</c> already
/// provide the necessary acquire/release memory ordering on their own.
/// </summary>
public sealed class ChatHistory
{
    /// <summary>
    /// Default history size. Sprint 52 raised it from 5 to 30; it is now 200 so the
    /// player can ask about earlier conversation. Only the newest few turns go into each prompt.
    /// Future: replace turn-count eviction with character-length-based eviction (TSK-0169).
    /// </summary>
    public const int MaxTurnsDefault = 200;

    private const int MaxFormattedMessageLength = 160;

    private readonly int _maxTurns;

    // NOT volatile — Volatile.Read/Write/Interlocked.CompareExchange provide the
    // required memory barriers. Declaring it volatile AND passing it by ref causes
    // CS0420 because the ref operation strips the volatile guarantee.
    private ChatTurn[] _buffer = [];

    private readonly object _factLock = new();
    private readonly List<ChatTurn> _facts = [];

    public void Remember(string fact)
    {
        var key = fact.Split(" is ", 2)[0];
        lock (_factLock)
        {
            _facts.RemoveAll(t => t.Message.StartsWith(key + " is ", StringComparison.OrdinalIgnoreCase));
            _facts.Add(new("Player memory", fact, DateTimeOffset.UtcNow));
            if (_facts.Count > 20) _facts.RemoveAt(0);
        }
    }

    public ChatHistory(int maxTurns = MaxTurnsDefault)
    {
        _maxTurns = Math.Max(1,maxTurns);
    }

    /// <summary>Number of turns currently stored (up to <c>maxTurns</c>).</summary>
    public int Count
    {
        get
        {
            var current = Volatile.Read(ref _buffer);
            return current.Length;
        }
    }

    /// <summary>
    /// Records a new turn. If the buffer is full, the oldest turn is dropped.
    /// </summary>
    private readonly Dictionary<string,string> _feedback = new(StringComparer.OrdinalIgnoreCase);
    public string? Feedback(string speaker)
    {
        lock (_feedback) return _feedback.GetValueOrDefault(speaker);
    }

    public string? LastMessage(string speaker) => Volatile.Read(ref _buffer)
        .LastOrDefault(t => t.Listener is null && string.Equals(t.Speaker,speaker,StringComparison.OrdinalIgnoreCase))?.Message;

    public void Record(string speaker, string message, string? listener = null, DateTimeOffset? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(message) || message.TrimStart().StartsWith('/')) return;
        if (message.TrimStart().StartsWith("[DEBUG]",StringComparison.OrdinalIgnoreCase))
        {
            lock (_feedback)
            {
                if (_feedback.Count >= _maxTurns && !_feedback.ContainsKey(speaker)) _feedback.Remove(_feedback.Keys.First());
                _feedback[speaker] = message.TrimStart()[7..].Trim();
            }
            return;
        }
        var turn = new ChatTurn(speaker, message, timestamp ?? DateTimeOffset.UtcNow, listener);
        while (true)
        {
            var current = Volatile.Read(ref _buffer);
            ChatTurn[] updated;
            if (current.Length < _maxTurns)
            {
                updated = new ChatTurn[current.Length + 1];
                Array.Copy(current, 0, updated, 0, current.Length);
                updated[current.Length] = turn;
            }
            else
            {
                updated = new ChatTurn[current.Length];
                Array.Copy(current, 1, updated, 0, current.Length - 1);
                updated[current.Length - 1] = turn;
            }
            if (Interlocked.CompareExchange(ref _buffer, updated, current) == current)
                return;
        }
    }

    /// <summary>
    /// Returns a snapshot of recent turns as a human-readable context string,
    /// suitable for injecting into the LLM system prompt. Returns null when empty.
    /// </summary>
    public string? FormatForPrompt()
    {
        var current = Volatile.Read(ref _buffer);
        if (current.Length == 0) return null;
        return string.Join("\n", current.Select(t => $"[{t.Timestamp:HH:mm}] {t.Speaker}: {t.Message}"));
    }

    /// <summary>The newest <paramref name="count"/> turns, oldest first, with relative times. Null when empty.</summary>
    public string? FormatTimeline(int count, DateTimeOffset now)
    {
        var recent = Volatile.Read(ref _buffer).TakeLast(Math.Max(0, count)).ToArray();
        if (recent.Length == 0) return null;
        return "Recent chat, oldest first:\n" + string.Join("\n", recent.Select(t => Format(t, now)));
    }

    /// <summary>Turns whose message contains <paramref name="term"/>, newest first.</summary>
    public IReadOnlyList<ChatTurn> Search(string term, int count)
    {
        if (string.IsNullOrWhiteSpace(term)) return [];
        var turns = Volatile.Read(ref _buffer);
        return turns.Reverse()
            .Where(t => t.Message.Contains(term.Trim(), StringComparison.OrdinalIgnoreCase))
            .Take(Math.Max(0, count)).ToArray();
    }

    /// <summary>Messages a player sent between two instants, oldest first.</summary>
    public IReadOnlyList<ChatTurn> PlayerTurnsBetween(string speaker, DateTimeOffset from, DateTimeOffset to) =>
        Volatile.Read(ref _buffer)
            .Where(t => t.Listener is null && string.Equals(t.Speaker, speaker, StringComparison.OrdinalIgnoreCase)
                && t.Timestamp >= from && t.Timestamp <= to)
            .ToArray();

    public static string Format(ChatTurn turn, DateTimeOffset now)
    {
        var message = turn.Message.ReplaceLineEndings(" ");
        if (message.Length > MaxFormattedMessageLength) message = message[..MaxFormattedMessageLength] + "…";
        return $"- {RecallFormat.Ago(now - turn.Timestamp)}, {turn.Speaker}: {message}";
    }

    public string? RelevantTo(string speaker, string bot, string message)
    {
        var terms = System.Text.RegularExpressions.Regex.Matches(message.ToLowerInvariant(), @"[\p{L}\d]{3,}")
            .Select(m => m.Value).Where(t => t is not ("the" or "and" or "you" or "what" or "are" or "can" or "that"))
            .ToHashSet();
        var turns = Volatile.Read(ref _buffer);
        var prior = turns.Where(t => t.Speaker == speaker || (t.Speaker == bot && t.Listener == speaker))
            .TakeLast(4).ToArray();
        ChatTurn[] facts;
        lock (_factLock) facts = [.. _facts];
        var matches = facts.Reverse()
            .Select(t => (Turn: t, Score: System.Text.RegularExpressions.Regex.Matches(
                t.Message.ToLowerInvariant(), @"[\p{L}\d]{3,}").Select(m => m.Value).Distinct().Count(terms.Contains)))
            .Where(m => m.Score > 0).OrderByDescending(m => m.Score).Take(3).Select(m => m.Turn);
        var continuation = System.Text.RegularExpressions.Regex.IsMatch(message,
            @"(?i)\b(it|that|there|those|again|continue|same|previous|before|earlier|also|yes|no|why|them|more|both|us|said|say|asked|last|just|coords)\b");
        var recent = prior.LastOrDefault()?.Timestamp > DateTimeOffset.UtcNow.AddMinutes(-3)
            && (prior.Any(t => t.Listener == speaker) || prior.Any(t =>
                System.Text.RegularExpressions.Regex.Matches(t.Message.ToLowerInvariant(), @"[\p{L}\d]{3,}")
                    .Any(m => terms.Contains(m.Value))));
        var selected = matches.Concat(continuation ? prior : recent ? prior.TakeLast(2) : []).Select(t =>
            $"{t.Speaker}: {t.Message[..Math.Min(220, t.Message.Length)].ReplaceLineEndings(" ")}").ToArray();
        return selected.Length == 0 ? null : "Relevant prior context:\n" + string.Join("\n", selected);
    }

    /// <summary>Clears all history (e.g. on reconnect or goal reset).</summary>
    public void Clear()
    {
        Volatile.Write(ref _buffer, []);
    }
}
