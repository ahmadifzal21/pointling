using System.Diagnostics;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingLiveStreamTests
{
    /// <summary>"seg:start:end:text" is a finished segment, "err:x" an error, "rej:x" a turned-down key; anything else is nothing.</summary>
    private sealed class FakeProtocol(bool hasKeepAlive = true) : MeetingStreamProtocol
    {
        public override Uri BuildUri(MeetingServiceSettings service, string language, bool speakerLabels) => new("wss://example.test/listen");
        public override IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey) => [new("Authorization", apiKey)];
        public override MeetingSocketMessage AudioMessage(byte[] pcm16) => MeetingSocketMessage.FromBinary(pcm16);
        public override MeetingSocketMessage? KeepAliveMessage => hasKeepAlive ? MeetingSocketMessage.FromText("ka") : null;
        public override MeetingSocketMessage FinishMessage => MeetingSocketMessage.FromText("fin");

        public override MeetingStreamEvent Parse(string message)
        {
            string[] parts = message.Split(':');
            return parts[0] switch
            {
                "seg" => new([new MeetingStreamSegment(double.Parse(parts[1]), double.Parse(parts[2]), parts[3], parts.Length > 4 ? parts[4] : null)]),
                "err" => new([], parts[1]),
                "rej" => new([], parts[1], IsPermanent: true),
                "part" => MeetingStreamEvent.InProgress(parts[1]),
                _ => MeetingStreamEvent.Nothing
            };
        }
    }

    private sealed class ScriptedSocket : IMeetingSocket
    {
        public TaskCompletionSource ConnectGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? ConnectFailure { get; init; }
        public Exception? SendFailure { get; set; }
        public Exception? ReceiveFailure { get; set; }
        public bool ClosesOnFinish { get; init; } = true;
        public TaskCompletionSource? FinishGate { get; init; }
        public Channel<string?> Incoming { get; } = Channel.CreateUnbounded<string?>();
        public List<MeetingSocketMessage> Sent { get; } = [];
        public IReadOnlyList<KeyValuePair<string, string>>? Headers { get; private set; }
        public bool IsDisposed { get; private set; }

        public async Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
        {
            Headers = headers;
            if (ConnectFailure is { } failure) throw failure;
            await ConnectGate.Task.WaitAsync(cancellationToken);
        }

        public async Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken)
        {
            if (SendFailure is { } failure) throw failure;
            if (message.Text == "fin" && FinishGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            lock (Sent) Sent.Add(message);
            if (message.Text == "fin" && ClosesOnFinish) Incoming.Writer.TryWrite(null);
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            string? message = await Incoming.Reader.ReadAsync(cancellationToken);
            if (ReceiveFailure is { } failure) throw failure;
            return message;
        }

        public MeetingSocketMessage[] SentSoFar()
        {
            lock (Sent) return [.. Sent];
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class Rig
    {
        private readonly Queue<ScriptedSocket> sockets = new();

        public List<ScriptedSocket> Created { get; } = [];
        public List<TimeSpan> Delays { get; } = [];
        public List<(TimeSpan Start, TimeSpan End, string Text)> Lines { get; } = [];
        public List<string?> ServiceSpeakers { get; } = [];
        public List<TimeSpan> Connections { get; } = [];
        public List<(string Reason, bool KeyRejected)> Drops { get; } = [];
        public List<string> Partials { get; } = [];
        public MeetingLiveStream Stream { get; }

        public Rig(MeetingStreamProtocol? protocol = null, TimeSpan? keepAliveAfter = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
            TimeSpan? healthyConnection = null, TimeSpan? closingSilenceAfter = null, params ScriptedSocket[] script)
        {
            foreach (ScriptedSocket socket in script) sockets.Enqueue(socket);
            Stream = new MeetingLiveStream(protocol ?? new FakeProtocol(), new Uri("wss://example.test/listen"), [new("Authorization", "key")],
                () =>
                {
                    ScriptedSocket socket = sockets.Count > 0 ? sockets.Dequeue() : new ScriptedSocket();
                    lock (Created) Created.Add(socket);
                    return socket;
                },
                delay ?? ((duration, _) =>
                {
                    lock (Delays) Delays.Add(duration);
                    return Task.CompletedTask;
                }),
                keepAliveAfter ?? TimeSpan.FromMinutes(5), healthyConnection ?? TimeSpan.Zero, closingSilenceAfter ?? TimeSpan.FromMinutes(5));
            Stream.LineFinished += (start, end, text, serviceSpeaker) =>
            {
                lock (Lines)
                {
                    Lines.Add((start, end, text));
                    ServiceSpeakers.Add(serviceSpeaker);
                }
            };
            Stream.Connected += meetingTime => { lock (Connections) Connections.Add(meetingTime); };
            Stream.PartialText += text => { lock (Partials) Partials.Add(text); };
            Stream.Disconnected += (reason, keyRejected) => { lock (Drops) Drops.Add((reason, keyRejected)); };
        }

        public int Count<T>(List<T> list)
        {
            lock (list) return list.Count;
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 500 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition(), "timed out");
    }

    private static float[] Samples(int count, float value = 0.5f) => Enumerable.Repeat(value, count).ToArray();

    [Fact]
    public async Task Audio_GoesOutIn100MsFrames_AndFinishedWords_ComeBackOnTheMeetingClock_AcrossAQuietGap()
    {
        ScriptedSocket socket = new();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        rig.Stream.Append(TimeSpan.FromSeconds(9), Samples(1600)); // Before the connection: dropped, but it sets when audio resumes.
        socket.ConnectGate.SetResult();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);

        rig.Stream.Append(TimeSpan.FromSeconds(10), Samples(2400));
        rig.Stream.Append(TimeSpan.FromSeconds(10.15), Samples(800)); // Continues the first: frames run on across buffers.
        rig.Stream.Append(TimeSpan.FromSeconds(20), Samples(1700)); // After a quiet gap: not sent, the clock re-anchors.
        await WaitForAsync(() => socket.SentSoFar().Length == 3);
        socket.Incoming.Writer.TryWrite("part:hel");
        socket.Incoming.Writer.TryWrite("seg:0.05:0.1:hello:0");
        socket.Incoming.Writer.TryWrite("seg:0.25:0.3:later");
        socket.Incoming.Writer.TryWrite("noise");
        await WaitForAsync(() => rig.Count(rig.Lines) == 2);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([TimeSpan.FromSeconds(9.1)], rig.Connections); // Where the audio had got to.
        Assert.Equal(["1:0", null], rig.ServiceSpeakers); // Made unique to the connection: services renumber on each one.
        Assert.Equal(["hel"], rig.Partials);
        Assert.Equal(["10.050-10.100 hello", "20.050-20.100 later"],
            rig.Lines.Select(line => $"{line.Start.TotalSeconds:F3}-{line.End.TotalSeconds:F3} {line.Text}"));
        MeetingSocketMessage[] sent = socket.SentSoFar();
        Assert.Equal([3200, 3200, 3200, 200], sent.Take(4).Select(message => message.Binary!.Length)); // The last partial frame goes at the end.
        Assert.Equal("fin", sent[^1].Text);
        Assert.Empty(rig.Drops);
        Assert.Equal([new KeyValuePair<string, string>("Authorization", "key")], socket.Headers);
        Assert.True(socket.IsDisposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AQuietStretch_SendsTheKeepAlive_OrSilenceForServicesWithout_AfterThePartialFrame(bool hasKeepAlive)
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(new FakeProtocol(hasKeepAlive), TimeSpan.FromMilliseconds(300), closingSilenceAfter: TimeSpan.FromMilliseconds(50), script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        rig.Stream.Append(TimeSpan.Zero, Samples(400));
        int closed = 1 + MeetingLiveStream.ClosingSilenceFrames;
        await WaitForAsync(() => socket.SentSoFar().Length >= closed + 1);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        MeetingSocketMessage[] sent = socket.SentSoFar();
        Assert.Equal(800, sent[0].Binary!.Length);
        Assert.All(sent[1..closed], message => Assert.Equal(new byte[3200], message.Binary)); // The closing silence, once.
        if (hasKeepAlive) Assert.Equal("ka", sent[closed].Text);
        else Assert.Equal(new byte[3200], sent[closed].Binary);
    }

    [Fact]
    public async Task AudioThatStops_IsFollowedByTwoSecondsOfSilence_SentNoFasterThanTheQuietLasts_ThenNothingMore()
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(closingSilenceAfter: TimeSpan.FromMilliseconds(50), script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        rig.Stream.Append(TimeSpan.FromSeconds(10), Samples(1600));
        Stopwatch watch = Stopwatch.StartNew();
        await WaitForAsync(() => socket.SentSoFar().Length == 1 + MeetingLiveStream.ClosingSilenceFrames);
        TimeSpan took = watch.Elapsed;
        await Task.Delay(300);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.True(took >= TimeSpan.FromSeconds(1.5), $"20 frames of silence went out in {took.TotalSeconds:F2} s"); // 19 of them one per 100 ms.
        MeetingSocketMessage[] sent = socket.SentSoFar();
        Assert.All(sent[1..^1], message => Assert.Equal(new byte[3200], message.Binary));
        Assert.Equal(2 + MeetingLiveStream.ClosingSilenceFrames, sent.Length); // Then quiet: the keep-alive is minutes away.
        Assert.Equal("fin", sent[^1].Text);
    }

    [Fact]
    public async Task TalkThatResumes_StopsTheClosingSilence_SoAShortPauseStaysShort_AndTheClockStaysRight()
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(closingSilenceAfter: TimeSpan.FromMilliseconds(50), script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        rig.Stream.Append(TimeSpan.FromSeconds(10), Samples(1600));
        await WaitForAsync(() => socket.SentSoFar().Length >= 1 + 3);
        rig.Stream.Append(TimeSpan.FromSeconds(10.1), Samples(1600)); // Straight on in meeting time, a little later in the stream.
        static bool IsAudio(MeetingSocketMessage message) => message.Binary is { } bytes && bytes.Any(value => value != 0);
        await WaitForAsync(() => socket.SentSoFar().Count(IsAudio) == 2);
        int resumedAt = Array.FindIndex(socket.SentSoFar(), 1, IsAudio);
        double resumedSeconds = resumedAt * 0.1;
        socket.Incoming.Writer.TryWrite("seg:0.05:0.1:before");
        socket.Incoming.Writer.TryWrite(FormattableString.Invariant($"seg:{resumedSeconds + 0.05}:{resumedSeconds + 0.1}:after"));
        await WaitForAsync(() => rig.Count(rig.Lines) == 2);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.InRange(resumedAt - 1, 3, MeetingLiveStream.ClosingSilenceFrames - 1); // Silence frames before the talk came back.
        Assert.Equal(["10.050 before", "10.150 after"], rig.Lines.Select(line => $"{line.Start.TotalSeconds:F3} {line.Text}"));
    }

    [Fact]
    public async Task AFailedConnection_IsRetriedAfter1Then2Seconds_AndAWorkingOneResetsTheWait()
    {
        ScriptedSocket unreachable = new() { ConnectFailure = new InvalidOperationException("no route") };
        ScriptedSocket alsoUnreachable = new() { ConnectFailure = new InvalidOperationException("no route") };
        ScriptedSocket working = new();
        working.ConnectGate.SetResult();
        ScriptedSocket afterDrop = new();
        afterDrop.ConnectGate.SetResult();
        Rig rig = new(script: [unreachable, alsoUnreachable, working, afterDrop]);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        working.Incoming.Writer.TryWrite("seg:0:1:hi:0");
        await WaitForAsync(() => rig.Count(rig.Lines) == 1);
        working.Incoming.Writer.TryWrite(null); // The service hangs up mid-call.
        await WaitForAsync(() => rig.Count(rig.Connections) == 2);
        afterDrop.Incoming.Writer.TryWrite("seg:0:1:again:0");
        await WaitForAsync(() => rig.Count(rig.Lines) == 2);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1)], rig.Delays);
        Assert.Equal(["1:0", "2:0"], rig.ServiceSpeakers); // The same service number on a new connection is a new key.
        Assert.Equal([("couldn't connect (no route)", false), ("couldn't connect (no route)", false), ("the service closed the connection", false)], rig.Drops);
    }

    [Fact]
    public async Task AConnectionThatTimesOut_CountsAsAFailedConnection_AndIsRetried()
    {
        // The real socket cancels its own 10 s connect timeout, which surfaces as a cancellation the stream didn't ask for.
        ScriptedSocket hangs = new() { ConnectFailure = new TaskCanceledException("no answer") };
        ScriptedSocket working = new();
        working.ConnectGate.SetResult();
        Rig rig = new(script: [hangs, working]);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([("couldn't connect (no answer)", false)], rig.Drops);
        Assert.Equal([TimeSpan.FromSeconds(1)], rig.Delays);
    }

    [Fact]
    public async Task AReconnect_StartsTheServicesSpeakerBookkeepingAfresh()
    {
        ElevenLabsStreamProtocol protocol = new();
        protocol.BuildUri(MeetingServiceSettings.ElevenLabsDefaults(), "en", speakerLabels: true);
        ScriptedSocket first = new();
        ScriptedSocket second = new();
        first.ConnectGate.SetResult();
        second.ConnectGate.SetResult();
        Rig rig = new(protocol, script: [first, second]);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        first.Incoming.Writer.TryWrite(ElevenLabsCommitted(1, 2, "One."));
        first.Incoming.Writer.TryWrite(ElevenLabsDiarized(1, 2, "One.", "speaker_0"));
        first.Incoming.Writer.TryWrite("""{"message_type":"speakers_merged","from_speaker_id":"speaker_1","to_speaker_id":"speaker_0"}""");
        first.Incoming.Writer.TryWrite(ElevenLabsCommitted(3, 4, "Two.")); // Its speaker version never comes: the drop hands it to local.
        first.Incoming.Writer.TryWrite(null);
        await WaitForAsync(() => rig.Count(rig.Connections) == 2);
        second.Incoming.Writer.TryWrite(ElevenLabsCommitted(1, 2, "Three."));
        second.Incoming.Writer.TryWrite(ElevenLabsDiarized(1, 2, "Three.", "speaker_1")); // A new person: the old merge doesn't apply.
        second.Incoming.Writer.TryWrite(null);
        await WaitForAsync(() => rig.Count(rig.Drops) == 2);
        await rig.Stream.FinishAsync(TimeSpan.FromMilliseconds(100)); // The third connection waits for ever: finishing cuts it off.

        Assert.Equal(["One.", "Three."], rig.Lines.Select(line => line.Text));
        Assert.Equal(["1:speaker_0", "2:speaker_1"], rig.ServiceSpeakers);
    }

    private static string ElevenLabsCommitted(double start, double end, string text) =>
        $$"""{"message_type":"committed_transcript_with_timestamps","text":"{{text}}","words":[{"text":"{{text}}","start":{{start}},"end":{{end}},"type":"word"}]}""";

    private static string ElevenLabsDiarized(double start, double end, string text, string speaker) =>
        $$"""{"message_type":"diarized_transcript","words":[{"text":"{{text}}","start":{{start}},"end":{{end}},"type":"word","speaker_id":"{{speaker}}"}]}""";

    [Fact]
    public async Task AConnectionThatFailsSoonAfterOpening_KeepsBackingOff_InsteadOfReconnectingEverySecond()
    {
        ScriptedSocket[] script = [.. Enumerable.Range(0, 4).Select(_ => new ScriptedSocket())];
        foreach (ScriptedSocket socket in script) socket.ConnectGate.SetResult();
        Rig rig = new(healthyConnection: TimeSpan.FromMinutes(1), script: script);
        rig.Stream.Start();
        for (int drop = 0; drop < 3; drop++)
        {
            await WaitForAsync(() => rig.Count(rig.Connections) == drop + 1);
            script[drop].Incoming.Writer.TryWrite("err:busy"); // Accepted, then failing at once.
        }
        await WaitForAsync(() => rig.Count(rig.Connections) == 4);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal([1, 2, 5], rig.Delays.Select(delay => delay.TotalSeconds));
    }

    [Fact]
    public async Task ARefusedSetting_StopsTheStreamForGood_LikeATurnedDownKey()
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        socket.Incoming.Writer.TryWrite("rej:diarize needs scribe_v3_live");
        await WaitForAsync(() => rig.Count(rig.Drops) == 1);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(("diarize needs scribe_v3_live", true), rig.Drops[0]);
        Assert.Single(rig.Created);
        Assert.Empty(rig.Delays);
    }

    [Fact]
    public async Task ManyFailedConnections_WaitAtMost30Seconds()
    {
        Rig rig = new(script: [.. Enumerable.Range(0, 7).Select(_ => new ScriptedSocket { ConnectFailure = new InvalidOperationException("down") })]);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Delays) >= 7);
        await rig.Stream.FinishAsync(TimeSpan.FromMilliseconds(100)); // The next connection waits for ever: finishing cuts it off.

        Assert.Equal([1, 2, 5, 10, 30, 30, 30], rig.Delays.Take(7).Select(delay => delay.TotalSeconds));
    }

    [Fact]
    public async Task ATurnedDownKey_AtConnect_StopsForGood()
    {
        Rig rig = new(script: new ScriptedSocket { ConnectFailure = new ApiKeyRejectedException("example.test turned the key down (HTTP 401)") });
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Drops) == 1);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(("example.test turned the key down (HTTP 401)", true), rig.Drops[0]);
        Assert.Single(rig.Created);
        Assert.Empty(rig.Connections);
    }

    [Fact]
    public async Task ATurnedDownKey_InAMessage_StopsForGood()
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        socket.Incoming.Writer.TryWrite("rej:invalid key");
        await WaitForAsync(() => rig.Count(rig.Drops) == 1);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(("invalid key", true), rig.Drops[0]);
        Assert.Single(rig.Created);
    }

    [Fact]
    public async Task AServiceError_ASendFailure_AndAReceiveFailure_EachReconnect()
    {
        ScriptedSocket reportsError = new();
        ScriptedSocket failsToSend = new() { SendFailure = new InvalidOperationException("broken pipe") };
        ScriptedSocket failsToReceive = new() { ReceiveFailure = new InvalidOperationException("reset") };
        ScriptedSocket last = new();
        foreach (ScriptedSocket socket in new[] { reportsError, failsToSend, failsToReceive, last }) socket.ConnectGate.SetResult();
        Rig rig = new(script: [reportsError, failsToSend, failsToReceive, last]);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        reportsError.Incoming.Writer.TryWrite("err:overloaded");
        await WaitForAsync(() => rig.Count(rig.Connections) == 2);
        rig.Stream.Append(TimeSpan.Zero, Samples(1600));
        await WaitForAsync(() => rig.Count(rig.Connections) == 3);
        failsToReceive.Incoming.Writer.TryWrite("anything");
        await WaitForAsync(() => rig.Count(rig.Connections) == 4);
        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["the service reported an error (overloaded)", "sending failed (broken pipe)", "receiving failed (reset)"],
            rig.Drops.Select(drop => drop.Reason));
    }

    [Fact]
    public async Task Finishing_WhenTheServiceNeverCloses_GivesUpAfterTheTimeout()
    {
        ScriptedSocket socket = new() { ClosesOnFinish = false };
        socket.ConnectGate.SetResult();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);

        await rig.Stream.FinishAsync(TimeSpan.FromMilliseconds(100));

        Assert.Equal("fin", socket.SentSoFar()[^1].Text);
    }

    [Fact]
    public async Task Finishing_WhileWaitingToReconnect_StopsTheWait()
    {
        Rig rig = new(delay: Task.Delay, script: new ScriptedSocket { ConnectFailure = new InvalidOperationException("down") });
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Drops) == 1);

        await rig.Stream.FinishAsync(TimeSpan.FromMilliseconds(50));

        Assert.Single(rig.Created);
    }

    [Fact]
    public async Task TheServiceClosing_WhileTheLastAudioIsStillGoing_CountsAsFinished()
    {
        TaskCompletionSource finishGate = new();
        ScriptedSocket socket = new() { FinishGate = finishGate };
        socket.ConnectGate.SetResult();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);

        Task finishing = rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        socket.Incoming.Writer.TryWrite(null);
        await finishing;

        Assert.Empty(rig.Drops);
    }

    [Fact]
    public async Task ASendFailure_WhileFinishing_DoesNotReconnect()
    {
        ScriptedSocket socket = new();
        socket.ConnectGate.SetResult();
        Rig rig = new(script: socket);
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Connections) == 1);
        socket.SendFailure = new InvalidOperationException("gone");

        await rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(("sending failed (gone)", false), Assert.Single(rig.Drops));
        Assert.Single(rig.Created);
    }

    [Fact]
    public async Task WithNobodyListening_EveryStepStillRuns_AndTheDefaultsAreUsed()
    {
        ScriptedSocket unreachable = new() { ConnectFailure = new InvalidOperationException("down") };
        ScriptedSocket working = new();
        working.ConnectGate.SetResult();
        ScriptedSocket rejecting = new() { ConnectFailure = new ApiKeyRejectedException("no") };
        Queue<ScriptedSocket> sockets = new([unreachable, working, rejecting]);
        MeetingLiveStream stream = new(new FakeProtocol(), new Uri("wss://example.test"), [], sockets.Dequeue, (_, _) => Task.CompletedTask);
        stream.Start();
        await WaitForAsync(() => working.SentSoFar().Length == 0 && sockets.Count == 1);
        working.Incoming.Writer.TryWrite("part:unseen");
        working.Incoming.Writer.TryWrite("seg:0:1:unheard:0");
        working.Incoming.Writer.TryWrite(null);
        await WaitForAsync(() => sockets.Count == 0);
        await stream.FinishAsync(TimeSpan.FromSeconds(5));

        MeetingLiveStream withDefaults = new(new FakeProtocol(), new Uri("wss://example.test"), [], () => rejecting);
        withDefaults.Start();
        await withDefaults.FinishAsync(TimeSpan.FromSeconds(5));
        Assert.True(rejecting.IsDisposed);
    }

    [Fact]
    public async Task Finishing_WhileARetryIsWaiting_EndsWithoutAnotherConnection()
    {
        TaskCompletionSource retryWait = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Rig rig = new(delay: (_, _) => retryWait.Task, script: new ScriptedSocket { ConnectFailure = new InvalidOperationException("down") });
        rig.Stream.Start();
        await WaitForAsync(() => rig.Count(rig.Drops) == 1);

        Task finishing = rig.Stream.FinishAsync(TimeSpan.FromSeconds(5));
        retryWait.SetResult(); // The wait ends after finishing began: the loop stops instead of connecting again.
        await finishing;

        Assert.Single(rig.Created);
    }

    [Fact]
    public void Pcm16_ClampsAndScales_LittleEndian()
    {
        Assert.Equal(new byte[] { 0xFF, 0x7F, 0x01, 0x80, 0x00, 0x00, 0x00, 0x40 }, MeetingLiveStream.ToPcm16([2f, -1f, 0f, 0.5f]));
    }

    [Fact]
    public void Clock_MapsStreamTimes_ToTheAnchorBeforeThem()
    {
        MeetingStreamClock clock = new();
        clock.Anchor(0, TimeSpan.FromSeconds(10));
        clock.Anchor(2, TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(11.5), clock.ToMeetingTime(1.5));
        Assert.Equal(TimeSpan.FromSeconds(30.5), clock.ToMeetingTime(2.5));
        Assert.Equal(TimeSpan.FromSeconds(0.5), new MeetingStreamClock().ToMeetingTime(0.5)); // No audio sent yet: stream time as is.
    }

    [Fact]
    public void AudioHistory_KeepsTheLastStretch_FillsGapsWithSilence_AndForgetsOnClear()
    {
        MeetingAudioHistory history = new(TimeSpan.FromSeconds(1)); // 16,000 samples.
        history.Append(TimeSpan.FromSeconds(-0.001), Samples(32, 0.1f)); // The first 16 samples fall before the meeting began.
        history.Append(TimeSpan.FromSeconds(0.5), Samples(8000, 0.2f));

        float[] early = history.Slice(TimeSpan.Zero, TimeSpan.FromSeconds(0.002));
        Assert.Equal([.. Samples(16, 0.1f), .. Samples(16, 0f)], early);
        Assert.Equal(Samples(16, 0.2f), history.Slice(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(0.501)));
        Assert.Equal(8000, history.Slice(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(9)).Length); // Cut to what's held.

        history.Append(TimeSpan.FromSeconds(1.5), Samples(160, 0.3f)); // Pushes the start out of the 1 s kept.
        Assert.Empty(history.Slice(TimeSpan.Zero, TimeSpan.FromSeconds(0.5)));
        Assert.Equal(Samples(160, 0.3f), history.Slice(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.51)));
        Assert.Equal(Samples(16, 0f), history.Slice(TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1.201))); // The gap is silence.

        history.Clear();
        Assert.Empty(history.Slice(TimeSpan.Zero, TimeSpan.FromSeconds(2)));
    }

    private static MeetingAudioPiece Piece(double start, double end) =>
        new(MeetingChannel.Them, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), [0f]);

    [Fact]
    public void Coverage_LocalHearsEverything_UntilTheServiceConnects_AndPiecesStartedBeforeThat()
    {
        MeetingCloudCoverage coverage = new(TimeSpan.FromSeconds(30));
        MeetingAudioPiece beforeConnecting = Piece(0, 3);
        Assert.Equal([beforeConnecting], coverage.PieceReady(beforeConnecting));

        coverage.CloudUp(TimeSpan.FromSeconds(4));
        MeetingAudioPiece straddling = Piece(3.5, 6);
        Assert.Equal([straddling], coverage.PieceReady(straddling));
        Assert.Empty(coverage.PieceReady(Piece(7, 9)));
    }

    [Fact]
    public void Coverage_TheServiceDropping_HandsBackOnlyWhatItNeverCovered_ThenLocalHearsEverything()
    {
        MeetingCloudCoverage coverage = new(TimeSpan.FromSeconds(30));
        coverage.CloudUp(TimeSpan.Zero);
        MeetingAudioPiece covered = Piece(1, 3);
        MeetingAudioPiece uncovered = Piece(5, 8);
        Assert.Empty(coverage.PieceReady(covered));
        Assert.Empty(coverage.PieceReady(uncovered));
        coverage.CloudLineFinished(TimeSpan.FromSeconds(2.5)); // Within the margin of the first piece's end.
        coverage.CloudLineFinished(TimeSpan.FromSeconds(2)); // An earlier line arriving late moves nothing back.
        Assert.Empty(coverage.PieceReady(Piece(2, 3.4))); // Already covered when it is cut: not held at all.

        Assert.Equal([uncovered], coverage.CloudDown());
        MeetingAudioPiece duringOutage = Piece(9, 11);
        Assert.Equal([duringOutage], coverage.PieceReady(duringOutage));
    }

    [Fact]
    public void Coverage_HandsBackHeldPieces_NoServiceLineReachedInTime_OnceEach()
    {
        MeetingCloudCoverage coverage = new(TimeSpan.FromSeconds(10));
        coverage.CloudUp(TimeSpan.Zero);
        MeetingAudioPiece missed = Piece(1, 2);
        MeetingAudioPiece later = Piece(20, 22);
        Assert.Empty(coverage.PieceReady(missed));
        Assert.Equal([missed], coverage.PieceReady(later)); // Connected but silent for 10 s past it: decoded here, not dropped.

        Assert.Equal([later], coverage.CloudDown());
    }
}
