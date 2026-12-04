using System.Text;
using System.Text.Json;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

/// <summary>The services' messages as their docs show them (checked 2 Dec 2026), with made-up values.</summary>
public sealed class MeetingStreamProtocolTests
{
    private static string Segments(MeetingStreamEvent parsed) =>
        string.Join(" | ", parsed.Segments.Select(segment => $"{segment.StartSeconds:F2}-{segment.EndSeconds:F2} {segment.Text}"));

    [Fact]
    public void Deepgram_AddressAndKey_TurnOffRetention_AndAskForSpeakersOnlyOnTheCall()
    {
        DeepgramStreamProtocol protocol = new();
        MeetingServiceSettings service = MeetingServiceSettings.DeepgramDefaults();

        Assert.Equal("wss://api.deepgram.com/v1/listen?model=nova-3&language=en&encoding=linear16&sample_rate=16000&channels=1&punctuate=true" +
            "&smart_format=true&endpointing=300&interim_results=true&diarize=true&mip_opt_out=true", protocol.BuildUri(service, "en", speakerLabels: true).AbsoluteUri);
        Assert.DoesNotContain("diarize", protocol.BuildUri(service, "", speakerLabels: false).Query);
        Assert.DoesNotContain("language", protocol.BuildUri(service, " ", speakerLabels: false).Query);
        Assert.Equal([new KeyValuePair<string, string>("Authorization", "Token dg-key")], protocol.Headers("dg-key"));
        Assert.Equal(new byte[] { 1, 2 }, protocol.AudioMessage([1, 2]).Binary);
        Assert.Equal("""{"type":"KeepAlive"}""", protocol.KeepAliveMessage!.Value.Text);
        Assert.Equal("""{"type":"CloseStream"}""", protocol.FinishMessage.Text);
    }

    [Fact]
    public void Deepgram_FinalResults_SplitIntoOneSpeakerRuns_AndEverythingElseIsNothingOrAnError()
    {
        DeepgramStreamProtocol protocol = new();
        const string final = """
            {"type":"Results","start":12.3,"is_final":true,"speech_final":true,"channel":{"alternatives":[{"transcript":"Hello there. Hi.",
             "words":[{"word":"hello","start":12.38,"end":12.78,"punctuated_word":"Hello","speaker":0},
                      {"word":"there","start":12.86,"end":13.26,"punctuated_word":"there.","speaker":0},
                      {"word":"hi","start":13.5,"end":13.7,"speaker":1}]}]}}
            """;

        Assert.Equal("12.38-13.26 Hello there. | 13.50-13.70 hi", Segments(protocol.Parse(final)));
        Assert.Equal(["0", "1"], protocol.Parse(final).Segments.Select(segment => segment.Speaker));
        Assert.Equal("1.00-1.50 ok", Segments(protocol.Parse("""{"type":"Results","is_final":true,"channel":{"alternatives":[{"words":[{"word":"ok","start":1,"end":1.5}]}]}}""")));
        Assert.Empty(protocol.Parse("[1]").Segments); // JSON, but not an object.
        Assert.Empty(protocol.Parse("""{"type":"Results","is_final":false,"channel":{"alternatives":[]}}""").Segments);
        Assert.Empty(protocol.Parse("""{"type":"Results","channel":{"alternatives":[{"transcript":"hel"}]}}""").Segments); // No is_final: in progress.
        Assert.Empty(protocol.Parse("""{"type":"Results","is_final":true}""").Segments);
        Assert.Empty(protocol.Parse("""{"type":"Results","channel":{"alternatives":[]}}""").Segments); // No is_final at all.
        Assert.Empty(protocol.Parse("""{"type":"Results","is_final":true,"channel":{"alternatives":[]}}""").Segments);
        Assert.Empty(protocol.Parse("""{"type":"Results","is_final":true,"channel":{"alternatives":[{"words":[{"start":1,"end":2}]}]}}""").Segments[0].Text);
        Assert.Empty(protocol.Parse("""{"type":"Metadata","duration":3}""").Segments);
        Assert.Same(MeetingStreamEvent.Nothing, protocol.Parse("not json"));
        Assert.Equal("Bad audio", protocol.Parse("""{"type":"Error","description":"Bad audio","message":"x"}""").Error);
        Assert.Equal("x", protocol.Parse("""{"type":"Error","message":"x"}""").Error);
        Assert.Equal("unknown error", protocol.Parse("""{"type":"Error"}""").Error);
        Assert.Equal("unknown error", protocol.Parse("""{"type":"Error","description":7}""").Error);
    }

