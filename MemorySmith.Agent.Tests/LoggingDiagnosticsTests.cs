using System.Runtime.CompilerServices;
using WebUI.Blazor.Dashboard.Logging;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class LoggingDiagnosticsTests
{
    [Test]
    public void Query_FiltersTheWholeBufferBeforeTakingTheLatest()
    {
        var buffer = new LiveLogBuffer();
        Add(buffer, "Error", "first failure", "System.TimeoutException: boom");
        Add(buffer, "Warning", "careful");
        Add(buffer, "Error", "second failure");
        for (var i = 0; i < 20; i++)
            Add(buffer, "Information", $"noise {i}");

        Assert.Multiple(() =>
        {
            Assert.That(buffer.Query(5, level: "error").Select(e => e.Message),
                Is.EqualTo(new[] { "first failure", "second failure" }));
            Assert.That(buffer.Query(1, level: "Error").Single().Message, Is.EqualTo("second failure"));
            Assert.That(buffer.Query(5, text: "timeoutexception").Single().Message, Is.EqualTo("first failure"));
            Assert.That(buffer.Query(-1), Is.Empty);
            Assert.That(buffer.CountProblems(), Is.EqualTo((2, 1)));
        });
    }

    [Test]
    public void ProductionCode_DoesNotUseDebugWriteLine()
    {
        // Debug.WriteLine is compiled out of Release builds and never reaches the log sinks.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var offenders = Directory.EnumerateDirectories(root)
            .Where(dir => Path.GetFileName(dir).StartsWith("Agent.") || Path.GetFileName(dir) == "WebUI.Blazor")
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            .Where(file => File.ReadAllText(file).Contains("Debug.WriteLine("))
            .Select(file => Path.GetRelativePath(root, file));

        Assert.That(offenders, Is.Empty, "Use ILogger instead.");
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static void Add(LiveLogBuffer buffer, string level, string message, string? exception = null) =>
        buffer.Add(new DashboardLogEntry(DateTimeOffset.UtcNow, level, "Test", message, exception));
}
