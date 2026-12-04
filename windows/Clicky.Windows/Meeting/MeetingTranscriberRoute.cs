using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// One way of hearing the meeting. <paramref name="Decode"/> turns a piece left to this PC into text: the local model, or a
/// per-piece service. A streaming service also opens a source's stream (its handlers attached, not started yet), given the
/// source's recent audio for its lines' voice and echo checks.
/// </summary>
internal sealed record MeetingTranscriberPlan(string Provider, Func<float[], string> Decode,
    Func<MeetingStreamOrigin, MeetingAudioHistory, MeetingLiveStream>? OpenStream = null);

/// <summary>
/// One stream the meeting opened for a source, numbered across the meeting. Each new stream numbers its connections from 1,
/// so its service speakers ("{connection}:{speaker}") get keys of their own however often the user switches services. Only
/// the source's first stream's first connection numbers speakers as the meeting's own; a later stream's, like a
/// reconnect's, are matched by voice.
/// </summary>
internal sealed record MeetingStreamOrigin(MeetingAudioSource Source, int Number, bool IsSourcesFirst)
{
    /// <summary>The meeting-wide key of a service speaker heard on this stream; null when the service gave none.</summary>
    public string? SpeakerKey(string? serviceSpeaker) => serviceSpeaker is null ? null : $"{Source}/{Number}/{serviceSpeaker}";

    public bool IsFirstConnection(string? serviceSpeaker) => IsSourcesFirst && serviceSpeaker?.StartsWith("1:", StringComparison.Ordinal) == true;
}

/// <summary>
/// Where each piece of a running meeting goes, and the switch to another transcriber mid-meeting. With a streaming service a
/// source's stream opens on its first audio, and its <see cref="MeetingCloudCoverage"/> keeps the local model to what the
/// service misses. A switch stops the old streams' audio at once and gives them a short while for their last words; pieces
/// that began before the switch wait in the old coverage meanwhile, then every one the old service never covered is decoded
/// here. So a switch loses no line and writes none twice.
/// </summary>
internal sealed class MeetingTranscriberRoute(MeetingTranscriberPlan plan, Action<MeetingAudioSource, MeetingAudioPiece> decodeLocally)
{
    /// <summary>How long a held piece waits for the service's lines to reach it.</summary>
    internal static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(30);

    /// <summary>How much of a source's audio a cloud line can look back into.</summary>
    internal static readonly TimeSpan HistoryLength = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private volatile MeetingTranscriberPlan plan = plan;
    private readonly Dictionary<MeetingAudioSource, MeetingCloudCoverage> coverages = [];
    private readonly Dictionary<MeetingAudioSource, SourceStream> streams = [];
    private readonly List<SourceStream> draining = [];
    private readonly List<Task> drains = [];
    private readonly HashSet<MeetingAudioSource> streamedSources = [];
    private int streamsOpened;
    private bool isFinished;

    /// <summary>The provider hearing the meeting now.</summary>
    public string Provider => plan.Provider;

    /// <summary>Whether a streaming service hears the meeting now.</summary>
    public bool IsStreaming => plan.OpenStream is not null;

    /// <summary>The session's decode: whatever hears the meeting when the piece's turn comes.</summary>
    public string Transcribe(float[] samples) => plan.Decode(samples);

    /// <summary>A piece the pause cutter made (capture thread): decoded here unless a service is hearing it.</summary>
    public void PieceReady(MeetingAudioSource source, MeetingAudioPiece piece)
    {
        MeetingCloudCoverage? coverage;
        lock (gate)
        {
            // Begun before a switch: the old service heard it, so it waits for that service's last words.
            coverage = draining.FirstOrDefault(stream => stream.Source == source && piece.Start < stream.AudioEnd)?.Coverage
                ?? (IsStreaming ? CoverageOf(source) : null);
        }
        foreach (MeetingAudioPiece uncovered in coverage?.PieceReady(piece) ?? [piece]) decodeLocally(source, uncovered);
    }

    /// <summary>
    /// A source's audio (capture thread), for the streaming service hearing the meeting: its stream opens on the first audio,
    /// so a device that isn't there costs no connection.
    /// </summary>
    /// <param name="silenceForService">Clicky's own voice is playing: the service hears silence instead.</param>
    public void Append(MeetingAudioSource source, TimeSpan start, float[] samples, bool silenceForService)
    {
        lock (gate)
        {
            if (!streams.TryGetValue(source, out SourceStream? stream))
            {
                if (isFinished || plan.OpenStream is not { } open || Open(source, open) is not { } opened) return;
                stream = opened;
            }
            stream.History.Append(start, samples);
            stream.Live.Append(start, silenceForService ? new float[samples.Length] : samples);
            stream.AudioEnd = start + TimeSpan.FromSeconds(samples.Length / (double)SpeechClip.SampleRateHertz);
        }
    }

