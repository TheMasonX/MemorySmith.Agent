using Agent.Core;
using Agent.Planning;
using Agent.Planning.Llm;
using Agent.Tools;

namespace MemorySmith.Agent.Tests;

[TestFixture]
[Description("Box area scan: ASCII rendering, chat summary, dropped items, and deterministic routing of surroundings questions.")]
public sealed class AreaScanTests
{
    private static readonly Position Center = new(0, 64, 0);

    [Test]
    public void Render_PlacesBotAtCenterAndBlockAtOffsetInCorrectRowAndColumn()
    {
        // One oak log one block east (+X) and one block up (+Y) from the bot.
        var blocks = new[] { new AreaBlock(1, 65, 0, "oak_log") };

        var lines = AreaScanRenderer.Render(Center, 1, 1, 1, blocks, []).Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        var topHeader = Array.IndexOf(lines, "y=65");
        var bottomHeader = Array.IndexOf(lines, "y=64 (your level)");
        Assert.That(topHeader, Is.GreaterThanOrEqualTo(0), "Top layer header should be present.");
        Assert.That(lines[topHeader + 2], Is.EqualTo("..O"), "Block at +X,+Y sits in the middle row, east column of the top layer.");
        Assert.That(lines[bottomHeader + 2], Is.EqualTo(".@."), "Bot cell sits in the middle row, middle column of its layer.");
    }

    [Test]
    public void Render_AnisotropicBox_UsesPerAxisExtentsAndMarksDroppedItems()
    {
        // Wide horizontal, flat vertical: 5 columns (rx=2), 3 rows (rz=1), a single layer (ry=0).
        var items = new[] { new AreaItem(2, 64, 0, "cobblestone", 3) };

        var lines = AreaScanRenderer.Render(Center, 2, 0, 1, [], items).Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        var layerHeader = Array.IndexOf(lines, "y=64 (your level)");
        Assert.That(layerHeader, Is.GreaterThanOrEqualTo(0));
        Assert.That(lines[layerHeader + 1], Is.EqualTo("....."), "Row north of the bot is five columns wide.");
        Assert.That(lines[layerHeader + 2], Is.EqualTo("..@.*"), "Dropped item two blocks east shows as '*'.");
        Assert.That(string.Join("\n", lines), Does.Contain("* dropped item"));
    }

    [Test]
    public void Render_LegendNamesEachBlockKindWithItsSymbol()
    {
        var blocks = new[] { new AreaBlock(0, 64, 1, "oak_log"), new AreaBlock(0, 63, 0, "stone") };

        var legend = AreaScanRenderer.Render(Center, 1, 1, 1, blocks, []).Split('\n').Last(line => line.StartsWith("Legend:", StringComparison.Ordinal));

        Assert.That(legend, Does.Contain("@ you").And.Contain("oak_log").And.Contain("stone"));
    }

    [Test]
    public void Summarize_EmptyScanReportsOnlyAir()
    {
        var summary = AreaScanRenderer.Summarize(Center, 3, 3, 3, [], []);

        Assert.That(summary, Does.Contain("only air").And.Contain("7x7x7"));
    }

    [Test]
    public void Summarize_ReportsNearestPositionOfMostCommonKindAndDroppedItems()
    {
        var blocks = new[]
        {
            new AreaBlock(5, 64, 0, "oak_log"),
            new AreaBlock(2, 64, 0, "oak_log"),
            new AreaBlock(0, 60, 0, "stone"),
        };
        var items = new[] { new AreaItem(1, 64, 1, "stone", 2) };

        var summary = AreaScanRenderer.Summarize(Center, 6, 3, 6, blocks, items);

        Assert.That(summary, Does.Contain("2 oak_log (nearest 2 away at 2, 64, 0)"));
        Assert.That(summary, Does.Contain("Dropped items: 2 stone."));
    }

    [Test]
    public async Task AreaQuestion_RoutesToScanWithoutLlmOrWikiLookup()
    {
        var options = new ChatOptions { LlmEnabled = false, PlayerCooldownSeconds = 0, GlobalPerMinuteMax = 100, MaxMessageLength = 1024, MaxResponseDistanceBlocks = 64.0 };
        var interpreter = new LlmChatInterpreter(new NullLlmProvider(), new ChatInterpreter(options),
            new ChatRateLimiter(options), options);

        foreach (var message in new[] { "Leo, what blocks are around?", "Leo, any oak nearby?", "Leo, ascii of the area" })
        {
            var draft = await interpreter.InterpretAsync("Alex", message, "Leo", 1, Center, new Position(2, 64, 2), new WorldState());

            Assert.That(draft?.Intent, Is.EqualTo("scan_area"), message);
        }
    }

    [Test]
    public void Reply_NamesEachDroppedItemKindWithNearestPosition()
    {
        var items = new[]
        {
            new AreaItem(103, 4, 167, "cobblestone", 1),
            new AreaItem(101, 4, 168, "cobblestone", 1),
            new AreaItem(110, 4, 170, "creeper_spawn_egg", 1),
        };

        var reply = AreaScanRenderer.Reply(Center, items);

        Assert.That(reply, Does.Contain("2 cobblestone at (101, 4, 168)"));
        Assert.That(reply, Does.Contain("1 creeper_spawn_egg at (110, 4, 170)"));
    }

