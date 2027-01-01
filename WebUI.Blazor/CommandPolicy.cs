namespace WebUI.Blazor;

/// <summary>Deny-list check for slash commands chosen by the model.</summary>
public static class CommandPolicy
{
    private const string VanillaNamespace = "minecraft:";

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/tp"] = "/teleport",
        ["/xp"] = "/experience",
    };

    public static bool IsDenied(string command, IReadOnlySet<string> denied)
    {
        // Minecraft chat sends each line separately, so a second line would skip the check.
        if (command.AsSpan().IndexOfAny('\r', '\n') >= 0)
            return true;

        var name = CommandName(command);
        if (name is null)
            return false;

        return denied.Contains(name)
            || (Aliases.TryGetValue(name, out var canonical) && denied.Contains(canonical));
    }

    public static bool IsCreativeAllowed(string command, IReadOnlySet<string> creativeAllowed)
    {
        if (command.AsSpan().IndexOfAny('\r', '\n') >= 0)
            return false;

        var name = CommandName(command);
        return name is not null && creativeAllowed.Contains(name);
    }

    private static string? CommandName(string command)
    {
        var parts = command.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var name = parts[0].ToLowerInvariant();
        if (name.StartsWith("/" + VanillaNamespace, StringComparison.Ordinal))
            name = "/" + name[(VanillaNamespace.Length + 1)..];
        return name;
    }
}
