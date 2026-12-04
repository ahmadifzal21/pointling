using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.Wave;

namespace Clicky.Windows.Voice;

/// <summary>
/// Clicky's speaker: Kokoro (<paramref name="kokoro"/>) unless the user picked Woof Juno and accepted its licence. Picking it
/// sets Woof up in the background (<paramref name="startWoofAsync"/>); until it's ready, or if it fails, Kokoro speaks. Shows
/// "Voice by Underdog Woof" when Woof is in use, as Woof's NOTICE asks.
/// </summary>
internal sealed class WoofSpeaker : ITextToSpeechSpeaker
{
    private static readonly TimeSpan PauseAfterLine = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan TrailingSilence = TimeSpan.FromMilliseconds(250);

    private readonly ITextToSpeechSpeaker kokoro;
    private readonly Func<Action<string>, CancellationToken, Task<IWoofVoice>> startWoofAsync;
    private readonly KokoroAudioOutput audioOutput;
    private readonly IReadOnlyList<string> prerenderedLines;
    private readonly CancellationTokenSource disposal = new();
    private TextToSpeechEngineKind engine = TextToSpeechEngineKind.Kokoro;
    private volatile bool isStarting;
    private IWoofVoice? woof;
    private Dictionary<string, float[]> prerendered = [];
    private CancellationTokenSource? currentSpeechCancellation;
    private Task currentWoofSpeech = Task.CompletedTask;

    [ExcludeFromCodeCoverage(Justification = "Wires the real setup, helper and sound output; the speaker is tested with fakes.")]
    public WoofSpeaker(ITextToSpeechSpeaker kokoro, IReadOnlyList<string> prerenderedLines)
        : this(kokoro, StartRealWoofAsync, [ExcludeFromCodeCoverage] () => new WaveOutEvent(), KokoroAudioOutput.GetDefaultOutputDeviceId, prerenderedLines)
    {
    }

    internal WoofSpeaker(ITextToSpeechSpeaker kokoro, Func<Action<string>, CancellationToken, Task<IWoofVoice>> startWoofAsync,
        Func<IWavePlayer> createWavePlayer, Func<string?> getDefaultOutputDeviceId, IReadOnlyList<string> prerenderedLines)
    {
        this.kokoro = kokoro;
        this.startWoofAsync = startWoofAsync;
        this.prerenderedLines = prerenderedLines;
        audioOutput = new KokoroAudioOutput(createWavePlayer, KokoroPlayback.waveFormat, getDefaultOutputDeviceId);
        kokoro.StatusChanged += status => StatusChanged?.Invoke(status);
        kokoro.SoundStarted += () => SoundStarted?.Invoke();
    }

    public event Action<string>? StatusChanged;

    public event Action? SoundStarted;

    /// <summary>Woof Juno was picked but its licence isn't accepted yet: ask the user (accepting saves the config, which prepares again).</summary>
    public event Action? LicenseNeeded;

    public bool IsSpeaking => !currentWoofSpeech.IsCompleted || kokoro.IsSpeaking;

    /// <summary>True once Woof is set up and speaking for Clicky.</summary>
    public bool IsWoofReady => woof is not null && engine == TextToSpeechEngineKind.WoofJuno;

    public void Prepare(VoiceSettings voiceSettings)
    {
        kokoro.Prepare(voiceSettings); // The default voice, and the fallback while Woof is set up or if it fails.
        bool isWoofPicked = voiceSettings.VoiceEngine == TextToSpeechEngineKind.WoofJuno;
        engine = isWoofPicked && voiceSettings.WoofLicenseAccepted ? TextToSpeechEngineKind.WoofJuno : TextToSpeechEngineKind.Kokoro;
        if (isWoofPicked && !voiceSettings.WoofLicenseAccepted) LicenseNeeded?.Invoke(); // Never used, even if loaded, without it.
        if (engine != TextToSpeechEngineKind.WoofJuno || woof is not null || isStarting) return;
        isStarting = true;
        _ = StartWoofAsync();
    }

    private async Task StartWoofAsync()
    {
        try
        {
            IWoofVoice startedWoof = await startWoofAsync(status => StatusChanged?.Invoke(status), disposal.Token);
            Dictionary<string, float[]> fillers = [];
            foreach (string line in prerenderedLines)
            {
                List<float> samples = [];
                await foreach (float[] piece in startedWoof.SpeakAsync(line, disposal.Token)) samples.AddRange(piece);
                fillers[line] = [.. samples];
            }
            prerendered = fillers;
            woof = startedWoof;
            StatusChanged?.Invoke("Woof Juno is ready. Voice by Underdog Woof.");
        }
        catch (Exception exception)
        {
            if (disposal.IsCancellationRequested) return; // Clicky is closing.
            Console.WriteLine($"Woof Juno setup failed: {exception}");
            StatusChanged?.Invoke($"Couldn't set up Woof Juno ({exception.Message}); Kokoro speaks for now. Saving settings tries again.");
        }
        finally
        {
            isStarting = false;
        }
    }

