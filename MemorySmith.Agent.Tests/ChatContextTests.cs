using Agent.Core;
using Agent.Planning;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class ChatContextTests
{
    private static string Prompt(string text)
    {
        var state = new WorldState { Inventory = { ["cobblestone"] = 7 }, Facts = { ["nearbyEntities"] = "slime" } };
        return ChatContext.Build("Leo", text, new(), new(2,64,3), state, 2, null, null, true);
    }

    [Test]
    public void CommandIntentIsOfferedOnlyInCreativeMode()
    {
        static string Build(string mode) =>
            ChatContext.Build("Leo", "strike me with lightning", new(), null, new WorldState { GameMode = mode }, 1, null, null, true);

        Assert.That(Build("creative"), Does.Contain("|command"));
        Assert.That(Build("survival"), Does.Not.Contain("|command"));
    }

    private const int GreetingPromptBudget = 1200;

    [Test]
    public void GreetingDoesNotSendUnrelatedData()
    {
        var context = Prompt("hello");
        Assert.That(context.Length, Is.LessThan(GreetingPromptBudget));
        Assert.That(context, Does.Not.Contain("cobblestone").And.Not.Contain("slime").And.Not.Contain("small-house"));
    }

    [Test]
    public void ScopingSeparatesObservationsAndBuildInstructions()
    {
        Assert.That(Prompt("what can you see?"), Does.Contain("slime").And.Not.Contain("cobblestone"));
        Assert.That(Prompt("build a bridge"), Does.Contain("cobblestone").And.Contain("small-house").And.Not.Contain("slime"));
    }

    [Test]
    public void EquipmentRequestsCanDelegateToEquipArmorIntent()
    {
        Assert.That(Prompt("put it on"), Does.Contain("equip_armor").And.Contain("consume"));
    }

    [Test]
    public void PositionQuestionsQuoteAbsoluteCoordinatesAndBearing()
    {
        var context = ChatContext.Build("Leo", "where are you?", new(2,64,3), new(-4,64,-6), new WorldState(), 1, null, null, false);
        Assert.That(context, Does.Contain("Your position: (2,64,3)").And.Contain("absolute world positions"));
        Assert.That(context, Does.Contain("Speaker: (-4,64,-6), northwest of you"));
    }

    [Test]
    public void ThreatQuestionsGetFocusedEvidence()
    {
        var state = new WorldState { Facts = { ["nearbyHostiles"] = "slime", ["nearbyEntities"] = "cow" } };
        var context = ChatContext.Build("Leo", "what is attacking you?", new(), null, state, 1, null, null, false);
        Assert.That(context, Does.Contain("slime").And.Contain("HP ").And.Not.Contain("cow"));
        Assert.That(Prompt("are you safe?"), Does.Contain("unobserved").And.Contain("Estimated daylight"));
    }

    [Test]
    public void SavedFactsSurviveChatAndPreferCurrentValues()
    {
        var history = new ChatHistory(2);
        history.Remember("camp is west");
        history.Remember("camp is east");
        for (int i = 0; i < 10; i++) history.Record("Alex", "hello");
        Assert.That(history.RelevantTo("Alex", "Leo", "where is camp?"), Does.Contain("east").And.Not.Contain("west"));
        Assert.That(history.RelevantTo("Alex", "Leo", "campfire"), Is.Null);
    }

    [Test]
    public void RecallDoesNotExposeUnrelatedTurns()
    {
        var history = new ChatHistory();
        history.Remember("camp marker is blue");
        history.Remember("farm is south");
        history.Record("Sam", "other conversation");
        history.Record("Alex", "previous question");
        Assert.That(history.RelevantTo("Alex", "Leo", "where is camp?"), Does.Contain("blue").And.Not.Contain("farm"));
        Assert.That(history.RelevantTo("Alex", "Leo", "say that again"), Does.Contain("previous question").And.Not.Contain("Sam"));
    }
}
