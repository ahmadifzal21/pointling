using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Dictation heard live by a service (dictation.speechModel "elevenlabs", "assemblyai" or "deepgram").</summary>
public sealed class ServiceLiveDictationTests
{
    private sealed class ScriptedSocket : IMeetingSocket
    {
        public TaskCompletionSource ConnectGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<string?> Incoming { get; } = Channel.CreateUnbounded<string?>();
        public List<MeetingSocketMessage> Sent { get; } = [];
        public Uri? Uri { get; private set; }
        public IReadOnlyList<KeyValuePair<string, string>>? Headers { get; private set; }

        public async Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
        {
            Uri = uri;
            Headers = headers;
            await ConnectGate.Task.WaitAsync(cancellationToken);
        }

        public Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken)
        {
            lock (Sent) Sent.Add(message);
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken) => await Incoming.Reader.ReadAsync(cancellationToken);

        public int SentCount()
        {
            lock (Sent) return Sent.Count;
        }

        public void Dispose()
        {
        }
    }

    private static readonly float[] LoudSecond = [.. Enumerable.Range(0, SpeechClip.SampleRateHertz).Select(index => MathF.Sin(index / 5f) * 0.5f)];

    private static string Committed(string text) =>
        $$"""{"message_type":"committed_transcript_with_timestamps","text":"{{text}}","words":[{"type":"word","text":"x","start":0,"end":0.5}]}""";

    private static string Partial(string text) => $$"""{"message_type":"partial_transcript","text":"{{text}}"}""";

    private static async Task Until(Func<bool> condition)
    {
        for (int tries = 0; !condition(); tries++)
        {
            Assert.True(tries < 2000, "The condition never came true.");
            await Task.Delay(10);
        }
    }

    private static (DictationSpeechToText Dictation, ScriptedSocket Socket, List<string> Problems, List<float[]> HeardLocally) Rig(string speechModel, string apiKey = "key-1")
    {
        ScriptedSocket socket = new();
        List<float[]> heardLocally = [];
        FakeSpeechToTextTranscriber nemotron = new(samples =>
        {
            heardLocally.Add(samples);
            return Task.FromResult("heard locally");
        });
        DictationSpeechToText dictation = new(nemotron, createServiceSocket: () => socket);
        List<string> problems = [];
        dictation.StatusChanged += problems.Add;
        MeetingTranscriptionSettings meeting = new();
        meeting.GetService(speechModel)!.ApiKey = apiKey;
        dictation.Use(new DictationSettings { SpeechModel = speechModel }, meeting);
        return (dictation, socket, problems, heardLocally);
    }

    [Fact]
    public async Task ElevenLabs_ShowsWordsAsTheyAreSaid_KeepsWhatWasSaidWhileConnecting_AndEndsWithTheLastLine()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;
        List<(string Text, int? Stable)> heard = [];
        live.TextChanged += text => heard.Add((text, live.StableWordCount));

        live.Append(LoudSecond); // Said before the service has connected.
        Assert.Equal(0, socket.SentCount());
        socket.ConnectGate.SetResult();
        await Until(() => socket.SentCount() == 10); // One second in 100 ms frames.
        Assert.Equal("api.elevenlabs.io", socket.Uri!.Host);
        Assert.Contains(socket.Headers!, header => header is { Key: "xi-api-key", Value: "key-1" });

        socket.Incoming.Writer.TryWrite(Partial("hello wor"));
        socket.Incoming.Writer.TryWrite(Committed("Hello world."));
        socket.Incoming.Writer.TryWrite(Partial("and more"));
        await Until(() => heard.Count == 3);
        Assert.Equal([("hello wor", 0), ("Hello world.", 2), ("Hello world. and more", 2)], heard);

        Task<string> finishing = live.FinishAsync(CancellationToken.None);
        socket.Incoming.Writer.TryWrite(Committed("And more."));

        Assert.Equal("Hello world. And more.", await finishing);
        Assert.Empty(problems);
        Assert.Empty(heardLocally);
    }

    [Theory]
    [InlineData("deepgram", "api.deepgram.com")]
    [InlineData("assemblyai", "streaming.assemblyai.com")]
    public async Task TheOtherLiveServices_AreReachedWithTheirMeetingSettings(string speechModel, string host)
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, _, _) = Rig(speechModel);
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;

        await Until(() => socket.Uri is not null);

        Assert.IsType<ServiceLiveDictation>(live);
        Assert.Equal(host, socket.Uri!.Host);
    }

    [Fact]
    public async Task AServiceThatDrops_LeavesTheWholeNoteToTheLocalModel_AndSaysSo()
    {
        (DictationSpeechToText dictation, ScriptedSocket socket, List<string> problems, List<float[]> heardLocally) = Rig("elevenlabs");
        using ILiveTranscription live = dictation.BeginLiveTranscription()!;
        socket.ConnectGate.SetResult();
        live.Append(LoudSecond);
        await Until(() => socket.SentCount() == 10);

        socket.Incoming.Writer.TryWrite("""{"message_type":"quota_exceeded","error":"out of credit"}""");
        await Until(() => problems.Count == 1);
        live.Append(LoudSecond);

        Assert.Equal("heard locally", await live.FinishAsync(CancellationToken.None));
        Assert.Equal(2 * SpeechClip.SampleRateHertz, Assert.Single(heardLocally).Length);
        Assert.Contains("ElevenLabs stopped listening", problems[0]);
        Assert.Contains("out of credit", problems[0]);
    }

    [Fact]
    public void WithoutTheServicesKey_NemotronHearsTheNote_AndTheProblemIsReported()
    {
        (DictationSpeechToText dictation, _, List<string> problems, _) = Rig("elevenlabs", apiKey: "");

        Assert.Null(dictation.BeginLiveTranscription()); // The fake Nemotron has no live model: the note goes to it at the stop.
        Assert.Contains("needs your ElevenLabs key", Assert.Single(problems));
    }

    [Fact]
    public void WordsTheServiceMayStillRewrite_WaitForAPause_BeforeTheyAreCorrected()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("First line. Second one. still going", stableWordCount: 2);

        Assert.Equal("First line.", transcript.TakePhraseToPolish(atPause: false)); // "Second one." isn't committed yet.
        transcript.CompletePhrase("First line.");
        Assert.Null(transcript.TakePhraseToPolish(atPause: false));
        Assert.Equal("Second one. Still going", transcript.TakePhraseToPolish(atPause: true));
    }
}