    [Test]
    public void Reply_WithoutItemsSaysNothingIsInRange()
    {
        var reply = AreaScanRenderer.Reply(Center, Array.Empty<AreaItem>());

        Assert.That(reply, Does.Contain("don't see any dropped items"));
    }

    [Test]
    public async Task ItemSurroundingsQuestions_RouteToScanNotWiki()
    {
        var options = new ChatOptions { LlmEnabled = false, PlayerCooldownSeconds = 0, GlobalPerMinuteMax = 100, MaxMessageLength = 1024, MaxResponseDistanceBlocks = 64.0 };
        var interpreter = new LlmChatInterpreter(new NullLlmProvider(), new ChatInterpreter(options),
            new ChatRateLimiter(options), options);

        foreach (var message in new[]
                 {
                     "Leo, is there anything on the ground near you?",
                     "Leo, look around for dropped items",
                     "Leo, do you see any drops nearby?",
                 })
        {
            var draft = await interpreter.InterpretAsync("Alex", message, "Leo", 1, Center, new Position(2, 64, 2), new WorldState());

            Assert.That(draft?.Intent, Is.EqualTo("scan_area"), message);
        }
    }

    [Test]
    public async Task DropAndPickUpRequests_RouteWithoutLlm()
    {
        var options = new ChatOptions { LlmEnabled = false, PlayerCooldownSeconds = 0, GlobalPerMinuteMax = 100, MaxMessageLength = 1024, MaxResponseDistanceBlocks = 64.0 };
        var interpreter = new LlmChatInterpreter(new NullLlmProvider(), new ChatInterpreter(options),
            new ChatRateLimiter(options), options);

        var drop = await interpreter.InterpretAsync("Alex", "Leo, drop 3 oak logs", "Leo", 1, Center, new Position(2, 64, 2), new WorldState());
        Assert.That(drop?.Intent, Is.EqualTo("drop_item"));
        Assert.That(drop?.Item, Is.EqualTo("oak_log"));
        Assert.That(drop?.Count, Is.EqualTo(3));

        var pickUp = await interpreter.InterpretAsync("Alex", "Leo, pick up the dropped items", "Leo", 1, Center, new Position(2, 64, 2), new WorldState());
        Assert.That(pickUp?.Intent, Is.EqualTo("pick_up_item"));
    }

    [Test]
    public async Task DropAndPickUpPhrasesThatAreNotItems_DoNotRouteToDropOrPickUp()
    {
        var options = new ChatOptions { LlmEnabled = false, PlayerCooldownSeconds = 0, GlobalPerMinuteMax = 100, MaxMessageLength = 1024, MaxResponseDistanceBlocks = 64.0 };
        var interpreter = new LlmChatInterpreter(new NullLlmProvider(), new ChatInterpreter(options),
            new ChatRateLimiter(options), options);

        foreach (var message in new[] { "Leo, drop by the house", "Leo, pick up your stuff" })
        {
            var draft = await interpreter.InterpretAsync("Alex", message, "Leo", 1, Center, new Position(2, 64, 2), new WorldState());

            Assert.That(draft?.Intent, Is.Not.EqualTo("drop_item"), message);
            Assert.That(draft?.Intent, Is.Not.EqualTo("pick_up_item"), message);
        }
    }

    [Test]
    public async Task ScanAreaTool_SendsWireActionWithClampedPerAxisExtentsAndOffsets()
    {
        var adapter = new MockWorldAdapter();
        var tool = new ScanAreaTool(adapter);
        using var args = System.Text.Json.JsonDocument.Parse("""{"rx": 50, "ry": 50, "rz": 2, "ahead": -99, "up": 4}""");

        var result = await tool.ExecuteAsync(args.RootElement);

        Assert.That(result.Success, Is.True);
        var sent = adapter.SentActions.Single();
        Assert.That(sent.Tool, Is.EqualTo(ActionProtocol.ScanArea));
        Assert.That(sent.Arguments["rx"], Is.EqualTo(ScanAreaTool.MaxHorizontalRadius));
        Assert.That(sent.Arguments["ry"], Is.EqualTo(ScanAreaTool.MaxVerticalRadius));
        Assert.That(sent.Arguments["rz"], Is.EqualTo(2));
        Assert.That(sent.Arguments["ahead"], Is.EqualTo(-ScanAreaTool.MaxOffset));
        Assert.That(sent.Arguments["up"], Is.EqualTo(4));
    }

    [Test]
    public void ItemDropped_DecrementsInventoryAndLeavesWorldFactOnly()
    {
        var state = new WorldState().With(b => b.AddInventoryItem("oak_log", 5));

        var projected = new WorldStateProjector().Apply(state, new ItemDroppedEvent("oak_log", 2, new Position(1, 64, 1), "c1", DateTimeOffset.UtcNow));

        Assert.That(projected.Inventory["oak_log"], Is.EqualTo(3));
    }
}
