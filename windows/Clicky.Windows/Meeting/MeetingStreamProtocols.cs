using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Meeting;

/// <summary>Shared pieces of the three streaming protocols: the address check and JSON reading.</summary>
internal static class MeetingStreamProtocolParts
{
    /// <summary>
    /// "{baseUrl}/{route}?{query}" as a WebSocket address. The base must be https (wss), or http on this PC only, like every
    /// other address Clicky sends a key to.
    /// </summary>
    public static Uri StreamUri(string baseUrl, string route, string settingName, IEnumerable<(string Name, string? Value)> query)
    {
        Uri httpUri = ApiEndpointChatBackend.BuildUri(baseUrl, route, settingName);
        UriBuilder builder = new(httpUri) { Scheme = httpUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", Port = httpUri.IsDefaultPort ? -1 : httpUri.Port };
        builder.Query = string.Join("&", query.Where(parameter => !string.IsNullOrWhiteSpace(parameter.Value))
            .Select(parameter => $"{parameter.Name}={Uri.EscapeDataString(parameter.Value!.Trim())}"));
        return builder.Uri;
    }

    public static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    public static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    /// <summary>At most this many words at the start of a speaker's run can be the end of the previous speaker's sentence.</summary>
    internal const int HandOverWords = 3;

    /// <summary>
    /// Words as runs of one speaker each (a word with no speaker joins the run before it). At a hand-over the service often gives
    /// the last words of one person's sentence to the next person, because it compares voices over a second or so of audio
    /// that holds both: when the previous run stops mid-sentence and the next one opens with up to
    /// <see cref="HandOverWords"/> words that finish a sentence, those words go back to the previous speaker.
    /// </summary>
    public static IReadOnlyList<MeetingStreamSegment> SpeakerRuns(IEnumerable<(double Start, double End, string Text, string? Speaker)> words)
    {
        List<List<(double Start, double End, string Text, string? Speaker)>> runs = [];
        foreach ((double Start, double End, string Text, string? Speaker) word in words)
        {
            if (runs.Count > 0 && (word.Speaker is null || word.Speaker == runs[^1][0].Speaker)) runs[^1].Add(word);
            else runs.Add([word]);
        }
        for (int index = 1; index < runs.Count; index++)
        {
            if (EndsSentence(runs[index - 1][^1].Text)) continue;
            int sentenceEnd = runs[index].FindIndex(0, Math.Min(HandOverWords, runs[index].Count - 1), word => EndsSentence(word.Text));
            if (sentenceEnd < 0) continue;
            runs[index - 1].AddRange(runs[index].Take(sentenceEnd + 1));
            runs[index].RemoveRange(0, sentenceEnd + 1);
        }
        return [.. runs.Select(run => new MeetingStreamSegment(run[0].Start, run[^1].End, string.Join(" ", run.Select(word => word.Text)), run[0].Speaker))];
    }

    internal static bool EndsSentence(string word) => word.TrimEnd('"', '\'', ')', '”', '’') is [.., '.' or '?' or '!'];

    /// <summary>Parses a service message, or null when it isn't JSON (ignored rather than ending the stream).</summary>
    public static JsonDocument? TryParse(string message)
    {
        try
        {
            return JsonDocument.Parse(message);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Deepgram live (Nova-3): raw PCM frames, finished results per pause, a speaker number per word, and <c>mip_opt_out</c> so
/// Deepgram keeps neither audio nor transcript. Speakers use <c>diarize=true</c> (Deepgram's v1 diarizer): on a 4-person
/// recording it told 4 voices apart, where the newer <c>diarize_model=latest</c> put almost every line under one speaker.
/// </summary>
internal sealed class DeepgramStreamProtocol : MeetingStreamProtocol
{
    public override Uri BuildUri(MeetingServiceSettings service, string language, bool speakerLabels) =>
        MeetingStreamProtocolParts.StreamUri(service.BaseUrl, "v1/listen", "meeting.transcription.deepgram.baseUrl",
        [
            ("model", service.Model), ("language", language), ("encoding", "linear16"), ("sample_rate", "16000"), ("channels", "1"),
            ("punctuate", "true"), ("smart_format", "true"), ("endpointing", "300"), ("interim_results", "true"),
            ("diarize", speakerLabels ? "true" : null),
            ("mip_opt_out", "true")
        ]);

    public override IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey) => [new("Authorization", "Token " + apiKey)];

    public override MeetingSocketMessage AudioMessage(byte[] pcm16) => MeetingSocketMessage.FromBinary(pcm16);

    public override MeetingSocketMessage? KeepAliveMessage { get; } = MeetingSocketMessage.FromText("""{"type":"KeepAlive"}""");

    public override MeetingSocketMessage FinishMessage { get; } = MeetingSocketMessage.FromText("""{"type":"CloseStream"}""");

    public override MeetingStreamEvent Parse(string message)
    {
        using JsonDocument? document = MeetingStreamProtocolParts.TryParse(message);
        if (document is null) return MeetingStreamEvent.Nothing;
        JsonElement root = document.RootElement;
        string? type = MeetingStreamProtocolParts.Text(root, "type");
        if (type == "Error")
            return new([], MeetingStreamProtocolParts.Text(root, "description") ?? MeetingStreamProtocolParts.Text(root, "message") ?? "unknown error");
        if (type != "Results" || !root.TryGetProperty("channel", out JsonElement channel)) return MeetingStreamEvent.Nothing;
        JsonElement alternative = MeetingStreamProtocolParts.Items(channel, "alternatives").FirstOrDefault();
        if (alternative.ValueKind != JsonValueKind.Object) return MeetingStreamEvent.Nothing;
        if (!MeetingStreamProtocolParts.IsTrue(root, "is_final")) return MeetingStreamEvent.InProgress(MeetingStreamProtocolParts.Text(alternative, "transcript"));
        return new(MeetingStreamProtocolParts.SpeakerRuns(MeetingStreamProtocolParts.Items(alternative, "words").Select(word => (
            word.GetProperty("start").GetDouble(), word.GetProperty("end").GetDouble(),
            MeetingStreamProtocolParts.Text(word, "punctuated_word") ?? MeetingStreamProtocolParts.Text(word, "word") ?? "",
            word.TryGetProperty("speaker", out JsonElement speaker) ? speaker.GetRawText() : null))));
    }
}

/// <summary>
/// AssemblyAI Universal-Streaming v3: raw PCM frames, a finished turn when it is both ended and formatted, word times in
/// milliseconds. It keeps nothing only when the account has opted out of model training (there is no per-request flag).
/// </summary>
internal sealed class AssemblyAiStreamProtocol : MeetingStreamProtocol
{
    public override Uri BuildUri(MeetingServiceSettings service, string language, bool speakerLabels) =>
        MeetingStreamProtocolParts.StreamUri(service.BaseUrl, "v3/ws", "meeting.transcription.assemblyAi.baseUrl",
        [
            ("sample_rate", "16000"), ("encoding", "pcm_s16le"), ("speech_model", service.Model),
            ("speaker_labels", speakerLabels ? "true" : null), ("max_speakers", speakerLabels ? "10" : null)
        ]);

    public override IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey) => [new("Authorization", apiKey)];

    public override MeetingSocketMessage AudioMessage(byte[] pcm16) => MeetingSocketMessage.FromBinary(pcm16);

    /// <summary>AssemblyAI's KeepAlive only counts with an inactivity timeout set, so quiet stretches send silence.</summary>
    public override MeetingSocketMessage? KeepAliveMessage => null;

    public override MeetingSocketMessage FinishMessage { get; } = MeetingSocketMessage.FromText("""{"type":"Terminate"}""");

    public override MeetingStreamEvent Parse(string message)
    {
        using JsonDocument? document = MeetingStreamProtocolParts.TryParse(message);
        if (document is null) return MeetingStreamEvent.Nothing;
        JsonElement root = document.RootElement;
        string? type = MeetingStreamProtocolParts.Text(root, "type");
        if (MeetingStreamProtocolParts.Text(root, "error") is { } error)
            return new([], error, IsPermanent: error.Contains("auth", StringComparison.OrdinalIgnoreCase));
        if (type != "Turn") return MeetingStreamEvent.Nothing;
        if (!MeetingStreamProtocolParts.IsTrue(root, "end_of_turn") || !MeetingStreamProtocolParts.IsTrue(root, "turn_is_formatted"))
            return MeetingStreamEvent.InProgress(MeetingStreamProtocolParts.Text(root, "transcript"));
        return new(MeetingStreamProtocolParts.SpeakerRuns(MeetingStreamProtocolParts.Items(root, "words").Select(word => (
            word.GetProperty("start").GetDouble() / 1000, word.GetProperty("end").GetDouble() / 1000,
            MeetingStreamProtocolParts.Text(word, "text") ?? "", MeetingStreamProtocolParts.Text(word, "speaker")))));
    }
}

/// <summary>
/// ElevenLabs Scribe realtime: base64 audio in JSON, lines committed at each pause (its own voice detection), word times when
/// asked for. With speaker labels on, each committed line is sent again later as a "diarized" one with a speaker per word, in
/// the same order: that one is used, and the plain one dropped. If no diarized line has come after
/// <see cref="CommittedLinesBeforeGivingUp"/> committed ones (a model without speaker labels), the plain lines are used after
/// all. "Speakers merged" messages are followed. One instance per stream: it keeps that state, per connection.
/// </summary>
internal sealed class ElevenLabsStreamProtocol : MeetingStreamProtocol
{
    /// <summary>Errors a reconnect can't cure: the key, the terms, or settings the model refuses (speaker labels on scribe_v2).</summary>
    private static readonly HashSet<string> PermanentErrorTypes = ["auth_error", "unaccepted_terms", "invalid_request"];

    /// <summary>Committed lines held for their diarized versions before deciding none are coming.</summary>
    internal const int CommittedLinesBeforeGivingUp = 3;

    private readonly Queue<MeetingStreamSegment> committedAwaitingSpeakers = new();
    private readonly Dictionary<string, string> mergedSpeakers = [];
    private bool speakerLabelsAsked;
    private bool diarizedLinesArrive;
    private bool diarizedLinesMissing;

    private static readonly HashSet<string> ErrorTypes =
    [
        "error", "auth_error", "quota_exceeded", "commit_throttled", "unaccepted_terms", "rate_limited", "queue_overflow",
        "resource_exhausted", "session_time_limit_exceeded", "input_error", "invalid_request", "chunk_size_exceeded",
        "insufficient_audio_activity", "transcriber_error"
    ];

    public override Uri BuildUri(MeetingServiceSettings service, string language, bool speakerLabels) =>
        MeetingStreamProtocolParts.StreamUri(service.BaseUrl, "v1/speech-to-text/realtime", "meeting.transcription.elevenLabs.baseUrl",
        [
            ("model_id", service.Model), ("audio_format", "pcm_16000"), ("language_code", language), ("commit_strategy", "vad"),
            ("include_timestamps", "true"), ("diarize", (speakerLabelsAsked = speakerLabels && SupportsSpeakerLabels(service.Model)) ? "true" : null)
        ]);

    public override IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey) => [new("xi-api-key", apiKey)];

    public override MeetingSocketMessage AudioMessage(byte[] pcm16) => MeetingSocketMessage.FromText(AudioChunk(Convert.ToBase64String(pcm16), commit: false));

    /// <summary>ElevenLabs closes after 15 s without a message and has no keep-alive message, so quiet stretches send silence.</summary>
    public override MeetingSocketMessage? KeepAliveMessage => null;

    public override MeetingSocketMessage FinishMessage { get; } = MeetingSocketMessage.FromText(AudioChunk("", commit: true));

    private static string AudioChunk(string base64Audio, bool commit) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["message_type"] = "input_audio_chunk", ["audio_base_64"] = base64Audio, ["commit"] = commit, ["sample_rate"] = 16000
    });

    public override MeetingStreamEvent Parse(string message)
    {
        using JsonDocument? document = MeetingStreamProtocolParts.TryParse(message);
        if (document is null) return MeetingStreamEvent.Nothing;
        JsonElement root = document.RootElement;
        string? type = MeetingStreamProtocolParts.Text(root, "message_type");
        if (type is not null && ErrorTypes.Contains(type))
            return new([], $"{type}: {MeetingStreamProtocolParts.Text(root, "error") ?? "no details"}", IsPermanent: PermanentErrorTypes.Contains(type));
        if (type == "speakers_merged")
        {
            if (MeetingStreamProtocolParts.Text(root, "from_speaker_id") is { } from && MeetingStreamProtocolParts.Text(root, "to_speaker_id") is { } to)
                mergedSpeakers[from] = to;
            return MeetingStreamEvent.Nothing;
        }
        if (type == "diarized_transcript") return Diarized(root);
        if (type == "partial_transcript") return MeetingStreamEvent.InProgress(MeetingStreamProtocolParts.Text(root, "text"));
        if (type != "committed_transcript_with_timestamps") return MeetingStreamEvent.Nothing;
        JsonElement[] words = Words(root);
        string text = (MeetingStreamProtocolParts.Text(root, "text") ?? "").Trim();
        if (words.Length == 0 || text.Length == 0) return MeetingStreamEvent.Nothing;
        MeetingStreamSegment committed = new(words[0].GetProperty("start").GetDouble(), words[^1].GetProperty("end").GetDouble(), text);
        if (!speakerLabelsAsked || diarizedLinesMissing) return new([committed]);
        committedAwaitingSpeakers.Enqueue(committed);
        if (diarizedLinesArrive || committedAwaitingSpeakers.Count < CommittedLinesBeforeGivingUp) return MeetingStreamEvent.Nothing;
        // No speaker version came for several lines: this model doesn't label speakers, so the plain lines go out.
        diarizedLinesMissing = true;
        MeetingStreamSegment[] held = [.. committedAwaitingSpeakers];
        committedAwaitingSpeakers.Clear();
        return new(held);
    }

    /// <summary>
    /// The old connection's merges and its lines still waiting for speakers don't carry over: the new one numbers speakers
    /// afresh, and the waiting lines' audio is decoded locally after the drop. Whether the model labels speakers does carry over.
    /// </summary>
    public override void NewConnection()
    {
        committedAwaitingSpeakers.Clear();
        mergedSpeakers.Clear();
    }

    /// <summary>A committed line again, a speaker per word: it replaces the oldest plain line still waiting.</summary>
    private MeetingStreamEvent Diarized(JsonElement root)
    {
        if (diarizedLinesMissing) return MeetingStreamEvent.Nothing; // Already gone out as plain lines.
        diarizedLinesArrive = true;
        committedAwaitingSpeakers.TryDequeue(out _);
        return new(MeetingStreamProtocolParts.SpeakerRuns(Words(root).Select(word => (
            word.GetProperty("start").GetDouble(), word.GetProperty("end").GetDouble(), MeetingStreamProtocolParts.Text(word, "text") ?? "",
            MeetingStreamProtocolParts.Text(word, "speaker_id") is { } speaker ? mergedSpeakers.GetValueOrDefault(speaker, speaker) : null))));
    }

    /// <summary>scribe_v1 and scribe_v2 refuse speaker labels when streaming; a config saved with one still works, unlabelled.</summary>
    internal static bool SupportsSpeakerLabels(string model) =>
        !model.Trim().StartsWith("scribe_v1", StringComparison.OrdinalIgnoreCase) && !model.Trim().StartsWith("scribe_v2", StringComparison.OrdinalIgnoreCase);

    private static JsonElement[] Words(JsonElement root) =>
        [.. MeetingStreamProtocolParts.Items(root, "words").Where(word => MeetingStreamProtocolParts.Text(word, "type") == "word")];
}
