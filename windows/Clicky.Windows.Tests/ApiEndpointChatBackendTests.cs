using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

public class ApiEndpointChatBackendTests
{
    private static readonly CompanionChatRequest SampleRequest = new(
        "You are Pointling.",
        [new([0xFF, 0xD8, 0x01], "screen 1 of 1 — cursor is on this screen")],
        [new("what is this?", "a settings window")],
        "where is save?") { TurnContext = "[context] app: Word" };

    // llama-server's stream: a role-only first chunk, content chunks, a final empty delta with finish_reason, then [DONE].
    private const string OpenAiEventStream =
        ": OPENROUTER PROCESSING\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":null}}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Click \"}}]}\n\n" +
        "data: not json\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"save [POINT:10,20:save]\"}}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    private const string AnthropicEventStream =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\"}}\n\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Click \"}}\n\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"save\"}}\n\n" +
        "data: {\"type\":\"message_stop\"}\n\n";

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1", "chat/completions", "http://127.0.0.1:8080/v1/chat/completions")]
    [InlineData(" https://api.anthropic.com/v1/ ", "messages", "https://api.anthropic.com/v1/messages")]
    public void BuildUri_AppendsTheRoute(string baseUrl, string route, string expectedUri) =>
        Assert.Equal(expectedUri, ApiEndpointChatBackend.BuildUri(new() { BaseUrl = baseUrl }, route).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("file:///c:/models")]
    public void BuildUri_RejectsMissingOrNonHttpUrls(string baseUrl) =>
        Assert.Contains("apiEndpoint.baseUrl", Assert.Throws<InvalidOperationException>(() =>
            ApiEndpointChatBackend.BuildUri(new() { BaseUrl = baseUrl }, "messages")).Message);

    [Theory]
    [InlineData("http://192.168.1.20:8080/v1")]
    [InlineData("http://api.example.com/v1")]
    public void PlainHttp_IsOnlyForAServerOnThisPc(string baseUrl) =>
        Assert.Contains("must use https://", Assert.Throws<InvalidOperationException>(() =>
            ApiEndpointChatBackend.BuildUri(new() { BaseUrl = baseUrl }, "messages")).Message);

    [Theory]
    [InlineData("anthropic", true)]
    [InlineData(" Anthropic ", true)]
    [InlineData("openai", false)]
    [InlineData("something else", false)]
    public void OnlyAnthropicPicksTheClaudeFormat(string apiFormat, bool isAnthropic) =>
        Assert.Equal(isAnthropic, ApiEndpointChatBackend.IsAnthropicFormat(new() { ApiFormat = apiFormat }));

    [Fact]
    public void OpenAiRequest_SendsSystemHistoryThenContextImagesLabelsAndQuestion()
    {
        using JsonDocument body = JsonDocument.Parse(OpenAiChatProtocol.BuildRequestJson(SampleRequest, " qwen2.5vl:7b "));
        JsonElement root = body.RootElement;

        Assert.Equal("qwen2.5vl:7b", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(1024, root.GetProperty("max_tokens").GetInt32());
        using JsonDocument shortReply = JsonDocument.Parse(OpenAiChatProtocol.BuildRequestJson(SampleRequest, "", maxTokens: 300));
        Assert.Equal(300, shortReply.RootElement.GetProperty("max_tokens").GetInt32()); // apiEndpoint.maxTokens
        JsonElement[] messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("You are Pointling.", messages[0].GetProperty("content").GetString());
        Assert.Equal("a settings window", messages[2].GetProperty("content").GetString());
        JsonElement[] parts = messages[3].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(["text", "image_url", "text", "text"], parts.Select(part => part.GetProperty("type").GetString()));
        Assert.Equal("[context] app: Word", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/jpeg;base64,/9gB", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("where is save?", parts[3].GetProperty("text").GetString());
    }

    [Fact]
    public void OpenAiRequest_LeavesOutAnEmptyModel_AndCanCapWithMaxCompletionTokens()
    {
        using JsonDocument body = JsonDocument.Parse(OpenAiChatProtocol.BuildRequestJson(SampleRequest, "", useMaxCompletionTokens: true));
        Assert.False(body.RootElement.TryGetProperty("model", out _));
        Assert.False(body.RootElement.TryGetProperty("max_tokens", out _));
        Assert.Equal(1024, body.RootElement.GetProperty("max_completion_tokens").GetInt32());
    }

    [Fact]
    public async Task OpenAiStream_JoinsTheDeltas_AndStreamsEachOne()
    {
        List<string> deltas = [];
        string text = await OpenAiChatProtocol.ReadResponseTextAsync(new StringReader(OpenAiEventStream), CancellationToken.None, deltas.Add);

        Assert.Equal("Click save [POINT:10,20:save]", text);
        Assert.Equal(["Click ", "save [POINT:10,20:save]"], deltas);
    }

    [Fact]
    public async Task OpenAiStream_ErrorThrows_AndNoTextIsAnError()
    {
        Assert.Contains("context size exceeded", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatProtocol.ReadResponseTextAsync(new StringReader("data: {\"error\":{\"message\":\"context size exceeded\"}}\n\n"),
                CancellationToken.None))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OpenAiChatProtocol.ReadResponseTextAsync(new StringReader("data: [DONE]\n\n"), CancellationToken.None));
    }

    [Fact]
    public async Task OpenAiFormat_PostsToChatCompletions_WithABearerKey()
    {
        List<HttpRequestMessage> sentRequests = [];
        ApiEndpointChatBackend backend = CreateBackend(request => { sentRequests.Add(request); return Stream(OpenAiEventStream); }, apiKey: "secret");

        string text = await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);

        Assert.Equal("Click save [POINT:10,20:save]", text);
        Assert.Equal("http://127.0.0.1:8080/v1/chat/completions", sentRequests.Single().RequestUri!.ToString());
        Assert.Equal("Bearer secret", sentRequests.Single().Headers.Authorization!.ToString());
        Assert.Equal(ChatBackendKind.ApiEndpoint, backend.BackendKind);
    }

    [Fact]
    public async Task EncryptedKey_IsSentDecrypted()
    {
        List<HttpRequestMessage> sentRequests = [];
        ApiEndpointChatBackend backend = CreateBackend(request => { sentRequests.Add(request); return Stream(OpenAiEventStream); },
            apiKey: UserSecret.ProtectKey("sk-encrypted-endpoint"));

        await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);

        Assert.Equal("Bearer sk-encrypted-endpoint", sentRequests.Single().Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task ClaudeFormat_PostsToMessages_WithXApiKeyAndVersion_AndReadsAnthropicEvents()
    {
        List<(HttpRequestMessage Request, string Body)> sentRequests = [];
        ApiEndpointChatBackend backend = CreateBackend(request =>
        {
            sentRequests.Add((request, request.Content!.ReadAsStringAsync().Result));
            return Stream(AnthropicEventStream);
        }, apiKey: "sk-ant-test", apiFormat: "anthropic", model: "claude-sonnet-5-5", baseUrl: "https://api.anthropic.com/v1");

        string text = await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);

        Assert.Equal("Click save", text);
        (HttpRequestMessage request, string body) = sentRequests.Single();
        Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri!.ToString());
        Assert.Equal("sk-ant-test", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
        Assert.Null(request.Headers.Authorization);
        using JsonDocument json = JsonDocument.Parse(body);
        Assert.Equal("claude-sonnet-5-5", json.RootElement.GetProperty("model").GetString());
        Assert.Equal("You are Pointling.", json.RootElement.GetProperty("system").GetString());
        Assert.Equal("image", json.RootElement.GetProperty("messages")[2].GetProperty("content")[1].GetProperty("type").GetString());
    }

    [Fact]
    public async Task ARefusedMaxTokens_IsRetriedWithMaxCompletionTokens_AndRemembered()
    {
        List<string> sentBodies = [];
        ApiEndpointChatBackend backend = CreateBackend(request =>
        {
            string body = request.Content!.ReadAsStringAsync().Result;
            sentBodies.Add(body);
            return body.Contains("\"max_tokens\"")
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.\"}}")
                }
                : Stream(OpenAiEventStream);
        });

        await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);
        await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);

        Assert.Equal(3, sentBodies.Count); // Refused, retried, then the remembered name straight away.
        Assert.Contains("\"max_tokens\"", sentBodies[0]);
        Assert.Contains("\"max_completion_tokens\"", sentBodies[1]);
        Assert.Contains("\"max_completion_tokens\"", sentBodies[2]);
    }

    [Fact]
    public async Task AnotherBadRequest_IsNotRetried_AndNamesTheSettingToCheck()
    {
        int requestCount = 0;
        ApiEndpointChatBackend backend = CreateBackend(_ =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":{\"message\":\"model 'llava' not found\"}}") };
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(SampleRequest, CancellationToken.None));

        Assert.Equal(1, requestCount);
        Assert.Contains("HTTP 404", exception.Message);
        Assert.Contains("apiEndpoint.baseUrl", exception.Message);
        Assert.Contains("model 'llava' not found", exception.Message);
    }

    [Fact]
    public async Task ClaudeFormat_ErrorsShowAnthropicsErrorTypeAndKeyHint()
    {
        ApiEndpointChatBackend backend = CreateBackend(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"x-api-key header is required\"}}")
        }, apiFormat: "anthropic");

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(SampleRequest, CancellationToken.None));

        Assert.Equal("The API endpoint returned HTTP 401. Check apiEndpoint.apiKey. authentication_error: x-api-key header is required", exception.Message);
    }

    [Fact]
    public async Task ServerNotRunning_SaysSo()
    {
        ApiEndpointChatBackend backend = CreateBackend(_ => throw new HttpRequestException("No connection could be made"));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(SampleRequest, CancellationToken.None));

        Assert.Contains("Is it running?", exception.Message);
    }

    private static HttpResponseMessage Stream(string events) =>
        new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };

    private static ApiEndpointChatBackend CreateBackend(Func<HttpRequestMessage, HttpResponseMessage> respond, string apiKey = "",
        string apiFormat = "openai", string model = "", string baseUrl = "http://127.0.0.1:8080/v1") =>
        new(() => new ApiEndpointSettings { ApiKey = apiKey, ApiFormat = apiFormat, Model = model, BaseUrl = baseUrl },
            new HttpClient(new FakeHttpMessageHandler(respond)));

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
