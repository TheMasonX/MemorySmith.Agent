namespace Agent.Memory;

using System.Net;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>Turns MediaWiki markup into compact text and picks the sections worth sending to a model.</summary>
public static class WikiText
{
    private const int MaxNestingPasses = 20;
    private const char HeadingSeparator = '/';
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private static readonly string[] StructuredTemplates =
        ["infobox", "crafting", "smelting", "brewing", "smithing", "stonecutting"];

    // Navigation hatnotes and layout helpers that carry no article content.
    private static readonly HashSet<string> HiddenTemplates =
        ["about", "for", "redirect", "distinguish", "hatnote", "anchor", "main", "clear", "reflist"];

    private static readonly HashSet<string> IgnoredSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "History", "Sounds", "Gallery", "Issues", "Trivia", "References", "Videos",
        "Data values", "Achievements", "Advancements", "See also", "External links", "Navigation",
    };

    private static readonly string[] PrimarySections = ["Obtaining", "Crafting"];
    private static readonly string[] SecondarySections =
        ["Usage", "Brewing", "Smelting", "Breeding", "Taming", "Spawning", "Drops", "Behavior"];

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "how", "what", "why", "does", "can", "you", "are", "with",
        "that", "this", "from", "have", "get", "make", "use", "about", "tell",
    };

    public static string ToPlainText(string wikitext)
    {
        var text = Replace(wikitext, @"<!--.*?-->", "");
        text = Replace(text, @"<ref[^>]*/>|<ref[^>]*>.*?</ref>|<gallery[^>]*>.*?</gallery>", "");
        text = ReplaceInnermost(text, @"\[\[([^\[\]]*)\]\]", m => Link(m.Groups[1].Value));
        text = Replace(text, @"\[https?://[^\s\]]+ ([^\]]*)\]", "$1");
        text = Replace(text, @"\[https?://[^\]]*\]", "");
        text = ReplaceInnermost(text, @"\{\{([^{}]*)\}\}", m => Template(m.Groups[1].Value));
        text = Replace(text, @"(?m)^[ \t]*(\{\||\|\}|\|-).*$", "");
        text = Replace(text, @"(?m)^[ \t]*[|!]", "");
        text = Replace(text, @"\b(class|style|rowspan|colspan|data-[a-z-]+)=""[^""]*""[ \t]*\|?", "");
        text = Replace(text, @"<br\s*/?>", ", ");
        text = WebUtility.HtmlDecode(Replace(text, @"</?[a-zA-Z][^>]*>", ""));
        text = Replace(text, @"'{2,}", "");
        text = Replace(text, @"[ \t]{2,}", " ");
        return Replace(text, @"(\r?\n[ \t]*){3,}", "\n\n").Trim();
    }

    /// <summary>Keeps the introduction plus the sections that best match <paramref name="focus"/>.</summary>
    /// <param name="subject">Article title; its words appear everywhere, so they do not rank sections.</param>
    public static string SelectExcerpt(string plainText, string? focus, int maxChars, string? subject = null)
    {
        if (plainText.Length <= maxChars) return plainText;

        var words = Regex.Matches(focus ?? "", @"[A-Za-z]{3,}", RegexOptions.None, RegexTimeout)
            .Select(m => m.Value)
            .Where(w => !StopWords.Contains(w) && !(subject ?? "").Contains(w, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var sections = Sections(plainText);
        var picked = new SortedDictionary<int, string>
        {
            [0] = Truncate(sections[0].Body, maxChars / 2),
        };
        var remaining = maxChars - picked[0].Length;
        foreach (var (section, index) in sections.Select((s, i) => (s, i)).Skip(1)
                     .OrderByDescending(p => Score(p.s, words)).ThenBy(p => p.i))
        {
            if (remaining <= 0) break;
            var block = Truncate(section.Body, remaining);
            picked[index] = block;
            remaining -= block.Length;
        }
        return string.Join("\n", picked.Values).Trim();
    }

    private static int Score((string Heading, string Body) section, List<string> words)
    {
        var path = section.Heading.Split(HeadingSeparator);
        var score = path.Intersect(PrimarySections, StringComparer.OrdinalIgnoreCase).Any() ? 3
            : path.Intersect(SecondarySections, StringComparer.OrdinalIgnoreCase).Any() ? 2 : 1;
        foreach (var word in words)
        {
            if (section.Heading.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 10;
            else if (section.Body.Contains(word, StringComparison.OrdinalIgnoreCase)) score += 2;
        }
        return score;
    }

    // First entry is the introduction; ignored sections take their subsections with them.
    private static List<(string Heading, string Body)> Sections(string text)
    {
        var sections = new List<(string Heading, string Body)>();
        var heading = "";
        var ancestors = new List<(int Level, string Name)>();
        var body = new StringBuilder();
        var ignoredLevel = 0;

        void Flush()
        {
            var content = body.ToString().Trim();
            if (sections.Count == 0 || content.Contains('\n'))
                sections.Add((heading, content));
            body.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            var match = Regex.Match(line, @"^(={2,6})\s*(.*?)\s*\1\s*$", RegexOptions.None, RegexTimeout);
            if (match.Success)
            {
                var level = match.Groups[1].Length;
                if (ignoredLevel > 0 && level > ignoredLevel) continue;
                if (ignoredLevel == 0) Flush();
                var name = match.Groups[2].Value;
                ancestors.RemoveAll(a => a.Level >= level);
                ancestors.Add((level, name));
                heading = string.Join(HeadingSeparator, ancestors.Select(a => a.Name));
                ignoredLevel = IgnoredSections.Contains(name) ? level : 0;
            }
            if (ignoredLevel == 0) body.AppendLine(line.TrimEnd('\r'));
        }
        if (ignoredLevel == 0) Flush();
        return sections;
    }

    private static string Link(string inner)
    {
        var isMedia = Regex.IsMatch(inner, @"^\s*(File|Image|Category|[a-z]{2,3}(-[a-z]+)?):",
            RegexOptions.None, RegexTimeout);
        return isMedia ? "" : inner[(inner.LastIndexOf('|') + 1)..];
    }

    private static string Template(string inner)
    {
        var parts = inner.Split('|').Select(p => p.Trim()).ToArray();
        var name = parts[0].ToLowerInvariant();
        var args = parts.Skip(1).Where(p => p.Length > 0).ToArray();
        // A converted inner template can contain '=' yet still be a positional value.
        var positional = args.Where(p => !Regex.IsMatch(p, @"^[\w .-]*=", RegexOptions.None, RegexTimeout)).ToArray();

        // "...line" templates (e.g. DropLine) carry their data in named fields.
        if (StructuredTemplates.Any(t => name.StartsWith(t, StringComparison.Ordinal))
            || name.EndsWith("line", StringComparison.Ordinal))
        {
            var fields = args.Where(p =>
                !p.Contains(".png", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains(".gif", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains(".webp", StringComparison.OrdinalIgnoreCase) &&
                !Regex.IsMatch(p, @"^(showdescription|group|invimage|image|\d)[\w-]*\s*=",
                    RegexOptions.IgnoreCase, RegexTimeout));
            return $"[{parts[0]}: {string.Join("; ", fields)}]";
        }

        if (name.StartsWith("navbox", StringComparison.Ordinal) || HiddenTemplates.Contains(name))
            return "";
        if (name is "hp" or "hunger" or "armor" && positional.Length > 0)
            return $"{positional[0]} {name}";
        if (name is "in" or "only")
            return positional.Length > 0 ? $"({string.Join(", ", positional)}{(name == "only" ? " only" : "")})" : "";
        if (name == "jebe" && positional.Length >= 2)
            return $"Java: {positional[0]}, Bedrock: {positional[1]}";
        return string.Join(" ", positional);
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..Math.Max(0, max)];

    private static string Replace(string input, string pattern, string replacement) =>
        // Line-anchored patterns must not let '.' run past the end of the line.
        Regex.Replace(input, pattern, replacement,
            pattern.StartsWith("(?m)", StringComparison.Ordinal) ? RegexOptions.None : RegexOptions.Singleline,
            RegexTimeout);

    private static string ReplaceInnermost(string input, string pattern, MatchEvaluator evaluator)
    {
        for (var pass = 0; pass < MaxNestingPasses; pass++)
        {
            var next = Regex.Replace(input, pattern, evaluator, RegexOptions.None, RegexTimeout);
            if (next == input) break;
            input = next;
        }
        return input;
    }
}
