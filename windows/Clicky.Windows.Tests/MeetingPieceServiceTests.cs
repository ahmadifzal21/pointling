using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The per-piece meeting services (OpenAI-compatible and Gemini), their local fallback, and "Test key".</summary>
public sealed class MeetingPieceServiceTests
{
    private sealed class FakeServer(Func<HttpRequestMessage, string, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        public FakeServer(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : this((request, body) => Task.FromResult(respond(request, body)))
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return await respond(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MeetingServiceSettings Gemini(string key = "gm-key") => new() { BaseUrl = "https://gemini.example.com/v1beta", Model = "gemini-3.5-flash-lite", ApiKey = key };

    [Fact]
    public async Task Gemini_SendsThePieceAsWav_WithTheKeyHeaderAndLanguage_AndReadsTheCandidatesText()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, """{"candidates":[{"content":{"parts":[{"text":" Hello "},{"text":"there."},{"inline":1}]}}]}"""));
        GeminiPieceTranscriber transcriber = new(Gemini(UserSecret.ProtectKey("gm-secret")), "en", new HttpClient(server));

        string text = await transcriber.TranscribeAsync([0f, 0.5f], CancellationToken.None);

        Assert.Equal("Hello there.", text);
        (HttpRequestMessage request, string body) = Assert.Single(server.Requests);
        Assert.Equal("https://gemini.example.com/v1beta/models/gemini-3.5-flash-lite:generateContent", request.RequestUri!.AbsoluteUri);
        Assert.Equal("gm-secret", request.Headers.GetValues("x-goog-api-key").Single());
        JsonElement parts = JsonDocument.Parse(body).RootElement.GetProperty("contents")[0].GetProperty("parts");
        Assert.Contains("\"en\"", parts[0].GetProperty("text").GetString());
        Assert.Equal(Convert.ToBase64String(ApiDictationTranscriber.ToWav([0f, 0.5f])), parts[1].GetProperty("inline_data").GetProperty("data").GetString());
        Assert.Equal("gemini.example.com", transcriber.Host);
    }

    [Theory]
    [InlineData("""{"candidates":[]}""", "")]
    [InlineData("""{"candidates":[{"finishReason":"SAFETY"}]}""", "")]
    [InlineData("""{"promptFeedback":{}}""", "")]
    [InlineData("""{"candidates":[{"content":{}}]}""", "")]
    public void Gemini_WithNoCandidateText_HeardNothing(string body, string expected)
    {
        Assert.Equal(expected, GeminiPieceTranscriber.ReadText(body));
    }

