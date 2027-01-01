// MemorySmith.Agent — Web UI & Agent Host
// Sprint 60 — Architectural Stability & Legacy Cleanup

using Agent.Construction;
using Agent.Core;
using Agent.Core.Runtime;
using WebUI.Blazor.Managers;
using Agent.Memory;
using Agent.Planning;
using Agent.Planning.Llm;
using Agent.Tools;
using Agent.World.Minecraft;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using System.Reflection;
using WebUI.Blazor;
using WebUI.Blazor.Dashboard.Logging;
using WebUI.Blazor.Logging;
using WebUI.Blazor.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, loggerConfig) =>
{
    var loggingConfig = context.Configuration.GetSection("Agent:Logging");
    var defaultLevelName = loggingConfig.GetValue<string?>("Default") ?? "Information";
    if (Enum.TryParse<LogEventLevel>(defaultLevelName, true, out var configuredDefault))
        loggerConfig.MinimumLevel.Is(configuredDefault);
    else
        loggerConfig.MinimumLevel.Information();

    foreach (var overrideEntry in loggingConfig.GetSection("Overrides").GetChildren())
    {
        if (Enum.TryParse<LogEventLevel>(overrideEntry.Value, true, out var overrideLevel))
            loggerConfig.MinimumLevel.Override(overrideEntry.Key, overrideLevel);
    }

    loggerConfig
        .MinimumLevel.Override("Microsoft",              LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore",   LogEventLevel.Warning)
        .MinimumLevel.Override("System.Net.Http",        LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.Extensions.Http", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss}] {Message:lj}{NewLine}{Exception}")
        .WriteTo.File(
            path: "logs/memorysmith-agent-.log",
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 14,
            shared: true,
            restrictedToMinimumLevel: LogEventLevel.Debug,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] {SourceContext}: {Message:lj} {Properties:j}{NewLine}{Exception}");

    // Wire the live dashboard log buffer sink.
    // Registered as a singleton below so the same buffer is shared between
    // the Serilog sink, REST endpoints, and SignalR push.
    var buffer = services.GetRequiredService<LiveLogBuffer>();
    loggerConfig.WriteTo.Sink(new DashboardLogSink(buffer));

    // SQLite sink REMOVED Sprint 51: Serilog.Sinks.SQLite 7.0.0 transitively depends on
    // SQLitePCLRaw.lib.e_sqlite3 2.1.11 which is DEPRECATED with an UNPATCHED high-severity
    // CVE (GHSA-2m69-gcr7-jv3q / CVE-2025-6965, CVSS 7.2). The File sink provides
    // persistent log storage without the dependency chain. See BREAKING_CHANGES.md.
});


// ── Options ───────────────────────────────────────────────────────────────────────────

// Map MEMORYSMITH_API_KEY env var → Agent:Memory:ApiKey so the RestMemoryGateway
// sends the correct X-Api-Key header to the MemorySmith API server.
var memorysmithApiKey = Environment.GetEnvironmentVariable("MEMORYSMITH_API_KEY");
if (!string.IsNullOrEmpty(memorysmithApiKey))
{
    builder.Configuration["Agent:Memory:ApiKey"] = memorysmithApiKey;
}

// Map MSA_LLM_API_KEY env var → Agent:Chat:LlmApiKey so cloud LLM providers
// (DeepSeek, OpenAI, Anthropic, etc.) can use credentials without hardcoding
// them in appsettings.json.
var llmApiKey = Environment.GetEnvironmentVariable("MSA_LLM_API_KEY");
if (!string.IsNullOrEmpty(llmApiKey))
{
    builder.Configuration["Agent:Chat:LlmApiKey"] = llmApiKey;
}

builder.Services.Configure<SafetyOptions>(
    builder.Configuration.GetSection("Agent:Safety"));
builder.Services.Configure<RestMemoryGatewayOptions>(
    builder.Configuration.GetSection("Agent:Memory"));
builder.Services.Configure<MinecraftAdapterConfig>(
    builder.Configuration.GetSection("Agent:Minecraft"));

// Live log buffer for the dashboard — must be registered before the Serilog
// config lambda above so the DashboardLogSink can resolve it.
builder.Services.AddSingleton<LiveLogBuffer>();

// Chat, model calls, tool calls and journal events, for the dashboard, REST API and MCP server.
builder.Services.AddSingleton<ActivityLog>(sp => new ActivityLog(
    Path.Combine(Directory.GetCurrentDirectory(), "logs", "activity"),
    sp.GetRequiredService<ILogger<ActivityLog>>()));
builder.Services.AddSingleton<IActivityLog>(sp => sp.GetRequiredService<ActivityLog>());
builder.Services.AddMcpServer(options =>
        options.ServerInfo = new() { Name = "MemorySmith.Agent runtime", Version = "0.66.0" })
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<AgentMcpTools>();

var agentEnabled = builder.Configuration.GetValue<bool>("Agent:Enabled");

