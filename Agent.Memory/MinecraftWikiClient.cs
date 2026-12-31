namespace Agent.Memory;

using Agent.Core;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// Reads main-namespace articles through the MediaWiki API and caches them on disk.
/// Talk, user and comment pages are never returned.
/// </summary>
public sealed class MinecraftWikiClient(
    HttpClient http,
    WikiOptions options,
    ILogger<MinecraftWikiClient>? logger = null,
    TimeProvider? clock = null) : IWikiSource
{
    private const int MaxQueryLength = 100;
    private const string PageProps = "action=query&format=json&formatversion=2&redirects=1" +
                                     "&prop=revisions&rvprop=content&rvslots=main";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed record CacheEntry(string? Title, string? Text, DateTimeOffset FetchedAt);

    public async Task<WikiArticle?> LookupAsync(string query, string? focus, CancellationToken ct = default)
    {
        var term = Normalize(query);
        if (term.Length == 0) return null;

        var path = Path.Combine(options.CacheDirectory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(term.ToLowerInvariant()))) + ".json");
        var cached = await ReadCacheAsync(path, ct);
        if (cached is not null)
        {
            var ttl = TimeSpan.FromHours(cached.Title is null ? options.NotFoundTtlHours : options.CacheTtlHours);
            if (_clock.GetUtcNow() - cached.FetchedAt < ttl)
            {
                logger?.LogInformation("[wiki] cache hit for '{Query}' ({Title})", term, cached.Title ?? "not found");
                return ToArticle(cached, focus);
            }
        }

        CacheEntry entry;
        try
        {
            entry = await FetchAsync(term, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && cached?.Title is not null
            && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogWarning(ex, "[wiki] fetch failed for '{Query}'; using the expired cache entry", term);
            return ToArticle(cached, focus);
        }

        logger?.LogInformation("[wiki] fetched '{Query}' ({Title}, {Length} chars)",
            term, entry.Title ?? "not found", entry.Text?.Length ?? 0);
        await WriteCacheAsync(path, entry, ct);
        return ToArticle(entry, focus);
    }

    private static string Normalize(string query)
    {
        // '|' would request several titles at once; the rest are not valid in titles.
        var term = Regex.Replace(query, @"[|#<>\[\]{}_\s]+", " ").Trim();
        return term.Length > MaxQueryLength ? term[..MaxQueryLength].Trim() : term;
    }

    private WikiArticle? ToArticle(CacheEntry entry, string? focus) =>
        entry.Title is null || entry.Text is null ? null : new WikiArticle(
            entry.Title,
            $"{options.BaseUrl.TrimEnd('/')}/w/{Uri.EscapeDataString(entry.Title.Replace(' ', '_'))}",
            // The cache holds raw wikitext so converter improvements apply to cached pages too.
            WikiText.SelectExcerpt(WikiText.ToPlainText(entry.Text), focus, options.MaxExcerptChars, entry.Title));

    private async Task<CacheEntry> FetchAsync(string term, CancellationToken ct)
    {
        var encoded = Uri.EscapeDataString(term);
        var page = await QueryAsync($"{PageProps}&titles={encoded}", ct)
            ?? await QueryAsync($"{PageProps}&generator=search&gsrnamespace=0&gsrlimit=1&gsrsearch={encoded}", ct);
        return page is { } found
            ? new CacheEntry(found.Title, found.Content, _clock.GetUtcNow())
            : new CacheEntry(null, null, _clock.GetUtcNow());
    }

    private async Task<(string Title, string Content)?> QueryAsync(string parameters, CancellationToken ct)
    {
        using var response = await http.GetAsync($"{options.BaseUrl.TrimEnd('/')}/api.php?{parameters}", ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
            throw new HttpRequestException($"Wiki API error: {error.GetRawText()}");

        if (!root.TryGetProperty("query", out var result) || !result.TryGetProperty("pages", out var pages))
            return null;

        foreach (var page in pages.EnumerateArray())
        {
            if (page.TryGetProperty("ns", out var ns) && ns.GetInt32() == 0 &&
                page.TryGetProperty("revisions", out var revisions) && revisions.GetArrayLength() > 0)
            {
                return (page.GetProperty("title").GetString()!,
                    revisions[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString() ?? "");
            }
        }
        return null;
    }

    private async Task<CacheEntry?> ReadCacheAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<CacheEntry>(await File.ReadAllTextAsync(path, ct));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "[wiki] ignoring unreadable cache file {Path}", path);
            return null;
        }
    }

    private async Task WriteCacheAsync(string path, CacheEntry entry, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(options.CacheDirectory);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(entry), ct);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "[wiki] could not write cache file {Path}", path);
        }
    }
}
