using System.IO;
using System.Text;
using System.Text.Json;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>
/// Request building and SSE parsing for an OpenAI-compatible <c>/chat/completions</c> server: llama.cpp's llama-server,
/// LM Studio, Ollama, vLLM and others. Kept apart from HttpClient so it is unit-testable.
/// </summary>
internal static class LocalModelProtocol
{
    /// <summary>Returns "{BaseUrl}/chat/completions", or throws an error the user can act on.</summary>
    public static Uri BuildChatCompletionsUri(LocalModelBackendSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            throw new InvalidOperationException("The local model backend is not set up. Set localModel.baseUrl in clicky.config.json.");
        if (!Uri.TryCreate(settings.BaseUrl.Trim().TrimEnd('/') + "/chat/completions", UriKind.Absolute, out Uri? chatUri) ||
            (chatUri.Scheme != Uri.UriSchemeHttps && chatUri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException(
                $"localModel.baseUrl '{settings.BaseUrl}' is not an http(s) URL, e.g. http://127.0.0.1:8080/v1.");
        return chatUri;
    }

    /// <summary>
    /// Chat Completions body: the system prompt, history as plain text turns, then the context, each screenshot as a JPEG
    /// data URL followed by its label, and the question (the same order as the Claude backends).
    /// </summary>
    public static string BuildRequestJson(CompanionChatRequest companionChatRequest, string model)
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
            ["max_tokens"] = CloudflareWorkerProtocol.MaximumResponseTokens,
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
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string eventData = line[5..].TrimStart();
            if (eventData == "[DONE]") break;

            JsonElement eventPayload;
            try { eventPayload = JsonSerializer.Deserialize<JsonElement>(eventData); }
            catch (JsonException) { continue; }
            if (eventPayload.ValueKind != JsonValueKind.Object) continue;

            if (eventPayload.TryGetProperty("error", out _))
                throw new InvalidOperationException($"The local model reported an error mid-answer: {DescribeApiError(eventData)}");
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
            : throw new InvalidOperationException("The local model returned an empty answer.");
    }

    /// <summary>Message for a non-2xx response, with a hint for the usual local-server mistakes.</summary>
    public static string DescribeHttpError(int statusCode, string responseBody)
    {
        string details = DescribeApiError(responseBody);
        string hint = statusCode switch
        {
            401 or 403 => " Check localModel.apiKey.",
            404 => " Check localModel.baseUrl (it usually ends in /v1) and localModel.model.",
            _ => ""
        };
        return $"The local model server returned HTTP {statusCode}.{hint}{(details.Length > 0 ? " " + details : "")}";
    }

    /// <summary>OpenAI-style <c>{"error":{"message":...}}</c> (or a plain string error); otherwise the trimmed raw body.</summary>
    private static string DescribeApiError(string body)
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
