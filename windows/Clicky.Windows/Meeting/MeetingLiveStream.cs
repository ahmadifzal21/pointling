using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>One WebSocket frame: text (JSON) or binary (audio).</summary>
internal readonly record struct MeetingSocketMessage(string? Text, byte[]? Binary)
{
    public static MeetingSocketMessage FromText(string text) => new(text, null);
    public static MeetingSocketMessage FromBinary(byte[] binary) => new(null, binary);
}

/// <summary>A WebSocket as the live stream needs it; tests pass a scripted one.</summary>
internal interface IMeetingSocket : IDisposable
{
    /// <exception cref="ApiKeyRejectedException">The service refused the key.</exception>
    Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken);

    Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken);

    /// <summary>The next text message, or null when the service closed the connection.</summary>
    Task<string?> ReceiveTextAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A run of words one speaker said, as a service sent it back: times in seconds from the start of its stream, and the
/// service's own name for the speaker (null when it doesn't label speakers).
/// </summary>
internal sealed record MeetingStreamSegment(double StartSeconds, double EndSeconds, string Text, string? Speaker = null);

/// <summary>
/// What one message from a service means: finished words, nothing, or an error. A permanent error (a turned-down key, or
/// settings the service refuses, like ElevenLabs' speaker labels on a model without them) won't go away by reconnecting.
/// </summary>
/// <param name="Partial">Words still being said, as the service hears them so far; shown live, never saved.</param>
internal sealed record MeetingStreamEvent(IReadOnlyList<MeetingStreamSegment> Segments, string? Error = null, bool IsPermanent = false, string? Partial = null)
{
    public static readonly MeetingStreamEvent Nothing = new([]);

    public static MeetingStreamEvent InProgress(string? text) =>
        string.IsNullOrWhiteSpace(text) ? Nothing : new([], Partial: text.Trim());
}

/// <summary>What differs between the streaming services: address, key header, audio framing, and their messages.</summary>
internal abstract class MeetingStreamProtocol
{
    /// <summary>The streaming protocol of a provider, or null for local and the per-piece services.</summary>
    public static MeetingStreamProtocol? ForProvider(string provider) => provider switch
    {
        Configuration.MeetingTranscriptionSettings.DeepgramProvider => new DeepgramStreamProtocol(),
        Configuration.MeetingTranscriptionSettings.AssemblyAiProvider => new AssemblyAiStreamProtocol(),
        Configuration.MeetingTranscriptionSettings.ElevenLabsProvider => new ElevenLabsStreamProtocol(),
        _ => null
    };

    public abstract Uri BuildUri(Configuration.MeetingServiceSettings service, string language, bool speakerLabels);

    public abstract IReadOnlyList<KeyValuePair<string, string>> Headers(string apiKey);

    public abstract MeetingSocketMessage AudioMessage(byte[] pcm16);

    /// <summary>Sent when no audio has gone for a while; null means the service takes a little silence instead.</summary>
    public abstract MeetingSocketMessage? KeepAliveMessage { get; }

    /// <summary>Asks the service to send its last words and close.</summary>
    public abstract MeetingSocketMessage FinishMessage { get; }

    public abstract MeetingStreamEvent Parse(string message);

    /// <summary>A new connection opened: forget what the last one said (services number speakers afresh each time).</summary>
    public virtual void NewConnection()
    {
    }
}

/// <summary>
/// Maps a service's stream times to the meeting clock. A source sends nothing while it is quiet (the sound output when the
/// call is silent), and those gaps aren't sent, so each stretch sent after a gap starts a new anchor.
/// </summary>
internal sealed class MeetingStreamClock
{
    private readonly List<(double StreamSeconds, TimeSpan MeetingTime)> anchors = [];

    // Written by the sending loop, read by the receiving one.
    public void Anchor(double streamSeconds, TimeSpan meetingTime)
    {
        lock (anchors) anchors.Add((streamSeconds, meetingTime));
    }

    public TimeSpan ToMeetingTime(double streamSeconds)
    {
        (double anchorStream, TimeSpan anchorMeeting) anchor;
        lock (anchors) anchor = anchors.LastOrDefault(candidate => candidate.StreamSeconds <= streamSeconds, anchors.FirstOrDefault());
        return anchor.anchorMeeting + TimeSpan.FromSeconds(streamSeconds - anchor.anchorStream);
    }
}

/// <summary>
/// One audio source streamed live to a transcription service: audio goes out in 100 ms frames as it arrives, finished words
/// come back as lines on the meeting clock. A dropped connection is retried after 1, 2, 5, 10, then every 30 seconds; the
/// audio of the gap isn't sent (local Whisper fills in, see <see cref="MeetingCloudCoverage"/>). A turned-down key stops it
/// for good. Nothing is kept: each frame is dropped once sent.
/// </summary>
internal sealed class MeetingLiveStream
{
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>Audio goes in frames this long: what the services ask for (AssemblyAI takes 50 to 1000 ms).</summary>
    internal const int FrameSamples = SpeechClip.SampleRateHertz / 10;

