namespace Agent.Memory;

using Agent.Core;
using System.Text.RegularExpressions;

public interface IFactPageIndex
{
    Task<IEnumerable<string>> RecentFactIdsAsync(CancellationToken ct);
}

public static class SessionFacts
{
    private const string Prefix = "agent-facts-";
    private const int MaxKeyLength = 60;
    private const int MaxValueLength = 200;
    private static readonly TimeSpan ParseTimeout = TimeSpan.FromMilliseconds(100);

    public static bool TryParse(string message, string bot, out string key, out string value)
    {
        var match = Regex.Match(message.Trim(),
            $@"^(?:{Regex.Escape(bot)}[,!: ]+)?(?:please +)?remember +(?:that +)?(?<key>[\p{{L}}\p{{N}} _-]{{1,{MaxKeyLength}}}?) +is +(?<value>[^\r\n]{{1,{MaxValueLength}}})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, ParseTimeout);
        key = match.Groups["key"].Value.Trim();
        value = match.Groups["value"].Value.Trim().TrimEnd('.', '!');
        return key.Any(char.IsLetterOrDigit) && value.Length > 0;
    }

    public static async Task SaveAsync(IMemoryGateway gateway, string key, string value, CancellationToken ct)
    {
        var slug = Prefix + Regex.Replace(key.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
        await gateway.CreatePageAsync(slug, $"{key} is {value}", "markdown", ct);
    }

    public static async Task<IReadOnlyList<string>> LoadAsync(IMemoryGateway gateway, CancellationToken ct)
    {
        var ids = gateway is IFactPageIndex index
            ? await index.RecentFactIdsAsync(ct)
            : (await gateway.SearchAsync(Prefix, ct)).Where(r => r.Kind == "page").Select(r => r.PageId);
        var facts = new List<string>();
        foreach (var id in ids.Where(id => id.StartsWith(Prefix, StringComparison.Ordinal)).Distinct().Take(20))
        {
            var content = await gateway.GetPageAsync(id, ct);
            if (!string.IsNullOrWhiteSpace(content))
                facts.Add(content.Trim());
        }
        facts.Reverse();
        return facts;
    }
}