if (agentEnabled)
{
    builder.Services.AddSingleton<IWorldAdapter>(sp =>
        new MinecraftAdapter(
            sp.GetRequiredService<IOptions<MinecraftAdapterConfig>>().Value,
            sp.GetRequiredService<ILoggerFactory>()));

    builder.Services.AddHttpClient("memorysmith", (sp, http) =>
    {
        var opts = sp.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value;
        http.BaseAddress = new Uri(opts.BaseUrl);
        http.Timeout     = TimeSpan.FromSeconds(opts.TimeoutSeconds);
        if (!string.IsNullOrEmpty(opts.ApiKey))
            http.DefaultRequestHeaders.Add("X-Api-Key", opts.ApiKey);
    })
    .AddStandardResilienceHandler(); // Sprint 53 (TSK-0194): retry with backoff + circuit breaker
    builder.Services.AddSingleton<IMemoryGateway>(sp =>
    {
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        var opts    = sp.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value;
        return new RestMemoryGateway(factory.CreateClient("memorysmith"), opts);
    });

    builder.Services.AddHttpClient("memorysmith-world", (sp, http) =>
    {
        var opts     = sp.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value;
        var worldUrl = string.IsNullOrWhiteSpace(opts.WorldKbUrl) ? opts.BaseUrl : opts.WorldKbUrl;
        http.BaseAddress = new Uri(worldUrl);
        http.Timeout     = TimeSpan.FromSeconds(opts.WorldTimeoutSeconds);
        var apiKey   = opts.WorldApiKey ?? opts.ApiKey;
        if (!string.IsNullOrEmpty(apiKey))
            http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
    })
    .AddStandardResilienceHandler(); // Sprint 53 (TSK-0194): retry with backoff + circuit breaker
    builder.Services.AddKeyedSingleton<IMemoryGateway>("world", (sp, _) =>
    {
        var factory  = sp.GetRequiredService<IHttpClientFactory>();
        var opts     = sp.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value;
        var worldUrl = string.IsNullOrWhiteSpace(opts.WorldKbUrl) ? opts.BaseUrl : opts.WorldKbUrl;
        var worldOpts = opts with
        {
            BaseUrl        = worldUrl,
            ApiKey         = opts.WorldApiKey ?? opts.ApiKey,
            TimeoutSeconds = opts.WorldTimeoutSeconds,
        };
        return new RestMemoryGateway(factory.CreateClient("memorysmith-world"), worldOpts);
    });

    // Minecraft wiki lookups (opt out with Agent:Wiki:Enabled = false).
    var wikiOpts = builder.Configuration.GetSection("Agent:Wiki").Get<WikiOptions>() ?? new WikiOptions();
    if (wikiOpts.Enabled)
    {
        wikiOpts = wikiOpts with
        {
            CacheDirectory = Path.GetFullPath(wikiOpts.CacheDirectory, builder.Environment.ContentRootPath),
        };
        builder.Services.AddHttpClient("minecraft-wiki", http =>
        {
            http.Timeout = TimeSpan.FromSeconds(wikiOpts.TimeoutSeconds);
            http.MaxResponseContentBufferSize = 4 * 1024 * 1024;
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "MemorySmith.Agent (https://github.com/TheMasonX/MemorySmith.Agent)");
        })
        // A redirect must not be able to move lookups to another site.
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IWikiSource>(sp => new MinecraftWikiClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("minecraft-wiki"),
            wikiOpts,
            sp.GetRequiredService<ILogger<MinecraftWikiClient>>()));
    }

    builder.Services.AddSingleton<IItemRegistry>(sp =>
        new MemorySmithItemRegistry(
            sp.GetRequiredService<IMemoryGateway>(),
            sp.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value,
            logger: sp.GetService<ILogger<MemorySmithItemRegistry>>()));
    builder.Services.AddSingleton<IBlueprintRepository>(sp =>
        new MemorySmithBlueprintRepository(
            sp.GetRequiredService<IMemoryGateway>(),
            logger: sp.GetService<ILogger<MemorySmithBlueprintRepository>>()));

    builder.Services.AddSingleton<IKnowledgeResolver>(sp =>
        new LocalKnowledgeResolver(
            sp.GetRequiredService<IItemRegistry>(),
            sp.GetRequiredService<IMemoryGateway>(),
            () => sp.GetService<AgentBackgroundService>()?.WorldState));

    builder.Services.AddSingleton<GoalFactory>(sp => new GoalFactory(
        sp.GetRequiredService<IItemRegistry>(),
        sp.GetRequiredService<IBlueprintRepository>(),
        sp.GetRequiredService<ILogger<GoalFactory>>())); // Sprint 33 DEF-S32-A
    builder.Services.AddSingleton<IGoalFactory>(sp => sp.GetRequiredService<GoalFactory>());

    var chatOpts = new ChatOptions();
    var chatSection = builder.Configuration.GetSection("Agent:Chat");
    chatSection.Bind(chatOpts);

    // Sprint 57 (TSK-0303): Wire DeniedCommands from SafetyOptions into ChatOptions
    // so LlmChatInterpreter.BuildSystemPrompt can filter the KNOWN COMMANDS section.
    var safetySection = builder.Configuration.GetSection("Agent:Safety");
    var safetyOpts = new SafetyOptions();
    safetySection.Bind(safetyOpts);
    // Sprint 58 (TSK-0318): normalize DeniedCommands entries to always have
    // leading slash so runtime checks are consistent regardless of config format.
    if (safetyOpts.DeniedCommands is { Count: > 0 })
    {
        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in safetyOpts.DeniedCommands)
        {
            var entry = cmd.StartsWith('/') ? cmd : $"/{cmd}";
            normalized.Add(entry);
        }
        chatOpts = chatOpts with { DeniedCommands = normalized };
    }

    // Sprint 58 Wave C (TSK-0327): normalize SafetyOptions.DeniedCommands at startup
    // for the runtime path used by ABS (AgentBackgroundService.DeniedCommands property).
    // The ChatOptions normalization above only covers the LLM prompt path.
    // SafetyOptions is a record; we mutate the HashSet in-place via PostConfigure.
    builder.Services.PostConfigure<SafetyOptions>(opts =>
    {
        if (opts.DeniedCommands is { Count: > 0 })
        {
            var toNormalize = opts.DeniedCommands
                .Where(cmd => !cmd.StartsWith('/'))
                .ToList();
            foreach (var cmd in toNormalize)
            {
                opts.DeniedCommands.Remove(cmd);
                opts.DeniedCommands.Add($"/{cmd}");
            }
        }
    });

    // Sprint 52: ChatHistory keeps up to ChatHistoryMaxTurns turns (default 200) so the
    // bot can answer "what did I say N minutes ago?" from the seeded log.
    // Future TSK-0169 will add character-length-based eviction.
    builder.Services.AddSingleton<RecentPlaces>();
    builder.Services.AddSingleton<ChatHistory>(
        sp =>
        {
            var history = new ChatHistory(chatOpts.ChatHistoryMaxTurns);
            foreach (var entry in sp.GetRequiredService<ActivityLog>().Query(ActivityKinds.ChatIn, limit: chatOpts.ChatHistoryMaxTurns))
            {
                if (entry.Data is not { ValueKind: System.Text.Json.JsonValueKind.Object } data ||
                    !data.TryGetProperty("username", out var name) || !data.TryGetProperty("message", out var text) ||
                    name.ValueKind != System.Text.Json.JsonValueKind.String || text.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                history.Record(name.GetString()!, text.GetString()!, timestamp:entry.TimestampUtc);
            }
            return history;
        });
    var legacyModel = chatSection["Model"];
    if (!string.IsNullOrWhiteSpace(legacyModel) && string.IsNullOrWhiteSpace(chatSection["LlmModel"]))
        chatOpts = chatOpts with { LlmModel = legacyModel };
    builder.Services.AddSingleton(chatOpts);

    // ── Chat I/O disk logging (opt-out) ────────────────────────────────────────
    // Logs all inbound/outbound chat as JSON lines to logs/chat/chat-*.log.
    // Disable via Agent:Chat:Logging:Enabled = false in appsettings.json.
    var chatLoggingSection = chatSection.GetSection("Logging");
    builder.Services.Configure<ChatLoggingOptions>(chatLoggingSection);
    // Bind immediately so we can read the Enabled flag during DI setup.
    var chatLoggingOpts = new ChatLoggingOptions();
    chatLoggingSection.Bind(chatLoggingOpts);
    builder.Services.AddSingleton<IChatLogger>(sp => new ActivityChatLogger(
        chatLoggingOpts.Enabled
            ? ActivatorUtilities.CreateInstance<FileChatLogger>(sp)
            : NullChatLogger.Instance,
        sp.GetRequiredService<IActivityLog>()));

    ILlmProvider Recorded(IServiceProvider sp, string purpose) => new RecordingLlmProvider(
        sp.GetRequiredService<ILlmProvider>(), sp.GetRequiredService<IActivityLog>(),
        purpose, chatOpts.LlmModel);

    builder.Services.AddHttpClient("llm", http =>
    {
        http.BaseAddress = new Uri(chatOpts.ResolvedBaseUrl);
        http.Timeout     = TimeSpan.FromSeconds(chatOpts.LlmTimeoutSeconds + 2);
    });
    builder.Services.AddSingleton<ILlmProvider>(sp =>
    {
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("llm");
        var ollamaLogger = sp.GetRequiredService<ILogger<OllamaProvider>>();
        return LlmProviderFactory.Create(http, chatOpts, ollamaLogger);
    });

    builder.Services.AddSingleton<ChatRateLimiter>();
    // Sprint 37 P1-A: IntentManager maps IntentDraft → GoalRequest for GoalFactory.
    // Enforces PRINCIPLE-1: parsers (LlmChatInterpreter) never create goals.
    builder.Services.AddSingleton<IntentManager>();
    builder.Services.AddSingleton<ChatInterpreter>();
    // Sprint 51: dedicated LLM context dump logger for full raw request/response audit.
    builder.Services.AddSingleton<LlmContextLogger>();
    builder.Services.AddSingleton<IChatInterpreter>(sp =>
    {
        // Sprint 55: pass ITool objects (not just names) so the LLM prompt includes
        // tool descriptions, parameter names, and required/optional markers.
        var tools = (sp.GetRequiredService<IToolCaller>() as ToolDispatcher)
                        ?.All
                    ?? (IReadOnlyList<ITool>)Array.Empty<ITool>();
        // Sprint 37 P1-B: inject IntentManager so ParseDecision delegates
        // intent→goal mapping to it (PRINCIPLE-1: parsers never create goals).
        return new LlmChatInterpreter(
            Recorded(sp, "chat"),
            sp.GetRequiredService<ChatInterpreter>(),
            sp.GetRequiredService<ChatRateLimiter>(),
            chatOpts,
            sp.GetRequiredService<ChatHistory>(),
            sp.GetRequiredService<ILogger<LlmChatInterpreter>>(),
            registeredTools: tools,
            intentManager: sp.GetRequiredService<IntentManager>(),
            contextLogger: sp.GetRequiredService<LlmContextLogger>(),
            wiki: sp.GetService<IWikiSource>(),
            places: sp.GetRequiredService<RecentPlaces>());
    });

    // ── Tools ──────────────────────────────────────────────────────────────────────────────────
    builder.Services.AddSingleton<IToolCaller>(sp =>
    {
        var world  = sp.GetRequiredService<IWorldAdapter>();
        var memory = sp.GetRequiredService<IMemoryGateway>();
        // Sprint 23 P0-B: SearchMemory + CreatePage route to world KB; GetPage uses agent KB.
        var worldMemory = sp.GetKeyedService<IMemoryGateway>("world") ?? memory;
        var journal = sp.GetRequiredService<IAgentJournal>();
        // TSK-0120: pass ILogger<ToolDispatcher> so duplicate-registration warnings emit correctly.
        var d = new ToolDispatcher(journal, sp.GetRequiredService<ILogger<ToolDispatcher>>(),
            sp.GetRequiredService<IActivityLog>());
        d.Register(new MoveToTool(world));
        // Sprint 25 P0-B: StatusTool deleted (duplicate of GetStatusTool).
        // GetStatusTool is registered under its canonical name "GetStatus" and aliased as "Status"
        // for backward compatibility with plans and runtime paths that use the old name.
        d.Register(new GetStatusTool(world));
        d.Register(new ShelterTool(world));
        d.Register(new ShelterActivityTool(world, sp.GetRequiredService<ILlmProvider>(), sp.GetRequiredService<ILogger<ShelterActivityTool>>()));
        d.Register("Status", new GetStatusTool(world));
        d.Register(new MineBlockTool(world));
        d.Register(new WanderTool(world));
        d.Register(new PlaceBlockTool(world));
        d.Register("place", new PlaceBlockTool(world)); // wire protocol alias (BlueprintExecutor uses "place")
        d.Register(new SearchMemoryTool(worldMemory, sp.GetService<ILogger<SearchMemoryTool>>())); // world KB
        d.Register(new GetPageTool(memory));           // agent KB
        d.Register(new CreatePageTool(worldMemory));   // world KB
        d.Register(new ChatTool(world));
        d.Register(new CraftItemTool(world));
        d.Register(new FurnaceTool(world));
        d.Register(new FindFlatAreaTool(world));
        // Sprint 55 Wave B: environment query tools.
        d.Register(new QueryBlocksTool(world));
        d.Register(new QueryEntitiesTool(world));
        d.Register(new ScanBlocksTool(world));
        d.Register(new ScanAreaTool(world));
        d.Register(new DropItemTool(world));
        d.Register(new PickUpItemTool(world));
        d.Register(new ConsumeTool(world));
        d.Register(new EquipArmorTool(world));
        if (sp.GetService<IWikiSource>() is { } wiki)
            d.Register(new SearchWikiTool(wiki, sp.GetRequiredService<ILogger<SearchWikiTool>>()));
        return d;
    });
    builder.Services.AddSingleton<ToolDispatcher>(sp =>
        (ToolDispatcher)sp.GetRequiredService<IToolCaller>()); // Sprint 55: concrete type for LLM fallback

    // Sprint 57: ActionRegistry — structured action metadata for the planner.
    // Populated from the ToolDispatcher's registered tools so the planner and LLM
    // have a canonical list of available actions with descriptions.
    builder.Services.AddSingleton<ActionRegistry>(sp =>
    {
        var dispatcher = (ToolDispatcher)sp.GetRequiredService<IToolCaller>();
        var registry = new ActionRegistry();
        foreach (var tool in dispatcher.All)
        {
            registry.Register(new ActionDescriptor(tool.Name, tool.Description));
        }
        return registry;
    });

    builder.Services.AddSingleton<HtnTaskLibrary>();
    builder.Services.AddSingleton<HtnPlanner>(sp =>
        new HtnPlanner(
            sp.GetRequiredService<HtnTaskLibrary>(),
            sp.GetRequiredService<ILogger<HtnPlanner>>(),
            Recorded(sp, "planner"),
            sp.GetRequiredService<ToolDispatcher>())); // Sprint 55: LLM fallback + tool names

    builder.Services.AddSingleton<IWorldModel>(new WorldModel());

    builder.Services.AddSingleton<DecomposerRegistry>(sp =>
    {
        var lib = sp.GetRequiredService<HtnTaskLibrary>();
        var lf  = sp.GetRequiredService<ILoggerFactory>(); // Sprint 32 BLK-01: BuildGoalDecomposer requires ILogger
        var reg = new DecomposerRegistry();
        reg.Register(new BuildGoalDecomposer(lib, lf.CreateLogger<BuildGoalDecomposer>()));
        // Sprint 54: PlaceBlockGoalDecomposer MUST be registered before
        // GatherGoalDecomposer. GatherGoalDecomposer.CanHandle matches IItemSpecGoal
        // which would also match PlaceBlockGoal if it implemented that interface.
        // Registration order ensures PlaceBlockGoal reaches the right decomposer.
        reg.Register(new PlaceBlockGoalDecomposer()); // Sprint 54
        reg.Register(new GatherGoalDecomposer(lib));
        reg.Register(new SurviveNightGoalDecomposer(lib));
        reg.Register(new CraftItemGoalDecomposer(lib)); // Sprint 27 P0-D
        reg.Register(new SmeltGoalDecomposer(lib)); // Sprint 44 (TSK-0079)
        reg.Register(new TaskSequenceGoalDecomposer(reg)); // Sprint 55
        return reg;
    });
    builder.Services.AddSingleton<PlannerRouter>(sp =>
        new PlannerRouter(
            sp.GetRequiredService<DecomposerRegistry>(),
            sp.GetRequiredService<HtnPlanner>()));
    builder.Services.AddSingleton<IPlanner>(sp =>
        sp.GetRequiredService<PlannerRouter>());  // Sprint 27 P0-D: route through decomposer registry first

    builder.Services.AddSingleton<IAgentJournal>(sp => new AgentJournal(sp.GetRequiredService<IActivityLog>()));

    // Sprint 41: increased threshold from 3 to 5 to prevent false stalls under
    // the 2-second replan interval — a 6-second stall window was too short when
    // block placement + pathfinding can take 4-10 seconds per action.
    builder.Services.AddSingleton<IReplanGovernor>(
        _ => new ReplanGovernor(identicalPlanThreshold: 5));

    // Sprint 27 P0-C: injectable time provider for deterministic testing.
    builder.Services.AddSingleton<ITimeProvider>(SystemTimeProvider.Instance);

    builder.Services.AddSignalR();

    // Sprint 39 P1: LLM evaluator for observation-driven replanning.
    builder.Services.AddSingleton<ILlmEvaluator>(sp => new LlmEvaluatorImpl(
        Recorded(sp, "evaluator"),
        sp.GetRequiredService<ILogger<LlmEvaluatorImpl>>()));

    // Sprint 39 P2: AgentRuntime component implementations.
    builder.Services.AddSingleton<IIntentManager>(sp =>
    {
        var cfg2 = sp.GetRequiredService<IOptions<MinecraftAdapterConfig>>().Value;
        return new IntentManagerImpl(
            sp.GetRequiredService<IChatInterpreter>(),
            sp.GetRequiredService<IntentManager>(),
            cfg2.BotUsername,
            sp.GetRequiredService<ILogger<IntentManagerImpl>>());
    });
    builder.Services.AddSingleton<IPlanningManager>(sp => new PlanningManagerImpl(
        sp.GetRequiredService<IPlanner>(),
        sp.GetService<IReplanGovernor>(),
        sp.GetRequiredService<ILogger<PlanningManagerImpl>>()));
    builder.Services.AddSingleton<IExecutionManager>(sp => new ExecutionManagerImpl(
        sp.GetRequiredService<IToolCaller>(),
        sp.GetRequiredService<ILogger<ExecutionManagerImpl>>()));
    builder.Services.AddSingleton<IRecoveryManager>(sp => new RecoveryManagerImpl(
        sp.GetRequiredService<ILogger<RecoveryManagerImpl>>()));
    builder.Services.AddSingleton<IStateManager>(sp => new StateManagerImpl(
        sp.GetRequiredService<ILogger<StateManagerImpl>>()));
    builder.Services.AddSingleton<IDashboardPublisher>(sp => new DashboardPublisherImpl(
        sp.GetService<IHubContext<AgentHub>>(),
        sp.GetRequiredService<IStateManager>(),
        sp.GetRequiredService<ILogger<DashboardPublisherImpl>>()));
    builder.Services.AddSingleton<AgentRuntime>(sp => new AgentRuntime(
        sp.GetRequiredService<IIntentManager>(),
        sp.GetRequiredService<IPlanningManager>(),
        sp.GetRequiredService<IExecutionManager>(),
        sp.GetRequiredService<IRecoveryManager>(),
        sp.GetRequiredService<IStateManager>(),
        sp.GetRequiredService<IDashboardPublisher>()));

    builder.Services.AddSingleton<AgentBackgroundService>(sp =>
    {
        // Sprint 60 (TSK-0134): wrap factory in try/catch so missing DI registrations
        // produce a clear error message instead of a silent startup failure.
        try
        {
        var cfg = sp.GetRequiredService<IOptions<MinecraftAdapterConfig>>().Value;
        return new AgentBackgroundService(
            sp.GetRequiredService<IWorldAdapter>(),
            sp.GetRequiredService<IToolCaller>(),
            sp.GetRequiredService<ILogger<AgentBackgroundService>>(),
            sp.GetRequiredService<IPlanner>(),
            hubContext:      sp.GetRequiredService<IHubContext<AgentHub>>(),
            goalFactory:     sp.GetRequiredService<GoalFactory>(),
            chatInterpreter: sp.GetRequiredService<IChatInterpreter>(),
            chatLogger:      sp.GetRequiredService<IChatLogger>(),
            activityLog:     sp.GetRequiredService<IActivityLog>(),
            botName:         cfg.BotUsername,
            journal:         sp.GetRequiredService<IAgentJournal>(),
            replanGovernor:  sp.GetRequiredService<IReplanGovernor>(),
            timeProvider:    sp.GetRequiredService<ITimeProvider>(),
            // Sprint 39 P1-C: inject IntentManager for chat → goal routing in HandleChatEventAsync.
            intentManager:   sp.GetRequiredService<IntentManager>(),
            // Sprint 39 P1: LLM evaluator for observation-driven replanning.
            llmEvaluator:    sp.GetRequiredService<ILlmEvaluator>(),
            // Sprint 52: ChatHistory for recording bot responses so LLM has
            // conversational context across turns.
            chatHistory:              sp.GetRequiredService<ChatHistory>(),
            // Recent places for "where were you last?" and the prompt's places section.
            recentPlaces:             sp.GetRequiredService<RecentPlaces>(),
            // Sprint 54 (TSK-0203): IMemoryGateway for cross-session fact persistence.
            memoryGateway:            sp.GetService<IMemoryGateway>(),
            // Sprint 52: configurable max concurrent PlaceBlock dispatches.
            maxConcurrentPlaceBlock:  builder.Configuration.GetValue<int>("Agent:Build:MaxConcurrentPlaceBlock", 8),
            // Sprint 54 (TSK-0199): max chat response length before splitting.
            chatMaxResponseLength:    chatOpts.ChatMaxResponseLength,
            // Sprint 56 (TSK-0286): configurable denied commands.
            safetyOptions:            sp.GetRequiredService<IOptions<SafetyOptions>>());
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine($"[FATAL] AgentBackgroundService DI resolution failed: {ex.Message}");
            Console.Error.WriteLine($"  This usually means a required service is not registered in DI.");
            throw; // Crash-fast — agent cannot function without its dependencies.
        }
    });
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentBackgroundService>());
}

