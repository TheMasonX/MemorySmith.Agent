using Agent.Memory;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class LocalPageNameTests
{
    [TestCase("small-house", true)]
    [TestCase("oak_log", true)]
    [TestCase("../secret", false)]
    [TestCase("..\\secret", false)]
    [TestCase("C:\\secret", false)]
    [TestCase("nested/name", false)]
    [TestCase("", false)]
    public void ValidatesSingleFileNames(string slug, bool expected)
    {
        Assert.That(LocalPageName.IsValid(slug), Is.EqualTo(expected));
    }
}