    /// <summary>After this long without audio a keep-alive goes, well inside the services' 10 to 15 s idle limits.</summary>
    internal static readonly TimeSpan DefaultKeepAliveAfter = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Audio that stops this long, rather than turning to silence, is followed by up to <see cref="ClosingSilenceFrames"/> of
    /// silence, sent as the quiet goes on (that much at once, then a frame every 100 ms), so a short pause stays as short and
    /// the stream never runs ahead of the call. The sound card sends nothing at all once a call's audio stops playing, and the
    /// services only finish a line after hearing about 1.5 s of quiet: without it the last line of a question came 30 to 45 s
    /// late (one keep-alive frame every 4 s).
    /// </summary>
    internal static readonly TimeSpan DefaultClosingSilenceAfter = TimeSpan.FromSeconds(0.5);

    /// <summary>2 s of silence: more than ElevenLabs' 1.5 s end-of-speech wait.</summary>
    internal const int ClosingSilenceFrames = 20;

    private static readonly TimeSpan FrameLength = TimeSpan.FromSeconds(FrameSamples / (double)SpeechClip.SampleRateHertz);

    /// <summary>No closing silence is owed: none since the last audio, or all of it sent.</summary>
    private const int NoSilenceOwed = -1;

    /// <summary>
    /// A connection that lasted this long was working, so after it drops the retries start again at 1 s. One that drops sooner
    /// (a service that accepts and then fails at once) keeps backing off, rather than reconnecting every second.
    /// </summary>
    internal static readonly TimeSpan DefaultHealthyConnection = TimeSpan.FromSeconds(30);

    /// <summary>A gap longer than this between two buffers isn't sent: the next audio starts a new clock anchor.</summary>
    private static readonly TimeSpan GapToSkip = TimeSpan.FromSeconds(0.3);

    private readonly MeetingStreamProtocol protocol;
    private readonly Uri uri;
    private readonly IReadOnlyList<KeyValuePair<string, string>> headers;
    private readonly Func<IMeetingSocket> createSocket;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly TimeSpan keepAliveAfter;
    private readonly TimeSpan closingSilenceAfter;
    private readonly TimeSpan healthyConnection;
    private readonly CancellationTokenSource stopping = new();
    private Channel<(TimeSpan Start, float[] Samples)> audio = NewAudioChannel();
    private volatile bool isConnected;
    private volatile bool isFinishing;
    private TimeSpan latestAudioEnd;
    private int connectionNumber;
    private Task running = Task.CompletedTask;