if (!agentEnabled)
{
    builder.Services.AddSingleton<IAgentJournal>(NullAgentJournal.Instance);
    builder.Services.AddSingleton<IWorldModel>(new WorldModel());
}

// Sprint 60 (TSK-0350): Register antiforgery services for CSRF protection.
// Validated by UseAntiforgery() middleware on POST/PUT/DELETE/PATCH requests.
// The SignalR hub at /agent-hub is exempted via .DisableAntiforgery().
// Registered even when the agent is disabled because the middleware always runs.
builder.Services.AddAntiforgery();

var app = builder.Build();
// Sprint 51: Suppress HTTP request logging for dashboard polling endpoints.
// The dashboard polls /api/dashboard/*, /api/agent/queue, and /api/agent/status
// every 1-3 seconds — logging every poll doubles the log volume with noise.
app.UseSerilogRequestLogging(opts =>
{
    opts.GetLevel = (ctx, elapsed, ex) =>
    {
        if (ex is not null) return LogEventLevel.Error;
        var path = ctx.Request.Path.Value ?? "";
        // Suppress dashboard polling noise
        if (path.StartsWith("/api/dashboard/", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/activity", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/agent/queue", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/api/agent/status", StringComparison.OrdinalIgnoreCase))
            return LogEventLevel.Debug;
        return LogEventLevel.Information;
    };
});
app.UseDefaultFiles();
app.UseStaticFiles();

// Sprint 30 P1-C (SEC-01): gate all /api/* and /mcp routes behind ApiKeyMiddleware.
// Configure Agent:ApiKey in appsettings.json or Agent__ApiKey env var.
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/mcp"),
    branch => branch.UseMiddleware<ApiKeyMiddleware>()
);

// MCP clients and scripts send no Origin header; a web page on another site does, and must not
// get in to MCP or shut the agent down.
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/mcp") || ctx.Request.Path.StartsWithSegments("/api/agent/shutdown"),
    branch => branch.Use(async (context, next) =>
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && !(Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(context);
    })
);

