using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using NAudio.Wave;

namespace Clicky.Windows.Voice;

/// <summary>What <see cref="WoofSpeaker"/> needs from Kokoro besides speaking: kept on disk, but out of memory while Woof speaks.</summary>
internal interface IKokoroBackup : ITextToSpeechSpeaker
{
    /// <summary>Woof is the voice: download the model without loading it. Already loaded (or loading), it just takes the settings.</summary>
    void PrepareAsBackup(VoiceSettings voiceSettings);

    /// <summary>Stops speaking, stops a load and frees the model; the next <see cref="ITextToSpeechSpeaker.Prepare"/> loads it again.</summary>
    void Release();
}

/// <summary>
/// Clicky's speaker: Kokoro (<paramref name="kokoro"/>) unless the user picked Woof Juno and accepted its licence, or a paid
/// service (<c>voice.voiceService</c>, which comes before Woof and is treated like it: Kokoro stands in when it fails). Only
/// the voice in use is loaded. With Woof picked, Kokoro is downloaded but loaded only while Woof isn't ready (it's set up in the
/// background by <paramref name="startWoofAsync"/>) or after Woof failed, with the Windows voice speaking until it has loaded;
/// once Woof speaks, Kokoro is freed again. Picking Kokoro ends Woof's helper. Shows "Voice by Underdog Woof" when Woof is in
/// use, as Woof's NOTICE asks.
/// </summary>
internal sealed class WoofSpeaker : ITextToSpeechSpeaker
{
    /// <summary>
    /// The one switch for Woof Juno (Underdog Non-Commercial License). False drops it from this build: a saved "woof-juno"
    /// reads as Kokoro, the tour and Settings offer Kokoro only, and nothing is set up or asked. Settable so tests try both.
    /// </summary>
    internal static bool IsAvailableInThisBuild { get; set; } = true;

    /// <summary>The engine that speaks: Woof only when this build has it, it is picked and its licence accepted.</summary>
    internal static TextToSpeechEngineKind EngineToUse(VoiceSettings voiceSettings) =>
        IsWoofPicked(voiceSettings) && voiceSettings.WoofLicenseAccepted ? TextToSpeechEngineKind.WoofJuno : TextToSpeechEngineKind.Kokoro;

    private static bool IsWoofPicked(VoiceSettings voiceSettings) =>
        IsAvailableInThisBuild && voiceSettings.VoiceEngine == TextToSpeechEngineKind.WoofJuno;

    private static readonly TimeSpan PauseAfterLine = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan TrailingSilence = TimeSpan.FromMilliseconds(250);

    private readonly IKokoroBackup kokoro;
    private readonly Func<Action<string>, CancellationToken, Task<IWoofVoice>> startWoofAsync;
    private readonly Func<string, MeetingServiceSettings, VoiceSettings, IWoofVoice> createServiceVoice;
    private readonly KokoroAudioOutput audioOutput;
    private readonly IReadOnlyList<string> prerenderedLines;
    private readonly CancellationTokenSource disposal = new();
    private TextToSpeechEngineKind engine = TextToSpeechEngineKind.Kokoro;
    private VoiceSettings voiceSettings = new();

    /// <summary>Set while Woof (or a service's voice) is being set up or runs; cancelled when another voice is picked or Clicky closes.</summary>
    private CancellationTokenSource? woofLifetime;

    /// <summary>What <see cref="woofLifetime"/> runs: "woof", or a service with the settings it was started with (never shown: it holds the key).</summary>
    private string? startedVoice;
    private string voiceName = "Kokoro";
    private string? serviceProblem;
    private IWoofVoice? woof;
    private Dictionary<string, float[]> prerendered = [];
    private CancellationTokenSource? currentSpeechCancellation;
    private Task currentWoofSpeech = Task.CompletedTask;

    [ExcludeFromCodeCoverage(Justification = "Wires the real setup, helper and sound output; the speaker is tested with fakes.")]
    public WoofSpeaker(IKokoroBackup kokoro, IReadOnlyList<string> prerenderedLines)
        : this(kokoro, StartRealWoofAsync, [ExcludeFromCodeCoverage] () => new WaveOutEvent(), KokoroAudioOutput.GetDefaultOutputDeviceId, prerenderedLines)
    {
    }