    [Fact]
    public async Task Gemini_TurnedDownKeys_OtherErrors_NonJson_AndTimeouts_SayWhatToCheck()
    {
        async Task<Exception> Fail(HttpStatusCode status, string body) => await Assert.ThrowsAnyAsync<Exception>(() =>
            new GeminiPieceTranscriber(Gemini(), "", new HttpClient(new FakeServer((_, _) => Json(status, body)))).TranscribeAsync([0f], CancellationToken.None));

        Assert.IsType<ApiKeyRejectedException>(await Fail(HttpStatusCode.Forbidden, "{}"));
        Exception invalidKey = await Fail(HttpStatusCode.BadRequest, """{"error":{"message":"API key not valid. Please pass a valid API key."}}""");
        Assert.IsType<ApiKeyRejectedException>(invalidKey);
        Assert.Contains("meeting.transcription.geminiCompatible.apiKey", invalidKey.Message);
        Exception badModel = await Fail(HttpStatusCode.BadRequest, """{"error":{"message":"model not found"}}""");
        Assert.IsType<InvalidOperationException>(badModel);
        Assert.Equal("The Gemini API returned HTTP 400. Check meeting.transcription.geminiCompatible.baseUrl and .model. model not found", badModel.Message);
        Assert.Contains("isn't JSON", (await Fail(HttpStatusCode.OK, "<html>")).Message);

        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => // Cancelled by the caller: not a timeout.
            new GeminiPieceTranscriber(Gemini(), "", new HttpClient(new CancelAfterHandler(new FakeServer((_, _) => Json(HttpStatusCode.OK, "{}"))))).TranscribeAsync([0f], cancelled.Token));
    }

    [Fact]
    public async Task Gemini_ThatNeverAnswers_TimesOutWithAMessage()
    {
        FakeServer neverAnswers = new(async (_, _) =>
        {
            await Task.Delay(Timeout.Infinite);
            return Json(HttpStatusCode.OK, "{}");
        });
        GeminiPieceTranscriber transcriber = new(Gemini(), "", new HttpClient(new CancelAfterHandler(neverAnswers)));

        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(() => transcriber.TranscribeAsync([0f], CancellationToken.None));
        Assert.Equal("The Gemini API (gemini.example.com) didn't answer within 60 s.", timeout.Message);
    }

    /// <summary>Stands in for the 60 s timeout firing: the request is cancelled as the inner token would be.</summary>
    private sealed class CancelAfterHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new OperationCanceledException();
    }

    [Fact]
    public void Gemini_NeedsAModel_AndASafeAddress()
    {
        Assert.Contains("geminiCompatible.model", Assert.Throws<InvalidOperationException>(() => new GeminiPieceTranscriber(new MeetingServiceSettings { BaseUrl = "https://x.test" }, "")).Message);
        Assert.Contains("must use https://", Assert.Throws<InvalidOperationException>(() =>
            new GeminiPieceTranscriber(new MeetingServiceSettings { BaseUrl = "http://gemini.example.com", Model = "m" }, "")).Message);
    }

    [Fact]
    public async Task OpenAiCompatible_ForMeetings_NamesTheMeetingSettings_AndATurnedDownKeyIsItsOwnError()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key"}}"""));
        ApiDictationTranscriber transcriber = new("https://api.example.com/v1", "gpt-transcribe", "sk-x", "en", "", 30,
            "meeting transcription API", "meeting.transcription.openAiCompatible", new HttpClient(server));

        ApiKeyRejectedException rejected = await Assert.ThrowsAsync<ApiKeyRejectedException>(() => transcriber.TranscribeAsync([0f], CancellationToken.None));

        Assert.Equal("The meeting transcription API returned HTTP 401. Check meeting.transcription.openAiCompatible.apiKey. Incorrect API key", rejected.Message);
        Assert.Contains("meeting.transcription.openAiCompatible.baseUrl", Assert.Throws<InvalidOperationException>(() =>
            ApiDictationTranscriber.ReadText("{}", "meeting.transcription.openAiCompatible")).Message);
    }

    [Fact]
    public void PieceTranscriber_UsesTheService_FallsBackPerPiece_AndAfterATurnedDownKeyStaysLocal()
    {
        Queue<Func<string>> cloudAnswers = new([() => "cloud words", () => throw new HttpRequestException("reset"), () => throw new ApiKeyRejectedException("HTTP 401"), () => "never asked"]);
        int cloudCalls = 0;
        List<string> statuses = [];
        MeetingPieceTranscriber transcriber = new("Gemini", (_, _) => { cloudCalls++; return Task.FromResult(cloudAnswers.Dequeue()()); },
            _ => "local words", statuses.Add);

        Assert.Equal("cloud words", transcriber.Transcribe([0f]));
        Assert.Equal("local words", transcriber.Transcribe([0f])); // One failed piece: local hears it.
        Assert.Equal("local words", transcriber.Transcribe([0f])); // Turned-down key: local from now on.
        Assert.Equal("local words", transcriber.Transcribe([0f]));

        Assert.Equal(3, cloudCalls);
        Assert.Equal("Gemini turned the key down, so local transcription hears the rest of this meeting. HTTP 401", Assert.Single(statuses));
    }

    [Fact]
    public void PieceTranscriber_WithoutLocal_LosesTheFailedPiece()
    {
        MeetingPieceTranscriber transcriber = new("OpenAI-compatible", (_, _) => throw new TimeoutException("slow"), null, _ => { });

        Assert.Equal("", transcriber.Transcribe([0f]));
    }

    private static ClickyConfiguration ConfigurationWithServices() => new()
    {
        ApiEndpoint = { BaseUrl = "https://chat.example.com/v1" },
        Dictation = { Api = { BaseUrl = "https://dictation.example.com/v1" } }
    };

    [Theory]
    [InlineData("apiEndpoint.apiKey", "https://chat.example.com/v1/models", "Authorization", "Bearer k")]
    [InlineData("dictation.api.apiKey", "https://dictation.example.com/v1/models", "Authorization", "Bearer k")]
    [InlineData("meeting.transcription.deepgram.apiKey", "https://api.deepgram.com/v1/projects", "Authorization", "Token k")]
    [InlineData("meeting.transcription.assemblyAi.apiKey", "https://api.assemblyai.com/v2/transcript?limit=1", "Authorization", "k")]
    [InlineData("meeting.transcription.elevenLabs.apiKey", "https://api.elevenlabs.io/v1/user", "xi-api-key", "k")]
    [InlineData("meeting.transcription.openAiCompatible.apiKey", "https://api.openai.com/v1/models", "Authorization", "Bearer k")]
    [InlineData("meeting.transcription.geminiCompatible.apiKey", "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1", "x-goog-api-key", "k")]
    public void KeyCheck_AsksEachServiceForSomethingCheapThatNeedsTheKey(string settingName, string expectedUri, string header, string expectedValue)
    {
        using HttpRequestMessage request = ApiKeyCheck.BuildRequest(settingName, "k", ConfigurationWithServices());

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(expectedUri, request.RequestUri!.AbsoluteUri);
        Assert.Equal(expectedValue, string.Join(" ", request.Headers.GetValues(header)));
    }

    [Fact]
    public void KeyCheck_TheClaudeFormatEndpoint_UsesItsOwnHeaders()
    {
        ClickyConfiguration configuration = ConfigurationWithServices();
        configuration.ApiEndpoint.ApiFormat = ApiEndpointSettings.AnthropicFormat;

        using HttpRequestMessage request = ApiKeyCheck.BuildRequest("apiEndpoint.apiKey", "k", configuration);

        Assert.Equal("k", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
        Assert.Null(request.Headers.Authorization);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{}", true, "The key works (host.test).")]
    [InlineData(HttpStatusCode.Unauthorized, "{}", false, "host.test turned the key down (HTTP 401). Check you copied the whole key.")]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":{"status":"invalid_api_key"}}""", false, "host.test turned the key down (HTTP 401). Check you copied the whole key.")]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":{"status":"missing_permissions"}}""", true,
        "host.test accepted the key; it isn't allowed to read the account, so its features weren't checked.")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"API key not valid: sk-secret"}}""", false, "host.test turned the key down: API key not valid: •••")]
    [InlineData(HttpStatusCode.NotFound, "", true, "host.test has no key check (HTTP 404); the key is saved untested.")]
    [InlineData(HttpStatusCode.InternalServerError, "", false, "host.test answered HTTP 500.")]
    [InlineData(HttpStatusCode.BadRequest, "bad request", false, "host.test answered HTTP 400: bad request")]
    public void KeyCheck_Answers_InPlainWords_WithoutEchoingTheKey(HttpStatusCode status, string body, bool works, string message)
    {
        Assert.Equal((works, message), ApiKeyCheck.Describe(status, body, "sk-secret", "host.test"));
    }

    [Fact]
    public void KeyCheck_CutsLongErrors_AndAnEmptyKeyMasksNothing()
    {
        (bool _, string message) = ApiKeyCheck.Describe(HttpStatusCode.BadGateway, new string('x', 300), "", "host.test");

        Assert.Equal($"host.test answered HTTP 502: {new string('x', 200)}…", message);
    }

    [Fact]
    public async Task KeyCheck_RunsTheRequest_AndReportsUnknownSettings_BadAddresses_UnreachableHosts_AndTimeouts()
    {
        ClickyConfiguration configuration = ConfigurationWithServices();
        FakeServer works = new((_, _) => Json(HttpStatusCode.OK, "{}"));
        Assert.Equal((true, "The key works (api.deepgram.com)."),
            await ApiKeyCheck.CheckAsync("meeting.transcription.deepgram.apiKey", " k ", configuration, CancellationToken.None, new HttpClient(works)));
        Assert.Equal("Token k", works.Requests[0].Request.Headers.Authorization!.ToString());

        Assert.Equal((false, "Pointling can't test voice.apiKey."), await ApiKeyCheck.CheckAsync("voice.apiKey", "k", configuration, CancellationToken.None));
        configuration.Meeting.Transcription.Deepgram.BaseUrl = "http://far.example.com";
        Assert.False((await ApiKeyCheck.CheckAsync("meeting.transcription.deepgram.apiKey", "k", configuration, CancellationToken.None)).Works);

        FakeServer unreachable = new((HttpRequestMessage _, string _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("No such host is known.")));
        Assert.Equal((false, "Can't reach dictation.example.com (No such host is known.)."),
            await ApiKeyCheck.CheckAsync("dictation.api.apiKey", "k", configuration, CancellationToken.None, new HttpClient(unreachable)));

        FakeServer silent = new((_, _) => Json(HttpStatusCode.OK, "{}"));
        Assert.Equal((false, "dictation.example.com didn't answer within 15 s."),
            await ApiKeyCheck.CheckAsync("dictation.api.apiKey", "k", configuration, CancellationToken.None, new HttpClient(new CancelAfterHandler(silent))));

        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ApiKeyCheck.CheckAsync("dictation.api.apiKey", "k", configuration, cancelled.Token, new HttpClient(new CancelAfterHandler(silent))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => // Clicky's own client, stopped before it sends anything.
            ApiKeyCheck.CheckAsync("dictation.api.apiKey", "k", configuration, cancelled.Token));
    }

    // ---- The answering API's Test also asks the model ----

    private static ClickyConfiguration AnsweringApi(string model, string format = ApiEndpointSettings.OpenAiFormat) => new()
    {
        ApiEndpoint = { BaseUrl = "https://chat.example.com/v1", Model = model, ApiFormat = format }
    };

    [Fact]
    public async Task AnsweringKey_ThenOneTinyRequestToTheModel_WithAnImageAndAOneTokenCap()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, "{}"));
        Assert.Equal((true, "Works: gpt-test answered (chat.example.com)."),
            await ApiKeyCheck.CheckAsync("apiEndpoint.apiKey", " sk-secret ", AnsweringApi(" gpt-test "), CancellationToken.None, new HttpClient(server)));

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("https://chat.example.com/v1/models", server.Requests[0].Request.RequestUri!.AbsoluteUri);
        (HttpRequestMessage chat, string body) = server.Requests[1];
        Assert.Equal((HttpMethod.Post, "https://chat.example.com/v1/chat/completions"), (chat.Method, chat.RequestUri!.AbsoluteUri));
        Assert.Equal("Bearer sk-secret", chat.Headers.Authorization!.ToString());
        JsonElement request = JsonDocument.Parse(body).RootElement;
        Assert.Equal(("gpt-test", 1), (request.GetProperty("model").GetString(), request.GetProperty("max_tokens").GetInt32()));
        Assert.StartsWith("data:image/jpeg;base64,", request.GetProperty("messages")[1].GetProperty("content")[0].GetProperty("image_url").GetProperty("url").GetString());

        // The Claude format: the Messages API, its headers, an image block.
        FakeServer claude = new((_, _) => Json(HttpStatusCode.OK, "{}"));
        Assert.True((await ApiKeyCheck.CheckAsync("apiEndpoint.apiKey", "sk-ant", AnsweringApi("claude-test", ApiEndpointSettings.AnthropicFormat), CancellationToken.None,
            new HttpClient(claude))).Works);
        (HttpRequestMessage messages, string messagesBody) = claude.Requests[1];
        Assert.Equal("https://chat.example.com/v1/messages", messages.RequestUri!.AbsoluteUri);
        Assert.Equal("sk-ant", messages.Headers.GetValues("x-api-key").Single());
        JsonElement messagesRequest = JsonDocument.Parse(messagesBody).RootElement;
        Assert.Equal(1, messagesRequest.GetProperty("max_tokens").GetInt32());
        Assert.Equal("image", messagesRequest.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task AnsweringKey_WithNoKeyAndNoModel_AsksTheLocalServersLoadedModel()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.OK, "{}"));
        ClickyConfiguration local = AnsweringApi("");
        local.ApiEndpoint.BaseUrl = "http://127.0.0.1:8080/v1";
        Assert.Equal((true, "Works: the model loaded on 127.0.0.1 answered."),
            await ApiKeyCheck.CheckAsync("apiEndpoint.apiKey", "", local, CancellationToken.None, new HttpClient(server)));
        Assert.All(server.Requests, sent => Assert.Null(sent.Request.Headers.Authorization));
        Assert.False(JsonDocument.Parse(server.Requests[1].Body).RootElement.TryGetProperty("model", out _));

        local.ApiEndpoint.ApiFormat = ApiEndpointSettings.AnthropicFormat;
        using HttpRequestMessage keyless = ApiKeyCheck.BuildRequest("apiEndpoint.apiKey", "", local);
        Assert.False(keyless.Headers.Contains("x-api-key"));
    }

    [Fact]
    public async Task AnsweringKey_ThatFailsItsOwnCheck_DoesNotAskTheModel()
    {
        FakeServer server = new((_, _) => Json(HttpStatusCode.Unauthorized, "{}"));
        Assert.False((await ApiKeyCheck.CheckAsync("apiEndpoint.apiKey", "k", AnsweringApi("m"), CancellationToken.None, new HttpClient(server))).Works);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"image input is not supported - hint: you may need to provide the mmproj"}}""", "m", "m can't read images; Pointling needs one that can.")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"Vision is unavailable"}}""", "", "This model can't read images; Pointling needs one that can.")]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"message":"The model `m` does not exist or you do not have access to it."}}""", "m", "chat.example.com has no model m, or your key can't use it.")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","message":"model: Field required"}}""", "", "chat.example.com needs a model: fill in API model.")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"model is busy"}}""", "m", "chat.example.com answered HTTP 400: model is busy")]
    [InlineData(HttpStatusCode.InternalServerError, "", "m", "chat.example.com answered HTTP 500.")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":{"message":"Rate limit for sk-secret"}}""", "m", "chat.example.com answered HTTP 429: Rate limit for •••")]
    public async Task AnsweringKey_SaysWhatTheModelsAnswerMeans(HttpStatusCode status, string body, string model, string message)
    {
        FakeServer server = new((request, _) => request.Method == HttpMethod.Get ? Json(HttpStatusCode.OK, "{}") : Json(status, body));
        Assert.Equal((false, message), await ApiKeyCheck.CheckAsync("apiEndpoint.apiKey", "sk-secret", AnsweringApi(model), CancellationToken.None, new HttpClient(server)));
    }
}
