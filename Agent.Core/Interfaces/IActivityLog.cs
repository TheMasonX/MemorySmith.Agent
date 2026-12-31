namespace Agent.Core;

/// <summary>
/// One stream of everything the agent said, asked the model, and did. It backs the dashboard,
/// the REST API and the MCP server, so people and agents see the same record.
/// </summary>
public interface IActivityLog
{
    /// <param name="kind">One of <see cref="ActivityKinds"/>.</param>
    /// <param name="summary">One readable line.</param>
    /// <param name="data">Full detail, serialized to JSON when recorded.</param>
    void Record(string kind, string summary, object? data = null);
}

public static class ActivityKinds
{
    public const string ChatIn = "chat.in";
    public const string ChatOut = "chat.out";
    public const string Llm = "llm";
    public const string Tool = "tool";
    public const string Action = "action";
    public const string Journal = "journal";

    // Status polls run constantly; recording the successful ones would push everything else out.
    public static bool IsRoutinePoll(string toolName) =>
        toolName.Equals("GetStatus", StringComparison.OrdinalIgnoreCase)
        || toolName.Equals("Status", StringComparison.OrdinalIgnoreCase);
}
