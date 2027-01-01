namespace Agent.Planning;

using Agent.Core;
using Agent.Planning.Llm;
using System.Text.RegularExpressions;

/// <summary>
/// Deterministic pattern-matching chat interpreter. Parses in-game player messages
/// into <see cref="IntentDraft"/> values using regex and alias dictionaries.
///
/// This class is the fast-path fallback used by <see cref="LlmChatInterpreter"/> for
/// safe, zero-risk operations (cancel, status, inventory, help) and as the fallback
/// when the LLM provider is unavailable or rate-limited.
///
/// Sprint 35 P1-D: GatherRegex, BuildRegex, and CraftRegex match blocks removed.
/// TSK-0118: dead regex field definitions removed (TSK-0118). All gather/build/craft
/// intent is handled by LlmChatInterpreter → LLM → IntentDraft pipeline.
/// Item aliases consolidated in <see cref="AliasRegistry"/> (TSK-0099).
///
/// Sprint 39 P1-C: <see cref="InterpretAsync"/> return type changed to
/// <see cref="IntentDraft"/>? — null means "not addressed" (replaces NotAddressed enum value).
/// </summary>
public sealed class ChatInterpreter : IChatInterpreter
{
    // ── Regex field definitions ──────────────────────────────────────────────

    // TSK-0118: GatherRegex, BuildRegex, and CraftRegex removed — dead code since
    // Sprint 35 P1-D removed their match blocks from ParseIntent. All gather/build/craft
    // intent is handled by LlmChatInterpreter → LLM → IntentDraft pipeline.
    // Item alias dictionaries were consolidated into AliasRegistry (TSK-0099).
    // GoToRegex is preserved for deterministic coordinate navigation.

    /// <summary>Matches explicit coordinate navigation commands.</summary>
    private const int InventoryReportMaxItemTypes = 10;