    internal WoofSpeaker(IKokoroBackup kokoro, Func<Action<string>, CancellationToken, Task<IWoofVoice>> startWoofAsync,
        Func<IWavePlayer> createWavePlayer, Func<string?> getDefaultOutputDeviceId, IReadOnlyList<string> prerenderedLines,
        Func<string, MeetingServiceSettings, VoiceSettings, IWoofVoice>? createServiceVoice = null)
    {
        this.kokoro = kokoro;
        this.startWoofAsync = startWoofAsync;
        this.createServiceVoice = createServiceVoice ?? ((provider, service, voice) => ServiceVoice.Create(provider, service, voice));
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

    /// <summary>True once Woof (or a service's voice) is set up and speaking for Clicky (it's ended whenever Kokoro becomes the voice).</summary>
    public bool IsWoofReady => woof is not null;

    /// <summary>Where the voice services' keys and addresses are kept; set before <see cref="Prepare"/>.</summary>
    public MeetingTranscriptionSettings? Services { get; set; }

    public void Prepare(VoiceSettings voiceSettings)
    {
        this.voiceSettings = voiceSettings;
        engine = EngineToUse(voiceSettings);
        if (IsWoofPicked(voiceSettings) && !voiceSettings.WoofLicenseAccepted) LicenseNeeded?.Invoke(); // Never used without it.

        string provider = voiceSettings.GetVoiceService();
        string serviceName = MeetingTranscriptionSettings.DisplayName(provider);
        MeetingServiceSettings? service = provider.Length > 0 ? Services?.GetService(provider) : null;
        string? problem = provider.Length > 0 && service is not { HasKey: true }
            ? $"{serviceName} needs its key to speak: paste it in Settings, under API keys. The voice on this PC speaks until then." : null;
        if (problem is not null && problem != serviceProblem) StatusChanged?.Invoke(problem);
        serviceProblem = problem;

        string? wantedVoice = service is { HasKey: true }
            ? string.Join('|', provider, service.BaseUrl, service.ApiKey, voiceSettings.ServiceVoice, voiceSettings.ServiceVoiceModel)
            : engine == TextToSpeechEngineKind.WoofJuno ? "woof" : null;
        if (wantedVoice != startedVoice) StopWoof(); // Another voice, or the service's settings changed.
        if (wantedVoice is null)
        {
            kokoro.Prepare(voiceSettings);
            return;
        }
        kokoro.PrepareAsBackup(voiceSettings); // On disk for when the other voice isn't ready or fails; loaded only then.
        if (woofLifetime is not null) return; // Starting or running already.
        startedVoice = wantedVoice;
        woofLifetime = CancellationTokenSource.CreateLinkedTokenSource(disposal.Token);
        _ = wantedVoice == "woof"
            ? StartWoofAsync(woofLifetime, "Woof Juno", "Woof Juno is ready. Voice by Underdog Woof.", startWoofAsync)
            : StartWoofAsync(woofLifetime, serviceName, $"{serviceName} speaks Pointling's replies.",
                (_, _) => Task.FromResult(createServiceVoice(provider, service!, voiceSettings)));
    }

    /// <summary>Kokoro is the voice now: Woof's helper process ends and a setup in progress stops.</summary>
    private void StopWoof()
    {
        if (woofLifetime is null) return;
        woofLifetime.Cancel();
        woofLifetime = null;
        startedVoice = null;
        woof?.Dispose();
        woof = null;
        prerendered = [];
        Console.WriteLine("Woof Juno or the voice service released: Kokoro speaks.");
    }

    /// <summary>
    /// Sets the voice up and has it say the waiting phrases once, to keep (for a service that is also the check that its key
    /// and voice work, before the first reply).
    /// </summary>
    private async Task StartWoofAsync(CancellationTokenSource lifetime, string name, string readyStatus,
        Func<Action<string>, CancellationToken, Task<IWoofVoice>> startAsync)
    {
        IWoofVoice? startedWoof = null;
        try
        {
            startedWoof = await startAsync(status => StatusChanged?.Invoke(status), lifetime.Token);
            Dictionary<string, float[]> fillers = [];
            foreach (string line in prerenderedLines)
            {
                List<float> samples = [];
                await foreach (float[] piece in startedWoof.SpeakAsync(line, lifetime.Token)) samples.AddRange(piece);
                fillers[line] = [.. samples];
            }
            lifetime.Token.ThrowIfCancellationRequested(); // Kokoro was picked again meanwhile.
            prerendered = fillers;
            woof = startedWoof;
            voiceName = (startedWoof as ServiceVoice)?.Description ?? name;
            Console.WriteLine($"Voice: {voiceName} is ready and speaks the replies.");
            StatusChanged?.Invoke(readyStatus);
            if (!kokoro.IsSpeaking) kokoro.Release(); // Kokoro mid-reply is freed once Woof is heard instead.
        }
        catch (Exception exception)
        {
            startedWoof?.Dispose();
            if (lifetime.IsCancellationRequested) return; // Kokoro was picked again, or Clicky is closing.
            woofLifetime = null; // The next settings save tries again.
            startedVoice = null;
            Console.WriteLine($"{name} setup failed: {exception}");
            StatusChanged?.Invoke($"Couldn't set up {name} ({exception.Message}); Kokoro speaks for now. Saving settings tries again.");
            kokoro.Prepare(voiceSettings); // Kokoro is the voice until then: load it now.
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
        Console.WriteLine(IsWoofReady ? $"Voice: {voiceName} speaks this reply." : "Voice: the voice on this PC (Kokoro) speaks this reply.");
        if (!IsWoofReady)
        {
            // Woof picked but not ready: Kokoro loads to stand in (the Windows voice says this reply if it hasn't loaded yet).
            if (startedVoice is not null) kokoro.Prepare(voiceSettings);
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
                // Kokoro, loaded while Woof set up or after it failed, leaves memory once Woof is heard again (not before:
                // a Woof that keeps failing would reload it at every reply).
                kokoro.Release();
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
            Console.WriteLine($"Voice: {voiceName} failed to speak ({exception.Message}); {(hasStartedPlaying ? "the reply stops" : "Kokoro says the reply")}.");
            // Nothing heard yet: Kokoro says the whole reply. Mid-reply it stops, so nothing is said twice in two voices.
            if (!hasStartedPlaying)
            {
                kokoro.Prepare(voiceSettings); // Loads now; until it has, the Windows voice says the reply.
                await kokoro.SpeakLinesAsync(SpokenLines.Prepend(lineInProgress, spokenLines, cancellationToken), cancellationToken);
            }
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
