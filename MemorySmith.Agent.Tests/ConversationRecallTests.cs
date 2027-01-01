using Agent.Core;
using Agent.Planning;
using Agent.Planning.Llm;
using NUnit.Framework;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class ConversationRecallTests
{
    [Test]
    public void RecentPlaces_ReturnsNewestFirstAndKeepsDistantVisitsOfTheSameLabel()
    {
        var now = DateTimeOffset.UtcNow;
        var places = new RecentPlaces(capacity: 5);
        places.Record("mined oak_log", new Position(0, 64, 0), now.AddMinutes(-3));
        places.Record("mined oak_log", new Position(40, 64, 0), now.AddMinutes(-1));

        var recent = places.Recent(5);

        Assert.That(recent.Select(v => v.Position.X), Is.EqualTo(new[] { 40, 0 }));
    }

    [Test]
    public void RecentPlaces_CoalescesNearbyVisitsWithTheSameLabel()
    {
        var now = DateTimeOffset.UtcNow;
        var places = new RecentPlaces(capacity: 5);
        places.Record("mined oak_log", new Position(0, 64, 0), now.AddMinutes(-3));
        places.Record("mined oak_log", new Position(3, 66, 2), now.AddMinutes(-1));

        var recent = places.Recent(5);

        Assert.That(recent, Has.Count.EqualTo(1));
        Assert.That(recent[0].Position, Is.EqualTo(new Position(3, 66, 2)));
    }

    [Test]
    public void RecentPlaces_DropsTheOldestVisitWhenFull()
    {
        var now = DateTimeOffset.UtcNow;
        var places = new RecentPlaces(capacity: 2);
        places.Record("died", new Position(1, 64, 0), now.AddMinutes(-3));
        places.Record("placed stone", new Position(20, 64, 0), now.AddMinutes(-2));
        places.Record("build site", new Position(40, 64, 0), now.AddMinutes(-1));

        Assert.That(places.Recent(5).Select(v => v.Label), Is.EqualTo(new[] { "build site", "placed stone" }));
    }

    [Test]
    public void ChatHistory_TimelineIsOldestFirstWithRelativeTimesAndHonoursTheCount()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new ChatHistory(10);
        history.Record("Steve", "first message", timestamp: now.AddMinutes(-10));
        history.Record("Steve", "second message", timestamp: now.AddMinutes(-1));

        var timeline = history.FormatTimeline(10, now);
        var latestOnly = history.FormatTimeline(1, now);

        Assert.That(timeline, Does.StartWith("Recent chat, oldest first:"));
        Assert.That(timeline!.IndexOf("first message", StringComparison.Ordinal),
            Is.LessThan(timeline.IndexOf("second message", StringComparison.Ordinal)));
        Assert.That(timeline, Does.Contain("10 min ago, Steve: first message"));
        Assert.That(latestOnly, Does.Contain("second message").And.Not.Contain("first message"));
    }

    [Test]
    public void ChatHistory_PlayerTurnsBetweenReturnsOnlyThatSpeakersTurnsInTheWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var history = new ChatHistory(10);
        history.Record("Steve", "wanted a roof", timestamp: now.AddMinutes(-5));
        history.Record("Alex", "someone else", timestamp: now.AddMinutes(-5));
        history.Record("Steve", "much later", timestamp: now.AddMinutes(-1));

        var turns = history.PlayerTurnsBetween("Steve", now.AddMinutes(-6), now.AddMinutes(-4));

        Assert.That(turns.Select(t => t.Message), Is.EqualTo(new[] { "wanted a roof" }));
    }

    [Test]
    public async Task WhereWereYouLast_AnswersFromRecordedPlacesWithoutCallingTheModel()
    {
        var places = new RecentPlaces();
        places.Record("mined oak_log", new Position(12, 70, -4), DateTimeOffset.UtcNow.AddMinutes(-2));
        var prompts = new List<string>();
        var interpreter = CreateInterpreter(prompts, [], places);

        var result = await interpreter.InterpretAsync("Steve", "Leo, where were you last?", "Leo", 1,
            new Position(0, 64, 0), null, new WorldState());

        Assert.That(prompts, Is.Empty);
        Assert.That(result!.Response, Does.Contain("mined oak_log at 12 70 -4"));
    }

    [Test]
    public async Task WhatDidISayMinutesAgo_QuotesTheMessagesFromThatTime()
    {
        var history = new ChatHistory(20);
        history.Record("Steve", "build me a tower", timestamp: DateTimeOffset.UtcNow.AddMinutes(-5));
        var prompts = new List<string>();
        var interpreter = CreateInterpreter(prompts, [], history: history);

        var result = await interpreter.InterpretAsync("Steve", "Leo, what did I say 5 minutes ago?", "Leo", 1,
            new Position(0, 64, 0), null, new WorldState());

        Assert.That(prompts, Is.Empty);
        Assert.That(result!.Response, Does.Contain("build me a tower"));
    }

    [Test]
    public async Task RecallIntent_AnswersFromTheMatchingChatRecordOnASecondPass()
    {
        var history = new ChatHistory(20);
        history.Record("Steve", "build me a house with a roof", timestamp: DateTimeOffset.UtcNow.AddMinutes(-20));
        var prompts = new List<string>();
        var replies = new Queue<string>(
        [
            """{"addressed":"yes","intent":"recall","item":"house","confidence":1,"response":"Checking."}""",
            "You asked for a house with a roof.",
        ]);
        var interpreter = CreateInterpreter(prompts, replies, history: history);

        var result = await interpreter.InterpretAsync("Steve", "Leo, what did I ask for the house?", "Leo", 1,
            new Position(0, 64, 0), null, new WorldState());

        Assert.That(prompts, Has.Count.EqualTo(2));
        Assert.That(prompts[1], Does.Contain("build me a house with a roof"));
        Assert.That(result!.Intent, Is.EqualTo("conversation"));
        Assert.That(result.Response, Is.EqualTo("You asked for a house with a roof."));
    }

    [Test]
    public async Task ContextIntent_AnswersFromTheRequestedTopicOnASecondPass()
    {
        var prompts = new List<string>();
        var replies = new Queue<string>(
        [
            """{"addressed":"yes","intent":"context","item":"inventory","confidence":1,"response":"Checking."}""",
            "You have 3 oak logs.",
        ]);
        var state = new WorldState();
        state.Inventory["oak_log"] = 3;
        var interpreter = CreateInterpreter(prompts, replies);

        var result = await interpreter.InterpretAsync("Steve", "Leo, how loaded are you right now?", "Leo", 1,
            new Position(0, 64, 0), null, state);

        Assert.That(prompts, Has.Count.EqualTo(2));
        Assert.That(prompts[1], Does.Contain("oak_log:3"));
        Assert.That(result!.Intent, Is.EqualTo("conversation"));
        Assert.That(result.Response, Is.EqualTo("You have 3 oak logs."));
    }

    [Test]
    public async Task ContextIntent_UnknownTopicListsTheTopicsWithoutASecondPass()
    {
        var prompts = new List<string>();
        var replies = new Queue<string>(
        [
            """{"addressed":"yes","intent":"context","item":"weather_report","confidence":1,"response":"Checking."}""",
        ]);
        var interpreter = CreateInterpreter(prompts, replies);

        var result = await interpreter.InterpretAsync("Steve", "Leo, what is the weather report?", "Leo", 1,
            new Position(0, 64, 0), null, new WorldState());

        Assert.That(prompts, Has.Count.EqualTo(1));
        Assert.That(result!.Response, Does.Contain("last_scan"));
        Assert.That(result.Response, Does.Contain("tools"));
    }

    [Test]
    public void ChatContext_PromptListsTheContextTopicsSoTheModelKnowsTheyExist()
    {
        var prompt = ChatContext.Build("Leo", "hello", new Position(0, 64, 0), null, new WorldState(),
            1, null, null, commands: false);

        Assert.That(prompt, Does.Contain("|context"));
        Assert.That(prompt, Does.Contain("last_scan"));
        Assert.That(prompt, Does.Contain("tools"));
    }

    [Test]
    public void ChatContext_PromptAlwaysIncludesTimelineAndPlaces()
    {
        var prompt = ChatContext.Build("Leo", "hello", new Position(0, 64, 0), null, new WorldState(),
            1, null, null, commands: false, timeline: "Recent chat, oldest first:\n- 1 min ago, Steve: hi",
            places: "Recent places, newest first:\n- mined oak_log at 1 2 3, just now");

        Assert.That(prompt, Does.Contain("Recent chat, oldest first"));
        Assert.That(prompt, Does.Contain("Recent places, newest first"));
        Assert.That(prompt, Does.Contain("|recall"));
    }

    private static LlmChatInterpreter CreateInterpreter(List<string> prompts, IEnumerable<string> replies,
        RecentPlaces? places = null, ChatHistory? history = null)
    {
        var opts = new ChatOptions { LlmEnabled = true };
        return new LlmChatInterpreter(new ScriptedProvider(prompts, new Queue<string>(replies)),
            new ChatInterpreter(opts), new ChatRateLimiter(opts), opts,
            history: history ?? new ChatHistory(20), places: places);
    }

    private sealed class ScriptedProvider(List<string> prompts, Queue<string> replies) : ILlmProvider
    {
        public string ProviderName => "scripted";
        public bool IsAvailable => true;

        public Task<string?> CompleteAsync(string systemPrompt, string userMessage, CancellationToken ct = default)
        {
            prompts.Add(systemPrompt);
            return Task.FromResult<string?>(replies.Dequeue());
        }
    }
}
