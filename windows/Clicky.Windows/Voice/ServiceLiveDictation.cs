using Clicky.Windows.Meeting;

namespace Clicky.Windows.Voice;

/// <summary>
/// One dictation note (or held-key question) streamed to a transcription service as it is spoken (<c>dictation.speechModel</c>: "elevenlabs",
/// "assemblyai" or "deepgram"), over the same live stream meeting notes use. The line being said is rewritten as the service
/// hears more; a line it has finished (at a pause) stays. The whole note is kept until the stop: if the service never connects or drops, the local model hears it then.
/// </summary>
internal sealed class ServiceLiveDictation : ILiveTranscription
{
    /// <summary>How long the stop waits for the last line when words are still uncommitted, and when none seem to be.</summary>
    internal static readonly TimeSpan LastLineWait = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan NoLastLineWait = TimeSpan.FromSeconds(0.7);

    private readonly string serviceName;
    private readonly MeetingLiveStream stream;
    private readonly Func<float[], CancellationToken, Task<string>> transcribeLocally;
    private readonly object gate = new();
    private readonly List<float[]> heard = []; // The whole note, for the local model if the service fails.
    private readonly TaskCompletionSource lineAfterStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int sentBuffers;
    private long sentSamples;
    private bool isConnected;
    private bool isStopping;
    private string? failure;
    private string committed = "";
    private string pending = "";

    /// <param name="transcribeLocally">Hears the whole note when the service couldn't.</param>
    /// <param name="reportProblem">Told once, when the service drops mid-note.</param>
    public ServiceLiveDictation(string serviceName, MeetingLiveStream stream, Func<float[], CancellationToken, Task<string>> transcribeLocally,
        Action<string> reportProblem)
    {
        this.serviceName = serviceName;
        this.stream = stream;
        this.transcribeLocally = transcribeLocally;
        stream.Connected += _ =>
        {
            lock (gate)
            {
                isConnected = true;
                Console.WriteLine($"Speech to text: connected to {serviceName}.");
                SendWaiting(); // What was said while connecting isn't lost.
            }
        };
        stream.Disconnected += (reason, isPermanent) =>
        {
            lock (gate)
            {
                if (isStopping) return; // Never a second drop: the FinishAsync below ends the stream's retries.
                failure = reason;
            }
            _ = stream.FinishAsync(TimeSpan.Zero); // No retries: the audio of the gap would be missing from the note.
            reportProblem($"{serviceName} stopped listening ({reason}); the model on this PC hears it when you stop.");
        };
        stream.PartialText += partial => Heard(() => pending = partial);
        stream.LineFinished += (_, _, text, _) =>
        {
            Heard(() =>
            {
                committed = Join(committed, text);
                pending = "";
            });
            if (isStopping) lineAfterStop.TrySetResult();
        };
        stream.Start();
    }

    public event Action<string>? TextChanged;

    public int? StableWordCount
    {
        get
        {
            lock (gate) return committed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        }
    }

    public void Append(float[] samples)
    {
        lock (gate)
        {
            heard.Add(samples);
            if (isConnected && failure is null) SendWaiting();
        }
    }

    public async Task<string> FinishAsync(CancellationToken cancellationToken)
    {
        bool isWorking;
        TimeSpan wait;
        lock (gate)
        {
            isStopping = true;
            isWorking = isConnected && failure is null;
            // shortcut: words said in the last instant may have no partial text yet and so get the short wait.
            // Upgrade to always waiting LastLineWait if note ends go missing.
            wait = pending.Length > 0 ? LastLineWait : NoLastLineWait;
        }
        if (isWorking)
        {
            // Sends what's left and asks for the line being said; over when that line comes, the service closes, or the wait ends.
            await Task.WhenAny(lineAfterStop.Task, stream.FinishAsync(wait)).ConfigureAwait(false);
            lock (gate)
            {
                Console.WriteLine($"Speech to text: {serviceName} heard {Join(committed, pending).Length} characters from {sentSamples / (double)SpeechClip.SampleRateHertz:0.0} s of audio sent.");
                return Join(committed, pending);
            }
        }
        Console.WriteLine($"Speech to text: {serviceName} wasn't usable ({failure ?? "it hadn't connected"}); the model on this PC hears the recording.");
        float[] note;
        lock (gate) note = [.. heard.SelectMany(buffer => buffer)];
        return SpeechClip.GetRejection(note) == SpeechClipRejection.None ? await transcribeLocally(note, cancellationToken).ConfigureAwait(false) : "";
    }

    public void Dispose() => _ = stream.FinishAsync(TimeSpan.Zero);

    /// <summary>Caller holds <see cref="gate"/>: sends the buffers not sent yet, in order, on the note's own clock.</summary>
    private void SendWaiting()
    {
        while (sentBuffers < heard.Count)
        {
            float[] buffer = heard[sentBuffers++];
            stream.Append(TimeSpan.FromSeconds(sentSamples / (double)SpeechClip.SampleRateHertz), buffer);
            sentSamples += buffer.Length;
        }
    }

    private void Heard(Action update)
    {
        string text;
        lock (gate)
        {
            update();
            text = Join(committed, pending);
        }
        TextChanged?.Invoke(text);
    }

    private static string Join(string first, string second) => (first + " " + second).Trim();
}
