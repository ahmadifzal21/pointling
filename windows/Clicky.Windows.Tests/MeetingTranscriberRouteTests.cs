using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingTranscriberRouteTests
{
    /// <summary>"seg:start:end:text" is a finished line, "err:x" an error the stream reconnects after.</summary>
    private sealed class FakeProtocol : MeetingStreamProtocol
    {
        public override Uri BuildUri(MeetingServiceSettings service, string language, bool speakerLabels) => new("wss://example.test/listen");
        public override IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey) => [];
        public override MeetingSocketMessage AudioMessage(byte[] pcm16) => MeetingSocketMessage.FromBinary(pcm16);
        public override MeetingSocketMessage? KeepAliveMessage => null;
        public override MeetingSocketMessage FinishMessage => MeetingSocketMessage.FromText("fin");

        public override MeetingStreamEvent Parse(string message)
        {
            string[] parts = message.Split(':');
            return parts[0] == "seg" ? new([new MeetingStreamSegment(double.Parse(parts[1]), double.Parse(parts[2]), parts[3])]) : new([], parts[1]);
        }
    }

    /// <summary>Connects when the test says; the finish message can be held to keep a stream finishing.</summary>
    private sealed class FakeSocket : IMeetingSocket
    {
        private readonly List<byte[]> audio = [];

        public FakeSocket(bool holdFinish)
        {
            if (!holdFinish) FinishGate.SetResult();
        }

        public TaskCompletionSource ConnectGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<string?> Incoming { get; } = Channel.CreateUnbounded<string?>();

        public byte[][] Audio()
        {
            lock (audio) return [.. audio];
        }

        public async Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken) =>
            await ConnectGate.Task.WaitAsync(cancellationToken);

        public async Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken)
        {
            if (message.Binary is { } binary)
            {
                lock (audio) audio.Add(binary);
                return;
            }
            await FinishGate.Task.WaitAsync(cancellationToken); // The finish message: the service closes after its last words.
            Incoming.Writer.TryWrite(null);
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken) => await Incoming.Reader.ReadAsync(cancellationToken);

        public void Dispose()
        {
        }
    }

    private sealed record Opened(string Provider, MeetingStreamOrigin Origin, FakeSocket Socket, MeetingLiveStream Live, MeetingAudioHistory History)
    {
        public MeetingAudioSource Source => Origin.Source;
    }

    private sealed class Rig
    {
        private readonly List<(MeetingAudioSource Source, MeetingAudioPiece Piece)> decoded = [];
        private readonly List<Opened> opened = [];

        public MeetingTranscriberRoute Route { get; private set; } = null!;

        public Rig Start(MeetingTranscriberPlan plan)
        {
            Route = new MeetingTranscriberRoute(plan, (source, piece) => { lock (decoded) decoded.Add((source, piece)); });
            return this;
        }

        public (MeetingAudioSource Source, double Start)[] Decoded()
        {
            lock (decoded) return [.. decoded.Select(entry => (entry.Source, entry.Piece.Start.TotalSeconds))];
        }

        public Opened[] OpenedStreams()
        {
            lock (opened) return [.. opened];
        }

        public static MeetingTranscriberPlan Local() => new("local", _ => "heard here");

        public MeetingTranscriberPlan Streaming(string provider, bool holdFinish = false) => new(provider, _ => "a gap", (origin, history) =>
        {
            FakeSocket socket = new(holdFinish);
            // A dropped stream waits to reconnect until it is told to finish.
            MeetingLiveStream live = new(new FakeProtocol(), new Uri("wss://example.test/listen"), [], () => socket,
                (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken), keepAliveAfter: TimeSpan.FromMinutes(5));
            lock (opened) opened.Add(new Opened(provider, origin, socket, live, history));
            return live;
        });

        /// <summary>Connects the stream; its handlers run after the route's, so the route has seen it when this returns.</summary>
        public static async Task ConnectAsync(Opened stream)
        {
            TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stream.Live.Connected += _ => connected.TrySetResult();
            stream.Socket.ConnectGate.SetResult();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public static async Task ReceiveLineAsync(Opened stream, string message)
        {
            TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stream.Live.LineFinished += (_, _, _, _) => received.TrySetResult();
            stream.Socket.Incoming.Writer.TryWrite(message);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // Meeting times start at 10 s: a service's lines count as covering anything up to 1 s past them, so the clock's first second is always covered.
    private static float[] Samples(double seconds) => Enumerable.Repeat(0.5f, (int)(seconds * 16_000)).ToArray();

    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    private static MeetingAudioPiece Piece(double start, double end, MeetingChannel channel = MeetingChannel.Me) => new(channel, At(start), At(end), []);

    [Fact]
    public async Task Locally_EveryPieceIsDecodedAtOnce_AndNoStreamOpens()
    {
        Rig rig = new Rig().Start(Rig.Local());

        rig.Route.Append(MeetingAudioSource.Microphone, At(0), Samples(0.1), silenceForService: false);
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(0, 0.1));

        Assert.False(rig.Route.IsStreaming);
        Assert.Equal("local", rig.Route.Provider);
        Assert.Equal("heard here", rig.Route.Transcribe([]));
        Assert.Equal([(MeetingAudioSource.Microphone, 0.0)], rig.Decoded());
        Assert.Empty(rig.OpenedStreams());
        await rig.Route.FinishAsync(At(1)).WaitAsync(At(10));
    }

    [Fact]
    public async Task SwitchingFromAStreamToLocal_TheServiceFinishesItsLastWords_AndEveryPieceItNeverCoveredIsDecodedOnce()
    {
        Rig rig = new();
        rig.Start(rig.Streaming("deepgram", holdFinish: true));
        Assert.True(rig.Route.IsStreaming);
        Assert.Equal("a gap", rig.Route.Transcribe([]));

        rig.Route.Append(MeetingAudioSource.Microphone, At(10), Samples(0.1), silenceForService: false); // Opens the stream, not connected yet.
        Opened deepgram = Assert.Single(rig.OpenedStreams());
        Assert.Equal(MeetingAudioSource.Microphone, deepgram.Source);
        await Rig.ConnectAsync(deepgram); // Hears audio from 10.1 s on.
        rig.Route.Append(MeetingAudioSource.Microphone, At(10.1), Samples(1.0), silenceForService: true); // Clicky talking: the service hears silence.
        Assert.All(deepgram.History.Slice(At(10.1), At(10.2)), sample => Assert.Equal(0.5f, sample));

        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(10, 10.05)); // Before the service heard anything: decoded here.
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(10.2, 10.9)); // Held, then covered by the line below.
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(11.0, 12.9)); // Held, never covered.
        await Rig.ReceiveLineAsync(deepgram, "seg:0:0.7:hello"); // 10.1 to 10.8 on the meeting clock.
        Assert.True(rig.Route.IsCurrent(deepgram.Live));

        Task switching = rig.Route.SwitchAsync(Rig.Local(), At(10));
        Assert.False(rig.Route.IsCurrent(deepgram.Live));
        Assert.Equal("local", rig.Route.Provider);
        Assert.Equal("heard here", rig.Route.Transcribe([]));
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(11.05, 12.0)); // Begun before the switch: waits for Deepgram's last words.
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(11.2, 11.6)); // Deepgram never heard it: decoded at once.
        rig.Route.PieceReady(MeetingAudioSource.Output, Piece(10.5, 10.9, MeetingChannel.Them)); // A source Deepgram wasn't hearing.
        rig.Route.Append(MeetingAudioSource.Microphone, At(11.1), Samples(0.1), silenceForService: false); // Local: no stream opens.
        Assert.Single(rig.OpenedStreams());
        Assert.False(switching.IsCompleted);

        deepgram.Socket.FinishGate.SetResult();
        await switching.WaitAsync(At(10));
        Assert.Equal([(MeetingAudioSource.Microphone, 10.0), (MeetingAudioSource.Microphone, 11.2), (MeetingAudioSource.Output, 10.5),
            (MeetingAudioSource.Microphone, 11.0), (MeetingAudioSource.Microphone, 11.05)], rig.Decoded());
        Assert.Empty(deepgram.History.Slice(At(10), At(12))); // No audio outlives the stream.
        byte[][] sent = deepgram.Socket.Audio();
        Assert.NotEmpty(sent);
        Assert.All(sent, frame => Assert.All(frame, value => Assert.Equal(0, value)));
        await rig.Route.FinishAsync(At(1)).WaitAsync(At(10));
    }

    [Fact]
    public async Task AStreamThatDrops_HandsItsHeldPiecesBack_AndStopCutsItsRetryShort()
    {
        Rig rig = new();
        rig.Start(rig.Streaming("assemblyai"));
        rig.Route.Append(MeetingAudioSource.Output, At(10), Samples(0.1), silenceForService: false);
        Opened assemblyAi = Assert.Single(rig.OpenedStreams());
        await Rig.ConnectAsync(assemblyAi);
        rig.Route.Append(MeetingAudioSource.Output, At(10.1), Samples(0.5), silenceForService: false);
        rig.Route.PieceReady(MeetingAudioSource.Output, Piece(10.2, 10.5, MeetingChannel.Them)); // Held while the service hears it.
        Assert.Empty(rig.Decoded());

        TaskCompletionSource dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        assemblyAi.Live.Disconnected += (_, _) => dropped.TrySetResult();
        assemblyAi.Socket.Incoming.Writer.TryWrite("err:boom");
        await dropped.Task.WaitAsync(At(10));
        rig.Route.PieceReady(MeetingAudioSource.Output, Piece(10.6, 10.7, MeetingChannel.Them)); // While it is down: decoded at once.

        Assert.Equal([(MeetingAudioSource.Output, 10.2), (MeetingAudioSource.Output, 10.6)], rig.Decoded());
        await rig.Route.FinishAsync(TimeSpan.FromMilliseconds(100)).WaitAsync(At(10));
        Assert.Empty(assemblyAi.History.Slice(At(10), At(11)));
    }

    [Fact]
    public async Task SwitchingServices_OpensTheNewOnesStreamOnTheNextAudio_AndStopWaitsForTheOldOnesLastWords()
    {
        Rig rig = new();
        rig.Start(rig.Streaming("deepgram", holdFinish: true));
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(0, 0.05)); // Not connected yet: decoded here.
        rig.Route.Append(MeetingAudioSource.Microphone, At(0), Samples(0.1), silenceForService: false);
        Opened deepgram = Assert.Single(rig.OpenedStreams());
        await Rig.ConnectAsync(deepgram);

        Task switching = rig.Route.SwitchAsync(rig.Streaming("elevenlabs"), At(10));
        rig.Route.Append(MeetingAudioSource.Microphone, At(0.1), Samples(0.1), silenceForService: false);
        Opened elevenLabs = rig.OpenedStreams()[1];
        Assert.Equal(["deepgram", "elevenlabs"], rig.OpenedStreams().Select(stream => stream.Provider));
        Assert.False(rig.Route.IsCurrent(deepgram.Live));
        Assert.True(rig.Route.IsCurrent(elevenLabs.Live));
        Assert.Equal("elevenlabs", rig.Route.Provider);

        Task finishing = rig.Route.FinishAsync(TimeSpan.FromMilliseconds(100)); // ElevenLabs never connected: cut short.
        await Task.Delay(300);
        Assert.False(finishing.IsCompleted); // Deepgram's last words are still on their way.
        deepgram.Socket.FinishGate.SetResult();
        await finishing.WaitAsync(At(10));
        Assert.True(switching.IsCompleted);

        await rig.Route.SwitchAsync(Rig.Local(), At(1)); // Stopped: nothing switches, and no stream opens.
        rig.Route.Append(MeetingAudioSource.Microphone, At(0.2), Samples(0.1), silenceForService: false);
        Assert.Equal("elevenlabs", rig.Route.Provider);
        Assert.Equal(2, rig.OpenedStreams().Length);
        Assert.Equal([(MeetingAudioSource.Microphone, 0.0)], rig.Decoded());
    }

    [Fact]
    public void AStreamThatCantOpen_LeavesTheMeetingToThisPC_WithoutThrowingOnTheCaptureThread()
    {
        Rig rig = new Rig().Start(new MeetingTranscriberPlan("deepgram", _ => "a gap",
            (_, _) => throw new InvalidOperationException("the Deepgram key was encrypted by another Windows account")));

        rig.Route.Append(MeetingAudioSource.Microphone, At(0), Samples(0.1), silenceForService: false);
        rig.Route.PieceReady(MeetingAudioSource.Microphone, Piece(0, 0.1));

        Assert.False(rig.Route.IsStreaming);
        Assert.Equal("deepgram", rig.Route.Provider);
        Assert.Equal([(MeetingAudioSource.Microphone, 0.0)], rig.Decoded());
    }

    [Fact]
    public void EachStream_KeepsItsServiceSpeakersApart_AndOnlyASourcesFirstStreamNumbersThemAsTheMeetingsOwn()
    {
        Rig rig = new();
        rig.Start(rig.Streaming("deepgram"));
        rig.Route.Append(MeetingAudioSource.Output, At(0), Samples(0.1), silenceForService: false);
        _ = rig.Route.SwitchAsync(rig.Streaming("assemblyai"), At(0.05));
        rig.Route.Append(MeetingAudioSource.Output, At(1), Samples(0.1), silenceForService: false);
        _ = rig.Route.SwitchAsync(rig.Streaming("deepgram"), At(0.05)); // Back to the first service: its numbering starts again.
        rig.Route.Append(MeetingAudioSource.Output, At(2), Samples(0.1), silenceForService: false);
        rig.Route.Append(MeetingAudioSource.CallOutput, At(2), Samples(0.1), silenceForService: false);

        MeetingStreamOrigin[] origins = [.. rig.OpenedStreams().Select(stream => stream.Origin)];
        Assert.Equal(["Output/1/1:0", "Output/2/1:0", "Output/3/1:0", "CallOutput/4/1:0"], origins.Select(origin => origin.SpeakerKey("1:0")));
        Assert.Equal([true, false, false, true], origins.Select(origin => origin.IsFirstConnection("1:0")));
        Assert.False(origins[0].IsFirstConnection("2:0")); // A reconnect's speakers are matched by voice.
        Assert.False(origins[0].IsFirstConnection(null));
        Assert.Null(origins[0].SpeakerKey(null)); // A line the service gave no speaker.
    }

    [Fact]
    public void AStreamThatCouldntOpen_DoesntCountAsTheSourcesFirst()
    {
        Rig rig = new();
        rig.Start(new MeetingTranscriberPlan("deepgram", _ => "a gap", (_, _) => throw new InvalidOperationException("no key")));
        rig.Route.Append(MeetingAudioSource.Output, At(0), Samples(0.1), silenceForService: false);
        _ = rig.Route.SwitchAsync(rig.Streaming("assemblyai"), At(0.05));
        rig.Route.Append(MeetingAudioSource.Output, At(1), Samples(0.1), silenceForService: false);

        Assert.True(Assert.Single(rig.OpenedStreams()).Origin.IsFirstConnection("1:0"));
    }
}
