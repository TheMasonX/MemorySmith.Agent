namespace Agent.World.Minecraft;

using Agent.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Net.Sockets;

/// <summary>
/// IWorldAdapter implementation for Minecraft via Node.js/Mineflayer.
///
/// Connection flow:
///   1. If AutoStartNode is true, spawn MineflayerAdapter/index.js as a subprocess.
///   2. Poll until the WebSocket server port is open (Node.js startup).
///   3. Connect WebSocketBridge to the WS server.
///   4. On bot.once('spawn'), Node sends {"event":"spawn",...} — agent is live.
///
/// C# → Node command:  {"action":"move","x":10,"y":64,"z":20}
/// Node → C# event:    {"event":"blockMined","block":"stone","count":3}
/// </summary>
public sealed class MinecraftAdapter(
    MinecraftAdapterConfig config,
    ILoggerFactory? loggerFactory = null) : IWorldAdapter, IDisposable
{
    private readonly ILogger<MinecraftAdapter> _logger =
        loggerFactory?.CreateLogger<MinecraftAdapter>() ?? NullLogger<MinecraftAdapter>.Instance;
    private WebSocketBridge? _bridge;
    private Process? _nodeProcess;

    private const string ShutdownAction = "shutdown";
    private static readonly TimeSpan NodeExitTimeout = TimeSpan.FromSeconds(3);

    public bool IsConnected => _bridge?.IsOpen ?? false;

    public async Task<bool> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        if (_bridge is not { IsOpen: true } bridge)
            return false;

        await bridge.SendAsync(new ActionData { Tool = ShutdownAction }, cancellationToken);

        // Give a subprocess we own time to leave the server before DisconnectAsync kills it.
        if (_nodeProcess is { HasExited: false } node)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(NodeExitTimeout);
            try
            {
                await node.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Adapter process did not exit within {Timeout}; it will be killed.", NodeExitTimeout);
            }
        }
        return true;
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (config.AutoStartNode && !string.IsNullOrWhiteSpace(config.NodeScriptPath))
            await StartNodeProcessAsync(cancellationToken);

        _bridge = new WebSocketBridge(config.WebSocketUrl, loggerFactory?.CreateLogger<WebSocketBridge>());
        // Sprint 32 SEC-02: pass AdapterSecret so the bridge sends the handshake.
        // Secret is not logged by WebSocketBridge.ConnectAsync.
        await _bridge.ConnectAsync(cancellationToken, config.AdapterSecret);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_bridge is not null)
            await _bridge.CloseAsync(cancellationToken);

        if (_nodeProcess is not { HasExited: false })
            return;

        // Windows has no SIGTERM equivalent for a console child, so go straight to the kill.
        if (!OperatingSystem.IsWindows())
        {
            // 1. Send SIGTERM for graceful shutdown.
            //    .NET's Process.Kill() sends SIGKILL on Linux, so we use kill -TERM
            //    to give the Node process a chance to flush state and exit cleanly.
            try
            {
                var pid = _nodeProcess.Id;
                using var killProc = new Process
                {
                    StartInfo = new ProcessStartInfo("kill", $"-TERM {pid}")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    }
                };
                killProc.Start();
                killProc.WaitForExit(1000);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not send SIGTERM to the adapter process: {Message}", ex.Message);
            }

            // 2. Wait up to 5 seconds for the process to exit gracefully.
            try
            {
                _nodeProcess.WaitForExit(5000);
            }
            catch (SystemException ex)
            {
                _logger.LogWarning(ex, "Waiting for the adapter process to exit failed: {Message}", ex.Message);
            }
        }

        // 3. If still alive, force-kill the entire tree.
        if (!_nodeProcess.HasExited)
        {
            try
            {
                _nodeProcess.Kill(entireProcessTree: true);
                await _nodeProcess.WaitForExitAsync(cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Adapter process exited before it could be killed: {Message}", ex.Message);
            }
        }
    }

    public Task SendActionAsync(ActionData action, CancellationToken cancellationToken = default)
    {
        if (_bridge is null || !_bridge.IsOpen)
            throw new InvalidOperationException("Minecraft adapter is not connected.");

        return _bridge.SendAsync(action, cancellationToken);
    }

    public IAsyncEnumerable<WorldEvent> ReceiveEventsAsync(CancellationToken cancellationToken = default)
    {
        if (_bridge is null)
            throw new InvalidOperationException("Minecraft adapter is not connected.");

        return _bridge.ReceiveAsync(cancellationToken);
    }

    // ── Private helpers ──────────────────────────────

    private async Task StartNodeProcessAsync(CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("node", config.NodeScriptPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.EnvironmentVariables["WS_PORT"]      = config.WebSocketPort.ToString();
        psi.EnvironmentVariables["MC_HOST"]       = config.ServerHost;
        psi.EnvironmentVariables["MC_PORT"]       = config.ServerPort.ToString();
        psi.EnvironmentVariables["MC_USERNAME"]   = config.BotUsername;
        // Sprint 32 SEC-02 (BLK-S32-02): inject WS_TOKEN so the Node.js adapter validates
        // the shared secret. Only inject when AdapterSecret is configured; when null/empty,
        // leave WS_TOKEN unset so the adapter runs in open dev mode (WS_TOKEN = null in JS).
        if (!string.IsNullOrEmpty(config.AdapterSecret))
            psi.EnvironmentVariables["WS_TOKEN"] = config.AdapterSecret;

        _nodeProcess = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start Node process: {config.NodeScriptPath}");

        // TSK-0389: Drain stdout/stderr pipes asynchronously to prevent the OS pipe
        // buffer from filling up and blocking the Node.js subprocess. Without this,
        // verbose adapter logging causes the subprocess to hang.
        _nodeProcess.BeginOutputReadLine();
        _nodeProcess.BeginErrorReadLine();
        // stdout goes to Debug (file/console); stderr is Warning so it reaches the dashboard.
        // The adapter's structured logger (logger.cjs) remains the primary log.
        _nodeProcess.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
                _logger.LogDebug("[adapter:stdout] {Line}", args.Data);
        };
        _nodeProcess.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrEmpty(args.Data))
                _logger.LogWarning("[adapter:stderr] {Line}", args.Data);
        };

        await WaitForPortAsync(config.WebSocketPort, config.NodeStartTimeoutMs, cancellationToken);
    }

    private static async Task WaitForPortAsync(int port, int timeoutMs, CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs / 1000.0 * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("127.0.0.1", port, ct);
                return; // port is open
            }
            catch
            {
                await Task.Delay(200, ct);
            }
        }
        throw new TimeoutException($"Node.js WS server did not open port {port} within {timeoutMs}ms.");
    }

    public void Dispose()
    {
        _bridge?.Dispose();
        _nodeProcess?.Dispose();
    }
}
