using System.Text.Json;

namespace Agent.Tools;

internal static class ToolLimits
{
    public const int MaxScanRadius = 64;
    public const int MaxWanderRadius = 64;
    public const int MaxWanderBoundary = 1024;

    public static int ReadClamped(JsonElement arguments, string name, int fallback, int min, int max)
    {
        var value = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var property) &&
            property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var parsed) ? parsed : fallback;
        return Math.Clamp(value, min, max);
    }
}
