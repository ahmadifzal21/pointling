using System.IO;
using System.Text;
using System.Text.Json;

namespace Clicky.Windows.AI;

/// <summary>
/// The Anthropic Messages API's request body and server-sent events, for the API backend's Claude format (Anthropic itself, or a
/// server that speaks its API). Kept apart from HttpClient so it is unit-testable.
/// </summary>
internal static class AnthropicMessagesProtocol
{
    /// <summary>Same cap as the Mac's streaming request; replies are one or two spoken sentences plus their marks.</summary>
    public const int MaximumResponseTokens = 1024;

    /// <summary>The API version header Anthropic requires (2023-06-01 is the current Messages API version).</summary>
    public const string ApiVersion = "2023-06-01";

    /// <summary>
    /// Messages body, matching ClaudeAPI.analyzeImageStreaming: history as plain text turns, then images + labels + question.
    /// An empty <paramref name="model"/> is left out (some local servers use their loaded model; Anthropic itself needs one).
    /// </summary>
    public static string BuildRequestJson(CompanionChatRequest companionChatRequest, string model, int maxTokens = MaximumResponseTokens)
    {
        var messages = new List<object>();
        foreach (ConversationExchange exchange in companionChatRequest.ConversationHistory)
        {
            messages.Add(new { role = "user", content = exchange.UserTranscript });
            messages.Add(new { role = "assistant", content = exchange.AssistantResponse });
        }
        messages.Add(new { role = "user", content = ClaudeCodeCliProtocol.BuildCurrentUserContentBlocks(companionChatRequest) });
        var body = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(model)) body["model"] = model.Trim();
        body["max_tokens"] = maxTokens;
        body["stream"] = true;
        body["system"] = companionChatRequest.SystemPrompt;
        body["messages"] = messages;
        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// Reads the SSE stream to the end and returns the concatenated <c>text_delta</c> chunks, handing each to
    /// <paramref name="onTextDelta"/> as it arrives. An in-stream <c>error</c> event (e.g. overloaded) throws; the router falls
    /// back only if no text had arrived yet. <paramref name="sourceName"/> names the server in errors ("The API endpoint").
    /// </summary>
    public static async Task<string> ReadResponseTextAsync(TextReader eventStreamReader, string sourceName, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null)
    {
        var responseText = new StringBuilder();
        while (await eventStreamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string eventData = line[5..].TrimStart();
            if (eventData == "[DONE]") break;

            JsonElement eventPayload;
            try { eventPayload = JsonSerializer.Deserialize<JsonElement>(eventData); }
            catch (JsonException) { continue; } // The Mac skips malformed lines too.
            if (eventPayload.ValueKind != JsonValueKind.Object) continue;

            switch (GetStringProperty(eventPayload, "type"))
            {
                case "content_block_delta"
                    when eventPayload.TryGetProperty("delta", out JsonElement delta) &&
                         GetStringProperty(delta, "type") == "text_delta" &&
                         GetStringProperty(delta, "text") is { } textChunk:
                    responseText.Append(textChunk);
                    onTextDelta?.Invoke(textChunk);
                    break;
                case "error":
                    throw new InvalidOperationException($"The Claude API reported an error mid-answer: {DescribeApiError(eventData)}");
                case "message_stop":
                    return RequireText(responseText, sourceName);
            }
        }
        return RequireText(responseText, sourceName);
    }

    /// <summary>
    /// Pulls error.message (with error.type when there is one) out of Anthropic's or OpenAI's error JSON, or a plain string
    /// error; otherwise the trimmed raw body. A key the server echoed back is hidden either way.
    /// </summary>
    public static string DescribeApiError(string body) => ErrorText.Redact(ReadApiError(body));

    private static string ReadApiError(string body)
    {
        try
        {
            JsonElement root = JsonSerializer.Deserialize<JsonElement>(body);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString()!;
                if (error.ValueKind == JsonValueKind.Object && GetStringProperty(error, "message") is { } message)
                    return GetStringProperty(error, "type") is { } errorType ? $"{errorType}: {message}" : message;
            }
        }
        catch (JsonException) { }
        string trimmed = body.Trim();
        return trimmed.Length > 1500 ? trimmed[..1500] + "…" : trimmed;
    }

    private static string RequireText(StringBuilder responseText, string sourceName) => responseText.Length > 0
        ? responseText.ToString()
        : throw new InvalidOperationException($"{sourceName} returned an empty answer.");

    // An element that isn't an object (an odd chunk's "delta": "text") has no properties: null, not an exception.
    private static string? GetStringProperty(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
