using Agent.Core;

namespace WebUI.Blazor;

public static class ShelterDecision
{
    public static bool ShouldSecure(WorldState state)
    {
        if (state.GameMode != "survival" || state.IsInventoryStale || state.Health <= 0 ||
            state.LastFreshInventoryAt is null) return false;
        if (string.Equals(state.Facts.GetValueOrDefault("inShelter")?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            return false;
        var phase = state.Facts.GetValueOrDefault("timeOfDay")?.ToString();
        var threats = state.Facts.GetValueOrDefault("nearbyHostiles")?.ToString();
        var observedAt = DateTimeOffset.TryParse(state.Facts.GetValueOrDefault("nearbyHostilesUpdatedAt")?.ToString(), out var at)
            && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(15);
        var hostile = observedAt && threats is not (null or "" or "none");
        return (state.Health <= 8 && hostile) || (phase is "dusk" or "night" && hostile);
    }
}
