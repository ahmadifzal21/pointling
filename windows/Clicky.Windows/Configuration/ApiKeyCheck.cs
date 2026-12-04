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
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Works is true when the key can be saved: it was accepted, or the server has no way to check it.</summary>
    public static async Task<(bool Works, string Message)> CheckAsync(string settingName, string plainKey, ClickyConfiguration configuration,
        CancellationToken cancellationToken, HttpClient? httpClient = null)
    {
        HttpRequestMessage request;
        try
        {
            request = BuildRequest(settingName, plainKey.Trim(), configuration);
        }
        catch (InvalidOperationException setupError)
        {
            return (false, setupError.Message);
        }
        using (request)
        using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(CheckTimeout);
            try
            {
                using HttpResponseMessage response = await (httpClient ?? SharedHttpClient).SendAsync(request, timeout.Token).ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                return Describe(response.StatusCode, body, plainKey.Trim(), request.RequestUri!.Host);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (false, $"{request.RequestUri!.Host} didn't answer within {CheckTimeout.TotalSeconds:F0} s.");
            }
            catch (HttpRequestException unreachable)
            {
                return (false, $"Can't reach {request.RequestUri!.Host} ({unreachable.Message}).");
            }
        }
    }

    internal static HttpRequestMessage BuildRequest(string settingName, string plainKey, ClickyConfiguration configuration)
    {
        MeetingTranscriptionSettings meeting = configuration.Meeting.Transcription;
        HttpRequestMessage request;
        switch (settingName)
        {
            case "apiEndpoint.apiKey":
                request = Get(configuration.ApiEndpoint.BaseUrl, "models", "apiEndpoint.baseUrl");
                if (ApiEndpointChatBackend.IsAnthropicFormat(configuration.ApiEndpoint))
                {
                    request.Headers.Add("x-api-key", plainKey);
                    request.Headers.Add("anthropic-version", "2023-06-01");
                }
                else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainKey);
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
                throw new InvalidOperationException($"Clicky can't test {settingName}.");
        }
    }

    private static HttpRequestMessage Get(string baseUrl, string route, string settingName) =>
        new(HttpMethod.Get, ApiEndpointChatBackend.BuildUri(baseUrl, route, settingName));

    internal static (bool Works, string Message) Describe(HttpStatusCode statusCode, string body, string plainKey, string host)
    {
        string details = AnthropicMessagesProtocol.DescribeApiError(body);
        if (plainKey.Length > 0) details = details.Replace(plainKey, "•••"); // A service that echoes the key back doesn't get it shown.
        if (details.Length > 200) details = details[..200] + "…";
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
}
