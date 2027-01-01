using System.Reflection;
using System.Text.Json;
using Agent.Planning;
using WebUI.Blazor;

namespace MemorySmith.Agent.Tests;

/// <summary>Regressions for the msa-quick-wins-handoff audit findings.</summary>
[TestFixture]
public sealed class QuickWinsTests
{
    private static readonly HashSet<string> Denied =
        new(StringComparer.OrdinalIgnoreCase) { "/op", "/teleport", "/experience", "/clear" };

    private static readonly HashSet<string> CreativeAllowed =
        new(StringComparer.OrdinalIgnoreCase) { "/summon", "/weather" };

    [TestCase("/op Bob")]
    [TestCase("/op\tBob")]
    [TestCase("/OP  Bob")]
    [TestCase("/minecraft:op Bob")]
    [TestCase("/tp Bob 0 0 0")]
    [TestCase("/xp add Bob 5")]
    [TestCase("/time set day\n/op Bob")]
    public void CommandPolicy_DeniesBypassAttempts(string command) =>
        Assert.That(CommandPolicy.IsDenied(command, Denied), Is.True);

    [TestCase("/give @s oak_log 3")]
    [TestCase("/time set day")]
    public void CommandPolicy_AllowsOtherCommands(string command) =>
        Assert.That(CommandPolicy.IsDenied(command, Denied), Is.False);

    [TestCase("/summon lightning_bolt ~ ~ ~", true)]
    [TestCase("/weather thunder", true)]
    [TestCase("/op Bob", false)]
    [TestCase("/summon zombie\n/op Bob", false)]
    public void CommandPolicy_CreativeAllowlistIsSourcedFromConfig(string command, bool allowed) =>
        Assert.That(CommandPolicy.IsCreativeAllowed(command, CreativeAllowed), Is.EqualTo(allowed));

    [Test]
    public void ParseCommandString_RejectsOverflowingCountInsteadOfThrowing() =>
        Assert.That(IntentManager.ParseCommandString("gather 3000000000 oak_log"), Is.Null);

    [Test]
    public void ParseDecision_AsksForClarification_WhenTruncatedReplyHasLowConfidence()
    {
        var draft = ParseDecision(
            """{"addressed":"yes","intent":"gather","item":"oak_log","confidence":0.2,"clarificationQuestion":"Which wood?","resp""");

        Assert.That((draft!.Intent, draft.Response), Is.EqualTo(("clarify", "Which wood?")));
    }

    [Test]
    public void ParseDecision_KeepsIntent_WhenCountIsNotAWholeNumber()
    {
        var draft = ParseDecision("""{"addressed":"yes","intent":"gather","item":"oak_log","count":2.5}""");

        Assert.That((draft!.Intent, draft.Count), Is.EqualTo(("gather", (int?)null)));
    }

    [Test]
    public void ParseDecision_HonorsExplicitDropIntent_WhenModelContradictsItselfWithAddressedNo()
    {
        var draft = ParseDecision("""{"addressed":"no","intent":"drop_item","item":"cobblestone","count":2}""");

        Assert.That((draft!.Intent, draft.Item, draft.Count), Is.EqualTo(("drop_item", "cobblestone", 2)));
    }

    [Test]
    public void ParseDecision_IgnoresChatter_WhenModelSaysNotAddressed()
    {
        Assert.That(ParseDecision("""{"addressed":"no","intent":"conversation","response":"hi"}"""), Is.Null);
    }

    [Test]
    public void PredictPlace_UsesBlockArgument_WhenMaterialIsAbsent()
    {
        var model = new WorldModel();
        model.Observe(Observation(food: 20, new() { ["stone"] = 2 }));

        var prediction = model.Predict("PlaceBlock", new Dictionary<string, object?> { ["block"] = "stone" });

        Assert.That(prediction.PredictedInventory["stone"], Is.EqualTo(1));
    }

    [Test]
    public void Predict_NeverReturnsNegativeFood()
    {
        var model = new WorldModel();
        model.Observe(Observation(food: 0, new()));

        var prediction = model.Predict("wander", new Dictionary<string, object?>());

        Assert.That(prediction.PredictedFood, Is.Zero);
    }

    [Test]
    public void ValidateSchema_EnforcesRequired_WhenSchemaHasNoProperties()
    {
        var method = typeof(ToolDispatcher).GetMethod("ValidateAgainstSchema",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        var error = (string?)method.Invoke(null,
        [
            JsonDocument.Parse("{}").RootElement,
            JsonDocument.Parse("""{"type":"object","required":["query"]}""").RootElement,
        ]);

        Assert.That(error, Does.Contain("query"));
    }

    [Test]
    public void Projector_ReportsEventsWithoutAProjection()
    {
        var messages = new List<string>();

        new WorldStateProjector(messages.Add).Apply(new WorldState(), new UnknownEvent(DateTimeOffset.UtcNow));

        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0], Does.Contain(nameof(UnknownEvent)));
    }

    [Test]
    public void LlmContextLogger_ArchivesOldLogsAsGzip()
    {
        var directory = Directory.CreateTempSubdirectory("msa-llm-context-").FullName;
        try
        {
            var oldLog = Path.Combine(directory, "llm-context-2000-01-01.log");
            File.WriteAllText(oldLog, "old");

            using (var logger = new LlmContextLogger(directory))
                logger.LogResponse("provider", "model", "response", TimeSpan.Zero);

            Assert.That(File.Exists(oldLog), Is.False);
            Assert.That(File.Exists(Path.Combine(directory, "archive", "llm-context-2000-01-01.log.gz")), Is.True);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ObservationState Observation(int food, Dictionary<string, int> inventory) =>
        new(20, food, new Position(0, 64, 0), inventory, [], DateTimeOffset.UtcNow);

    private static IntentDraft? ParseDecision(string content) =>
        (IntentDraft?)typeof(LlmChatInterpreter)
            .GetMethod("ParseDecision", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [content, 0.6, null]);

    private sealed record UnknownEvent(DateTimeOffset At) : WorldEvent(At);
}
