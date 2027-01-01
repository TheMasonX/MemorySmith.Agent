using Agent.Core;
using Agent.Planning;
using Agent.Planning.Llm;
using Agent.Tools;

namespace MemorySmith.Agent.Tests;

[TestFixture]
[Description("Cube area scan: ASCII rendering, chat summary, and deterministic routing of surroundings questions.")]
public sealed class AreaScanTests
{
    private static readonly Position Center = new(0, 64, 0);

    [Test]
    public void Render_PlacesBotAtCenterAndBlockAtOffsetInCorrectRowAndColumn()
    {
        // One oak log one block east (+X) and one block up (+Y) from the bot.
        var blocks = new[] { new AreaBlock(1, 65, 0, "oak_log") };

        var lines = AreaScanRenderer.Render(Center, 1, blocks).Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

        var topHeader = Array.IndexOf(lines, "y=65");
        var bottomHeader = Array.IndexOf(lines, "y=64 (your level)");
        Assert.That(topHeader, Is.GreaterThanOrEqualTo(0), "Top layer header should be present.");
        Assert.That(lines[topHeader + 2], Is.EqualTo("..O"), "Block at +X,+Y sits in the middle row, east column of the top layer.");
        Assert.That(lines[bottomHeader + 2], Is.EqualTo(".@."), "Bot cell sits in the middle row, middle column of its layer.");
    }

    [Test]
    public void Render_LegendNamesEachBlockKindWithItsSymbol()
    {
        var blocks = new[] { new AreaBlock(0, 64, 1, "oak_log"), new AreaBlock(0, 63, 0, "stone") };

        var legend = AreaScanRenderer.Render(Center, 1, blocks).Split('\n').Last(line => line.StartsWith("Legend:", StringComparison.Ordinal));

        Assert.That(legend, Does.Contain("@ you").And.Contain("oak_log").And.Contain("stone"));
    }

    [Test]
    public void Summarize_EmptyScanReportsOnlyAir()
    {
        var summary = AreaScanRenderer.Summarize(Center, 3, []);

        Assert.That(summary, Does.Contain("only air").And.Contain("7x7x7"));
    }

    [Test]
    public void Summarize_ReportsNearestPositionOfMostCommonKind()
    {
        var blocks = new[]
        {
            new AreaBlock(5, 64, 0, "oak_log"),
            new AreaBlock(2, 64, 0, "oak_log"),
            new AreaBlock(0, 60, 0, "stone"),
        };

        var summary = AreaScanRenderer.Summarize(Center, 6, blocks);

        Assert.That(summary, Does.Contain("2 oak_log (nearest 2 away at 2, 64, 0)"));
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
    public async Task ScanAreaTool_SendsWireActionWithClampedRadius()
    {
        var adapter = new MockWorldAdapter();
        var tool = new ScanAreaTool(adapter);
        using var args = System.Text.Json.JsonDocument.Parse("""{"radius": 50}""");

        var result = await tool.ExecuteAsync(args.RootElement);

        Assert.That(result.Success, Is.True);
        var sent = adapter.SentActions.Single();
        Assert.That(sent.Tool, Is.EqualTo(ActionProtocol.ScanArea));
        Assert.That(sent.Arguments["radius"], Is.EqualTo(ScanAreaTool.MaxRadius));
    }

    [Test]
    public void ChatMessages_SplitsIntoSummaryLayersAndLegend()
    {
        var messages = AreaScanRenderer.ChatMessages(Center, 1, []);

        Assert.That(messages, Has.Count.EqualTo(1 + 3 + 1));
        Assert.That(messages[1], Does.StartWith("y=65:"));
        Assert.That(messages[^1], Does.StartWith("Legend:"));
    }
}