if (agentEnabled)
{
    var agentVersion = System.Diagnostics.FileVersionInfo
        .GetVersionInfo(typeof(Program).Assembly.Location)
        .ProductVersion ?? "unknown";
    app.Logger.LogInformation("MemorySmith.Agent v{Version} starting", agentVersion);
    var opts = app.Services.GetRequiredService<ChatOptions>();
    app.Logger.LogInformation(
        "Chat LLM config: enabled={Enabled}, provider={Provider}, model={Model}, baseUrl={BaseUrl}",
        opts.LlmEnabled, opts.LlmProvider, opts.LlmModel, opts.ResolvedBaseUrl);

    var mcCfg  = app.Services.GetRequiredService<IOptions<MinecraftAdapterConfig>>().Value;
    var memCfg = app.Services.GetRequiredService<IOptions<RestMemoryGatewayOptions>>().Value;
    app.Logger.LogInformation(
        "=== Agent config: bot={Bot} mc={Host}:{McPort} | " +
        "llmTimeout={LlmTimeout}s rateCooldown={Cooldown}s maxPerMin={Max} | " +
        "memory={MemUrl} actionTimeout=30s replanInterval=2s ===",
        mcCfg.BotUsername, mcCfg.ServerHost, mcCfg.ServerPort,
        opts.LlmTimeoutSeconds, opts.PlayerCooldownSeconds, opts.GlobalPerMinuteMax,
        memCfg.BaseUrl);

    // Sprint 23 B-1: warn when WorldKbUrl is not configured.
    if (string.IsNullOrWhiteSpace(memCfg.WorldKbUrl))
    {
        app.Logger.LogWarning(
            "World KB URL is not configured (WorldKbUrl is null). World observations will be stored " +
            "in agent KB. Set WorldKbUrl in Agent:Memory:WorldKbUrl to enable world KB separation. " +
            "See Data/Pages/Guides/world-kb-deployment.md");
    }

    // Sprint 33 DEF-S32-H: log when AdapterSecret is null so misconfiguration is visible.
    // When null, no handshake is sent; if WS_TOKEN is set externally the connection will fail.
    if (string.IsNullOrEmpty(mcCfg.AdapterSecret))
    {
        app.Logger.LogDebug(
            "MinecraftAdapter: AdapterSecret is not configured (null/empty). No WebSocket handshake " +
            "will be sent on connect. If WS_TOKEN is set in the Node.js environment the connection " +
            "will be rejected. Set Agent:Minecraft:AdapterSecret to enable auth.");
    }

    // Sprint 57: Log safety configuration so operators can verify denied commands
    // and destructive-command policy at startup without inspecting config files.
    var safetyCfg = app.Services.GetRequiredService<IOptions<SafetyOptions>>().Value;
    var deniedList = safetyCfg.DeniedCommands is { Count: > 0 }
        ? string.Join(", ", safetyCfg.DeniedCommands.OrderBy(c => c))
        : "(built-in default)";
    app.Logger.LogInformation(
        "=== Safety config: AllowDestructiveCommands={AllowDestructive}, " +
        "DeniedCommands=[{Denied}] ===",
        safetyCfg.AllowDestructiveCommands, deniedList);
}

