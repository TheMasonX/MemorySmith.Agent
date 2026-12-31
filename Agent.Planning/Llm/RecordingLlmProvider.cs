using System.Diagnostics;
using Agent.Core;

namespace Agent.Planning.Llm;

/// <summary>Records the full prompt and reply of every model call, labelled by caller.</summary>
public sealed class RecordingLlmProvider(
    ILlmProvider inner, IActivityLog activity, string purpose, string model) : ILlmProvider
{
    public string ProviderName => inner.ProviderName;

    public bool IsAvailable => inner.IsAvailable;

    public async Task<string?> CompleteAsync(
        string systemPrompt, string userMessage, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        string? response = null;
        string? error = null;
        try
        {
            response = await inner.CompleteAsync(systemPrompt, userMessage, ct);
            return response;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            var elapsedMs = timer.ElapsedMilliseconds;
            activity.Record(ActivityKinds.Llm,
                $"{purpose}: {model} {(response is null ? "gave no answer" : "answered")} in {elapsedMs} ms",
                new
                {
                    purpose, provider = ProviderName, model, elapsedMs,
                    systemPrompt, userMessage, response, error,
                });
        }
    }
}
