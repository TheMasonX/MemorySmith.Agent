namespace Agent.Memory;

/// <summary>Bound from the "Agent:Wiki" configuration section.</summary>
public sealed record WikiOptions
{
    /// <summary>Set to false to stop the agent from querying the wiki.</summary>
    public bool Enabled { get; init; } = true;

    public string BaseUrl { get; init; } = "https://minecraft.wiki";

    /// <summary>Relative paths are resolved against the application content root.</summary>
    public string CacheDirectory { get; init; } = "cache/wiki";

    public int CacheTtlHours { get; init; } = 168;

    /// <summary>How long a "no such article" result is remembered.</summary>
    public int NotFoundTtlHours { get; init; } = 24;

    public int TimeoutSeconds { get; init; } = 8;

    /// <summary>Upper bound on article text handed to the model for one question.</summary>
    public int MaxExcerptChars { get; init; } = 4000;
}
