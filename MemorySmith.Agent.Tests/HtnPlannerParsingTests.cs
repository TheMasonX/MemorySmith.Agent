using System.Reflection;
using Agent.Core;
using Agent.Planning;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class HtnPlannerParsingTests
{
    [Test]
    public void MalformedActionEntriesAreSkipped()
    {
        var planner = new HtnPlanner(new HtnTaskLibrary());
        var parse = typeof(HtnPlanner).GetMethod("ParseLlmActions", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var result = parse.Invoke(planner, ["""[null, 4, {"tool": 3}, {"tool":"GetStatus"}]"""]);
        var actions = (IReadOnlyList<ActionData>?)result;
        Assert.That(actions, Has.Count.EqualTo(1));
        Assert.That(actions![0].Tool, Is.EqualTo("GetStatus"));
        Assert.That(parse.Invoke(planner, ["{}"]), Is.Null);
    }
}
