namespace Agent.Tools;

using Agent.Core;
using Microsoft.Extensions.Logging;
using System.Text.Json;

/// <summary>Looks up game knowledge on the Minecraft wiki.</summary>
public sealed class SearchWikiTool(IWikiSource wiki, ILogger<SearchWikiTool>? logger = null) : ITool
{
    public string Name => "SearchWiki";
    public string Description => "Look up a Minecraft item, block, mob or mechanic on the Minecraft wiki.";
    public JsonElement InputSchema { get; } = JsonDocument.Parse(
        """
        {"type":"object","properties":{
          "query":{"type":"string","description":"Article title or search term","maxLength":100},
          "focus":{"type":"string","description":"What you want to know, used to pick sections"}},
         "required":["query"]}
        """).RootElement;

    public async Task<ToolResult> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var query = arguments.TryGetProperty("query", out var q) ? q.GetString() : null;
        if (string.IsNullOrWhiteSpace(query))
            return new ToolResult(false, "SearchWiki requires a non-empty 'query'.");
        var focus = arguments.TryGetProperty("focus", out var f) ? f.GetString() : null;

        try
        {
            var article = await wiki.LookupAsync(query, focus, cancellationToken);
            return article is null
                ? new ToolResult(false, $"No wiki article found for '{query}'.")
                : new ToolResult(true, $"Wiki article '{article.Title}' loaded ({article.Excerpt.Length} chars).",
                    new Dictionary<string, object?>
                    {
                        ["title"] = article.Title,
                        ["url"] = article.Url,
                        ["content"] = article.Excerpt,
                    });
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "[wiki] lookup failed for '{Query}'", query);
            return new ToolResult(false, "The Minecraft wiki could not be reached.");
        }
    }
}
