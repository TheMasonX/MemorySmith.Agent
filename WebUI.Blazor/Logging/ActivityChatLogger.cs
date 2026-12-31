using Agent.Core;

namespace WebUI.Blazor.Logging;

/// <summary>Adds chat to the activity stream, then passes it to the chat file logger.</summary>
public sealed class ActivityChatLogger(IChatLogger inner, IActivityLog activity) : IChatLogger
{
    public void LogInbound(string username, string message, string? correlationId = null)
    {
        activity.Record(ActivityKinds.ChatIn, $"<{username}> {message}",
            new { username, message, correlationId });
        inner.LogInbound(username, message, correlationId);
    }

    public void LogOutbound(string username, string message, string? correlationId = null)
    {
        activity.Record(ActivityKinds.ChatOut, $"<{username}> {message}",
            new { username, message, correlationId });
        inner.LogOutbound(username, message, correlationId);
    }
}
