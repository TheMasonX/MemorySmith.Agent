namespace Agent.Memory;

using Agent.Core;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// IMemoryGateway implementation that calls MemorySmith's REST API.
///
/// API contract (TheMasonX/MemorySmith):
///   GET  /api/search?query={q}&amp;limit={n}  — unified search (memories + pages)
///   GET  /api/pages/{slug}                — get a page by slug
///   POST /api/pages                       — create page { slug, title, markdown, minimumRole }
///   PUT  /api/pages/{slug}                — update page { slug, title, markdown, minimumRole }
///
/// Auth: optional X-Api-Key header when MemorySmith is configured with ApiKey.
/// </summary>
public sealed class RestMemoryGateway(HttpClient http, RestMemoryGatewayOptions options, ILogger<RestMemoryGateway>? logger = null) : IMemoryGateway, IFactPageIndex
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<RestMemoryGateway> _logger = logger ?? NullLogger<RestMemoryGateway>.Instance;

    // ── Search ────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        string query, CancellationToken cancellationToken = default)
    {
        // Sprint 53 (TSK-0193): transient HTTP failures return empty results rather
        // than crashing the tool loop. OperationCanceledException is intentionally
        // propagated for cooperative cancellation.
        try
        {
            var url = $"api/search?query={Uri.EscapeDataString(query)}&limit=20";
            var hits = await http.GetFromJsonAsync<SearchHit[]>(url, JsonOpts, cancellationToken)
                       ?? [];
            // Preserve MemorySmith's server-side ordering (score desc, then date desc).
            // Kind="page" → PageId is a slug usable in GetPageAsync.
            // Kind="memory" → PageId is a UUID, NOT a valid page slug.
            // Sprint 60 (TSK-0347): Page results from MemorySmith's /api/search
            // return Score=null because PageSummary lacks a Score field. Until the
            // base repo fix (MSR-001) is deployed, give pages a minimum score floor
            // so they appear in results instead of being invisible at Score=0.0.
            // Memory results carry their RRF hybrid score and are unaffected.
            const double PageScoreFloor = 0.05;
            return hits
                .Select(h => new SearchResult(h.Id, h.Score ?? (h.Kind == "page" ? PageScoreFloor : 0.0), h.Snippet, h.Kind))
                .ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // cooperative cancellation — propagate
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[search] HTTP error for query '{Query}': {Message}", query, ex.Message);
            return [];
        }
        catch (TaskCanceledException ex)
        {
            // Timeout (token not cancelled, but HTTP call timed out)
            _logger.LogWarning(ex, "[search] timeout for query '{Query}'", query);
            return [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "[search] JSON deserialization error for query '{Query}': {Message}", query, ex.Message);
            return [];
        }
    }

    // ── Pages ─────────────────────────────────────────────────────────────────

    public async Task<IEnumerable<string>> RecentFactIdsAsync(CancellationToken ct)
    {
        var pages = await http.GetFromJsonAsync<PageSummary[]>(
            "api/pages?query=agent-facts&limit=100", JsonOpts, ct);
        return (pages ?? []).OrderByDescending(p => p.LastUpdatedUtc).Select(p => p.Slug);
    }

    private sealed record PageSummary(string Slug, DateTimeOffset LastUpdatedUtc);

    public async Task<string?> GetPageAsync(
        string pageId, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = PagePath(pageId);
            var resp = await http.GetAsync(url, cancellationToken);
            if (!resp.IsSuccessStatusCode) return null;

            var page = await resp.Content.ReadFromJsonAsync<PageResponse>(JsonOpts, cancellationToken);
            return page?.Markdown;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[page] HTTP error reading '{PageId}': {Message}", pageId, ex.Message);
            return null;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "[page] JSON error reading '{PageId}': {Message}", pageId, ex.Message);
            return null;
        }
    }

    public async Task<string> CreatePageAsync(
        string title, string content, string type, CancellationToken cancellationToken = default)
    {
        var slug = ToSlug(title);
        try
        {
            var req = new PageSaveRequest(slug, title, content, options.DefaultPageRole);
            var resp = await http.PostAsJsonAsync("api/pages", req, JsonOpts, cancellationToken);
            resp.EnsureSuccessStatusCode();

            var created = await resp.Content.ReadFromJsonAsync<PageResponse>(JsonOpts, cancellationToken);
            return created?.Slug ?? slug;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            _logger.LogError(ex, "[page] failed to create '{Title}': {Message}", title, ex.Message);
            throw;
        }
    }

    public async Task UpdatePageAsync(
        string pageId, string content, string? title = null, CancellationToken cancellationToken = default)
    {
        var url = PagePath(pageId);

        // Sprint 51 (TSK-0138): when an explicit title is provided, skip the fetch
        // and use it directly. This eliminates the race condition where a page is
        // updated between the GET and PUT calls, and avoids the slug-derived fallback
        // which guessed wrong for non-English or special-character page IDs.
        if (title is not null)
        {
            var req = new PageSaveRequest(pageId, title, content, options.DefaultPageRole);
            var resp = await http.PutAsJsonAsync(url, req, JsonOpts, cancellationToken);
            resp.EnsureSuccessStatusCode();
            return;
        }

        // Fetch existing page to preserve its title on update.
        // If the page doesn't exist we fall back to pageId as a reasonable title
        // (the PUT will create it as an upsert on MemorySmith's side).
        // TSK-0111: only HttpRequestException with 404 triggers the upsert fallback.
        // Auth failures, timeouts, and 500s propagate to avoid silent data loss.
        PageResponse? existing = null;
        try
        {
            existing = await http.GetFromJsonAsync<PageResponse>(url, JsonOpts, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            _logger?.LogInformation("RestMemoryGateway.UpdatePageAsync: page '{PageId}' not found — will upsert.", pageId);
        }

        var resolvedTitle = existing?.Title ?? pageId.Replace("-", " ");
        var req2 = new PageSaveRequest(pageId, resolvedTitle, content, options.DefaultPageRole);
        var resp2 = await http.PutAsJsonAsync(url, req2, JsonOpts, cancellationToken);
        resp2.EnsureSuccessStatusCode();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string PagePath(string pageId)
    {
        var parts = pageId.Split('/');
        if (parts.Any(part => part is "" or "." or ".."))
            throw new ArgumentException("Invalid wiki page path.", nameof(pageId));
        return "api/pages/" + string.Join("/", parts.Select(Uri.EscapeDataString));
    }

    private static string ToSlug(string title) =>
        title.ToLowerInvariant()
             .Replace(' ', '-')
             .Replace(".", "")
             .Replace("/", "-")
             .Trim('-');

    // ── Internal DTOs ─────────────────────────────────────────────────────────

    private sealed record SearchHit(
        string Kind, string Id, string Title, string Snippet, string Url,
        double? Score);

    private sealed record PageResponse(
        string Slug, string Title, string Markdown);

    private sealed record PageSaveRequest(
        string Slug, string Title, string Markdown, string MinimumRole);
}
