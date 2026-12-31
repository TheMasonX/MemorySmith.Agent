namespace Agent.Core;

/// <summary>Compass bearings use Minecraft's east-positive X and south-positive Z.</summary>
public static class SpatialContext
{
    private static readonly string[] Directions =
        ["east", "southeast", "south", "southwest", "west", "northwest", "north", "northeast"];

    public static string Bearing(Position origin, Position target)
    {
        double dx = (double)target.X - origin.X;
        double dz = (double)target.Z - origin.Z;
        if (dx == 0 && dz == 0)
            return target.Y == origin.Y ? "here" : target.Y > origin.Y ? "above" : "below";
        var sector = (int)Math.Round(Math.Atan2(dz, dx) * 4 / Math.PI);
        return Directions[(sector + 8) % 8];
    }

    public static string Describe(EntityObservedEvent observation)
    {
        if (observation.Entities.Count == 0) return "none";
        return string.Join(", ", observation.Entities
            .GroupBy(e => (e.Type, e.Name))
            .OrderByDescending(g => g.Any(e => e.Username is not null))
            .ThenBy(g => g.Min(e => e.Distance))
            .Take(10)
            .Select(g =>
            {
                var e = g.MinBy(entity => entity.Distance)!;
                var bearing = Bearing(observation.BotPosition, new Position(e.X, e.Y, e.Z));
                var label = g.Count() == 1 ? e.Name : $"{g.Count()}x {e.Name}, nearest";
                return $"{label} {e.Distance:F0} blocks {bearing} ({e.X},{e.Y},{e.Z})";
            }));
    }
}
