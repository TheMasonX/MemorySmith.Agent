using System.Text.Json;

namespace Agent.Tools;

internal static class ToolCoordinates
{
    public static bool TryRead(JsonElement arguments, string xName, string yName, string zName,
        out int x, out int y, out int z)
    {
        x = y = z = 0;
        return arguments.ValueKind == JsonValueKind.Object &&
            TryReadInt(arguments, xName, out x) && TryReadInt(arguments, yName, out y) &&
            TryReadInt(arguments, zName, out z);
    }

    private static bool TryReadInt(JsonElement arguments, string name, out int value)
    {
        value = 0;
        return arguments.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number &&
            property.TryGetInt32(out value);
    }
}