    private static readonly Regex GoToRegex = new(
        @"\b(go\s+to|goto|move\s+to|walk\s+to|navigate\s+to|teleport\s+to|tp\s+to)\b\s+(?<x>-?\d{1,8})[, ]+(?<y>-?\d{1,5})[, ]+(?<z>-?\d{1,8})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ── State ─────────────────────────────────────────────────────────────────

    private readonly string _botName;
    private DateTimeOffset _lastBotSpoke = DateTimeOffset.MinValue;
    private readonly int _conversationWindowSeconds;
    private readonly double _maxResponseDistanceBlocks;

    // TSK-0105: compiled regex for whole-word bot name matching (avoids substring false positives)
    private Regex? _botNameRegex;

    // ── Constructor ───────────────────────────────────────────────────────────

    public ChatInterpreter(string botName, int conversationWindowSeconds = 60,
        double maxResponseDistanceBlocks = 64.0)
    {
        _botName = botName;
        _conversationWindowSeconds = conversationWindowSeconds;
        _maxResponseDistanceBlocks = maxResponseDistanceBlocks;
        if (!string.IsNullOrEmpty(botName))
            _botNameRegex = BuildBotNameRegex(botName);
    }

    /// <summary>
    /// Sprint 39 P1-C: convenience constructor that takes <see cref="ChatOptions"/>.
    /// Bot name is not stored here — it arrives via the <c>botName</c> parameter of
    /// <see cref="InterpretAsync"/> at call time.
    /// TSK-0103: also extracts MaxResponseDistanceBlocks for distance-based gating.
    /// </summary>
    public ChatInterpreter(ChatOptions opts)
        : this(string.Empty, opts.ConversationWindowSeconds, opts.MaxResponseDistanceBlocks) { }

    /// <summary>
    /// TSK-0105: Builds a compiled word-boundary regex for bot name matching.
    /// Uses \b word boundaries to prevent substring false positives
    /// (e.g. "Leo" won't match "helios").
    /// RegexOptions.IgnoreCase for case-insensitive matching.
    /// </summary>
    private static Regex BuildBotNameRegex(string botName)
    {
        var escaped = Regex.Escape(botName);
        return new Regex($@"\b{escaped}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
    }

    // ── IChatInterpreter ──────────────────────────────────────────────────────

    // Sprint 39 P1-C: returns IntentDraft? — null means the message is not addressed at this bot.
    public Task<IntentDraft?> InterpretAsync(
        string username, string message, string botName,
        int onlinePlayers, Position botPosition, Position? playerPosition,
        WorldState state, CancellationToken ct = default)
    {
        var directed = IsDirectedAtBot(message, botName, onlinePlayers, playerPosition, botPosition);
        if (!directed)
            return Task.FromResult<IntentDraft?>(null);

        if (IsDirectCommand(message, botName, @"how far(?: away)? are you(?: from me)?|how far am i from you", allowQuestion: true))
        {
            var answer = playerPosition is null ? "I cannot see your position right now." :
                $"About {Distance(botPosition, playerPosition):F0} blocks horizontally. I'm at ({botPosition.X}, {botPosition.Y}, {botPosition.Z}).";
            return Task.FromResult<IntentDraft?>(new IntentDraft("yes", "status", null, null, null, null, null, null, 1.0, null, answer));
        }
        if (IsDirectCommand(message, botName, @"are you (?:safe|sheltered|in shelter)(?: now)?|shelter status", allowQuestion: true))
            return Task.FromResult<IntentDraft?>(new IntentDraft("yes", "status", null, null, null, null, null, null,
                1.0, null, SurvivalStatus.Describe(state)));
        if (IsDirectCommand(message, botName,
            @"my pos(?:ition)?|position|where are we|(?:give|show|tell)(?: me)? (?:both|our)(?: exact)? (?:coords|coordinates|positions)(?: for us)?|(?:both|our)(?: exact)? (?:coords|coordinates|positions)(?: for us)?",
            allowQuestion:true))
        {
            var player = playerPosition is null ? "I can't see your position." :
                $"You're at ({playerPosition.X}, {playerPosition.Y}, {playerPosition.Z}).";
            return Task.FromResult<IntentDraft?>(new IntentDraft("yes","status",null,null,null,null,null,null,1,null,
                $"I'm at ({botPosition.X}, {botPosition.Y}, {botPosition.Z}). {player}"));
        }
        var pickaxe = Regex.Match(message.Trim(),
            $@"^(?:{Regex.Escape(botName)}[,!: ]+)?(?:please +)?(?:craft|make) +(?:(?:me +)?(?:a|an|one|1) +)?(?<tier>wood(?:en)?|stone|iron|diamond)[ _]+pickaxe[.! ]*$",
            RegexOptions.IgnoreCase);
        if (pickaxe.Success)
        {
            var tier = pickaxe.Groups["tier"].Value.ToLowerInvariant();
            if (tier == "wood") tier = "wooden";
            return Task.FromResult<IntentDraft?>(new IntentDraft("yes","craft",tier+"_pickaxe",null,1,null,null,null,
                1.0,null,$"I'll check supplies for a {tier} pickaxe."));
        }
        IntentDraft? result = ParseIntent(message, state, botName);
        return Task.FromResult<IntentDraft?>(result);
    }

    public void RecordBotSpoke() => _lastBotSpoke = DateTimeOffset.UtcNow;

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Determines whether this message is directed at the bot.
    /// Criteria (any of):
    ///   - Bot name appears in the message (whole-word match, TSK-0105)
    ///   - Only 1 player is online (must be talking to the bot)
    ///   - Bot spoke recently (within conversation window) — continuation heuristic
    ///
    /// TSK-0103: When none of the above apply, also checks distance gate:
    /// if the player is too far away, the message is not considered addressed.
    /// </summary>
    private bool IsDirectedAtBot(
        string message, string botName,
        int onlinePlayers, Position? playerPosition, Position botPosition)
    {
        // TSK-0105: whole-word match instead of substring Contains
        if (MatchesBotName(message, botName))
            return true;

        // Solo player — must be talking to the bot
        if (onlinePlayers <= 1)
            return true;

        // Conversation continuation window
        var elapsed = DateTimeOffset.UtcNow - _lastBotSpoke;
        if (elapsed.TotalSeconds <= _conversationWindowSeconds)
            return true;

        // TSK-0103: distance gate — if player is far away, not addressed
        if (playerPosition is not null
            && Distance(botPosition, playerPosition) > _maxResponseDistanceBlocks)
            return false;

        return false;
    }

    /// <summary>
    /// TSK-0105: Checks if the bot name appears as a whole word in the message.
    /// Uses a compiled word-boundary regex to avoid substring false positives.
    ///
    /// AUD-48-002: Uses the cached compiled regex (when available and matching)
    /// instead of creating a new regex on every call. When the bot name differs
    /// from the constructor parameter (e.g. via <see cref="InterpretAsync"/>'s
    /// <c>botName</c> override), falls back to inline <see cref="Regex.IsMatch"/>.
    /// </summary>
    private bool MatchesBotName(string message, string botName)
    {
        if (_botNameRegex is not null
            && string.Equals(_botName, botName, StringComparison.OrdinalIgnoreCase))
        {
            return _botNameRegex.IsMatch(message);
        }

        var escaped = Regex.Escape(botName);
        return Regex.IsMatch(message, $@"\b{escaped}\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Horizontal distance (X/Z only) between two positions.
    /// AUD-48-003: delegates to shared <see cref="ChatDistance.Horizontal"/> so
    /// deterministic and LLM chat paths use the same calculation.
    /// Vertical separation (Y) is intentionally excluded — it does not affect
    /// whether a player is within chat-hearing range in Minecraft.
    /// </summary>
    private static double Distance(Position a, Position b) =>
        ChatDistance.Horizontal(a, b);

    // Allows a greeting, the bot's name and "please" around the command, and nothing else.
    private static bool IsDirectCommand(string message, string? botName, string command, bool allowQuestion = false)
    {
        var self = string.IsNullOrEmpty(botName) ? "(?!)" : $"@?{Regex.Escape(botName)}";
        var end = allowQuestion ? "[.!? ]*" : "[.! ]*";
        return Regex.IsMatch(message.Trim(),
            $@"^(?:(?:hey|ok|okay)[,!]? +)?(?:{self}[,:!]? +)?(?:please +)?" +
            $@"(?:{command})(?:[, ]+please)?(?:[, ]+{self})?{end}$",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Core pattern-matching parser. Returns a <see cref="ChatInterpretation"/>
    /// for each recognized command category.
    ///
    /// Sprint 35 P1-D: GatherRegex, BuildRegex, and CraftRegex match blocks removed.
    /// All gather/build/craft intent is now handled by LlmChatInterpreter → LLM → IntentDraft.
    /// The alias dictionaries (ItemAliases, BlueprintAliases, CraftAliases) and resolver methods
    /// ChatInterpreter (pattern-only fallback) returns "clarify" so LlmChatInterpreter
    /// always routes these to the LLM.
    /// </summary>
    /// <summary>
    /// Core pattern-matching parser. Returns an <see cref="IntentDraft"/> for each
    /// recognised command category.
    ///
    /// Sprint 35 P1-D: GatherRegex, BuildRegex, and CraftRegex match blocks removed.
    /// TSK-0118: dead regex field definitions removed. All gather/build/craft intent
    /// is handled by LlmChatInterpreter → LLM → IntentDraft.
    ///
    /// Sprint 39 P1-C: return type changed from <see cref="ChatInterpretation"/> to
    /// <see cref="IntentDraft"/>. navigate/come-here uses null X/Y/Z to signal "follow player".
    /// </summary>
    private static IntentDraft ParseIntent(string message, WorldState state, string? botName = null)
    {
        // Shortcuts that skip the model only fire when the message is nothing but the command,
        // so questions like "how do I stop a creeper exploding?" still reach it.
        // Sprint 54 (TSK-0200): "enough" removed — too many false positives in everyday language.
        if (IsDirectCommand(message, botName,
            @"(?:stop|cancel|quit|abort|never ?mind)" +
            @"(?: +(?:it|that|this|now|everything|what(?:ever)? +you(?:['’]?re| +are) +doing" +
            @"|following(?: +me)?|(?:the +)?(?:build(?:ing)?|mining|gathering|crafting|patrol(?:ling)?|goal|task)))?"))
            return new IntentDraft("yes", "cancel",
                null, null, null, null, null, null,
                1.0, null, "Ok, stopping.");

        // TSK-0015: inventory report command
        // Sprint 54 (TSK-0210): enriched with goal context and suggestions.
        if (IsDirectCommand(message, botName,
            @"(?:(?:show|list|check)(?: +me)?(?: +your)? +)?(?:inventory|items)" +
            @"|what(?:['’]?s| +is) +in +your +inventory" +
            @"|what +do +you +have(?: +on +you| +in +your +inventory)?" +
            @"|what +are +you +carrying", allowQuestion: true))
        {
            var rankedInventory = state.Inventory
                .OrderByDescending(kv => kv.Value)
                .ToList();
            var omittedTypes = Math.Max(0, rankedInventory.Count - InventoryReportMaxItemTypes);
            var inv = rankedInventory.Count == 0
                ? "empty"
                : string.Join(", ", rankedInventory
                    .Take(InventoryReportMaxItemTypes)
                    .Select(kv => $"{kv.Value}x {kv.Key}"))
                  + (omittedTypes > 0 ? $", +{omittedTypes} more types" : "");
            var goal = state.Facts.TryGetValue("currentGoal", out var cg) && cg is string s
                && !s.Equals("idle", StringComparison.OrdinalIgnoreCase)
                ? $" (Working on: {s})" : "";
            var suggestion = state.Inventory.Count == 0
                ? " Try 'get wood' to start gathering."
                : "";
            return new IntentDraft("yes", "status",
                null, null, null, null, null, null,
                1.0, null, $"Inventory{goal}: {state.Facts.GetValueOrDefault("equipment")} Pack: {inv}.{suggestion}");
        }

        if (IsDirectCommand(message, botName,
            @"(?:(?:show|give)(?: +me)?(?: +a| +your)? +)?(?:status|report)(?: +report)?" +
            @"|what(?:['’]?re| +are) +you +(?:doing|up +to)(?: +(?:right +)?now)?", allowQuestion: true))
        {
            // Sprint 54 (TSK-0210): enriched status with build progress, inventory summary,
            // and contextual suggestions instead of raw dumps.
            var goalStatus = state.Facts.TryGetValue("currentGoal", out var cg2) && cg2 is string gs
                ? gs : "Idle";

            // Top 5 inventory items for quick context
            var topItems = state.Inventory.Count > 0
                ? string.Join(", ", state.Inventory
                    .OrderByDescending(kv => kv.Value)
                    .Take(5)
                    .Select(kv => $"{kv.Value}x {kv.Key}"))
                : "nothing";

            var statusMsg = goalStatus.Equals("Idle", StringComparison.OrdinalIgnoreCase)
                ? $"Idle. HP: {state.Health}/20, Food: {state.Food}/20. Carrying: {topItems}."
                : $"Working on: {goalStatus}. HP: {state.Health}/20, Food: {state.Food}/20. Carrying: {topItems}.";

            return new IntentDraft("yes", "status",
                null, null, null, null, null, null,
                1.0, null, statusMsg);
        }

        // Sprint 54 (TSK-0200): only match "help"/"commands"/"usage" when the message is
        // essentially JUST the command, optionally preceded/followed by the bot name or
        // a casual prefix. Prevents false positives when these words appear incidentally
        // in longer sentences. Multi-word "what can you do" is unrestricted.
        var namePattern = string.IsNullOrEmpty(botName) ? @"\S+" : Regex.Escape(botName);
        if (IsDirectCommand(message, botName, @"(?:eat|eat something|have some food)"))
            return new IntentDraft("yes", "consume", null, null, null, null, null, null,
                1.0, null, "I'll check my food.");
        if (IsDirectCommand(message, botName, @"(?:wield|hold|equip) (?:your |my |the )?(?:sword|weapon)s?(?: +\(this should be a tool\))?"))
            return new IntentDraft("yes", "equip_armor", null, null, null, null, null, null,
                1.0, null, "I'll wield my best sword.");
        if (IsDirectCommand(message, botName, @"(?:equip (?:your |my )?(?:armor|stuff|gear|sword)|(?:equip|wear|put on) (?:it|them)|put (?:it|them) on|(?:put on|wear) (?:your |my )?(?:armor|stuff|gear|sword)|(?:wield|hold|equip) (?:your |my |the )?(?:sword|weapon)s?)(?: and (?:equip )?(?:your |the )?sword)?(?: +\(this should be a tool\))?"))
            return new IntentDraft("yes", "equip_armor", null, null, null, null, null, null,
                1.0, null, "I'll equip my best available armor.");
        if (IsDirectCommand(message, botName, @"hide(?: here)?|shelter|(?:take|find|build) (?:a )?shelter(?: here)?"))
            return new IntentDraft("yes", "take_shelter", null, null, null, null, null, null,
                1.0, null, "I'll find or make shelter here.");
        if (Regex.IsMatch(message.Trim(), $@"^(?:{namePattern}[,:! ]+)?(?:please +)?(?:survive (?:the night|tonight)|take shelter for the night|shelter for the night)[.!? ]*$", RegexOptions.IgnoreCase))
            return new IntentDraft("yes", "survive_night", null, null, null, null, null, null,
                1.0, null, "I'll check the daylight and take shelter if it's getting dark.");
        if (Regex.IsMatch(message, $@"^(?:hey\s+|ok\s+)?(?:{namePattern}\s+)?(help|commands|usage)(?:\s+{namePattern})?\s*$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(message, @"\bwhat can you do\b", RegexOptions.IgnoreCase))
            return new IntentDraft("yes", "help",
                null, null, null, null, null, null,
                1.0, null,
                "Commands: 'get/mine <item> [n]', 'craft <item>', 'build <blueprint> [at X Y Z]', " +
                "'go to X Y Z', 'come here', 'follow me', 'patrol', 'stop', 'status', 'inventory', 'help'");

        // Sprint 54 (TSK-0203): "remember X is Y" / "recall X" — deterministic fast-path
        // for explicit memory commands. Conversation-path remembers are handled by the LLM.
        var rememberMatch = Regex.Match(message,
            $@"^(?:{namePattern}[,:! ]+)?(?:please +)?remember\s+(?:the\s+)?(?<key>.+?)\s+is\s+(?<value>.+?)(?:[.!]?\s*$)",
            RegexOptions.IgnoreCase);
        if (rememberMatch.Success)
        {
            var key = rememberMatch.Groups["key"].Value.Trim();
            var value = rememberMatch.Groups["value"].Value.Trim();
            return new IntentDraft("yes", "remember",
                key, null, null, null, null, null,
                1.0, null, $"Got it — I'll remember that {key} is {value}.");
        }

        if (Regex.IsMatch(message, $@"^(?:{namePattern}[,:! ]+)?(?:please +)?(?:patrol(?: the area| around here)?|explore nearby|do your own thing)[.!? ]*$", RegexOptions.IgnoreCase))
            return new IntentDraft("yes", "patrol", null, null, null, null, null, null,
                1.0, null, "I'll patrol nearby. Say stop when you want me to stay put.");

        if (IsDirectCommand(message,botName,@"(?:dig your way out|get (?:yourself )?out(?: of (?:that|the|this) (?:hole|shelter))?|leave (?:the |your )?shelter)"))
            return new IntentDraft("yes","navigate",null,null,null,null,null,null,1,null,
                "I'll try to get out and come to you.");

        if (IsDirectCommand(message, botName, @"resume(?: your task)?"))
            return new IntentDraft("yes","resume",null,null,null,null,null,null,1,null,"Checking for paused work.");
        var recover = IsDirectCommand(message,botName,@"(?:come |go )?(?:get|recover|retrieve|pick up) (?:your |the )?(?:stuff|tuff|items|drops|gear)(?: back)?|go back to (?:where you died|your death spot)");
        if (recover || IsDirectCommand(message,botName,@"(?:go|come|return) (?:back )?to (?:the |your )?(?:original |last )?(?:build site|build area|area you wer[e]? building|house site)"))
        {
            var key = recover ? "deathSite" : "buildSite";
            if (state.Facts.GetValueOrDefault(key) is not Position site)
                return new IntentDraft("yes","status",null,null,null,null,null,null,1,null,
                    recover ? "I have no recorded death location." : "I have no recorded build site.");
            return new IntentDraft("yes","navigate",key,null,null,site.X,site.Y,site.Z,1,null,
                $"I'll try to reach ({site.X},{site.Y},{site.Z})" + (recover ? " and collect remaining drops." : "."));
        }

        // A rendezvous ends on arrival. Following stays active as the player moves.
        if (IsDirectCommand(message, botName,
            @"(?:follow me|stick with me|stay with me|tag along|keep up with me)(?: +now)?"))
            return new IntentDraft("yes", "navigate", "follow_player", null, null, null, null, null,
                1.0, null, "I'll follow you.");

        if (IsDirectCommand(message, botName, @"(?:come here|come ehre|come over here|come to me)(?: +now)?"))
            return new IntentDraft("yes", "navigate", null, null, null, null, null, null,
                1.0, null, "On my way!");

        var goTo = GoToRegex.Match(message);
        if (goTo.Success)
        {
            var x = int.Parse(goTo.Groups["x"].Value);
            var y = int.Parse(goTo.Groups["y"].Value);
            var z = int.Parse(goTo.Groups["z"].Value);
            return new IntentDraft("yes", "navigate",
                null, null, null, x, y, z,
                1.0, null, $"Heading to ({x},{y},{z}).");
        }

        // Sprint 35 P1-D: GatherRegex, BuildRegex, and CraftRegex match blocks removed.
        // All gather/build/craft intent is handled by LlmChatInterpreter → LLM → IntentDraft.
        // The alias dictionaries (ItemAliases, BlueprintAliases, CraftAliases) and resolver methods
        // are preserved for use by LlmChatInterpreter's item normalization in Sprint 36.
        // ChatInterpreter (pattern-only fallback) returns "clarify" so LlmChatInterpreter
        // always routes these to the LLM.

        return new IntentDraft("yes", "clarify",
            null, null, null, null, null, null,
            0.5, null, "Didn't catch that. Say 'help' for commands.");
    }

    // ── Item / blueprint resolution helpers ───────────────────────────────────

    /// <summary>
    /// Resolves a raw item token to a canonical Minecraft item ID.
    /// Checks <see cref="AliasRegistry.ItemAliases"/> first, then returns the token as-is
    /// (lowercased, spaces → underscores).
    /// </summary>
    public static string ResolveItem(string raw)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        if (AliasRegistry.ItemAliases.TryGetValue(normalized, out var alias))
            return alias;
        return normalized.Replace(' ', '_');
    }

    /// <summary>
    /// Resolves a raw blueprint token to a canonical blueprint ID.
    /// Checks <see cref="AliasRegistry.BlueprintAliases"/> first, then returns the token
    /// as-is (lowercased, spaces → hyphens).
    /// </summary>
    public static string ResolveBlueprint(string raw)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        if (AliasRegistry.BlueprintAliases.TryGetValue(normalized, out var alias))
            return alias;
        return normalized.Replace(' ', '-');
    }

    /// <summary>
    /// Resolves a raw craft item token to a canonical Minecraft item ID.
    /// Checks <see cref="AliasRegistry.CraftAliases"/> first, then falls back to
    /// <see cref="ResolveItem"/>.
    /// </summary>
    public static string ResolveCraftItem(string raw)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        if (AliasRegistry.CraftAliases.TryGetValue(normalized, out var alias))
            return alias;
        return ResolveItem(raw);
    }
}
