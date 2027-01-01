namespace Agent.Planning.Llm;

/// <summary>
/// Unified configuration for the chat interpretation system.
/// Bind from the "Agent:Chat" configuration section.
///
/// Example appsettings.json:
/// <code>
/// "Agent": {
///   "Chat": {
///     "LlmEnabled": true,
///     "LlmProvider": "ollama",
///     "LlmModel": "llama3.2",
///     "LlmBaseUrl": "http://localhost:11434",
///     "LlmTimeoutSeconds": 10,
///     "PlayerCooldownSeconds": 3,
///     "GlobalPerMinuteMax": 5,
///     "MaxMessageLength": 1024,
///     "MaxResponseDistanceBlocks": 64.0,
///     "ChatMaxResponseLength": 500,
///     "ChatHistoryMaxTurns": 200,
///     "ConversationWindowSeconds": 60,
///     "LlmConfidenceThreshold": 0.6
///   }
/// }
/// </code>
///
/// Quick-start (Ollama):
///   1. Install Ollama: https://ollama.com
///   2. Pull a model: ollama pull llama3.2
///   3. Set LlmEnabled: true
/// </summary>
public sealed record ChatOptions
{
    // ── LLM provider ──────────────────────────────────────────────────────────

    /// <summary>Enable LLM-powered chat interpretation. Default: false (pattern-matching only).</summary>
    public bool LlmEnabled { get; init; } = false;

    /// <summary>
    /// LLM provider identifier. Case-insensitive.
    /// Supported: ollama | openai | openrouter | deepseek | github-copilot | anthropic | gemini
    /// </summary>
    public string LlmProvider { get; init; } = "ollama";

    /// <summary>Model name passed to the provider, e.g. "llama3.2", "gpt-4o", "claude-3-5-sonnet-20241022".</summary>
    public string LlmModel { get; init; } = "llama3.2";

    /// <summary>
    /// Provider base URL. Defaults to the provider's standard endpoint when empty.
    /// Ollama: http://localhost:11434
    /// OpenAI: https://api.openai.com
    /// OpenRouter: https://openrouter.ai/api
    /// DeepSeek: https://api.deepseek.com
    /// Anthropic: https://api.anthropic.com
    /// Gemini: https://generativelanguage.googleapis.com
    /// </summary>
    public string LlmBaseUrl { get; init; } = string.Empty;

    /// <summary>API key for cloud providers (OpenAI, Anthropic, Gemini, etc.). Not required for Ollama.</summary>
    public string? LlmApiKey { get; init; }

    /// <summary>Per-request LLM timeout in seconds. Default: 10.</summary>
    public int LlmTimeoutSeconds { get; init; } = 10;

    /// <summary>
    /// Maximum tokens the LLM may generate per response (Ollama num_predict).
    /// Sprint 20: prevents JSON truncation from small models like llama3.2:3b.
    /// 0 = use the model's default.
    /// </summary>
    public int LlmMaxResponseTokens { get; init; } = 300;

    /// <summary>
    /// Minimum confidence threshold (0.0–1.0) for the LLM to proceed with an intent.
    /// When the LLM returns Confidence &lt; LlmConfidenceThreshold AND ClarificationQuestion
    /// is non-null, the interpreter returns Unknown and the bot asks the clarifying question.
    /// Sprint 35 P1-A: added for IntentDraft confidence handling.
    /// Default: 0.6 (60% confidence required before acting on LLM intent).
    /// </summary>
    public double LlmConfidenceThreshold { get; init; } = 0.6;

    // ── Rate limiting ─────────────────────────────────────────────────────────

    /// <summary>Minimum seconds between LLM calls for the same player. Default: 3.</summary>
    public int PlayerCooldownSeconds { get; init; } = 3;

    /// <summary>Maximum LLM calls across all players per minute. Default: 5.</summary>
    public int GlobalPerMinuteMax { get; init; } = 5;

    // ── Chat behaviour ────────────────────────────────────────────────────────

    /// <summary>
    /// Maximum in-game message length accepted for interpretation.
    /// Messages longer than this are truncated before processing.
    /// Prevents excessively long prompts from being sent to the LLM. Default: 1024.
    /// </summary>
    public int MaxMessageLength { get; init; } = 1024;

    /// <summary>
    /// Maximum character length for bot chat responses sent to Minecraft.
    /// Responses longer than this are split into multiple in-game chat messages
    /// at sentence boundaries. A value &lt;= 0 disables splitting.
    /// Default: 500.
    /// </summary>
    public int ChatMaxResponseLength { get; init; } = 500;

    /// <summary>
    /// Distance (blocks) beyond which the bot ignores messages not directed at it by name.
    /// Implements the "closest agent responds" heuristic for multi-bot deployments. Default: 64.
    /// </summary>
    public double MaxResponseDistanceBlocks { get; init; } = 64.0;

    /// <summary>
    /// Sprint 54: whether the agent is allowed to execute Minecraft server commands
    /// (e.g. /give, /tp, /setblock) via chat. When false, the LLM is told it cannot
    /// use commands and the "command" intent is rejected.
    /// Sprint 58 (TSK-0319): changed default from true to false (safe-by-default).
    /// BREAKING CHANGE: set "CommandExecutionEnabled": true in Agent:Chat config to restore.
    /// </summary>
    public bool CommandExecutionEnabled { get; init; } = false;

    /// <summary>
    /// Sprint 57 (TSK-0303): Minecraft server commands the LLM must NEVER be told about
    /// or allowed to dispatch. Commands in this set are filtered OUT of the KNOWN COMMANDS
    /// section of the LLM system prompt. Case-insensitive; leading slash optional.
    /// When null or empty, no filtering is applied (all known commands are shown).
    /// </summary>
    public IReadOnlySet<string>? DeniedCommands { get; init; }

    /// <summary>
    /// Seconds after the bot last spoke during which any message is treated as a continuation
    /// of the conversation (directed at the bot). Default: 60.
    /// </summary>
    public int ConversationWindowSeconds { get; init; } = 60;

    /// <summary>
    /// Maximum number of chat turns (player + bot messages) retained in the
    /// conversation history buffer injected into the LLM system prompt.
    /// Sprint 52: increased from 5 to 30. Future: replace with character-length-based
    /// eviction (TSK-0169) so short messages don't prematurely evict context.
    /// Default: 30.
    /// </summary>
    public int ChatHistoryMaxTurns { get; init; } = 200;

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Resolved base URL, applying provider-specific defaults when LlmBaseUrl is empty.</summary>
    public string ResolvedBaseUrl => string.IsNullOrEmpty(LlmBaseUrl)
        ? LlmProvider.ToLowerInvariant() switch
        {
            "openai"         => "https://api.openai.com",
            "openrouter"     => "https://openrouter.ai/api",
            "deepseek"       => "https://api.deepseek.com",
            "github-copilot" => "https://api.githubcopilot.com",
            "anthropic"      => "https://api.anthropic.com",
            "gemini"         => "https://generativelanguage.googleapis.com",
            _                => "http://localhost:11434", // ollama
        }
        : LlmBaseUrl;
}