    [Fact]
    public void AssemblyAi_AddressAndKey_AndTurnsInMilliseconds_OnlyWhenEndedAndFormatted()
    {
        AssemblyAiStreamProtocol protocol = new();
        MeetingServiceSettings service = MeetingServiceSettings.AssemblyAiDefaults();

        Assert.Equal("wss://streaming.assemblyai.com/v3/ws?sample_rate=16000&encoding=pcm_s16le&speech_model=assemblyai-stt-3-7-realtime" +
            "&speaker_labels=true&max_speakers=10", protocol.BuildUri(service, "en", speakerLabels: true).AbsoluteUri);
        Assert.DoesNotContain("speaker", protocol.BuildUri(service, "en", speakerLabels: false).Query);
        Assert.Equal([new KeyValuePair<string, string>("Authorization", "aai-key")], protocol.Headers("aai-key"));
        Assert.Equal(new byte[] { 3 }, protocol.AudioMessage([3]).Binary);
        Assert.Null(protocol.KeepAliveMessage);
        Assert.Equal("""{"type":"Terminate"}""", protocol.FinishMessage.Text);

        const string turn = """
            {"type":"Turn","turn_order":3,"turn_is_formatted":true,"end_of_turn":true,"transcript":"Good morning. Thanks.","speaker_label":"A",
             "words":[{"text":"Good","start":120,"end":280,"speaker":"A"},{"text":"morning.","start":280,"end":530,"speaker":"A"},
                      {"text":"Thanks.","start":900,"end":1200,"speaker":"B"},{"text":"all","start":1200,"end":1300}]}
            """;
        Assert.Equal("0.12-0.53 Good morning. | 0.90-1.30 Thanks. all", Segments(protocol.Parse(turn)));
        Assert.Empty(protocol.Parse("""{"type":"Turn","end_of_turn":false,"turn_is_formatted":true,"words":[]}""").Segments);
        Assert.Empty(protocol.Parse("""{"type":"Turn","end_of_turn":true,"turn_is_formatted":false,"words":[]}""").Segments);
        Assert.Empty(protocol.Parse("""{"type":"Turn","end_of_turn":true,"turn_is_formatted":true,"words":[{"start":1,"end":2}]}""").Segments[0].Text);
        Assert.Empty(protocol.Parse("""{"type":"Begin","id":"sess"}""").Segments);
        Assert.Same(MeetingStreamEvent.Nothing, protocol.Parse("{"));
        Assert.Empty(protocol.Parse("[1]").Segments);
        MeetingStreamEvent authError = protocol.Parse("""{"error":"Authentication error, API token missing/invalid."}""");
        Assert.True(authError.IsPermanent);
        MeetingStreamEvent otherError = protocol.Parse("""{"error":"Too many concurrent sessions"}""");
        Assert.False(otherError.IsPermanent);
        Assert.Equal("Too many concurrent sessions", otherError.Error);
    }

