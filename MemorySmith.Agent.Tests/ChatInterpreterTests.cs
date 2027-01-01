using Agent.Core;
using Agent.Planning;
using Agent.Planning.Llm;

namespace MemorySmith.Agent.Tests;

/// <summary>
/// Sprint 39 P1-C: assertions updated from ChatInterpretation to IntentDraft.
///   - null return  = not addressed  (was IntentType.NotAddressed)
///   - .Intent      = semantic intent string (was .IntentType enum)
///   - .Response    = in-game reply text (unchanged)
///   - .X/.Y/.Z     = navigate coords (was GoalParameters dict)
///   - Gather/Build tests updated: ChatInterpreter no longer handles them
///     (Sprint 35 P1-D) — those messages now return "clarify" from the
///     pattern-only fallback so LlmChatInterpreter routes them to the LLM.
/// </summary>
[TestFixture]
[Description("ChatInterpreter: directed-at-bot heuristics, intent parsing, aliases, response generation")]
public sealed class ChatInterpreterTests
{
    private const string BotName = "AgentBot";
    private static readonly Position BotPos    = new(0, 64, 0);
    private static readonly Position PlayerPos = new(5, 64, 5);
    private static readonly Position FarPlayerPos = new(200, 64, 200);
    private static readonly WorldState Empty   = new();

    private static readonly ChatOptions Opts = new()
    {
        MaxMessageLength          = 1024,
        MaxResponseDistanceBlocks = 64.0,
        ConversationWindowSeconds = 60,
    };

    private static Task<IntentDraft?> Interpret(ChatInterpreter interp,
        string message, int onlinePlayers = 1, WorldState? state = null,
        Position? playerPos = null) =>
        interp.InterpretAsync("Player1", message, BotName, onlinePlayers,
            BotPos, playerPos ?? PlayerPos, state ?? Empty);

    // ── IsDirectedAtBot ───────────────────────────────────────────────────────

    [Test]
    public async Task SafetyReportSeparatesEnclosureFromThreatsAndLowHealth()
    {
        var state = Empty.With(b => b.SetHealth(4).SetFood(17)
            .SetFact("timeOfDay","night",FactSource.Observed)
            .SetFact("currentGoal","SurviveNight",FactSource.Observed)
            .SetFact("inShelter","True",FactSource.Observed)
            .SetFact("nearbyHostiles","slime",FactSource.Observed));
        var result = await Interpret(new ChatInterpreter(Opts), "Are you safe now?", state:state);
        Assert.That(result?.Response, Does.Contain("inside a sealed refuge").And.Contain("4/20")
            .And.Contain("food to heal").And.Contain("Hostiles nearby").And.Contain("until morning"));
        var context = ChatContext.Build("Leo","Are you safe now? What do you still need, and when should you leave?",
            BotPos,PlayerPos,state,1,null,null,false);
        Assert.That(context, Does.Contain(result!.Response!).And.Not.Contain("ten dirt"));
    }