// Sprint 60 (TSK-0134): Health check endpoint.
// Reports agent and DI registration health without antiforgery requirements.
app.MapGet("/health", (IServiceProvider sp) =>
{
    // Check if the core agent service can be resolved.
    var agentHealthy = false;
    var agentError = (string?)null;
    try
    {
        using var scope = sp.CreateScope();
        var agent = scope.ServiceProvider.GetService<AgentBackgroundService>();
        agentHealthy = agent is not null;
    }
    catch (Exception ex)
    {
        agentError = ex.Message;
    }

    return Results.Ok(new
    {
        status    = agentHealthy ? "healthy" : "degraded",
        agent     = agentHealthy ? "resolved" : "unresolved",
        agentError,
        timestamp = DateTimeOffset.UtcNow,
    });
});

// Sprint 60 (TSK-0350): Global antiforgery middleware chain.
//
// 1. UseAntiforgery() — sets IAntiforgeryValidationFeature on requests. Does NOT
//    short-circuit the pipeline; safe methods (GET, HEAD, OPTIONS, TRACE) and
//    .DisableAntiforgery() endpoints are skipped automatically.
// 2. AntiforgeryValidationMiddleware — checks the feature and returns 400 when
//    validation fails, providing the actual short-circuit enforcement.
app.UseAntiforgery();
app.UseMiddleware<AntiforgeryValidationMiddleware>();