    [Fact]
    public void ElevenLabs_AddressKeyAndAudioJson_AndCommittedLinesWithTimes()
    {
        ElevenLabsStreamProtocol protocol = new();
        MeetingServiceSettings service = MeetingServiceSettings.ElevenLabsDefaults();

        Assert.Equal("wss://api.elevenlabs.io/v1/speech-to-text/realtime?model_id=scribe_v3_live&audio_format=pcm_16000&language_code=en" +
            "&commit_strategy=vad&include_timestamps=true&diarize=true", new ElevenLabsStreamProtocol().BuildUri(service, "en", speakerLabels: true).AbsoluteUri);
        Assert.DoesNotContain("diarize", protocol.BuildUri(service, "en", speakerLabels: false).Query); // The mic: one speaker, lines at once.
        Assert.DoesNotContain("diarize", new ElevenLabsStreamProtocol().BuildUri(new MeetingServiceSettings { BaseUrl = service.BaseUrl, Model = "scribe_v2_realtime" },
            "en", speakerLabels: true).Query); // A config saved with the old model: no labels asked, so it isn't refused.
        Assert.False(ElevenLabsStreamProtocol.SupportsSpeakerLabels(" Scribe_V1 "));
        Assert.Equal([new KeyValuePair<string, string>("xi-api-key", "el-key")], protocol.Headers("el-key"));
        JsonElement audio = JsonDocument.Parse(protocol.AudioMessage(Encoding.ASCII.GetBytes("hi")).Text!).RootElement;
        Assert.Equal("input_audio_chunk", audio.GetProperty("message_type").GetString());
        Assert.Equal("aGk=", audio.GetProperty("audio_base_64").GetString());
        Assert.False(audio.GetProperty("commit").GetBoolean());
        Assert.Equal(16000, audio.GetProperty("sample_rate").GetInt32());
        JsonElement finish = JsonDocument.Parse(protocol.FinishMessage.Text!).RootElement;
        Assert.True(finish.GetProperty("commit").GetBoolean());
        Assert.Equal("", finish.GetProperty("audio_base_64").GetString());
        Assert.Null(protocol.KeepAliveMessage);

        const string committed = """
            {"message_type":"committed_transcript_with_timestamps","text":" Hi there. ","language_code":"en",
             "words":[{"text":"Hi","start":4.10,"end":4.32,"type":"word"},{"text":" ","start":4.32,"end":4.36,"type":"spacing"},
                      {"text":"there.","start":4.36,"end":4.7,"type":"word"},{"text":" ","start":4.7,"end":4.8,"type":"spacing"}]}
            """;
        Assert.Equal("4.10-4.70 Hi there.", Segments(protocol.Parse(committed)));
        Assert.Empty(protocol.Parse("""{"message_type":"committed_transcript","text":"Hi there."}""").Segments);
        Assert.Empty(protocol.Parse("""{"message_type":"committed_transcript_with_timestamps","text":"Hi","words":[]}""").Segments);
        Assert.Empty(protocol.Parse("""{"message_type":"committed_transcript_with_timestamps","words":[{"text":"Hi","start":1,"end":2,"type":"word"}]}""").Segments);
        Assert.Empty(protocol.Parse("""{"message_type":"partial_transcript","text":"My"}""").Segments);
        Assert.Empty(protocol.Parse("""{"text":"no type"}""").Segments);
        Assert.Same(MeetingStreamEvent.Nothing, protocol.Parse("]"));
        Assert.Empty(protocol.Parse("[1]").Segments);
        MeetingStreamEvent authError = protocol.Parse("""{"message_type":"auth_error","error":"Invalid API key"}""");
        Assert.True(authError.IsPermanent);
        Assert.Equal("auth_error: Invalid API key", authError.Error);
        MeetingStreamEvent refusedSetting = protocol.Parse("""{"message_type":"invalid_request","error":"The 'diarize' parameter is only supported by scribe_v3_live."}""");
        Assert.True(refusedSetting.IsPermanent); // Settings the model refuses: reconnecting won't help.
        MeetingStreamEvent quota = protocol.Parse("""{"message_type":"quota_exceeded"}""");
        Assert.False(quota.IsPermanent);
        Assert.Equal("quota_exceeded: no details", quota.Error);
    }

    private static string Committed(double start, double end, string text) =>
        $$"""{"message_type":"committed_transcript_with_timestamps","text":"{{text}}","words":[{"text":"{{text}}","start":{{start}},"end":{{end}},"type":"word"}]}""";

    [Fact]
    public void ElevenLabs_WithSpeakerLabels_UsesTheDiarizedLine_InPlaceOfThePlainOne_AndFollowsMergedSpeakers()
    {
        ElevenLabsStreamProtocol protocol = new();
        protocol.BuildUri(MeetingServiceSettings.ElevenLabsDefaults(), "en", speakerLabels: true);

        Assert.Empty(protocol.Parse(Committed(1, 2, "Hi there.")).Segments); // Held for its speakers.
        const string diarized = """
            {"message_type":"diarized_transcript","segment_index":0,"text":"Hi there. Hello.",
             "words":[{"text":"Hi","start":1.0,"end":1.2,"type":"word","speaker_id":"speaker_0"},{"text":" ","start":1.2,"end":1.3,"type":"spacing"},
                      {"text":"there.","start":1.3,"end":1.6,"type":"word","speaker_id":"speaker_0"},
                      {"text":"Hello.","start":1.8,"end":2.0,"type":"word","speaker_id":"speaker_1"},{"text":"um","start":2.0,"end":2.1,"type":"word","speaker_id":null}]}
            """;
        MeetingStreamEvent parsed = protocol.Parse(diarized);
        Assert.Equal("1.00-1.60 Hi there. | 1.80-2.10 Hello. um", Segments(parsed));
        Assert.Equal(["speaker_0", "speaker_1"], parsed.Segments.Select(segment => segment.Speaker));

        Assert.Empty(protocol.Parse("""{"message_type":"speakers_merged","from_speaker_id":"speaker_1","to_speaker_id":"speaker_0"}""").Segments);
        Assert.Empty(protocol.Parse("""{"message_type":"speakers_merged","from_speaker_id":"speaker_2"}""").Segments); // Half a merge: ignored.
        Assert.Empty(protocol.Parse("""{"message_type":"speakers_merged","to_speaker_id":"speaker_0"}""").Segments); // The other half: ignored too.
        Assert.Empty(protocol.Parse(Committed(3, 4, "Right.")).Segments); // Speaker versions do come: always waits for them now.
        Assert.Empty(protocol.Parse(Committed(5, 6, "Okay.")).Segments);
        Assert.Empty(protocol.Parse(Committed(7, 8, "Sure.")).Segments);
        MeetingStreamEvent merged = protocol.Parse("""
            {"message_type":"diarized_transcript","words":[{"text":"Right.","start":3,"end":4,"type":"word","speaker_id":"speaker_1"}]}
            """);
        Assert.Equal("speaker_0", Assert.Single(merged.Segments).Speaker); // speaker_1 turned out to be speaker_0.
        MeetingStreamEvent textless = protocol.Parse("""
            {"message_type":"diarized_transcript","words":[{"text":"Okay.","start":5,"end":5.5,"type":"word","speaker_id":"speaker_0"},
                                                          {"start":5.5,"end":6,"type":"word","speaker_id":"speaker_0"}]}
            """);
        Assert.Equal("5.00-6.00 Okay. ", Segments(textless)); // A word with no text adds only a space, which the session trims.
    }

