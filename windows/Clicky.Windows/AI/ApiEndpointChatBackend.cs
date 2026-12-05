using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>
/// A model behind an API the user points Clicky at, local or paid, in one of two formats (<c>apiEndpoint.apiFormat</c>):
/// <list type="bullet">
/// <item>"openai": <c>POST {baseUrl}/chat/completions</c>, Bearer key — llama-server, LM Studio, Ollama, OpenRouter, OpenAI…</item>
/// <item>"anthropic": <c>POST {baseUrl}/messages</c>, <c>x-api-key</c> — Anthropic's API, or a server that speaks it.</item>
/// </list>
/// It needs a vision model. Measured on a Core Ultra 5 laptop (10 Nov), a 2B local vision model was too slow and too inaccurate,
/// so a local model is for PCs with a strong GPU.
/// </summary>
internal sealed class ApiEndpointChatBackend(Func<ApiEndpointSettings> getSettings, HttpClient? httpClient = null)
    : ICompanionChatBackend
{
    private ApiEndpointSettings settings => getSettings(); // Read per request: a hand edit of the config file replaces the object.
    // No redirects: .NET drops Authorization on a redirect but would carry x-api-key to the other host.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient httpClient = httpClient ?? SharedHttpClient;

    /// <summary>OpenAI-format base URLs that refused <c>max_tokens</c> once; they get <c>max_completion_tokens</c> from then on.</summary>
    private readonly ConcurrentDictionary<string, bool> wantsMaxCompletionTokens = new(StringComparer.OrdinalIgnoreCase);

    public ChatBackendKind BackendKind => ChatBackendKind.ApiEndpoint;
    public string DisplayName => "API endpoint";

    /// <summary>"anthropic" picks the Claude (Messages) format; anything else is the OpenAI format.</summary>
    internal static bool IsAnthropicFormat(ApiEndpointSettings settings) =>
        string.Equals(settings.ApiFormat?.Trim(), ApiEndpointSettings.AnthropicFormat, StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns "{BaseUrl}/{route}", or throws an error the user can act on.</summary>
    internal static Uri BuildUri(ApiEndpointSettings settings, string route) => BuildUri(settings.BaseUrl, route, "apiEndpoint.baseUrl");

    /// <summary>The same check for any base URL setting (<paramref name="settingName"/> names it in the errors).</summary>
    internal static Uri BuildUri(string? baseUrl, string route, string settingName)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException($"The API is not set up. Set {settingName} in clicky.config.json.");
        if (!Uri.TryCreate(baseUrl.Trim().TrimEnd('/') + "/" + route, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException(
                $"{settingName} '{baseUrl}' is not an http(s) URL, e.g. http://127.0.0.1:8080/v1 or https://api.openai.com/v1.");
        // Screenshots, audio and the key would cross the network unencrypted; plain http is only for a server on this PC.
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            throw new InvalidOperationException(
                $"{settingName} '{baseUrl}' must use https:// (http:// is only allowed for a server on this PC, like http://127.0.0.1:8080/v1).");
        return uri;
    }

    public async Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ApiEndpointSettings requestSettings = settings;
        bool isAnthropicFormat = IsAnthropicFormat(requestSettings);
        Uri requestUri = BuildUri(requestSettings, isAnthropicFormat ? "messages" : "chat/completions");
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(requestSettings.ResponseTimeoutSeconds));
        try
        {
            bool useMaxCompletionTokens = wantsMaxCompletionTokens.ContainsKey(requestUri.AbsoluteUri);
            while (true)
            {
                using HttpRequestMessage httpRequest = BuildRequest(companionChatRequest, requestSettings, requestUri, isAnthropicFormat, useMaxCompletionTokens,
                    requestSettings.GetMaxTokens());
                using HttpResponseMessage httpResponse = await httpClient
                    .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token).ConfigureAwait(false);
                if (!httpResponse.IsSuccessStatusCode)
                {
                    string errorBody = await ErrorText.ReadBodyStartAsync(httpResponse.Content, timeoutSource.Token).ConfigureAwait(false);
                    if (!isAnthropicFormat && !useMaxCompletionTokens && OpenAiChatProtocol.RejectsMaxTokens((int)httpResponse.StatusCode, errorBody))
                    {
                        // OpenAI's reasoning models: retry once with the newer name, and use it for this server from now on.
                        wantsMaxCompletionTokens[requestUri.AbsoluteUri] = true;
                        useMaxCompletionTokens = true;
                        continue;
                    }

                    throw new InvalidOperationException(DescribeHttpError((int)httpResponse.StatusCode, errorBody));
                }

                return await ReadAnswerAsync(httpResponse, isAnthropicFormat, timeoutSource.Token, onTextDelta).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The API endpoint did not answer within {requestSettings.ResponseTimeoutSeconds} seconds.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException(
                $"Could not reach the API endpoint at {requestUri.GetLeftPart(UriPartial.Authority)}. Is it running? {exception.Message}", exception);
        }
    }

    private static async Task<string> ReadAnswerAsync(HttpResponseMessage httpResponse, bool isAnthropicFormat, CancellationToken cancellationToken,
        Action<string>? onTextDelta)
    {
        await using Stream eventStream = await httpResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var eventStreamReader = new StreamReader(eventStream, Encoding.UTF8);
        return isAnthropicFormat
            ? await AnthropicMessagesProtocol.ReadResponseTextAsync(eventStreamReader, "The API endpoint", cancellationToken, onTextDelta).ConfigureAwait(false)
            : await OpenAiChatProtocol.ReadResponseTextAsync(eventStreamReader, cancellationToken, onTextDelta).ConfigureAwait(false);
    }

    /// <summary>The streamed request for a turn; Settings' key Test sends one too, with a one-token cap.</summary>
    internal static HttpRequestMessage BuildRequest(CompanionChatRequest companionChatRequest, ApiEndpointSettings requestSettings, Uri requestUri,
        bool isAnthropicFormat, bool useMaxCompletionTokens, int maxTokens)
    {
        string body = isAnthropicFormat
            ? AnthropicMessagesProtocol.BuildRequestJson(companionChatRequest, requestSettings.Model, maxTokens)
            : OpenAiChatProtocol.BuildRequestJson(companionChatRequest, requestSettings.Model, useMaxCompletionTokens, maxTokens);
        HttpRequestMessage httpRequest = new(HttpMethod.Post, requestUri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        string apiKey = UserSecret.RevealKey(requestSettings.ApiKey, "apiEndpoint.apiKey");
        if (isAnthropicFormat)
        {
            httpRequest.Headers.Add("anthropic-version", AnthropicMessagesProtocol.ApiVersion);
            if (apiKey.Length > 0) httpRequest.Headers.Add("x-api-key", apiKey);
        }
        else if (apiKey.Length > 0)
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        return httpRequest;
    }

    /// <summary>Message for a non-2xx response, with a hint for the usual setup mistakes.</summary>
    internal static string DescribeHttpError(int statusCode, string responseBody)
    {
        string details = AnthropicMessagesProtocol.DescribeApiError(responseBody); // Reads OpenAI's {"error":{"message"}} too.
        string hint = statusCode switch
        {
            401 or 403 => " Check apiEndpoint.apiKey.",
            404 => " Check apiEndpoint.baseUrl (it usually ends in /v1), apiEndpoint.model and apiEndpoint.apiFormat.",
            _ => ""
        };
        return $"The API endpoint returned HTTP {statusCode}.{hint}{(details.Length > 0 ? " " + details : "")}";
    }
}
