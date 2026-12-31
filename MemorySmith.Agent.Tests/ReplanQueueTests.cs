using Agent.Core;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class ReplanQueueTests
{
    [Test]
    public void ReplanningRetainsIndependentRequestsInOrder()
    {
        var queue = new ActionQueue();
        var planned = new ActionData { Tool = "GetStatus" };
        var player = new ActionData { Tool = "GetStatus" };
        var reply = new ActionData { Tool = "Chat" };
        queue.EnqueueAll([player, planned, reply]);
        queue.DiscardPlan([planned]);
        Assert.That(queue.Dequeue(), Is.SameAs(player));
        Assert.That(queue.Dequeue(), Is.SameAs(reply));
        Assert.That(queue.IsEmpty, Is.True);
    }
}
