namespace Agent.Core;

/// <summary>Part of a reference wiki article. The text is user-editable and must be treated as untrusted data.</summary>
public sealed record WikiArticle(string Title, string Url, string Excerpt);

public interface IWikiSource
{
    /// <summary>
    /// Finds the article for <paramref name="query"/> and returns the parts most relevant to
    /// <paramref name="focus"/>. Returns null when there is no such article; throws when the
    /// wiki cannot be reached and nothing is cached.
    /// </summary>
    Task<WikiArticle?> LookupAsync(string query, string? focus, CancellationToken ct = default);
}