    [Fact]
    public void ElevenLabs_WhenNoSpeakerVersionComes_ThePlainLinesGoOutAfterThree_AndFromThenOnAtOnce()
    {
        ElevenLabsStreamProtocol protocol = new();
        protocol.BuildUri(MeetingServiceSettings.ElevenLabsDefaults(), "en", speakerLabels: true);

        Assert.Empty(protocol.Parse(Committed(1, 2, "One.")).Segments);
        Assert.Empty(protocol.Parse(Committed(3, 4, "Two.")).Segments);
        Assert.Equal("1.00-2.00 One. | 3.00-4.00 Two. | 5.00-6.00 Three.", Segments(protocol.Parse(Committed(5, 6, "Three."))));
        Assert.Equal("7.00-8.00 Four.", Segments(protocol.Parse(Committed(7, 8, "Four."))));
        Assert.Empty(protocol.Parse("""{"message_type":"diarized_transcript","words":[{"text":"One.","start":1,"end":2,"type":"word","speaker_id":"speaker_0"}]}""").Segments);
    }

    [Fact]
    public void EachService_SendsTheWordsInProgress_ForThePanel_ButNoLine()
    {
        MeetingStreamEvent deepgram = new DeepgramStreamProtocol().Parse(
            """{"type":"Results","is_final":false,"channel":{"alternatives":[{"transcript":" so the plan ","words":[]}]}}""");
        Assert.Equal("so the plan", deepgram.Partial);
        Assert.Empty(deepgram.Segments);
        Assert.Same(MeetingStreamEvent.Nothing, new DeepgramStreamProtocol().Parse("""{"type":"Results","is_final":false,"channel":{"alternatives":[{"transcript":""}]}}"""));

        Assert.Equal("good morn", new AssemblyAiStreamProtocol().Parse("""{"type":"Turn","end_of_turn":false,"transcript":"good morn","words":[]}""").Partial);
        Assert.Equal("good morning", new AssemblyAiStreamProtocol().Parse(
            """{"type":"Turn","end_of_turn":true,"turn_is_formatted":false,"transcript":"good morning","words":[]}""").Partial); // Not formatted yet.

        Assert.Equal("My phone number", new ElevenLabsStreamProtocol().Parse("""{"message_type":"partial_transcript","text":"My phone number"}""").Partial);
        Assert.Same(MeetingStreamEvent.Nothing, new ElevenLabsStreamProtocol().Parse("""{"message_type":"partial_transcript"}"""));
        Assert.Same(MeetingStreamEvent.Nothing, MeetingStreamEvent.InProgress("   "));
    }

