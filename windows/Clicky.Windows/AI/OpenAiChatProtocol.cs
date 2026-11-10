using System.IO;
using System.Text;
using System.Text.Json;

namespace Clicky.Windows.AI;

/// <summary>
/// Request building and SSE parsing for an OpenAI-compatible <c>/chat/completions</c> server: llama.cpp's llama-server,
/// LM Studio, Ollama, vLLM, OpenRouter, OpenAI and others. Kept apart from HttpClient so it is unit-testable.
/// </summary>
internal static class OpenAiChatProtocol
{
    /// <summary>
    /// Chat Completions body: the system prompt, history as plain text turns, then the context, each screenshot as a JPEG
    /// data URL followed by its label, and the question (the same order as the Claude backends).
    /// </summary>
    /// <param name="useMaxCompletionTokens">
    /// Send the reply cap as <c>max_completion_tokens</c>: OpenAI's reasoning models reject <c>max_tokens</c> (E12 T12.7).
    /// </param>
    public static string BuildRequestJson(CompanionChatRequest companionChatRequest, string model, bool useMaxCompletionTokens = false)
    {
        var messages = new List<object> { new { role = "system", content = companionChatRequest.SystemPrompt } };
        foreach (ConversationExchange exchange in companionChatRequest.ConversationHistory)
        {
            messages.Add(new { role = "user", content = exchange.UserTranscript });
            messages.Add(new { role = "assistant", content = exchange.AssistantResponse });
        }

        var contentParts = new List<object>();
        if (!string.IsNullOrWhiteSpace(companionChatRequest.TurnContext))
            contentParts.Add(new { type = "text", text = companionChatRequest.TurnContext });
        foreach (LabeledScreenshotImage screenshot in companionChatRequest.LabeledScreenshotImages)
        {
            contentParts.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(screenshot.JpegImageBytes) } });
            contentParts.Add(new { type = "text", text = screenshot.ImageLabel });
        }
        contentParts.Add(new { type = "text", text = companionChatRequest.UserPrompt });
        messages.Add(new { role = "user", content = contentParts });

        var body = new Dictionary<string, object>
        {
            [useMaxCompletionTokens ? "max_completion_tokens" : "max_tokens"] = AnthropicMessagesProtocol.MaximumResponseTokens,
            ["stream"] = true,
            ["messages"] = messages
        };
        if (!string.IsNullOrWhiteSpace(model)) body["model"] = model.Trim(); // llama-server and LM Studio use the loaded model.
        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// Reads the SSE stream to the end and returns the concatenated <c>choices[0].delta.content</c> chunks, handing each to
    /// <paramref name="onTextDelta"/> as it arrives. An in-stream <c>error</c> object throws.
    /// </summary>
    public static async Task<string> ReadResponseTextAsync(TextReader eventStreamReader, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null)
    {
        var responseText = new StringBuilder();
        while (await eventStreamReader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue; // Also skips OpenRouter's ": OPENROUTER PROCESSING".
            string eventData = line[5..].TrimStart();
            if (eventData == "[DONE]") break;

            JsonElement eventPayload;
            try { eventPayload = JsonSerializer.Deserialize<JsonElement>(eventData); }
            catch (JsonException) { continue; }
            if (eventPayload.ValueKind != JsonValueKind.Object) continue;

            if (eventPayload.TryGetProperty("error", out _))
                throw new InvalidOperationException($"The API endpoint reported an error mid-answer: {DescribeApiError(eventData)}");
            if (eventPayload.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 && choices[0].TryGetProperty("delta", out JsonElement delta) &&
                delta.ValueKind == JsonValueKind.Object && delta.TryGetProperty("content", out JsonElement content) &&
                content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } textChunk)
            {
                responseText.Append(textChunk);
                onTextDelta?.Invoke(textChunk);
            }
        }

        return responseText.Length > 0
            ? responseText.ToString()
            : throw new InvalidOperationException("The API endpoint returned an empty answer.");
    }

    /// <summary>Whether a 400 is the server refusing <c>max_tokens</c> (it wants <c>max_completion_tokens</c>).</summary>
    public static bool RejectsMaxTokens(int statusCode, string responseBody) =>
        statusCode == 400 && responseBody.Contains("max_tokens", StringComparison.Ordinal);

    /// <summary>OpenAI-style <c>{"error":{"message":...}}</c> (or a plain string error); otherwise the trimmed raw body.</summary>
    public static string DescribeApiError(string body)
    {
        try
        {
            JsonElement root = JsonSerializer.Deserialize<JsonElement>(body);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out JsonElement error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString()!;
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out JsonElement message) &&
                    message.ValueKind == JsonValueKind.String) return message.GetString()!;
            }
        }
        catch (JsonException) { }
        string trimmed = body.Trim();
        return trimmed.Length > 1500 ? trimmed[..1500] + "…" : trimmed;
    }
}
