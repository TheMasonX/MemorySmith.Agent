namespace Agent.Memory;

using Agent.Construction;
using Agent.Core;
using Microsoft.Extensions.Logging;

/// <summary>
/// <see cref="IBlueprintRepository"/> backed by MemorySmith wiki pages.
///
/// Blueprint pages must live at slug "blueprints/{blueprintId}" and use the
/// standard blueprint markdown format: frontmatter + Y-layer grids + optional legend.
///
/// Page lookup strategy (in order):
///   1. Direct slug lookup on the live MemorySmith gateway.
///   2. Local file fallback: {localPagesRoot}/Data/Pages/blueprints/{id}.md (for offline/dev).
///   3. Search fallback via the gateway.
///
/// Returns null for unknown blueprints. <see cref="SaveAsync"/> is not implemented in
/// Phase 4b — blueprints are authored as wiki pages manually.
/// Never calls the LLM (D-003).
/// </summary>
public sealed class MemorySmithBlueprintRepository(
    IMemoryGateway memory,
    string? localPagesRoot = null,
    ILogger<MemorySmithBlueprintRepository>? logger = null) : IBlueprintRepository
{
    private const string PagePrefix = "blueprints/";
    private readonly string? _localPagesRoot = localPagesRoot ?? FindLocalPagesRoot();

    /// <inheritdoc/>
    public async Task<Blueprint?> GetAsync(
        string blueprintId, CancellationToken ct = default)
    {
        // Normalize to slug form: underscores → hyphens, lowercase.
        var slug   = blueprintId.Replace('_', '-').ToLowerInvariant();
        if (!LocalPageName.IsValid(slug)) return null;
        var pageId = $"{PagePrefix}{slug}";

        // 1. Direct page lookup (fast, deterministic — preferred per D-003).
        string? content;
        try
        {
            content = await memory.GetPageAsync(pageId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // TSK-0109: caller-initiated cancellation — propagate immediately.
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning(ex, "Gateway unavailable for blueprint '{Id}' (page={PageId}, HTTP: {Status})",
                blueprintId, pageId, ex.StatusCode);
            content = null;
        }
        catch (TaskCanceledException ex)
        {
            logger?.LogWarning(ex, "Gateway timeout for blueprint '{Id}' (page={PageId})", blueprintId, pageId);
            content = null;
        }
        if (!string.IsNullOrWhiteSpace(content))
            logger?.LogDebug("Blueprint '{Id}' found via gateway lookup (page={PageId})", blueprintId, pageId);

        // 2. Local file fallback (offline / dev runs using checked-in pages).
        if (string.IsNullOrWhiteSpace(content))
        {
            content = LoadLocalPage(slug);
            if (!string.IsNullOrWhiteSpace(content))
                logger?.LogInformation("Blueprint '{Id}' found via local fallback (Data/Pages/blueprints/{Slug}.md)", blueprintId, slug);
            else
                logger?.LogDebug("Blueprint '{Id}' not found locally (Data/Pages/blueprints/{Slug}.md)", blueprintId, slug);
        }

        // 3. Search fallback for IDs that don't match the normalisation convention.
        if (string.IsNullOrWhiteSpace(content))
        {
            logger?.LogInformation("Blueprint '{Id}' not found via gateway or local — trying search fallback...", blueprintId);
            try
            {
                var results = await memory.SearchAsync($"{PagePrefix}{blueprintId}", ct);
                var hit = results.FirstOrDefault(r =>
                    string.Equals(r.Kind, "page", StringComparison.OrdinalIgnoreCase) &&
                    r.PageId.Contains("blueprints", StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    logger?.LogInformation("Blueprint '{Id}' found via search (hit={HitPageId})", blueprintId, hit.PageId);
                    try
                    {
                        content = await memory.GetPageAsync(hit.PageId, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        logger?.LogWarning(ex, "Gateway unavailable fetching search hit for blueprint '{Id}' (hit={HitPageId}, HTTP: {Status})",
                            blueprintId, hit.PageId, ex.StatusCode);
                    }
                    catch (TaskCanceledException ex)
                    {
                        logger?.LogWarning(ex, "Gateway timeout fetching search hit for blueprint '{Id}' (hit={HitPageId})",
                            blueprintId, hit.PageId);
                    }
                }
                else
                {
                    logger?.LogWarning("Blueprint '{Id}' not found — gateway, local, and search all returned empty.", blueprintId);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                logger?.LogWarning(ex, "Gateway unavailable for blueprint search '{Id}' (HTTP: {Status})",
                    blueprintId, ex.StatusCode);
            }
            catch (TaskCanceledException ex)
            {
                logger?.LogWarning(ex, "Gateway timeout for blueprint search '{Id}'", blueprintId);
            }
        }

        if (string.IsNullOrWhiteSpace(content)) return null;

        var (blueprint, _) = BlueprintParser.Parse(content);

        // Sprint 45 (TSK-0094): reject blueprints with empty Id — matches SearchAsync pattern.
        if (string.IsNullOrEmpty(blueprint.Id))
        {
            logger?.LogWarning("Blueprint '{Id}' parsed but has empty Id — rejecting.", blueprintId);
            return null;
        }

        // Preserve the raw markdown so GoalFactory can re-parse blocks later.
        return blueprint with { RawMarkdown = content };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Blueprint>> SearchAsync(
        string query, CancellationToken ct = default)
    {
        IReadOnlyList<SearchResult> results;
        try
        {
            results = await memory.SearchAsync(query, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning(ex, "Gateway unavailable for blueprint search query '{Query}' (HTTP: {Status})",
                query, ex.StatusCode);
            results = [];
        }
        catch (TaskCanceledException ex)
        {
            logger?.LogWarning(ex, "Gateway timeout for blueprint search query '{Query}'", query);
            results = [];
        }

        var blueprints = new List<Blueprint>();

        foreach (var result in results.Where(r =>
            string.Equals(r.Kind, "page", StringComparison.OrdinalIgnoreCase) &&
            r.PageId.Contains("blueprints", StringComparison.OrdinalIgnoreCase)))
        {
            string? content;
            try
            {
                content = await memory.GetPageAsync(result.PageId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                logger?.LogWarning(ex, "Gateway unavailable fetching blueprint page '{Page}' (HTTP: {Status})",
                    result.PageId, ex.StatusCode);
                continue;
            }
            catch (TaskCanceledException ex)
            {
                logger?.LogWarning(ex, "Gateway timeout fetching blueprint page '{Page}'", result.PageId);
                continue;
            }
            if (content is null) continue;

            var (blueprint, _) = BlueprintParser.Parse(content);
            if (!string.IsNullOrEmpty(blueprint.Id))
                blueprints.Add(blueprint with { RawMarkdown = content });
        }

        // Supplement with any locally available blueprints not returned by the gateway.
        foreach (var local in LoadAllLocalBlueprints())
            if (blueprints.All(b => !string.Equals(b.Id, local.Id, StringComparison.OrdinalIgnoreCase)))
                blueprints.Add(local);

        return blueprints;
    }

    /// <inheritdoc/>
    /// <exception cref="NotImplementedException">
    /// Phase 4b: blueprints are authored as wiki pages. Full CRUD is Phase 5.
    /// </exception>
    public Task<string> SaveAsync(Blueprint blueprint, CancellationToken ct = default) =>
        throw new NotImplementedException(
            "MemorySmithBlueprintRepository.SaveAsync is not implemented in Phase 4b. " +
            "Author blueprints as MemorySmith wiki pages under blueprints/.");

    // ── Local file helpers ────────────────────────────────────────────────────

    private string? LoadLocalPage(string slug)
    {
        if (string.IsNullOrWhiteSpace(_localPagesRoot)) return null;

        if (!LocalPageName.IsValid(slug)) return null;
        var candidate = Path.Combine(_localPagesRoot, "Data", "Pages", "blueprints", $"{slug}.md");
        return File.Exists(candidate) ? File.ReadAllText(candidate) : null;
    }

    private IEnumerable<Blueprint> LoadAllLocalBlueprints()
    {
        if (string.IsNullOrWhiteSpace(_localPagesRoot)) yield break;

        var dir = Path.Combine(_localPagesRoot, "Data", "Pages", "blueprints");
        if (!Directory.Exists(dir)) yield break;

        foreach (var file in Directory.EnumerateFiles(dir, "*.md"))
        {
            var content = File.ReadAllText(file);
            var (blueprint, _) = BlueprintParser.Parse(content);
            if (!string.IsNullOrEmpty(blueprint.Id))
                yield return blueprint with { RawMarkdown = content };
        }
    }

    private static string? FindLocalPagesRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(current))
        {
            var candidate = Path.Combine(current, "Data", "Pages", "blueprints");
            if (Directory.Exists(candidate))
                return current;

            var parent = Directory.GetParent(current);
            if (parent is null) break;
            current = parent.FullName;
        }

        return null;
    }
}
