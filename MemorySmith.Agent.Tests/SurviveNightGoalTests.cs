using Agent.Core;
using Agent.Planning.Goals;

namespace MemorySmith.Agent.Tests;

/// <summary>
/// Tests for SurviveNightGoal — previously untested (Finding 7 from architecture review).
/// </summary>
[TestFixture]
public class SurviveNightGoalTests
{
    private SurviveNightGoal _goal = null!;

    [SetUp]
    public void SetUp() => _goal = new SurviveNightGoal();

    [Test]
    public void Name_IsSurviveNight()     => Assert.That(_goal.Name, Is.EqualTo("SurviveNight"));
    [Test]
    public void Description_IsNonEmpty() => Assert.That(_goal.Description, Is.Not.Empty);
    [Test]
    public void Phases_HasThreePhases()  => Assert.That(_goal.Phases, Has.Length.EqualTo(3));

    [TestCase("day", 0, false, "MineBlock")]
    [TestCase("dusk", 10, false, "BuildShelter")]
    [TestCase("night", 0, true, "ShelterActivity")]
    [TestCase("unknown", 10, false, "GetStatus")]
    public void PrepareAndWait(string phase, int dirt, bool enclosed, string tool)
    {
        var state = new WorldState().With(b => b.SetGameMode("survival")
            .SetInventory(new Dictionary<string,int> { ["dirt"] = dirt })
            .SetFact("timeOfDay", phase, FactSource.Observed)
            .SetFact("inShelter", enclosed.ToString(), FactSource.Observed));
        var actions = new global::Agent.Planning.HtnTaskLibrary().Decompose("SurviveNight", [], state);
        Assert.That(actions.Single().Tool, Is.EqualTo(tool));
    }

    // ── HasFailed ─────────────────────────────────────────────────────────────

    [Test]
    public void DaytimeThreatsFavorCheckedRefugeOverSlowGathering()
    {
        var state = new WorldState().With(b => b.SetGameMode("survival")
            .SetFact("timeOfDay", "day", FactSource.Observed)
            .SetFact("nearbyHostiles", "slime 3 blocks east", FactSource.Observed)
            .SetFact("canDigRefuge", "True", FactSource.Observed));
        var actions = new global::Agent.Planning.HtnTaskLibrary().Decompose("SurviveNight", [], state);
        Assert.That(actions.Single().Arguments["digRefuge"], Is.True);
    }

    [Test]
    public void NightWithoutMaterialsUsesCheckedSoilOnly()
    {
        var state = new WorldState().With(b => b.SetGameMode("survival")
            .SetFact("timeOfDay", "night", FactSource.Observed)
            .SetFact("canDigRefuge", "True", FactSource.Observed));
        var actions = new global::Agent.Planning.HtnTaskLibrary().Decompose("SurviveNight", [], state);
        Assert.That(actions.Single().Tool, Is.EqualTo("BuildShelter"));
        Assert.That(actions.Single().Arguments["digRefuge"], Is.True);
    }

    [Test]
    public void HasFailed_HealthAboveThreshold_IsFalse()
    {
        var state = new WorldState().With(b => b.SetHealth(5));
        Assert.That(_goal.HasFailed(state), Is.False);
    }

    [Test]
    public void HasFailed_CriticalHealthStillTriesToSurvive()
    {
        var state = new WorldState().With(b => b.SetHealth(4));
        Assert.That(_goal.HasFailed(state), Is.False);
    }

    [Test]
    public void HasFailed_HealthBelowThreshold_IsTrue()
    {
        var state = new WorldState().With(b => b.SetHealth(0));
        Assert.That(_goal.HasFailed(state), Is.True);
    }

    // ── IsComplete ────────────────────────────────────────────────────────────

    [Test]
    public void IsComplete_NoFacts_IsFalse()
    {
        Assert.That(_goal.IsComplete(new WorldState()), Is.False);
    }

    [Test]
    public void IsComplete_TimeOfDay_Day_IsTrue()
    {
        var state = new WorldState().With(b => b.SetFact("timeOfDay", "day", FactSource.Observed));
        Assert.That(_goal.IsComplete(state), Is.False);
        _goal.IsComplete(state.With(b => b.SetFact("timeOfDay", "night", FactSource.Observed)));
        Assert.That(_goal.IsComplete(state), Is.True);
    }

    [Test]
    public void IsComplete_TimeOfDay_Morning_IsTrue()
    {
        var state = new WorldState().With(b => b.SetFact("timeOfDay", "morning", FactSource.Observed));
        Assert.That(_goal.IsComplete(state), Is.False);
        _goal.IsComplete(state.With(b => b.SetFact("timeOfDay", "night", FactSource.Observed)));
        Assert.That(_goal.IsComplete(state), Is.True);
    }

    [Test]
    public void IsComplete_TimeOfDay_Night_IsFalse()
    {
        var state = new WorldState().With(b => b.SetFact("timeOfDay", "night", FactSource.Observed));
        Assert.That(_goal.IsComplete(state), Is.False);
    }

    [Test]
    public void IsComplete_ShelterAloneIsNotSunrise()
    {
        var state = new WorldState().With(b => b.SetFact("inShelter", true.ToString(), FactSource.Observed));
        Assert.That(_goal.IsComplete(state), Is.False);
    }

    [Test]
    public void IsComplete_InShelter_False_IsFalse()
    {
        var state = new WorldState().With(b => b.SetFact("inShelter", false.ToString(), FactSource.Observed));
        Assert.That(_goal.IsComplete(state), Is.False);
    }
}
