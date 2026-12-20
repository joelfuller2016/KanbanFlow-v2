using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KanbanFlow.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI;

namespace KanbanFlow.Tests;

/// <summary>
/// <see cref="LlmClient"/> over the REAL OpenAI SDK chat pipeline, the same <c>OpenAIClient → GetChatClient →
/// AsIChatClient</c> chain as <c>Program.cs</c>, with only the HTTP transport swapped for a stub
/// <see cref="HttpMessageHandler"/>, so every failure it classifies is one the SDK made (the pattern of
/// <see cref="EmbeddingServiceSdkShapeTests"/>). An input the provider refuses is told apart from a provider that
/// cannot serve requests (KF-40: one email the model refuses must not hold up the others).
/// </summary>
public sealed class LlmClientSdkShapeTests
{
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task AnInputTheProviderRefuses_FailsSoft_WithTheProviderStillAvailable(HttpStatusCode status)
    {
        var (client, handler) = Build();
        handler.Respond = _ => Error(status);

        var result = await client.CompleteAsync(null, "ping", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"HTTP {(int)status}", result.Error);
        Assert.False(result.ProviderUnavailable);
        Assert.Equal(1, handler.Requests); // a refusal is not retried
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AProviderThatCannotServeRequests_FailsSoft_AsUnavailable(HttpStatusCode status)
    {
        var (client, handler) = Build();
        handler.Respond = _ => Error(status);

        var result = await client.CompleteAsync(null, "ping", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains($"HTTP {(int)status}", result.Error);
        Assert.True(result.ProviderUnavailable);
    }

    [Fact]
    public async Task ARefusedConnection_FailsSoft_AsUnavailable()
    {
        var (client, handler) = Build();
        // What SocketsHttpHandler throws when nothing listens on the port (10061 = WSAECONNREFUSED).
        handler.Respond = _ => throw new HttpRequestException(
            "No connection could be made because the target machine actively refused it.", new SocketException(10061));

        var result = await client.CompleteAsync(null, "ping", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(result.ProviderUnavailable);
    }

    [Fact]
    public async Task AnAnswer_IsAReplyWithItsModel()
    {
        var (client, handler) = Build();
        handler.Respond = _ => Reply("pong");

        var result = await client.CompleteAsync(null, "ping", CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal("pong", result.Text);
        Assert.Equal("stub-model", result.Model);
    }

    /// <summary>A client over the SDK's own pipeline whose HTTP answers come from the returned handler.</summary>
    internal static (LlmClient Client, StubHandler Handler) Build()
    {
        var handler = new StubHandler();
        var openAi = new OpenAIClient(
            new ApiKeyCredential("stub-key"),
            new OpenAIClientOptions
            {
                Endpoint = new Uri("http://stub.invalid/v1"),
                RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            });
        var client = new LlmClient(openAi.GetChatClient("stub-model").AsIChatClient(),
            new LlmOptions { Model = "stub-model", TimeoutMs = 5_000 }, NullLogger<LlmClient>.Instance);
        return (client, handler);
    }

    /// <summary>A chat completion in the OpenAI wire format whose answer is <paramref name="content"/>.</summary>
    internal static HttpResponseMessage Reply(string content) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
    {
        id = "chatcmpl-stub",
        @object = "chat.completion",
        created = 1700000000,
        model = "stub-model",
        choices = new[] { new { index = 0, message = new { role = "assistant", content }, finish_reason = "stop" } },
        usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 },
    }));

    internal static HttpResponseMessage Error(HttpStatusCode status) =>
        Json(status, $$$"""{"error":{"message":"stub {{{(int)status}}}","type":"stub_error"}}""");

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The HTTP transport (test double: test project only). It answers each request from its body.</summary>
    internal sealed class StubHandler : HttpMessageHandler
    {
        public Func<string, HttpResponseMessage> Respond { get; set; } = _ => Reply("{}");
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return Respond(body);
        }
    }
}