    [TestCase("AgentBot, hide")]
    [TestCase("AgentBot shelter")]
    [TestCase("AgentBot, take shelter")]
    public async Task ShelterRequestsUseDirectIntent(string message)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result?.Intent, Is.EqualTo("take_shelter"));
    }

    [TestCase("come get your stuff","deathSite")]
    [TestCase("get your tuff","deathSite")]
    [TestCase("go back to the original area you wer building","buildSite")]
    public async Task RoutesToKnownSiteInsteadOfSpeaker(string message,string key)
    {
        var state = new WorldState { Facts = { [key] = new Position(120,4,199) } };
        var result = await Interpret(new ChatInterpreter(Opts),message,state:state);
        Assert.That((result?.Intent,result?.X,result?.Y,result?.Z), Is.EqualTo(("navigate",120,4,199)));
        Assert.That((await Interpret(new ChatInterpreter(Opts),message))?.Intent,Is.EqualTo("status"));
    }

    [Test]
    public void FeedbackRemainsSeparateFromActionableChat()
    {
        var h = new ChatHistory();
        h.Record("Luke","hello");
        h.Record("Luke","[DEBUG] dig here");
        Assert.That(h.Feedback("Luke"),Is.EqualTo("dig here"));
        Assert.That(h.Feedback("Alice"),Is.Null);
        Assert.That(h.LastMessage("Luke"),Is.EqualTo("hello"));
    }

    [TestCase("equip stuff", "equip_armor")]
    [TestCase("Equip your stuff (this should be a tool)", "equip_armor")]
    [TestCase("come ehre","navigate")]
    [TestCase("my pos?","status")]
    [TestCase("AgentBot, eat", "consume")]
    [TestCase("AgentBot, equip armor", "equip_armor")]
    [TestCase("wear it", "equip_armor")]
    [TestCase("put it on", "equip_armor")]
    [TestCase("AgentBot, put them on", "equip_armor")]
    public async Task SurvivalEquipmentRequestsUseDirectIntent(string message, string intent)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result?.Intent, Is.EqualTo(intent));
    }

    [TestCase("AgentBot, wield your sword", "I'll wield my best sword.")]
    [TestCase("hold my weapon", "I'll wield my best sword.")]
    [TestCase("wear it", "I'll equip my best available armor.")]
    public async Task WieldRequestsReplyWithTheirOwnAction(string message, string reply)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result?.Intent, Is.EqualTo("equip_armor"));
        Assert.That(result?.Response, Is.EqualTo(reply));
    }

    [TestCase("AgentBot, craft a wooden pickaxe","wooden_pickaxe")]
    [TestCase("make me a stone pickaxe","stone_pickaxe")]
    [TestCase("craft 1 iron_pickaxe","iron_pickaxe")]
    public async Task CraftPickaxeCarriesItem(string message,string id)
    {
        var intent=await Interpret(new ChatInterpreter(Opts),message);
        Assert.That(intent?.Intent,Is.EqualTo("craft"));
        Assert.That(intent?.Item,Is.EqualTo(id));
    }

    [Test]
    public async Task SoloPlayer_AlwaysAddressed()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "hello", onlinePlayers: 1);
        Assert.That(result, Is.Not.Null, "Solo player should always be addressed.");
    }

    [Test]
    public async Task MultiPlayer_NotAddressedWithoutName()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "let's go mining", onlinePlayers: 3, playerPos: FarPlayerPos);
        Assert.That(result, Is.Null, "Multi-player message not mentioning bot name should not be addressed.");
    }

    [Test]
    public async Task MultiPlayer_AddressedWhenStartsWithBotName()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "AgentBot get me wood", onlinePlayers: 3);
        Assert.That(result, Is.Not.Null, "Message mentioning bot name should be addressed.");
    }

    [Test]
    public async Task MultiPlayer_AddressedAfterBotSpokeRecently()
    {
        var interp = new ChatInterpreter(Opts);
        interp.RecordBotSpoke();
        var result = await Interpret(interp, "thanks", onlinePlayers: 2);
        Assert.That(result, Is.Not.Null, "Continuation message within window should be addressed.");
    }

    // ── Gather (now routes to LLM via clarify fallback) ──────────────────────
    // Sprint 35 P1-D removed gather/build/craft from ChatInterpreter.
    // ChatInterpreter returns "clarify" so LlmChatInterpreter routes them to the LLM.

    [Test]
    public async Task Gather_WoodAlias_ReturnsClarify()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "get me some wood");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("clarify"),
            "Gather commands fall through to 'clarify' so LlmChatInterpreter routes them to the LLM.");
    }

    [Test]
    public async Task Gather_WithCount_ReturnsClarify()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "gather 64 cobblestone");
        Assert.That(result!.Intent, Is.EqualTo("clarify"),
            "Count-qualified gather also falls through to LLM path.");
    }

    [Test]
    public async Task Build_HouseAlias_ReturnsClarify()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "build a house");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("clarify"),
            "Build commands fall through to LLM path since Sprint 35 P1-D.");
    }

    // ── Cancel ────────────────────────────────────────────────────────────────

    [Test]
    public async Task Cancel_StopKeyword()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "stop");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("cancel"));
        Assert.That(result.Response, Is.Not.Empty);
    }

    [Test]
    public async Task Cancel_QuitKeyword()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "quit what you're doing");
        Assert.That(result!.Intent, Is.EqualTo("cancel"));
    }

    [TestCase("AgentBot, stop!")]
    [TestCase("please stop following me")]
    [TestCase("ok cancel the build")]
    [TestCase("never mind AgentBot")]
    public async Task Cancel_DirectCommandForms(string message)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result!.Intent, Is.EqualTo("cancel"));
    }

    [TestCase("how do I stop a creeper exploding?")]
    [TestCase("don't stop")]
    [TestCase("can you cancel out poison with milk?")]
    [TestCase("stop by the village and get bread")]
    public async Task Cancel_WordInsideASentenceIsLeftToTheModel(string message)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result!.Intent, Is.Not.EqualTo("cancel"));
    }

    [TestCase("follow me")]
    [TestCase("AgentBot, come here please")]
    [TestCase("what do you have?")]
    [TestCase("show me your inventory")]
    [TestCase("status report")]
    [TestCase("hey AgentBot what are you up to?")]
    public async Task Shortcut_DirectCommandForms(string message)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result!.Intent, Is.EqualTo("navigate").Or.EqualTo("status"));
    }

    [Test]
    public async Task InventoryReport_ListsLowCountItemsAndNamesOmittedTypes()
    {
        var inventory = new Dictionary<string, int>();
        for (var i = 0; i < 11; i++) inventory[$"block_{i}"] = 20 + i;
        inventory["wooden_shovel"] = 1;
        var state = new WorldState { Inventory = inventory };

        var result = await Interpret(new ChatInterpreter(Opts), "show me your inventory", state: state);

        Assert.That(result!.Response, Does.Not.Contain("wooden_shovel").And.Contain("+2 more types"));
        var tenTypesOnly = await Interpret(new ChatInterpreter(Opts), "show me your inventory",
            state: new WorldState { Inventory = new Dictionary<string, int>(inventory.Where(kv => kv.Key != "block_0" && kv.Key != "wooden_shovel")) });
        Assert.That(tenTypesOnly!.Response, Does.Not.Contain("more types"));
    }

    [TestCase("will a wolf follow me?")]
    [TestCase("do cats come to me if I hold fish?")]
    [TestCase("what items do pandas drop?")]
    [TestCase("what do you have to do to tame a parrot?")]
    [TestCase("how does a trial spawner report progress?")]
    public async Task Shortcut_WordsInsideAQuestionAreLeftToTheModel(string message)
    {
        var result = await Interpret(new ChatInterpreter(Opts), message);
        Assert.That(result!.Intent, Is.EqualTo("clarify"));
    }

    // ── Status ────────────────────────────────────────────────────────────────

    [Test]
    public async Task Status_WhatAreYouDoing()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "what are you doing?");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("status"));
        Assert.That(result.Response, Is.Not.Empty);
    }

    // ── Help ──────────────────────────────────────────────────────────────────

    [Test]
    public async Task Help_ListsCommands()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "help");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("help"));
        Assert.That(result.Response, Does.Contain("gather").Or.Contain("get").IgnoreCase);
    }

    // ── Navigation ────────────────────────────────────────────────────────────

    [Test]
    public async Task Navigate_GoToCoords()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "go to 100 64 200");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("navigate"));
        Assert.That(result.X, Is.EqualTo(100));
        Assert.That(result.Y, Is.EqualTo(64));
        Assert.That(result.Z, Is.EqualTo(200));
    }

    [Test]
    public async Task Navigate_ComeHere()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "come here");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("navigate"));
        // null X/Y/Z signals "follow player" to HandleChatEventAsync
        Assert.That(result.X, Is.Null);
        Assert.That(result.Y, Is.Null);
        Assert.That(result.Z, Is.Null);
    }

    // ── Unknown / clarify ─────────────────────────────────────────────────────

    [Test]
    public async Task Unknown_ReturnsUnknownWithResponse()
    {
        var interp = new ChatInterpreter(Opts);
        var result = await Interpret(interp, "asdfghjkl qwerty");
        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Intent, Is.EqualTo("clarify"));
        Assert.That(result.Response, Is.Not.Empty);
    }

    // ── Max length truncation ─────────────────────────────────────────────────

    [Test]
    public async Task LongMessage_DoesNotThrow()
    {
        var shortOpts = Opts with { MaxMessageLength = 5 };
        var interp    = new ChatInterpreter(shortOpts);
        // 200-char message — solo player so always addressed; result may be clarify
        var result = await interp.InterpretAsync(
            "Player1", new string('x', 200), BotName, 1, BotPos, PlayerPos, Empty);
        Assert.That(result, Is.Not.Null);
    }
}