    public MeetingLiveStream(MeetingStreamProtocol protocol, Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers,
        Func<IMeetingSocket> createSocket, Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? keepAliveAfter = null,
        TimeSpan? healthyConnection = null, TimeSpan? closingSilenceAfter = null)
    {
        this.keepAliveAfter = keepAliveAfter ?? DefaultKeepAliveAfter;
        this.closingSilenceAfter = closingSilenceAfter ?? DefaultClosingSilenceAfter;
        this.healthyConnection = healthyConnection ?? DefaultHealthyConnection;
        this.protocol = protocol;
        this.uri = uri;
        this.headers = headers;
        this.createSocket = createSocket;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// A finished line: start and end on the meeting clock, its text, and the service's speaker for it made unique to this
    /// connection ("2:1"), since a service numbers speakers afresh each time it connects (raised on the receiving thread).
    /// </summary>
    public event Action<TimeSpan, TimeSpan, string, string?>? LineFinished;

    /// <summary>The words still being said, so far (raised on the receiving thread); a finished line follows.</summary>
    public event Action<string>? PartialText;

    /// <summary>Connected (again): audio from this meeting time on reaches the service.</summary>
    public event Action<TimeSpan>? Connected;

    /// <summary>Lost the service, with the reason; true when it won't work on a retry (key or settings refused), so none follows.</summary>
    public event Action<string, bool>? Disconnected;

    public void Start() => running = Task.Run(RunAsync);

    /// <summary>Audio that began at <paramref name="start"/> on the meeting clock (any thread). Dropped while disconnected.</summary>
    public void Append(TimeSpan start, float[] samples)
    {
        lock (stopping) latestAudioEnd = start + TimeSpan.FromSeconds(samples.Length / (double)SpeechClip.SampleRateHertz);
        if (isConnected) audio.Writer.TryWrite((start, samples));
    }

    /// <summary>The call ended: sends what's left, asks for the last words, waits for them up to <paramref name="timeout"/>.</summary>
    public async Task FinishAsync(TimeSpan timeout)
    {
        isFinishing = true;
        audio.Writer.TryComplete();
        stopping.CancelAfter(timeout);
        try
        {
            await running.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static Channel<(TimeSpan, float[])> NewAudioChannel() =>
        Channel.CreateUnbounded<(TimeSpan, float[])>(new UnboundedChannelOptions { SingleReader = true });

    private async Task RunAsync()
    {
        for (int attempt = 0; !isFinishing; attempt++)
        {
            using IMeetingSocket socket = createSocket();
            try
            {
                await socket.ConnectAsync(uri, headers, stopping.Token).ConfigureAwait(false);
            }
            catch (ApiKeyRejectedException rejected)
            {
                Disconnected?.Invoke(rejected.Message, true);
                return;
            }
            // A cancellation the stream didn't ask for is the socket's own connect timeout: a failure like any other.
            catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
            {
                Disconnected?.Invoke($"couldn't connect ({exception.Message})", false);
                await delay(RetryDelays[Math.Min(attempt, RetryDelays.Length - 1)], stopping.Token).ConfigureAwait(false);
                continue;
            }

            Stopwatch connectedFor = Stopwatch.StartNew();
            connectionNumber++;
            protocol.NewConnection();
            MeetingStreamClock clock = new();
            TimeSpan connectedAt;
            lock (stopping) connectedAt = latestAudioEnd;
            isConnected = true;
            Connected?.Invoke(connectedAt);
            string? dropReason = await StreamAsync(socket, clock).ConfigureAwait(false);
            isConnected = false;
            if (dropReason is null) return; // Finished normally.
            bool isPermanent = dropReason.StartsWith(PermanentPrefix, StringComparison.Ordinal);
            Disconnected?.Invoke(isPermanent ? dropReason[PermanentPrefix.Length..] : dropReason, isPermanent);
            if (isPermanent || isFinishing) return;
            audio = NewAudioChannel(); // The gap's audio isn't sent late: local fills it in.
            if (connectedFor.Elapsed >= healthyConnection) attempt = -1; // Worked a while: start the waits again at 1 s.
            await delay(RetryDelays[Math.Clamp(attempt, 0, RetryDelays.Length - 1)], stopping.Token).ConfigureAwait(false);
        }
    }

    private const string PermanentPrefix = "permanent:";

    /// <returns>Null when the stream finished normally, else why it dropped (prefixed when retrying can't help).</returns>
    private async Task<string?> StreamAsync(IMeetingSocket socket, MeetingStreamClock clock)
    {
        using CancellationTokenSource connection = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        Task<string?> receiving = ReceiveAsync(socket, clock, connection.Token);
        Task<string?> sending = SendAsync(socket, clock, connection.Token);
        Task<string?> first = await Task.WhenAny(receiving, sending).ConfigureAwait(false);
        string? reason = await first.ConfigureAwait(false);
        // All audio sent and the finish message gone: the service closes after its last words.
        if (reason is null && first == sending) return await receiving.ConfigureAwait(false);
        connection.Cancel();
        // Waits for the other side to stop; it ends cancelled (both catch every other error), which is expected, not a failure.
        await Task.WhenAny(Task.WhenAll(receiving, sending)).ConfigureAwait(false);
        return reason; // Null: the service closed while the call was finishing.
    }

    private async Task<string?> SendAsync(IMeetingSocket socket, MeetingStreamClock clock, CancellationToken cancellationToken)
    {
        try
        {
            ChannelReader<(TimeSpan Start, float[] Samples)> reader = audio.Reader;
            List<float> frame = new(FrameSamples);
            double streamSeconds = 0;
            TimeSpan? expectedNext = null;
            int silenceSent = NoSilenceOwed;
            while (true)
            {
                using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idle.CancelAfter(silenceSent == NoSilenceOwed ? keepAliveAfter : silenceSent == 0 ? closingSilenceAfter : FrameLength);
                bool hasAudio;
                try
                {
                    hasAudio = await reader.WaitToReadAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    streamSeconds += await SendFrameAsync(socket, frame, cancellationToken).ConfigureAwait(false);
                    if (silenceSent != NoSilenceOwed)
                    {
                        // As much as the quiet has lasted: the whole wait the first time, then one frame per frame's time.
                        int frames = silenceSent == 0 ? Math.Clamp((int)(closingSilenceAfter / FrameLength), 1, ClosingSilenceFrames) : 1;
                        for (int index = 0; index < frames; index++)
                            streamSeconds += await SendFrameAsync(socket, [.. new float[FrameSamples]], cancellationToken).ConfigureAwait(false);
                        silenceSent += frames;
                        if (silenceSent >= ClosingSilenceFrames) silenceSent = NoSilenceOwed;
                    }
                    else if (protocol.KeepAliveMessage is { } keepAlive) await socket.SendAsync(keepAlive, cancellationToken).ConfigureAwait(false);
                    else streamSeconds += await SendFrameAsync(socket, [.. new float[FrameSamples]], cancellationToken).ConfigureAwait(false);
                    expectedNext = null; // Silence went in between: the next audio anchors the clock afresh.
                    continue;
                }
                if (!hasAudio) break;
                while (reader.TryRead(out (TimeSpan Start, float[] Samples) buffer))
                {
                    if (expectedNext is not { } expected || buffer.Start - expected > GapToSkip)
                    {
                        streamSeconds += await SendFrameAsync(socket, frame, cancellationToken).ConfigureAwait(false);
                        clock.Anchor(streamSeconds, buffer.Start);
                    }
                    expectedNext = buffer.Start + TimeSpan.FromSeconds(buffer.Samples.Length / (double)SpeechClip.SampleRateHertz);
                    silenceSent = 0;
                    foreach (float sample in buffer.Samples)
                    {
                        frame.Add(sample);
                        if (frame.Count == FrameSamples) streamSeconds += await SendFrameAsync(socket, frame, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            await SendFrameAsync(socket, frame, cancellationToken).ConfigureAwait(false);
            await socket.SendAsync(protocol.FinishMessage, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return $"sending failed ({exception.Message})";
        }
    }

    /// <returns>Seconds of audio sent: none when the frame was empty.</returns>
    private async Task<double> SendFrameAsync(IMeetingSocket socket, List<float> frame, CancellationToken cancellationToken)
    {
        if (frame.Count == 0) return 0;
        double seconds = frame.Count / (double)SpeechClip.SampleRateHertz;
        byte[] pcm16 = ToPcm16(frame);
        frame.Clear();
        await socket.SendAsync(protocol.AudioMessage(pcm16), cancellationToken).ConfigureAwait(false);
        return seconds;
    }

    private async Task<string?> ReceiveAsync(IMeetingSocket socket, MeetingStreamClock clock, CancellationToken cancellationToken)
    {
        try
        {
            while (await socket.ReceiveTextAsync(cancellationToken).ConfigureAwait(false) is { } message)
            {
                MeetingStreamEvent parsed = protocol.Parse(message);
                if (parsed.IsPermanent) return PermanentPrefix + parsed.Error;
                if (parsed.Error is { } error) return $"the service reported an error ({error})";
                if (parsed.Partial is { } partial) PartialText?.Invoke(partial);
                foreach (MeetingStreamSegment segment in parsed.Segments)
                    LineFinished?.Invoke(clock.ToMeetingTime(segment.StartSeconds), clock.ToMeetingTime(segment.EndSeconds), segment.Text,
                        segment.Speaker is null ? null : $"{connectionNumber}:{segment.Speaker}");
            }
            return isFinishing ? null : "the service closed the connection";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return $"receiving failed ({exception.Message})";
        }
    }

    /// <summary>Samples in -1..1 as 16-bit little-endian PCM.</summary>
    internal static byte[] ToPcm16(IReadOnlyList<float> samples)
    {
        byte[] pcm16 = new byte[samples.Count * 2];
        for (int index = 0; index < samples.Count; index++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm16.AsSpan(index * 2), (short)Math.Round(Math.Clamp(samples[index], -1f, 1f) * short.MaxValue));
        return pcm16;
    }
}

/// <summary>The real WebSocket. Only talks to the network; the stream's logic is tested with a scripted socket.</summary>
[System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification = "Opens a real WebSocket to a paid service; MeetingLiveStream is tested with a scripted socket.")]
internal sealed class ClientMeetingSocket : IMeetingSocket
{
    private readonly ClientWebSocket socket = new();

    public async Task ConnectAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>> headers, CancellationToken cancellationToken)
    {
        socket.Options.CollectHttpResponseDetails = true;
        foreach ((string name, string value) in headers) socket.Options.SetRequestHeader(name, value);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await socket.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new ApiKeyRejectedException($"{uri.Host} turned the key down (HTTP {(int)socket.HttpStatusCode})");
        }
        catch (WebSocketException exception) when (socket.HttpStatusCode != 0)
        {
            throw new WebSocketException($"HTTP {(int)socket.HttpStatusCode} from {uri.Host}", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"no answer from {uri.Host} in 10 s", exception);
        }
    }

    public Task SendAsync(MeetingSocketMessage message, CancellationToken cancellationToken) => message.Text is { } text
        ? socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, cancellationToken)
        : socket.SendAsync(message.Binary!, WebSocketMessageType.Binary, true, cancellationToken);

    public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        using System.IO.MemoryStream message = new();
        while (true)
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public void Dispose() => socket.Dispose();
}
