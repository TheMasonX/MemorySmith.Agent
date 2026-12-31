namespace Agent.Planning.Goals;

using Agent.Core;

/// <summary>Entering shelter is progress. Only living through to daylight is success.</summary>
public sealed class SurviveNightGoal : IGoal
{
    public string Name => "SurviveNight";
    public string Description => "Take shelter at dusk or night and survive until daylight.";
    public string[] Phases => ["GatherMaterials", "BuildShelter", "WaitForSunrise"];
    public Guid Id { get; } = Guid.NewGuid();
    public string? FailureReason { get; set; }

    private bool _observedDarkness;

    public bool IsComplete(WorldState state)
    {
        var phase = state.Facts.GetValueOrDefault("timeOfDay")?.ToString()?.ToLowerInvariant();
        if (phase is "dusk" or "night" or "dawn") _observedDarkness = true;
        return _observedDarkness && state.Health > 0 && phase is "day" or "morning";
    }

    public bool HasFailed(WorldState state) => state.Health <= 0;
}
