using System.Buffers.Binary;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// Dictation through an OpenAI-compatible transcription API (<c>dictation.speechModel: "api"</c>, T14.2h): the whole note goes
/// as one WAV to <c>POST {baseUrl}/audio/transcriptions</c> when you stop, the request OpenWhispr and VoiceInk send to custom
/// endpoints. It has no live text. Settings are read when it is built; a config change builds a new one. Meeting notes use the
/// same request for each piece of a call (<c>meeting.transcription.openAiCompatible</c>), with their own setting names in errors.
/// </summary>
internal sealed class ApiDictationTranscriber : ISpeechToTextTranscriber
{
    // No redirects, like the chat API backend: the key never goes to a host it wasn't set for.
    private static readonly HttpClient SharedHttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024, // A transcript or a key check is far smaller; a bigger answer is refused.
    };

    private const string DictationApiName = "dictation API";
    private const string DictationSettingPrefix = "dictation.api";

    private readonly string model;
    private readonly string apiKey;
    private readonly string language;
    private readonly string prompt;
    private readonly int timeoutSeconds;
    private readonly string apiName;
    private readonly string settingPrefix;
    private readonly HttpClient httpClient;
    private readonly Uri requestUri;

    /// <exception cref="InvalidOperationException">The base URL is missing, not http(s), or plain http to another PC.</exception>
    public ApiDictationTranscriber(DictationApiSettings settings, HttpClient? httpClient = null)
        : this(settings.BaseUrl, settings.Model, settings.ApiKey, settings.Language, settings.Prompt, settings.TimeoutSeconds,
            DictationApiName, DictationSettingPrefix, httpClient)
    {
    }

    /// <summary>The same API for another feature: <paramref name="apiName"/> and <paramref name="settingPrefix"/> name it in errors.</summary>
    /// <exception cref="InvalidOperationException">The base URL is missing, not http(s), or plain http to another PC.</exception>
    public ApiDictationTranscriber(string baseUrl, string model, string apiKey, string language, string prompt, int timeoutSeconds,
        string apiName, string settingPrefix, HttpClient? httpClient = null)
    {
        this.model = model;
        this.apiKey = apiKey;
        this.language = language;
        this.prompt = prompt;
        this.timeoutSeconds = Math.Clamp(timeoutSeconds, DictationApiSettings.MinimumTimeoutSeconds, DictationApiSettings.MaximumTimeoutSeconds);
        this.apiName = apiName;
        this.settingPrefix = settingPrefix;
        this.httpClient = httpClient ?? SharedHttpClient;
        requestUri = ApiEndpointChatBackend.BuildUri(baseUrl, "audio/transcriptions", settingPrefix + ".baseUrl");
    }

    /// <summary>Where the audio goes ("api.groq.com"), for the notepad to say so.</summary>
    public string Host => requestUri.Host;

    /// <summary>The model asked for, for the log ("" when the server has only one).</summary>
    public string Model => model;

    public event Action<string>? StatusChanged { add { } remove { } }

    public void Prepare(VoiceSettings voiceSettings)
    {
    }

    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        using MultipartFormDataContent form = new();
        ByteArrayContent audio = new(ToWav(samples));
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "file", "dictation.wav");
        AddField(form, "model", model);
        AddField(form, "language", language);
        AddField(form, "prompt", prompt);
        AddField(form, "response_format", "json");
        using HttpRequestMessage request = new(HttpMethod.Post, requestUri) { Content = form };
        string plainKey = UserSecret.RevealKey(apiKey, settingPrefix + ".apiKey");
        if (plainKey.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plainKey);

        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(request, timeout.Token);
            string body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new ApiKeyRejectedException(DescribeHttpError((int)response.StatusCode, body, apiName, settingPrefix));
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException(DescribeHttpError((int)response.StatusCode, body, apiName, settingPrefix));
            return ReadText(body, settingPrefix);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {apiName} ({Host}) didn't answer within {timeoutSeconds} s.");
        }
    }

    private static void AddField(MultipartFormDataContent form, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) form.Add(new StringContent(value.Trim()), name);
    }

    /// <summary>The transcript from <c>{"text": "..."}</c>.</summary>
    internal static string ReadText(string responseBody, string settingPrefix = DictationSettingPrefix)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                return text.GetString()!.Trim();
        }
        catch (JsonException)
        {
        }
        throw new InvalidOperationException($"The API's answer has no \"text\". Check {settingPrefix}.baseUrl points to an OpenAI-compatible transcription API.");
    }

    internal static string DescribeHttpError(int statusCode, string responseBody, string apiName = DictationApiName, string settingPrefix = DictationSettingPrefix)
    {
        string details = AnthropicMessagesProtocol.DescribeApiError(responseBody); // Reads OpenAI's {"error":{"message"}} too.
        string hint = statusCode switch
        {
            401 or 403 => $" Check {settingPrefix}.apiKey.",
            404 => $" Check {settingPrefix}.baseUrl (it usually ends in /v1).",
            400 or 422 => $" Check {settingPrefix}.model and {settingPrefix}.language.",
            >= 300 and < 400 => $" The API redirected; Pointling doesn't follow redirects, so put the final URL in {settingPrefix}.baseUrl.",
            _ => ""
        };
        return $"The {apiName} returned HTTP {statusCode}.{hint}{(details.Length > 0 ? " " + details : "")}";
    }

    /// <summary>16 kHz mono samples in -1..1 as a 16-bit PCM WAV file.</summary>
    internal static byte[] ToWav(float[] samples)
    {
        const int headerBytes = 44;
        int dataBytes = samples.Length * 2;
        byte[] wav = new byte[headerBytes + dataBytes];
        Span<byte> header = wav;
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], 36 + dataBytes);
        "WAVEfmt "u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 16); // fmt chunk size
        BinaryPrimitives.WriteInt16LittleEndian(header[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], SpeechClip.SampleRateHertz);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], SpeechClip.SampleRateHertz * 2); // bytes per second
        BinaryPrimitives.WriteInt16LittleEndian(header[32..], 2); // block align
        BinaryPrimitives.WriteInt16LittleEndian(header[34..], 16); // bits per sample
        "data"u8.CopyTo(header[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..], dataBytes);
        for (int index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(headerBytes + index * 2), (short)Math.Round(Math.Clamp(samples[index], -1f, 1f) * short.MaxValue));
        return wav;
    }

    public void Dispose()
    {
    }
}
