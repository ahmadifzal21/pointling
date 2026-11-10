using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

public class LocalModelChatBackendTests
{
    private static readonly CompanionChatRequest SampleRequest = new(
        "You are Clicky.",
        [new([0xFF, 0xD8, 0x01], "screen 1 of 1 — cursor is on this screen")],
        [new("what is this?", "a settings window")],
        "where is save?") { TurnContext = "[context] app: Word" };

    // llama-server's stream: a role-only first chunk, content chunks, a final empty delta with finish_reason, then [DONE].
    private const string SampleEventStream =
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":null}}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Click \"}}]}\n\n" +
        "data: not json\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"save [POINT:10,20:save]\"}}]}\n\n" +
        "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1", "http://127.0.0.1:8080/v1/chat/completions")]
    [InlineData(" http://localhost:11434/v1/ ", "http://localhost:11434/v1/chat/completions")]
    public void BuildChatCompletionsUri_AppendsTheRoute(string baseUrl, string expectedUri) =>
        Assert.Equal(expectedUri, LocalModelProtocol.BuildChatCompletionsUri(new() { BaseUrl = baseUrl }).ToString());

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("file:///c:/models")]
    public void BuildChatCompletionsUri_RejectsMissingOrNonHttpUrls(string baseUrl) =>
        Assert.Contains("localModel.baseUrl", Assert.Throws<InvalidOperationException>(() =>
            LocalModelProtocol.BuildChatCompletionsUri(new() { BaseUrl = baseUrl })).Message);

    [Fact]
    public void BuildRequestJson_SendsSystemHistoryThenContextImagesLabelsAndQuestion()
    {
        using JsonDocument body = JsonDocument.Parse(LocalModelProtocol.BuildRequestJson(SampleRequest, " qwen2.5vl:7b "));
        JsonElement root = body.RootElement;

        Assert.Equal("qwen2.5vl:7b", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        JsonElement[] messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("You are Clicky.", messages[0].GetProperty("content").GetString());
        Assert.Equal("a settings window", messages[2].GetProperty("content").GetString());
        JsonElement[] parts = messages[3].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(["text", "image_url", "text", "text"], parts.Select(part => part.GetProperty("type").GetString()));
        Assert.Equal("[context] app: Word", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/jpeg;base64,/9gB", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("screen 1 of 1 — cursor is on this screen", parts[2].GetProperty("text").GetString());
        Assert.Equal("where is save?", parts[3].GetProperty("text").GetString());
    }

    [Fact]
    public void BuildRequestJson_LeavesOutAnEmptyModel_SoTheServerUsesItsLoadedOne()
    {
        using JsonDocument body = JsonDocument.Parse(LocalModelProtocol.BuildRequestJson(SampleRequest, ""));
        Assert.False(body.RootElement.TryGetProperty("model", out _));
    }

    [Fact]
    public async Task ReadResponseText_JoinsTheDeltas_AndStreamsEachOne()
    {
        List<string> deltas = [];
        string text = await LocalModelProtocol.ReadResponseTextAsync(new StringReader(SampleEventStream), CancellationToken.None, deltas.Add);

        Assert.Equal("Click save [POINT:10,20:save]", text);
        Assert.Equal(["Click ", "save [POINT:10,20:save]"], deltas);
    }

    [Fact]
    public async Task ReadResponseText_ErrorInTheStreamThrows() =>
        Assert.Contains("context size exceeded", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalModelProtocol.ReadResponseTextAsync(new StringReader("data: {\"error\":{\"message\":\"context size exceeded\"}}\n\n"),
                CancellationToken.None))).Message);

    [Fact]
    public async Task ReadResponseText_NoTextIsAnError() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalModelProtocol.ReadResponseTextAsync(new StringReader("data: [DONE]\n\n"), CancellationToken.None));

    [Fact]
    public async Task Backend_PostsToTheServer_WithTheKey_AndReturnsTheStreamedText()
    {
        HttpRequestMessage? sentRequest = null;
        LocalModelChatBackend backend = CreateBackend(request =>
        {
            sentRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleEventStream, Encoding.UTF8, "text/event-stream") };
        }, apiKey: "secret");

        string text = await backend.GetResponseTextAsync(SampleRequest, CancellationToken.None);

        Assert.Equal("Click save [POINT:10,20:save]", text);
        Assert.Equal("http://127.0.0.1:8080/v1/chat/completions", sentRequest!.RequestUri!.ToString());
        Assert.Equal("Bearer secret", sentRequest.Headers.Authorization!.ToString());
        Assert.Equal(ChatBackendKind.LocalModel, backend.BackendKind);
    }

    [Fact]
    public async Task Backend_ServerNotRunning_SaysSo()
    {
        LocalModelChatBackend backend = CreateBackend(_ => throw new HttpRequestException("No connection could be made"));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(SampleRequest, CancellationToken.None));

        Assert.Contains("Is it running?", exception.Message);
    }

    [Fact]
    public async Task Backend_HttpErrorNamesTheSettingToCheck()
    {
        LocalModelChatBackend backend = CreateBackend(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":{\"message\":\"model 'llava' not found\"}}")
        });

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(SampleRequest, CancellationToken.None));

        Assert.Contains("HTTP 404", exception.Message);
        Assert.Contains("localModel.baseUrl", exception.Message);
        Assert.Contains("model 'llava' not found", exception.Message);
    }

    private static LocalModelChatBackend CreateBackend(Func<HttpRequestMessage, HttpResponseMessage> respond, string apiKey = "") =>
        new(() => new LocalModelBackendSettings { ApiKey = apiKey }, new HttpClient(new FakeHttpMessageHandler(respond)));

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
