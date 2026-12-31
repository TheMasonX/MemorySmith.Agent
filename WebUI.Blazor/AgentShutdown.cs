namespace WebUI.Blazor;

/// <summary>Closes the adapter and then the application, for the dashboard, REST API and MCP server.</summary>
public static class AgentShutdown
{
    public static async Task<object> RunAsync(IServiceProvider services)
    {
        var adapterStopped = services.GetService<AgentBackgroundService>() is { } agent
            && await agent.PrepareShutdownAsync();

        // The host lets the request in flight finish before it exits.
        services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        return new { status = "shutting down", adapterStopped };
    }
}
