using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Meeting pieces through Google's Gemini API, or a server with the same request: each piece goes as a WAV inside
/// <c>POST {baseUrl}/models/{model}:generateContent</c> with an instruction to write down exactly what was said.
/// </summary>
internal sealed class GeminiPieceTranscriber
{
    private const string SettingPrefix = "meeting.transcription.geminiCompatible";

    // No redirects, like every other API Clicky sends a key to: the key never goes to a host it wasn't set for.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024, // A transcript or a key check is far smaller; a bigger answer is refused.
    };

    private readonly string apiKey;
    private readonly string instruction;
    private readonly HttpClient httpClient;
    private readonly Uri requestUri;

    /// <exception cref="InvalidOperationException">The base URL or model is missing, or the URL isn't https (or http on this PC).</exception>
    public GeminiPieceTranscriber(MeetingServiceSettings service, string language, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(service.Model))
            throw new InvalidOperationException($"Set {SettingPrefix}.model, e.g. gemini-3.5-flash-lite.");
        apiKey = service.ApiKey;
        this.httpClient = httpClient ?? SharedHttpClient;
        requestUri = ApiEndpointChatBackend.BuildUri(service.BaseUrl, $"models/{Uri.EscapeDataString(service.Model.Trim())}:generateContent", SettingPrefix + ".baseUrl");
        string languageNote = string.IsNullOrWhiteSpace(language) ? "" : $" The speech is in the language with code \"{language.Trim()}\".";
        instruction = "Transcribe this audio from a meeting word for word, with punctuation." + languageNote +
            " Reply with the spoken words only. If nobody speaks, reply with nothing.";
    }

    public string Host => requestUri.Host;

    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        string body = JsonSerializer.Serialize(new
        {
            contents = new[]
            {
                new { parts = new object[] { new { text = instruction }, new { inline_data = new { mime_type = "audio/wav", data = Convert.ToBase64String(ApiDictationTranscriber.ToWav(samples)) } } } }
            },
            generationConfig = new { temperature = 0 }
        });
        using HttpRequestMessage request = new(HttpMethod.Post, requestUri) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("x-goog-api-key", UserSecret.RevealKey(apiKey, SettingPrefix + ".apiKey"));
        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            string responseBody = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            string details = AnthropicMessagesProtocol.DescribeApiError(responseBody); // Reads Google's {"error":{"message"}} too.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ApiKeyRejectedException($"The Gemini API turned the key down (HTTP {(int)response.StatusCode}). Check {SettingPrefix}.apiKey. {details}".TrimEnd());
            if (response.StatusCode == HttpStatusCode.BadRequest && details.Contains("API key", StringComparison.OrdinalIgnoreCase))
                throw new ApiKeyRejectedException($"The Gemini API turned the key down. Check {SettingPrefix}.apiKey. {details}");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"The Gemini API returned HTTP {(int)response.StatusCode}. Check {SettingPrefix}.baseUrl and .model. {details}".TrimEnd());
            return ReadText(responseBody);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Gemini API ({Host}) didn't answer within 60 s.");
        }
    }

    /// <summary>The text parts of the first candidate; empty when there is none (nothing said, or the answer was withheld).</summary>
    internal static string ReadText(string responseBody)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseBody);
            JsonElement candidate = MeetingStreamProtocolParts.Items(document.RootElement, "candidates").FirstOrDefault();
            if (candidate.ValueKind != JsonValueKind.Object || !candidate.TryGetProperty("content", out JsonElement content)) return "";
            return string.Concat(MeetingStreamProtocolParts.Items(content, "parts").Select(part => MeetingStreamProtocolParts.Text(part, "text"))).Trim();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"The Gemini API's answer isn't JSON. Check {SettingPrefix}.baseUrl points to a Gemini-compatible API.");
        }
    }
}

/// <summary>
/// A meeting heard piece by piece by a cloud service (OpenAI-compatible or Gemini), with local Whisper when the service fails
/// for a piece. A turned-down key switches the rest of the meeting to local; any other failure only affects that piece.
/// </summary>
internal sealed class MeetingPieceTranscriber(string serviceName, Func<float[], CancellationToken, Task<string>> transcribeInCloud,
    Func<float[], string>? transcribeLocally, Action<string> reportStatus)
{
    private volatile bool keyRejected;

    /// <summary>Called on the session's decode thread, one piece at a time.</summary>
    public string Transcribe(float[] samples)
    {
        if (!keyRejected)
        {
            try
            {
                return transcribeInCloud(samples, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ApiKeyRejectedException rejected)
            {
                keyRejected = true;
                reportStatus($"{serviceName} turned the key down, so local transcription hears the rest of this meeting. {rejected.Message}");
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: {serviceName} couldn't transcribe a piece ({exception.GetType().Name}); {(transcribeLocally is null ? "it is lost" : "local heard it")}.");
            }
        }
        return transcribeLocally?.Invoke(samples) ?? "";
    }
}
