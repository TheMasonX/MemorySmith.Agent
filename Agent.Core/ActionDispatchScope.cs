namespace Agent.Core;

/// <summary>Transport metadata follows a tool call without becoming model input.</summary>
public sealed class ActionDispatchScope : IDisposable
{
    private static readonly AsyncLocal<Guid?> Active = new();
    public static Guid? Current => Active.Value;
    private readonly Guid? _prior = Current;

    public ActionDispatchScope(Guid correlationId) => Active.Value = correlationId;
    public void Dispose() => Active.Value = _prior;
}