    public Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(text)) return SpeakLinesAsync(SpokenLines.Single(text), cancellationToken);
        StopSpeaking();
        return Task.CompletedTask;
    }

    public async Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
    {
        StopSpeaking();
        if (!IsWoofReady)
        {
            await kokoro.SpeakLinesAsync(spokenLines, cancellationToken);
            return;
        }
        CancellationTokenSource speechCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        currentSpeechCancellation = speechCancellation;
        currentWoofSpeech = SpeakWithWoofAsync(spokenLines, woof!, speechCancellation.Token);
        await currentWoofSpeech;
    }

    public void StopSpeaking()
    {
        currentSpeechCancellation?.Cancel();
        kokoro.StopSpeaking();
    }

    /// <summary>
    /// Plays each Woof piece as soon as it's made, line after line. A line's OnStarted runs when playback reaches its first audio.
    /// If Woof fails before anything was heard, Kokoro says the whole reply instead. Never throws.
    /// </summary>
    private async Task SpeakWithWoofAsync(ChannelReader<SpokenLine> spokenLines, IWoofVoice voice, CancellationToken cancellationToken)
    {
        BufferedWaveProvider queuedAudio = new(KokoroPlayback.waveFormat) { ReadFully = true, BufferDuration = TimeSpan.FromMinutes(10) };
        long queuedByteCount = 0;
        Queue<(long StartByte, Action OnStarted)> pendingLineStarts = new();
        bool hasStartedPlaying = false;
        SpokenLine? lineInProgress = null;
        KokoroAudioOutput.Device? output = null;
        using CancellationTokenSource stopWatching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task watchingLineStarts = Task.CompletedTask;

        void StopPlaying() => output?.Stop(queuedAudio);

        void QueueAudio(float[] samples)
        {
            byte[] bytes = KokoroPlayback.GetBytes(samples);
            queuedAudio.AddSamples(bytes, 0, bytes.Length);
            queuedByteCount += bytes.Length;
        }

        void QueueSilence(TimeSpan duration) => QueueAudio(new float[(int)(duration.TotalSeconds * KokoroPlayback.waveFormat.SampleRate)]);

        void RunLineStartsThatHavePlayed()
        {
            long playedByteCount = queuedByteCount - queuedAudio.BufferedBytes;
            while (pendingLineStarts.Count > 0 && pendingLineStarts.Peek().StartByte <= playedByteCount) pendingLineStarts.Dequeue().OnStarted();
        }

        async Task WatchLineStartsAsync()
        {
            try
            {
                while (true)
                {
                    RunLineStartsThatHavePlayed();
                    await Task.Delay(30, stopWatching.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        try
        {
            Task<KokoroAudioOutput.Device> openingOutput = audioOutput.GetOrOpenAsync();
            using CancellationTokenRegistration stopOnCancel = cancellationToken.Register(StopPlaying);

            async Task StartPlayingIfNotYetAsync()
            {
                if (hasStartedPlaying) return;
                output = await openingOutput.WaitAsync(cancellationToken);
                hasStartedPlaying = true;
                output.Play(queuedAudio);
                SoundStarted?.Invoke();
                RunLineStartsThatHavePlayed();
                watchingLineStarts = WatchLineStartsAsync();
            }

            await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(cancellationToken))
            {
                lineInProgress = spokenLine;
                Action? startOfThisLine = spokenLine.OnStarted;
                void QueueStartOfThisLine()
                {
                    if (startOfThisLine is not null) pendingLineStarts.Enqueue((queuedByteCount, startOfThisLine));
                    startOfThisLine = null;
                }

                if (string.IsNullOrWhiteSpace(spokenLine.Text))
                {
                    QueueStartOfThisLine();
                    if (!hasStartedPlaying) RunLineStartsThatHavePlayed(); // A line that only points, before any sound.
                }
                else if (prerendered.TryGetValue(spokenLine.Text, out float[]? fillerSamples))
                {
                    QueueStartOfThisLine();
                    QueueAudio(fillerSamples);
                    QueueSilence(PauseAfterLine);
                    await StartPlayingIfNotYetAsync();
                }
                else
                {
                    await foreach (float[] piece in voice.SpeakAsync(spokenLine.Text.Trim(), cancellationToken))
                    {
                        QueueStartOfThisLine();
                        QueueAudio(piece);
                        await StartPlayingIfNotYetAsync();
                    }
                    QueueSilence(PauseAfterLine);
                }
                lineInProgress = null;
            }

            if (hasStartedPlaying) // A reply that only points never plays, so there is nothing to wait for.
            {
                QueueSilence(TrailingSilence);
                while (queuedAudio.BufferedBytes > 0) await Task.Delay(50, cancellationToken);
            }
            RunLineStartsThatHavePlayed(); // Everything has played, so every line has started.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Woof failed to speak: {exception.Message}");
            // Nothing heard yet: Kokoro says the whole reply. Mid-reply it stops, so nothing is said twice in two voices.
            if (!hasStartedPlaying)
                await kokoro.SpeakLinesAsync(SpokenLines.Prepend(lineInProgress, spokenLines, cancellationToken), cancellationToken);
        }
        finally
        {
            StopPlaying();
            stopWatching.Cancel();
            await watchingLineStarts;
        }
    }

    public void Dispose()
    {
        disposal.Cancel();
        StopSpeaking();
        woof?.Dispose();
        audioOutput.Dispose();
        kokoro.Dispose();
    }

    /// <summary>The helper script ships next to Clicky.exe; Woof itself lives in the models folder.</summary>
    [ExcludeFromCodeCoverage(Justification = "Sets up and starts the real Python helper.")]
    private static async Task<IWoofVoice> StartRealWoofAsync(Action<string> report, CancellationToken cancellationToken)
    {
        WoofSetup setup = new(Path.Combine(ModelFileDownload.ModelsFolderPath, "woof"), ModelFileDownload.SharedModelDownloadHttpClient);
        string python = await setup.EnsureReadyAsync(report, cancellationToken);
        report("Setting up Woof Juno: loading the voice…");
        return await WoofVoice.StartAsync(python, Path.Combine(AppContext.BaseDirectory, "Voice", "woof_helper.py"), setup.FolderPath,
            cancellationToken);
    }
}