    /// <summary>Whether this stream still hears the meeting; one switched away from is only finishing its last words.</summary>
    public bool IsCurrent(MeetingLiveStream live)
    {
        lock (gate) return streams.Values.Any(stream => stream.Live == live);
    }

    /// <summary>
    /// From now on <paramref name="next"/> hears the meeting. The old streams get no more audio and have up to
    /// <paramref name="timeout"/> for their last words; the task ends once what they never covered is handed back. Does nothing
    /// once the meeting has finished.
    /// </summary>
    public Task SwitchAsync(MeetingTranscriberPlan next, TimeSpan timeout)
    {
        lock (gate)
        {
            if (isFinished) return Task.CompletedTask;
            plan = next;
            return RetireStreams(timeout);
        }
    }

    /// <summary>
    /// The meeting stopped: every stream, including ones still finishing after a switch, sends its last words (up to
    /// <paramref name="timeout"/>), and every piece none of them covered is handed back before this ends.
    /// </summary>
    public Task FinishAsync(TimeSpan timeout)
    {
        lock (gate)
        {
            isFinished = true;
            RetireStreams(timeout);
            return Task.WhenAll(drains);
        }
    }

    private SourceStream? Open(MeetingAudioSource source, Func<MeetingStreamOrigin, MeetingAudioHistory, MeetingLiveStream> open)
    {
        MeetingAudioHistory history = new(HistoryLength);
        MeetingLiveStream live;
        try
        {
            live = open(new MeetingStreamOrigin(source, ++streamsOpened, !streamedSources.Contains(source)), history);
        }
        catch (Exception exception)
        {
            // Never thrown on the capture thread (a key that can't be decrypted, a bad address): this PC hears the meeting instead.
            Console.WriteLine($"Meeting: couldn't open the {plan.Provider} stream ({exception.Message}); transcribing on this PC.");
            plan = plan with { OpenStream = null };
            return null;
        }
        streamedSources.Add(source);
        MeetingCloudCoverage coverage = CoverageOf(source);
        live.Connected += coverage.CloudUp;
        live.LineFinished += (_, end, _, _) => coverage.CloudLineFinished(end);
        live.Disconnected += (_, _) => { foreach (MeetingAudioPiece uncovered in coverage.CloudDown()) decodeLocally(source, uncovered); };
        SourceStream stream = streams[source] = new SourceStream(source, live, history, coverage);
        live.Start();
        return stream;
    }

    /// <summary>The source's coverage under the current plan; it starts down, so the local model hears everything until the stream connects.</summary>
    private MeetingCloudCoverage CoverageOf(MeetingAudioSource source)
    {
        if (!coverages.TryGetValue(source, out MeetingCloudCoverage? coverage)) coverages[source] = coverage = new MeetingCloudCoverage(HoldFor);
        return coverage;
    }

    private Task RetireStreams(TimeSpan timeout)
    {
        SourceStream[] retired = [.. streams.Values];
        streams.Clear();
        coverages.Clear();
        draining.AddRange(retired);
        Task drain = DrainAsync(retired, timeout);
        drains.Add(drain);
        return drain;
    }

    private async Task DrainAsync(SourceStream[] retired, TimeSpan timeout)
    {
        await Task.WhenAll(retired.Select(stream => stream.Live.FinishAsync(timeout))).ConfigureAwait(false);
        foreach (SourceStream stream in retired)
        {
            foreach (MeetingAudioPiece uncovered in stream.Coverage.CloudDown()) decodeLocally(stream.Source, uncovered);
            stream.History.Clear(); // No audio outlives its stream.
        }
        lock (gate) draining.RemoveAll(retired.Contains);
    }

    /// <summary>One source's live stream, and how far its audio reached on the meeting clock.</summary>
    private sealed class SourceStream(MeetingAudioSource source, MeetingLiveStream live, MeetingAudioHistory history, MeetingCloudCoverage coverage)
    {
        public MeetingAudioSource Source { get; } = source;
        public MeetingLiveStream Live { get; } = live;
        public MeetingAudioHistory History { get; } = history;
        public MeetingCloudCoverage Coverage { get; } = coverage;
        public TimeSpan AudioEnd { get; set; }
    }
}