// The SignalR hub uses .DisableAntiforgery() because its negotiate endpoint (POST)
// carries WebSocket handshake parameters that cannot include antiforgery tokens.
// WebSocket connections are inherently same-origin and immune to CSRF via
// the WebSocket API (no cookie-based cross-origin requests possible).
if (agentEnabled)
    app.MapHub<AgentHub>("/agent-hub").DisableAntiforgery();

// Sprint 50 Wave C: root / now redirects to dashboard HTML.
// UseDefaultFiles + UseStaticFiles serve index.html from wwwroot/.
// This MapGet is a fallback in case static file middleware doesn't match.
app.MapGet("/", (HttpContext ctx) =>
{
    ctx.Response.Redirect("/index.html");
    return Task.CompletedTask;
});

// Sprint 60 (TSK-0350): Antiforgery token endpoint for the SPA dashboard.
// The dashboard fetches a token on load and includes it in POST/DELETE requests
// via the header returned in the response. This endpoint is a GET (safe method)
// so the UseAntiforgery() middleware skips it automatically. Placed at a path
// OUTSIDE /api/ so the ApiKeyMiddleware does not gate it — the dashboard must
// be able to fetch a token without an API key. The token is tied to the session
// cookie established during the initial page load, not the API key.
app.MapGet("/antiforgery/token", (IAntiforgery antiforgery, HttpContext context) =>
{
    var tokens = antiforgery.GetAndStoreTokens(context);
    return Results.Ok(new
    {
        token      = tokens.RequestToken,
        headerName = tokens.HeaderName,
    });
});

