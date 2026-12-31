using System.Net;
using System.Text;
using System.Text.Json;
using Agent.Planning.Llm;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public sealed class LlmProviderTokenLimitTests
{
    [Test]
    public async Task OpenAiCompatible_UsesConfiguredMaxResponseTokens()
    {
        var handler = new RecordingHandler("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        var provider = new OpenAICompatibleProvider(
            new HttpClient(handler) { BaseAddress = new Uri("https://example.test") },
            new ChatOptions
            {
                LlmEnabled = true,
                LlmProvider = "openai",
                LlmModel = "test-model",
                LlmMaxResponseTokens = 777,
            });

        var result = await provider.CompleteAsync("system", "user");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(handler.RequestBody.RootElement.GetProperty("max_tokens").GetInt32(), Is.EqualTo(777));
        });
    }

    [Test]
    public async Task Anthropic_UsesConfiguredMaxResponseTokens()
    {
        var handler = new RecordingHandler("{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}");
        var provider = new AnthropicProvider(
            new HttpClient(handler) { BaseAddress = new Uri("https://example.test") },
            new ChatOptions
            {
                LlmEnabled = true,
                LlmProvider = "anthropic",
                LlmModel = "test-model",
                LlmMaxResponseTokens = 888,
                LlmApiKey = "test-key",
            });

        var result = await provider.CompleteAsync("system", "user");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("ok"));
            Assert.That(handler.RequestBody.RootElement.GetProperty("max_tokens").GetInt32(), Is.EqualTo(888));
        });
    }

    private sealed class RecordingHandler(string responseBody) : HttpMessageHandler
    {
        public JsonDocument RequestBody { get; private set; } = null!;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            RequestBody = JsonDocument.Parse(Encoding.UTF8.GetBytes(body));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }
    }
}
