namespace Agent.Memory;

/// <summary>Validates a single wiki slug before it is used as a local file name.</summary>
public static class LocalPageName
{
    public static bool IsValid(string? slug) =>
        !string.IsNullOrWhiteSpace(slug) && slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
