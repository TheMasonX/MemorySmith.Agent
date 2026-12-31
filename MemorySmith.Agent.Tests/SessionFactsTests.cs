using Agent.Core;
using Agent.Memory;
using System.Net;
using System.Text.Json;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class SessionFactsTests
{
    [Test]
    public void ParsesExplicitRequestWithoutSplittingValue()
    {
        Assert.That(SessionFacts.TryParse("Leo, remember that camp name is This is Home!", "Leo", out var key, out var value));
        Assert.That(key, Is.EqualTo("camp name"));
        Assert.That(value, Is.EqualTo("This is Home"));
    }

    [TestCase("What do you remember about camp?")]
    [TestCase("Alex, remember camp is red")]
    [TestCase("remember camp is ...")]
    public void IgnoresNonRequests(string text) =>
        Assert.That(SessionFacts.TryParse(text, "Leo", out _, out _), Is.False);

    [Test]
    public async Task LoadsOnlyFactPages()
    {
        var gateway = new MockMemoryGateway();
        gateway.AddSearchResult("agent-facts-", new SearchResult("roadmap", 1),
            new SearchResult("agent-facts-other", 1, Kind: "memory"), new SearchResult("agent-facts-camp", 1));
        foreach (var id in new[] { "roadmap", "agent-facts-other", "agent-facts-camp" })
            gateway.AddPage(id, id);
        Assert.That(await SessionFacts.LoadAsync(gateway, default), Is.EqualTo(new[] { "agent-facts-camp" }));
    }

    [Test]
    public async Task UsesWikiMarkdownContract()
    {
        using var client = new HttpClient(new WikiHandler()) { BaseAddress = new Uri("http://localhost/") };
        var gateway = new RestMemoryGateway(client, new());
        await SessionFacts.SaveAsync(gateway, "Camp name", "Birch", default);
        Assert.That(await SessionFacts.LoadAsync(gateway, default), Is.EqualTo(new[] { "Camp name is Birch" }));
    }

    [Test]
    public async Task PreservesNestedPageRoutes()
    {
        using var client = new HttpClient(new WikiHandler()) { BaseAddress = new Uri("http://localhost/") };
        var gateway = new RestMemoryGateway(client, new());
        Assert.That(await gateway.GetPageAsync("blueprints/small-house"), Is.EqualTo("house"));
        Assert.ThrowsAsync<ArgumentException>(() => gateway.GetPageAsync("../admin"));
    }

    private sealed class WikiHandler : HttpMessageHandler
    {
        private string? page;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/pages/blueprints/small-house")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"markdown":"house"}""") };
            if (request.Method == HttpMethod.Post)
            {
                page = await request.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(page);
                Assert.That(doc.RootElement.GetProperty("markdown").GetString(), Is.EqualTo("Camp name is Birch"));
                Assert.That(doc.RootElement.GetProperty("slug").GetString(), Is.EqualTo("agent-facts-camp-name"));
            }
            var json = request.RequestUri!.Query.Length > 0 ? "[" + page + "]" : page!;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}
