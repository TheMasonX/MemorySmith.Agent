namespace Agent.Planning;

using Agent.Core;

internal static class SurvivalStatus
{
    public static string Describe(WorldState state)
    {
        var phase = state.Facts.GetValueOrDefault("timeOfDay")?.ToString();
        var inShelter = bool.TryParse(state.Facts.GetValueOrDefault("inShelter")?.ToString(), out var value)
            ? value : (bool?)null;
        var enclosure = inShelter switch
        {
            true => "I'm inside a sealed refuge.",
            false => "I can't verify a sealed refuge here.",
            null => "I haven't checked the enclosure yet."
        };
        var daylight = phase is "morning" or "day" or "dusk" or "night" or "dawn"
            ? $"It looks like {phase}." : "I can't estimate daylight here.";
        var nearby = state.Facts.GetValueOrDefault("nearbyHostiles")?.ToString();
        var risk = nearby switch
        {
            null or "" => "I haven't checked for threats.",
            "none" => "No hostiles in my latest scan.",
            _ => "Hostiles nearby."
        };
        var need = state.Health < 20 && state.Food < 18 ? " I need food to heal." : "";
        var plan = inShelter == true && state.Facts.GetValueOrDefault("currentGoal")?.ToString() == "SurviveNight"
            ? " I'll stay inside until morning and check for danger before leaving." : "";
        return $"{enclosure} {daylight} HP {state.Health}/20, food {state.Food}/20. {risk}{need}{plan}";
    }
}
