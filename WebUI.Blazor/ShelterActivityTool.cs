using Agent.Core;
using Agent.Planning.Llm;
using System.Text.Json;

namespace WebUI.Blazor;

/// <summary>Choose one locally verifiable action per sheltered planning turn.</summary>
public sealed class ShelterActivityTool(IWorldAdapter world, ILlmProvider model, ILogger<ShelterActivityTool> logger) : ITool
{
    public string Name => "ShelterActivity";
    public string Description => "Choose a safe activity while enclosed.";
    public JsonElement InputSchema => JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = true });
    // Keep the candidate list aligned with survivalEquipment.edibleFood.
    private static readonly string[] SafeFoods = ["bread","cooked_beef","cooked_porkchop","cooked_chicken",
        "cooked_mutton","cooked_rabbit","cooked_cod","cooked_salmon","apple","baked_potato","carrot","melon_slice"];
    private DateTimeOffset _nextDecision;

    public async Task<ToolResult> ExecuteAsync(JsonElement args, CancellationToken ct = default)
    {
        await world.SendActionAsync(ActionFactory.Create("status"), ct);
        if (DateTimeOffset.UtcNow < _nextDecision) return new(true, "Waiting for the next shelter assessment.");
        _nextDecision = DateTimeOffset.UtcNow.AddSeconds(45);
        var options = new List<string> { "wait", "inspect" };
        int Number(string key) => args.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) ? n : 0;
        bool Has(string key) => args.TryGetProperty("inventory", out var inv) &&
            inv.ValueKind == JsonValueKind.Object && inv.TryGetProperty(key, out var v) && v.TryGetInt32(out var n) && n > 0;
        if (Number("food") < 20 && SafeFoods.Any(Has)) options.Add("eat");
        if (Number("health") >= 14 && Number("food") >= 10)
        {
            if (Has("stick") && (Has("coal") || Has("charcoal"))) options.Add("craft_torches");
            if (Has("torch")) options.Add("place_torch");
        }
        string choice = "wait";
        if (model.IsAvailable)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var raw = await model.CompleteAsync(
                    "Choose one available action to improve the shelter or recover. Return JSON with choice and a short reason. Stay enclosed. Available actions are provided.",
                    JsonSerializer.Serialize(new { situation = args, options }), timeout.Token);
                using var json = JsonDocument.Parse(raw ?? "{}");
                if (json.RootElement.TryGetProperty("choice", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is string selected && options.Contains(selected))
                    choice = c.GetString()!;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Shelter planning unavailable, waiting safely");
            }
        }
        ct.ThrowIfCancellationRequested();
        logger.LogInformation("[shelter] selected {Choice} from {Options}", choice, string.Join(",", options));
        if (choice != "wait")
            await world.SendActionAsync(ActionFactory.Create("shelterActivity", ("choice", choice)), ct);
        return new(true, "Shelter assessment completed.");
    }
}

