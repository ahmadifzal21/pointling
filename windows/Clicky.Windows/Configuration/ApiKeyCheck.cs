using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Clicky.Windows.AI;

namespace Clicky.Windows.Configuration;

/// <summary>
/// "Test key" in Settings and the key dialog: one cheap read that needs the key (a list of projects, models or the account),
/// so a pasted key is known to work before a meeting depends on it. Nothing is created or charged.
/// </summary>
internal static class ApiKeyCheck
{
    // No redirects: the key never goes to a host it wasn't set for.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024, // A transcript or a key check is far smaller; a bigger answer is refused.
    };

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Works is true when the key can be saved: it was accepted, or the server has no way to check it. The answering API's key
    /// is then followed by one tiny real request to its model (<see cref="BuildModelRequest"/>), so a passing Test means it answers.
    /// </summary>
    public static async Task<(bool Works, string Message)> CheckAsync(string settingName, string plainKey, ClickyConfiguration configuration,
        CancellationToken cancellationToken, HttpClient? httpClient = null)
    {
        string trimmedKey = plainKey.Trim();
        HttpRequestMessage request;
        try
        {
            request = BuildRequest(settingName, trimmedKey, configuration);
        }
        catch (InvalidOperationException setupError)
        {
            return (false, setupError.Message);
        }
        (bool Works, string Message) keyResult = await SendAsync(request, (status, body, host) => Describe(status, body, trimmedKey, host),
            CheckTimeout, httpClient, cancellationToken).ConfigureAwait(false);
        if (!keyResult.Works || settingName != ModelCheckedSettingName) return keyResult;
        ApiEndpointSettings endpoint = configuration.ApiEndpoint;
        // The model's own timeout: a local server may load the model first.
        return await SendAsync(BuildModelRequest(trimmedKey, endpoint), (status, body, host) => DescribeModelAnswer(status, body, trimmedKey, host, endpoint.Model),
            TimeSpan.FromSeconds(endpoint.ResponseTimeoutSeconds), httpClient, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The one key whose Test also asks the model; its key is optional (local servers need none).</summary>
    public const string ModelCheckedSettingName = "apiEndpoint.apiKey";

    private static async Task<(bool Works, string Message)> SendAsync(HttpRequestMessage request, Func<HttpStatusCode, string, string, (bool, string)> describe,
        TimeSpan timeout, HttpClient? httpClient, CancellationToken cancellationToken)
    {
        using (request)
        using (CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutSource.CancelAfter(timeout);
            try
            {
                using HttpResponseMessage response = await (httpClient ?? SharedHttpClient).SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
                return describe(response.StatusCode, body, request.RequestUri!.Host);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (false, $"{request.RequestUri!.Host} didn't answer within {timeout.TotalSeconds:F0} s.");
            }
            catch (HttpRequestException unreachable)
            {
                return (false, $"Can't reach {request.RequestUri!.Host} ({unreachable.Message}).");
            }
        }
    }

    /// <summary>An 8x8 JPEG: Clicky sends screenshots, so the model must read images.</summary>
    private static readonly byte[] TinyJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAAIAAgDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDKooor94PhD//Z");

    /// <summary>
    /// One real request in the configured format, built by the API backend itself: the configured model (none when empty, so a
    /// local server uses its loaded one), a one-token cap, a short line and <see cref="TinyJpeg"/>. Costs next to nothing.
    /// </summary>
    internal static HttpRequestMessage BuildModelRequest(string plainKey, ApiEndpointSettings endpoint)
    {
        ApiEndpointSettings withTestedKey = new() { BaseUrl = endpoint.BaseUrl, ApiFormat = endpoint.ApiFormat, Model = endpoint.Model, ApiKey = plainKey };
        bool isAnthropicFormat = ApiEndpointChatBackend.IsAnthropicFormat(withTestedKey);
        CompanionChatRequest request = new("Reply with OK.", [new LabeledScreenshotImage(TinyJpeg, "A test image.")], [], "Reply with OK.");
        return ApiEndpointChatBackend.BuildRequest(request, withTestedKey, ApiEndpointChatBackend.BuildUri(withTestedKey, isAnthropicFormat ? "messages" : "chat/completions"),
            isAnthropicFormat, useMaxCompletionTokens: false, maxTokens: 1);
    }

    /// <summary>The model request's outcome: it answered, it can't read images, the model isn't there (or the key can't use it), or the server's error.</summary>
    internal static (bool Works, string Message) DescribeModelAnswer(HttpStatusCode statusCode, string body, string plainKey, string host, string model)
    {
        string modelName = model.Trim();
        int code = (int)statusCode;
        if (code / 100 == 2)
            return (true, modelName.Length > 0 ? $"Works: {modelName} answered ({host})." : $"Works: the model loaded on {host} answered.");
        string details = Details(body, plainKey);
        if (details.Contains("image", StringComparison.OrdinalIgnoreCase) || details.Contains("vision", StringComparison.OrdinalIgnoreCase))
            return (false, $"{(modelName.Length > 0 ? modelName : "This model")} can't read images; Pointling needs one that can.");
        if (details.Contains("model", StringComparison.OrdinalIgnoreCase)
            && (code is 403 or 404 || ModelProblemWords.Any(words => details.Contains(words, StringComparison.OrdinalIgnoreCase))))
            return (false, modelName.Length > 0 ? $"{host} has no model {modelName}, or your key can't use it." : $"{host} needs a model: fill in API model.");
        return (false, $"{host} answered HTTP {code}{(details.Length > 0 ? ": " + details : ".")}");
    }

    private static readonly string[] ModelProblemWords = ["not found", "does not exist", "invalid", "not allowed", "no access", "required"];

    internal static HttpRequestMessage BuildRequest(string settingName, string plainKey, ClickyConfiguration configuration)
    {
        MeetingTranscriptionSettings meeting = configuration.Meeting.Transcription;
        HttpRequestMessage request;
        switch (settingName)
        {
            case ModelCheckedSettingName:
                request = Get(configuration.ApiEndpoint.BaseUrl, "models", "apiEndpoint.baseUrl");
                // Like the backend: no key header without a key (a local server needs none).
                if (ApiEndpointChatBackend.IsAnthropicFormat(configuration.ApiEndpoint))
                {
                    if (plainKey.Length > 0) request.Headers.Add("x-api-key", plainKey);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                }
                else if (plainKey.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainKey);
                return request;
            case "dictation.api.apiKey":
                request = Get(configuration.Dictation.Api.BaseUrl, "models", "dictation.api.baseUrl");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainKey);
                return request;
            case "meeting.transcription.deepgram.apiKey":
                request = Get(meeting.Deepgram.BaseUrl, "v1/projects", "meeting.transcription.deepgram.baseUrl");
                request.Headers.Authorization = new AuthenticationHeaderValue("Token", plainKey);
                return request;
            case "meeting.transcription.assemblyAi.apiKey":
                // The key is checked on AssemblyAI's REST host: streaming.(eu.)assemblyai.com -> api.(eu.)assemblyai.com.
                string restBase = meeting.AssemblyAi.BaseUrl.Replace("://streaming.", "://api.", StringComparison.OrdinalIgnoreCase);
                request = Get(restBase, "v2/transcript?limit=1", "meeting.transcription.assemblyAi.baseUrl");
                request.Headers.TryAddWithoutValidation("Authorization", plainKey);
                return request;
            case "meeting.transcription.elevenLabs.apiKey":
                request = Get(meeting.ElevenLabs.BaseUrl, "v1/user", "meeting.transcription.elevenLabs.baseUrl");
                request.Headers.Add("xi-api-key", plainKey);
                return request;
            case "meeting.transcription.openAiCompatible.apiKey":
                request = Get(meeting.OpenAiCompatible.BaseUrl, "models", "meeting.transcription.openAiCompatible.baseUrl");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainKey);
                return request;
            case "meeting.transcription.geminiCompatible.apiKey":
                request = Get(meeting.GeminiCompatible.BaseUrl, "models?pageSize=1", "meeting.transcription.geminiCompatible.baseUrl");
                request.Headers.Add("x-goog-api-key", plainKey);
                return request;
            default:
                throw new InvalidOperationException($"Pointling can't test {settingName}.");
        }
    }

    private static HttpRequestMessage Get(string baseUrl, string route, string settingName) =>
        new(HttpMethod.Get, ApiEndpointChatBackend.BuildUri(baseUrl, route, settingName));

    internal static (bool Works, string Message) Describe(HttpStatusCode statusCode, string body, string plainKey, string host)
    {
        string details = Details(body, plainKey);
        int code = (int)statusCode;
        return code switch
        {
            >= 200 and < 300 => (true, $"The key works ({host})."),
            // A key limited to some features (ElevenLabs: speech to text only) may not read the account: it is still a real key.
            401 or 403 when body.Contains("missing_permissions", StringComparison.Ordinal) =>
                (true, $"{host} accepted the key; it isn't allowed to read the account, so its features weren't checked."),
            401 or 403 => (false, $"{host} turned the key down (HTTP {code}). Check you copied the whole key."),
            400 when details.Contains("API key", StringComparison.OrdinalIgnoreCase) => (false, $"{host} turned the key down: {details}"),
            404 or 405 => (true, $"{host} has no key check (HTTP {code}); the key is saved untested."),
            _ => (false, $"{host} answered HTTP {code}{(details.Length > 0 ? ": " + details : ".")}")
        };
    }

    /// <summary>The server's error message, the key masked (a service that echoes it back doesn't get it shown), cut to 200 characters.</summary>
    private static string Details(string body, string plainKey)
    {
        string details = AnthropicMessagesProtocol.DescribeApiError(body);
        if (plainKey.Length > 0) details = details.Replace(plainKey, "•••");
        return details.Length > 200 ? details[..200] + "…" : details;
    }
}
