using System.IO;
using System.Text.Json;
using Clicky.Windows.AI;

namespace Clicky.Windows.Tests;

/// <summary>The Anthropic Messages body and stream the API backend's Claude format uses (moved here from the removed Worker backend).</summary>
public class AnthropicMessagesProtocolTests
{
    private static readonly CompanionChatRequest SampleRequest = new(
        "You are Pointling.",
        [new([0xFF, 0xD8, 0x01], "screen 1 of 1 — cursor is on this screen")],
        [new("what is this?", "a settings window")],
        "where is save?");

    private const string SampleEventStream =
        "event: message_start\n" +
        "data: {\"type\":\"message_start\",\"message\":{\"id\":\"m\"}}\n\n" +
        "event: ping\ndata: {\"type\": \"ping\"}\n\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Click \"}}\n\n" +
        "data: not json\n\n" +
        "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"save [POINT:10,20:save]\"}}\n\n" +
        "data: {\"type\":\"message_stop\"}\n\n";

    [Fact]
    public void BuildRequestJson_MatchesMacMessagesShape()
    {
        using JsonDocument body = JsonDocument.Parse(AnthropicMessagesProtocol.BuildRequestJson(SampleRequest, "claude-test"));
        JsonElement root = body.RootElement;

        Assert.Equal("claude-test", root.GetProperty("model").GetString());
        Assert.Equal(1024, root.GetProperty("max_tokens").GetInt32());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("You are Pointling.", root.GetProperty("system").GetString());
        using JsonDocument shortReply = JsonDocument.Parse(AnthropicMessagesProtocol.BuildRequestJson(SampleRequest, "claude-test", maxTokens: 300));
        Assert.Equal(300, shortReply.RootElement.GetProperty("max_tokens").GetInt32()); // apiEndpoint.maxTokens

        JsonElement[] messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal("what is this?", messages[0].GetProperty("content").GetString());
        Assert.Equal("a settings window", messages[1].GetProperty("content").GetString());

        JsonElement[] blocks = messages[2].GetProperty("content").EnumerateArray().ToArray();
        Assert.Equal(["image", "text", "text"], blocks.Select(block => block.GetProperty("type").GetString()));
        Assert.Equal("image/jpeg", blocks[0].GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal(Convert.ToBase64String([0xFF, 0xD8, 0x01]), blocks[0].GetProperty("source").GetProperty("data").GetString());
        Assert.Equal("screen 1 of 1 — cursor is on this screen", blocks[1].GetProperty("text").GetString());
        Assert.Equal("where is save?", blocks[2].GetProperty("text").GetString());
    }

    [Fact]
    public void BuildRequestJson_LeavesOutAnEmptyModel()
    {
        using JsonDocument body = JsonDocument.Parse(AnthropicMessagesProtocol.BuildRequestJson(SampleRequest, " "));
        Assert.False(body.RootElement.TryGetProperty("model", out _));
    }

    [Fact]
    public async Task ReadResponseText_JoinsTextDeltasAndSkipsOtherEvents()
    {
        List<string> deltas = [];
        Assert.Equal("Click save [POINT:10,20:save]",
            await AnthropicMessagesProtocol.ReadResponseTextAsync(new StringReader(SampleEventStream), "The server", CancellationToken.None, deltas.Add));
        Assert.Equal(["Click ", "save [POINT:10,20:save]"], deltas);
    }

    [Fact]
    public async Task ReadResponseText_ErrorEventThrowsWithApiMessage()
    {
        const string stream =
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Half\"}}\n\n" +
            "event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n";

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AnthropicMessagesProtocol.ReadResponseTextAsync(new StringReader(stream), "The server", CancellationToken.None));
        Assert.Contains("overloaded_error: Overloaded", exception.Message);
    }

    [Fact]
    public async Task ReadResponseText_NoTextNamesTheServer()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AnthropicMessagesProtocol.ReadResponseTextAsync(new StringReader("data: {\"type\":\"message_stop\"}\n\n"), "The API endpoint",
                CancellationToken.None));
        Assert.Equal("The API endpoint returned an empty answer.", exception.Message);
    }
}
