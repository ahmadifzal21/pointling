using System.IO;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>
/// The Worker's <c>/chat</c> route forwards the body to the Anthropic Messages API unchanged and streams its server-sent events
/// back, so the body and the parsing are <see cref="AnthropicMessagesProtocol"/>'s; this adds the Worker's URL and error hints.
/// </summary>
internal static class CloudflareWorkerProtocol
{
    public const int MaximumResponseTokens = AnthropicMessagesProtocol.MaximumResponseTokens;

    /// <summary>Returns "{WorkerBaseUrl}/chat", or throws a "not set up" error the user can act on.</summary>
    public static Uri BuildChatUri(CloudflareWorkerBackendSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.WorkerBaseUrl))
            throw new InvalidOperationException(
                "The Cloudflare Worker backend is not set up. Deploy worker/ and set cloudflareWorker.workerBaseUrl in clicky.config.json.");
        if (!Uri.TryCreate(settings.WorkerBaseUrl.Trim().TrimEnd('/') + "/chat", UriKind.Absolute, out Uri? chatUri) ||
            (chatUri.Scheme != Uri.UriSchemeHttps && chatUri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException(
                $"cloudflareWorker.workerBaseUrl '{settings.WorkerBaseUrl}' is not an http(s) URL, e.g. https://clicky-proxy.you.workers.dev.");
        return chatUri;
    }

    public static string BuildRequestJson(CompanionChatRequest companionChatRequest, string model) =>
        AnthropicMessagesProtocol.BuildRequestJson(companionChatRequest, model);

    public static Task<string> ReadResponseTextAsync(TextReader eventStreamReader, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null) =>
        AnthropicMessagesProtocol.ReadResponseTextAsync(eventStreamReader, "The Cloudflare Worker", cancellationToken, onTextDelta);

    /// <summary>Message for a non-2xx response from the Worker (its own 500/404, or Anthropic's error JSON passed through).</summary>
    public static string DescribeHttpError(int statusCode, string responseBody)
    {
        string details = AnthropicMessagesProtocol.DescribeApiError(responseBody);
        string hint = statusCode switch
        {
            401 or 403 => " Check the ANTHROPIC_API_KEY secret on the Worker.",
            404 => " Check cloudflareWorker.workerBaseUrl points at the deployed worker/.",
            _ => ""
        };
        return $"The Cloudflare Worker returned HTTP {statusCode}.{hint}{(details.Length > 0 ? " " + details : "")}";
    }
}
