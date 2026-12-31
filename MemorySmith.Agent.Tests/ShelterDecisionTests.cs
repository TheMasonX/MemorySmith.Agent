using Agent.Core;
using WebUI.Blazor;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class ShelterDecisionTests
{
    [TestCase(4, "day", "slime", false, true)]
    [TestCase(20, "night", "zombie", false, true)]
    [TestCase(20, "day", "slime", false, false)]
    [TestCase(4, "night", "none", false, false)]
    [TestCase(4, "night", "slime", true, false)]
    public void ChoosesShelterFromObservedDanger(int health, string phase, string threats, bool sheltered, bool expected)
    {
        var state = new WorldState().With(b => b.SetGameMode("survival").SetHealth(health)
            .SetLastFreshInventoryAt(DateTimeOffset.UtcNow)
            .SetFact("timeOfDay", phase, FactSource.Observed)
            .SetFact("nearbyHostiles", threats, FactSource.Observed)
            .SetFact("nearbyHostilesUpdatedAt", DateTimeOffset.UtcNow.ToString("O"), FactSource.Observed)
            .SetFact("inShelter", sheltered.ToString(), FactSource.Observed));
        Assert.That(ShelterDecision.ShouldSecure(state), Is.EqualTo(expected));
    }
}

