using Agent.Core;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class SpatialContextTests
{
    [TestCase(84,111,"northwest")]
    [TestCase(92,108,"north")]
    [TestCase(82,116,"west")]
    [TestCase(92,124,"south")]
    [TestCase(100,124,"southeast")]
    public void CompassUsesMinecraftAxes(int x, int z, string expected) =>
        Assert.That(SpatialContext.Bearing(new(92,4,116), new(x,4,z)), Is.EqualTo(expected));
}