app.MapGet("/api/about", ([FromServices] IGoalFactory? factory) =>
{
    var assembly = typeof(Program).Assembly;
    var build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";
    return Results.Ok(new
    {
        Name    = "MemorySmith.Agent",
        Version = build.Split('+')[0],
        Build   = build,
        Phase   = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "Phase")?.Value ?? "unknown",
        License = "MIT",
        Repository  = "https://github.com/TheMasonX/MemorySmith.Agent",
        Dashboard   = "/index.html",
        RegisteredGoals = factory?.RegisteredGoals ?? [],
    });
});

app.MapGet("/api/agent/status", (IServiceProvider sp) => Results.Ok(AgentViews.Status(sp)));

app.MapGet("/api/agent/capabilities", (IServiceProvider sp) => Results.Ok(AgentViews.Capabilities(sp)));

app.MapGet("/api/activity", (
    ActivityLog activity,
    string? kind = null,
    string? q = null,
    long? after = null,
    int limit = 100,
    bool includeData = false) =>
    Results.Ok(AgentViews.Activity(activity, kind, q, after, limit, includeData)));

app.MapGet("/api/activity/{id:long}", (long id, ActivityLog activity) =>
    activity.Get(id) is { } entry ? Results.Ok(entry) : Results.NotFound());

app.MapMcp("/mcp").DisableAntiforgery(); // no cookies; cross-site browsers are refused by the Origin check

app.MapGet("/api/goals", ([FromServices] IGoalFactory? factory) =>
    Results.Ok(factory?.RegisteredGoals ?? []));

app.MapPost("/api/agent/plan", async (PlanRequest req, [FromServices] AgentBackgroundService? agent,
    [FromServices] IGoalFactory? factory, [FromServices] IPlanner? planner) =>
{
    if (agent is null || planner is null || factory is null)
        return Results.Problem("Agent not enabled. Set Agent:Enabled=true.");

    var goal = await factory.CreateAsync(req.GoalName, req.Parameters);
    if (goal is null)
        return Results.BadRequest(new
        {
            Error     = $"Unknown goal '{req.GoalName}'.",
            Available = factory.RegisteredGoals,
        });

    var plan = await planner.PlanAsync(goal, agent.WorldState);
    agent.SetGoal(goal);
    return Results.Ok(new
    {
        Goal        = goal.Name,
        Description = goal.Description,
        Phases      = plan.Phases,
        ActionCount = plan.Actions.Count,
        Actions     = plan.Actions.Take(5).Select(a => new { a.Tool, a.Arguments }),
    });
});

app.MapDelete("/api/agent/goal", ([FromServices] AgentBackgroundService? agent) =>
{
    if (agent is null) return Results.BadRequest("Agent not enabled.");
    agent.CancelGoal();
    return Results.Ok(new { Status = "cancelled" });
});

app.MapGet("/api/agent/queue", ([FromServices] AgentBackgroundService? agent) =>
{
    var actions = agent?.GetPendingActions() ?? [];
    return Results.Ok(new { Count = actions.Count, Actions = actions.Select(a => new { a.Tool, Args = a.Arguments }) });
});

app.MapPost("/api/agent/origin", (OriginRequest req, [FromServices] AgentBackgroundService? agent) =>
{
    if (agent is null) return Results.BadRequest("Agent not enabled.");
    agent.SetBuildOrigin(req.BlueprintId, req.X, req.Y, req.Z);
    return Results.Ok(new { Status = "origin set", req.BlueprintId, req.X, req.Y, req.Z });
});

app.MapPost("/api/agent/chat", (ChatRequest req, [FromServices] AgentBackgroundService? agent) =>
{
    if (agent is null) return Results.BadRequest("Agent not enabled.");
    agent.Enqueue(new ActionData { Tool = "Chat", Arguments = { ["message"] = req.Message ?? string.Empty } });
    return Results.Ok(new { Status = "queued" });
});

app.MapGet("/api/blueprints", () => Results.Ok(new[]
    { new { Id = "small-house", Name = "Small Survival House", Tags = new[] { "house", "starter" } } }));

app.MapPost("/api/agent/connect", () => Results.Ok(new { Status = "connected" }));
app.MapPost("/api/agent/stop", ([FromServices] AgentBackgroundService? agent) =>
{
    if (agent is null) return Results.BadRequest("Agent not enabled.");
    agent.CancelGoal();
    return Results.Ok(new { Status = "stop requested" });
});
app.MapPost("/api/agent/shutdown", (IServiceProvider sp) => AgentShutdown.RunAsync(sp))
    .DisableAntiforgery(); // scripts must be able to call it; browsers on other sites fail the Origin check
