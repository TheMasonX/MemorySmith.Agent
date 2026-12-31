using Agent.Construction;
using Agent.Core;
using Agent.Planning;
using Agent.Planning.Goals;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class BuildSnapshotTests
{
    private static BuildGoal Arch() => new(
        new Blueprint { Id = "arch", Name = "Oak Arch" },
        [new(0,0,0,"oak_planks"), new(2,0,0,"oak_planks"), new(2,1,0,"oak_planks")],
        new BuildOrigin(-2, 28, 115, BuildOriginSource.Explicit));

    [Test]
    public void CheckpointUsesDisplayNameAndAbsolutePositions()
    {
        var state = new WorldState { Facts = { [BuildFactKeys.BlockStatus("Oak Arch", 0)] = BuildFactKeys.BlockStatusPlaced } };
        var snapshot = BuildSnapshot.Capture(Arch(), state)!;
        Assert.That(snapshot.Summary, Does.Contain("1/3 placed").And.Contain("(0,28,115)").And.Contain("3x2x1"));
        Assert.That(snapshot.Query().Arguments["x2"], Is.EqualTo(0));
        Assert.That(snapshot.Query().Arguments["y2"], Is.EqualTo(29));
    }

    [Test]
    public void ComparisonDistinguishesMissingCellsFromUnknownAndIgnoresGaps()
    {
        var snapshot = BuildSnapshot.Capture(Arch(), new())!;
        var result = snapshot.Compare(new BlocksQueriedEvent(
            [new(-2,28,115,"oak_planks",1), new(-1,28,115,"air",0), new(0,28,115,"air",0)],
            snapshot.From, snapshot.To, null, DateTimeOffset.UtcNow));
        Assert.That(result, Does.Contain("1/3").And.Contain("1 unobserved").And.Contain("(0,28,115)").And.Contain("found air"));
    }

    [Test]
    public void ContextOnlyDisclosesCheckpointForRelatedQuestions()
    {
        var state = new WorldState { Facts = { ["chatBuild"] = "Oak Arch 3/7" } };
        string Prompt(string message) => ChatContext.Build("Leo", message, new(), null, state, 1, null, null, false);
        Assert.That(Prompt("hello"), Does.Not.Contain("Oak Arch"));
        Assert.That(Prompt("how many blocks have you placed?"), Does.Contain("Oak Arch").And.Contain("verify_build"));
        Assert.That(BuildSnapshot.VerificationRequest("Leo, please verify the last build!", "Leo"), Is.True);
        Assert.That(BuildSnapshot.VerificationRequest("Leo, what can you use to verify the last build?", "Leo"), Is.False);
    }
}