    [Fact]
    public void StreamAddresses_FollowTheBaseUrl_KeepItsPort_AndRefuseUnencryptedRemoteHosts()
    {
        MeetingServiceSettings local = new() { BaseUrl = "http://127.0.0.1:8090", Model = "nova-3" };
        MeetingServiceSettings remotePlain = new() { BaseUrl = "http://deepgram.example.com" };
        MeetingServiceSettings regional = new() { BaseUrl = "https://api.eu.deepgram.com/", Model = "nova-3" };

        Assert.StartsWith("ws://127.0.0.1:8090/v1/listen?", new DeepgramStreamProtocol().BuildUri(local, "en", false).AbsoluteUri);
        Assert.StartsWith("wss://api.eu.deepgram.com/v1/listen?", new DeepgramStreamProtocol().BuildUri(regional, "en", false).AbsoluteUri);
        InvalidOperationException plain = Assert.Throws<InvalidOperationException>(() => new DeepgramStreamProtocol().BuildUri(remotePlain, "en", false));
        Assert.Contains("meeting.transcription.deepgram.baseUrl", plain.Message);
        Assert.Contains("must use https://", plain.Message);
    }

    [Fact]
    public void AHandOver_GivesTheEndOfASentence_BackToWhoeverWasSayingIt()
    {
        IReadOnlyList<MeetingStreamSegment> runs = MeetingStreamProtocolParts.SpeakerRuns(
            [(0, 1, "my", "A"), (1, 2, "level", "A"), (2, 3, "isn't", "A"), (3, 4, "there", "B"), (4, 5, "yet.", "B"), (5, 6, "Do", "B"), (6, 7, "you", "B")]);

        Assert.Equal(["A: my level isn't there yet.", "B: Do you"], runs.Select(run => $"{run.Speaker}: {run.Text}"));
        Assert.Equal(5, runs[0].EndSeconds);
        Assert.Equal(5, runs[1].StartSeconds);
    }

    [Theory]
    [InlineData("A done.|B Right. So", "A done.|B Right. So")] // The previous speaker had finished: nothing moves.
    [InlineData("A so|B one two three four. Next", "A so|B one two three four. Next")] // Too many words to be the tail of a sentence.
    [InlineData("A so|B yes.", "A so|B yes.")] // Moving the only word would leave the next speaker with nothing.
    [InlineData("A it's|B \"done.\" Then", "A it's \"done.\"|B Then")] // Closing quotes after the stop still end a sentence.
    [InlineData("A why|B not? Well|C sure! Okay", "A why not?|B Well sure!|C Okay")]
    public void HandOvers_MoveOnlyAShortSentenceTail(string spoken, string expected)
    {
        double time = 0;
        List<(double, double, string, string?)> words = [];
        foreach (string run in spoken.Split('|'))
        {
            string[] parts = run.Split(' ');
            foreach (string word in parts.Skip(1)) words.Add((time, ++time, word, parts[0]));
        }

        IReadOnlyList<MeetingStreamSegment> runs = MeetingStreamProtocolParts.SpeakerRuns(words);

        Assert.Equal(expected, string.Join("|", runs.Select(run => $"{run.Speaker} {run.Text}")));
    }

    [Theory]
    [InlineData("yet.", true)]
    [InlineData("really?", true)]
    [InlineData("wow!", true)]
    [InlineData("so,", false)]
    [InlineData("\"", false)]
    [InlineData("", false)]
    public void ASentenceEnds_AtAStopQuestionOrExclamationMark(string word, bool ends)
    {
        Assert.Equal(ends, MeetingStreamProtocolParts.EndsSentence(word));
    }

    [Theory]
    [InlineData("deepgram", typeof(DeepgramStreamProtocol))]
    [InlineData("assemblyai", typeof(AssemblyAiStreamProtocol))]
    [InlineData("elevenlabs", typeof(ElevenLabsStreamProtocol))]
    [InlineData("openai-compatible", null)]
    [InlineData("gemini-compatible", null)]
    [InlineData("local", null)]
    public void OnlyTheStreamingServices_HaveAStreamProtocol(string provider, Type? expected)
    {
        Assert.Equal(expected, MeetingStreamProtocol.ForProvider(provider)?.GetType());
    }

    [Fact]
    public void SpeakerRuns_AWordWithNoSpeakerJoinsTheRunBeforeIt_AndTheFirstWordStartsARunEvenWithout()
    {
        IReadOnlyList<MeetingStreamSegment> runs = MeetingStreamProtocolParts.SpeakerRuns(
            [(0, 1, "well", null), (1, 2, "yes", "A"), (2, 3, "no", "B"), (3, 4, "really", null)]);

        Assert.Equal(["well", "yes", "no really"], runs.Select(run => run.Text));
        Assert.Equal([null, "A", "B"], runs.Select(run => run.Speaker));
        Assert.Equal(4, runs[^1].EndSeconds);
    }
}