app.MapPost("/api/agent/command", (CommandRequest req, [FromServices] AgentBackgroundService? agent,
    [FromServices] IToolCaller? tools) =>
{
    if (agent is null) return Results.BadRequest("Agent not enabled.");
    if (tools is not ToolDispatcher dispatcher)
        return Results.Problem("Tool dispatcher not available.");
    if (dispatcher.Get(req.Command) is null)
        return Results.BadRequest(new { Error = $"Unknown tool '{req.Command}'.", Registered = dispatcher.RegisteredNames });
    agent.Enqueue(new ActionData { Tool = req.Command });
    return Results.Ok(new { Received = req.Command, Status = "queued" });
});

app.MapGet("/api/agent/journal", (
    IAgentJournal? journal,
    int limit = 50,
    string? type = null) =>
{
    if (journal is NullAgentJournal or null)
        return Results.Ok(new { count = 0, returned = 0, entries = Array.Empty<JournalEntryDto>() });

    JournalEntryType? typeFilter = null;
    if (type is not null && Enum.TryParse<JournalEntryType>(type, ignoreCase: true, out var t))
        typeFilter = t;

    var entries = journal.Query(typeFilter).Take(limit).ToList();
    var dtos = entries.Select(e => new JournalEntryDto(
        e.Timestamp.ToString("O"),
        e.Type.ToString(),
        e.Summary,
        (e.Details ?? new Dictionary<string, object?>())
            .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString())
    )).ToList();

    return Results.Ok(new { count = journal.Count, returned = dtos.Count, entries = dtos });
});

app.MapGet("/api/dashboard/logs", (
    LiveLogBuffer? buffer,
    int limit = 100,
    string? level = null,
    string? source = null,
    string? q = null) =>
{
    if (buffer is null)
        return Results.Ok(new { count = 0, returned = 0, errorCount = 0, warningCount = 0, entries = Array.Empty<object>() });

    var entries = buffer.Query(limit, level, source, q);
    var (errorCount, warningCount) = buffer.CountProblems();

    return Results.Ok(new { count = buffer.Count, returned = entries.Count, errorCount, warningCount, entries });
});

app.MapGet("/api/dashboard/timeline", (
    IAgentJournal? journal,
    LiveLogBuffer? buffer,
    int limit = 50) =>
{
    // Merge recent journal entries and log events into a unified timeline,
    // newest first.
    var timeline = new List<object>();

    if (journal is not NullAgentJournal && journal is not null)
    {
        var journalEntries = journal.Query(null).Take(limit).ToList();
        foreach (var je in journalEntries)
        {
            timeline.Add(new
            {
                timestamp = je.Timestamp.ToString("O"),
                type = "journal",
                source = je.Type.ToString(),
                summary = je.Summary,
                details = (je.Details ?? new Dictionary<string, object?>())
                    .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString())
            });
        }
    }

    if (buffer is not null)
    {
        var logEntries = buffer.GetLatest(limit);
        foreach (var le in logEntries)
        {
            timeline.Add(new
            {
                timestamp = le.TimestampUtc.ToString("O"),
                type = "log",
                level = le.Level,
                source = le.Source,
                summary = le.Message,
                details = le.Exception is not null
                    ? new Dictionary<string, string?> { ["exception"] = le.Exception }
                    : null
            });
        }
    }

    // Sort by timestamp descending, take limit
    var merged = timeline
        .OrderByDescending(e =>
        {
            var ts = e.GetType().GetProperty("timestamp")?.GetValue(e) as string;
            return ts is not null && DateTimeOffset.TryParse(ts, out var dt) ? dt : DateTimeOffset.MinValue;
        })
        .Take(limit)
        .ToList();

    return Results.Ok(new { count = merged.Count, entries = merged });
});

app.MapGet("/api/agent/worldmodel", (IWorldModel? model, bool detail = true) =>
{
    if (model is null)
        return Results.Ok(new { available = false });

    if (!detail)
    {
        return Results.Ok(new
        {
            available      = true,
            uncertainty    = model.Uncertainty,
            position       = model.Belief.Position,
            health         = model.Belief.Health,
            food           = model.Belief.Food,
            inventoryCount = model.Belief.Inventory.Count,
        });
    }

    return Results.Ok(new
    {
        available   = true,
        uncertainty = model.Uncertainty,
        belief      = model.Belief,
        observed    = model.Observed,
    });
});

app.MapGet("/api/agent/resolve", async (
    [FromServices] IKnowledgeResolver? resolver,
    string? q,
    string? types = null,
    float confidenceThreshold = 0.0f,
    int topN = 5) =>
{
    if (resolver is null)
        return Results.Problem("Knowledge resolver not available. Set Agent:Enabled=true.");

    if (string.IsNullOrWhiteSpace(q))
        return Results.BadRequest(new { Error = "q parameter is required." });

    CandidateType[]? typeFilter = null;
    if (!string.IsNullOrWhiteSpace(types))
    {
        typeFilter = types
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => Enum.TryParse<CandidateType>(t, ignoreCase: true, out _))
            .Select(t => Enum.Parse<CandidateType>(t, ignoreCase: true))
            .ToArray();
    }

    var query  = new KnowledgeQuery(q, typeFilter, confidenceThreshold, Math.Max(1, topN));
    var result = await resolver.ResolveAsync(query);

    return Results.Ok(new
    {
        query          = q,
        candidateCount = result.Candidates.Count,
        wasAmbiguous   = result.WasAmbiguous,
        best           = result.Best is { } b
            ? new { b.Id, b.DisplayName, type = b.Type.ToString(), b.Confidence, b.Detail }
            : (object?)null,
        candidates = result.Candidates.Select(c => new
        {
            c.Id,
            c.DisplayName,
            type       = c.Type.ToString(),
            c.Confidence,
            c.Detail,
        }),
    });
});

app.Run();

record CommandRequest(string Command);
record PlanRequest(string GoalName, IReadOnlyDictionary<string, object?>? Parameters = null);
record OriginRequest(string BlueprintId, int X, int Y, int Z);
record ChatRequest(string? Message);
