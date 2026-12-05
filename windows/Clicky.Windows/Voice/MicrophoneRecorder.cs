using System.Diagnostics;
using NAudio.Wave;

namespace Clicky.Windows.Voice;

/// <summary>
/// Records the default microphone while push-to-talk is held: 16 kHz mono PCM16, the format Whisper wants, so no
/// resampling is needed (the WinMM driver converts).
/// Opening a WinMM device blocks for 0.35–1.3 s, so it is opened on a worker thread. After a recording the device can
/// stay open for <see cref="KeepOpenAfterRecording"/>, so a follow-up press records within one 50 ms buffer.
/// <see cref="Timeout.InfiniteTimeSpan"/> keeps it open while Clicky runs ("instant listening"). While open and idle,
/// only the last <see cref="PreRollMilliseconds"/> of audio are kept in memory, to catch words started as the key went down.
/// Called from the UI thread; buffers arrive on NAudio's capture thread.
/// </summary>
internal sealed class MicrophoneRecorder : IDisposable
{
    public const int PreRollMilliseconds = 300;

    /// <summary>One open (or opening) device, and the recording it is feeding right now, if any.</summary>
    internal sealed class OpenMicrophone(IWaveIn waveIn, int inputDeviceCount)
    {
        public IWaveIn WaveIn { get; } = waveIn;
        public int InputDeviceCount { get; } = inputDeviceCount;
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Recording? Recording; // Guarded by stateLock.
        public readonly Queue<float[]> PreRollBuffers = new(); // Guarded by stateLock.
    }

    internal sealed class Recording(List<float> preRollSamples)
    {
        public List<float> Samples { get; } = preRollSamples;
        public float[]? UnsentPreRoll = preRollSamples.Count > 0 ? preRollSamples.ToArray() : null;
        public TaskCompletionSource? NextBuffer;
        public double AudioPowerLevel;
        public string OpenKind = PushToTalkOpenKind;
        public Stopwatch? SinceStartAsync; // Until the first buffer is logged.
    }

    /// <summary>What a recording or open was for, in the log lines: launch or instant-listening warm-up, push-to-talk, dictation.</summary>
    internal const string WarmUpOpenKind = "warmup", PushToTalkOpenKind = "ptt", DictationOpenKind = "dictation";

    private readonly object stateLock = new();
    private readonly Func<IWaveIn> createWaveIn;
    private readonly Func<int> getInputDeviceCount;
    private Task<OpenMicrophone>? openMicrophoneTask; // Guarded by stateLock: the device that is open, or being opened.
    private Recording? activeRecording; // Guarded by stateLock: only its buffers reach the events.
    private Task<(OpenMicrophone Microphone, Recording Recording)>? currentStart; // UI thread: set from the press until the release.
    private CancellationTokenSource? pendingClose; // UI thread.
    private TimeSpan keepOpenAfterRecording = TimeSpan.Zero;

    public MicrophoneRecorder() : this(CreateDefaultMicrophoneWaveIn, GetDefaultInputDeviceCount)
    {
    }

    internal static IWaveIn CreateDefaultMicrophoneWaveIn() =>
        new WaveInEvent { WaveFormat = new WaveFormat(SpeechClip.SampleRateHertz, 16, 1), BufferMilliseconds = 50 };

    internal static int GetDefaultInputDeviceCount() => WaveInEvent.DeviceCount;

    /// <summary>Takes the device factory and count so tests can stand in for the sound card.</summary>
    internal MicrophoneRecorder(Func<IWaveIn> createWaveIn, Func<int> getInputDeviceCount)
    {
        this.createWaveIn = createWaveIn;
        this.getInputDeviceCount = getInputDeviceCount;
    }

    /// <summary>Raised on the NAudio callback thread with the Mac-style 0..1 level, about every 50 ms.</summary>
    public event Action<double>? AudioPowerLevelChanged;

    /// <summary>Raised on the NAudio callback thread with each new buffer of samples (-1..1), for live transcription.</summary>
    public event Action<float[]>? SamplesRecorded;

    /// <summary>True from <see cref="StartAsync"/> until <see cref="StopAsync"/>, including while the device is still opening.</summary>
    public bool IsRecording => currentStart is not null;

    /// <summary>Whether a device is open right now (between recordings: within the warm window, or instant listening).</summary>
    public bool IsDeviceOpen => CurrentMicrophone() is not null;

    /// <summary>
    /// How long the device stays open after a recording: zero closes it at once, <see cref="Timeout.InfiniteTimeSpan"/>
    /// keeps it open (and opens it now). Windows shows its "microphone in use" icon for as long as it is open.
    /// </summary>
    public TimeSpan KeepOpenAfterRecording
    {
        get => keepOpenAfterRecording;
        set
        {
            keepOpenAfterRecording = value;
            lock (stateLock) pendingClose?.Cancel();
            if (IsRecording) return; // Applied when this recording stops.
            if (value == Timeout.InfiniteTimeSpan) _ = OpenInBackgroundAsync();
            else if (CurrentMicrophone() is { } idleMicrophone) CloseLater(idleMicrophone, value);
        }
    }

    /// <summary>
    /// Starts recording. Returns at once when the device is already open; otherwise the device opens on a worker thread.
    /// Throws <see cref="MicrophoneUnavailableException"/> with a fix-it message.
    /// </summary>
    public Task StartAsync() => StartAsync(PushToTalkOpenKind);

    /// <param name="openKind"><see cref="PushToTalkOpenKind"/> or <see cref="DictationOpenKind"/>, for the log.</param>
    public Task StartAsync(string openKind)
    {
        if (currentStart is not null) return currentStart;
        lock (stateLock) pendingClose?.Cancel(); // Under the lock, so a close that is due either sees this or already let go.
        currentStart = StartRecordingAsync(openKind, Stopwatch.StartNew(), Interlocked.Increment(ref latestPress)); // A failed start stays here until StopAsync, like a recording.
        return currentStart;
    }

    private int latestPress;

    /// <returns>The device and this press's own recording: a later press on the same device makes its own.</returns>
    private async Task<(OpenMicrophone Microphone, Recording Recording)> StartRecordingAsync(string openKind, Stopwatch sinceStartAsync, int press)
    {
        OpenMicrophone microphone = await GetOrOpenMicrophoneAsync(openKind);
        Recording recording;
        lock (stateLock)
        {
            recording = new(microphone.PreRollBuffers.SelectMany(buffer => buffer).ToList())
            {
                OpenKind = openKind,
                SinceStartAsync = sinceStartAsync
            };
            // A press released before the device opened (a tap) whose start finishes after the next press's: the device is
            // that press's, so this recording is never installed and its release returns nothing.
            if (press == latestPress)
            {
                microphone.PreRollBuffers.Clear();
                microphone.Recording = recording;
                activeRecording = recording;
            }
        }

        return (microphone, recording);
    }

    /// <summary>Stops recording and returns everything captured since <see cref="StartAsync"/>, as -1..1 floats.</summary>
    public async Task<float[]> StopAsync()
    {
        Task<(OpenMicrophone Microphone, Recording Recording)>? start = currentStart;
        currentStart = null;
        if (start is null) return [];

        OpenMicrophone microphone;
        Recording recording;
        try
        {
            (microphone, recording) = await start;
        }
        catch (MicrophoneUnavailableException)
        {
            return []; // The press already showed why.
        }

        // Not this press's recording any more: the device failed and was dropped mid-recording, or a later press (after a tap
        // released while the device was opening) records on it now.
        lock (stateLock)
            if (microphone.Recording != recording) return [];

        // A press made while this one's device opened records on it too: closing it now would leave that press nothing.
        if (KeepOpenAfterRecording == TimeSpan.Zero && !IsRecording)
        {
            await CloseAsync(microphone); // The driver hands over the last buffers before it reports stopped.
        }
        else
        {
            // The device stays open: wait for the buffer holding the audio up to the release (50 ms buffers).
            TaskCompletionSource nextBuffer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (stateLock) recording.NextBuffer = nextBuffer;
            await Task.WhenAny(nextBuffer.Task, Task.Delay(150));
        }

        float[] recordedSamples;
        lock (stateLock)
        {
            if (microphone.Recording == recording) microphone.Recording = null;
            if (activeRecording == recording) activeRecording = null;
            recordedSamples = recording.Samples.ToArray();
        }

        AudioPowerLevelChanged?.Invoke(0);
        if (KeepOpenAfterRecording != TimeSpan.Zero && !IsRecording) CloseLater(microphone, KeepOpenAfterRecording);
        return recordedSamples;
    }

    private Task<OpenMicrophone> GetOrOpenMicrophoneAsync(string openKind)
    {
        lock (stateLock)
        {
            if (openMicrophoneTask is { IsCompletedSuccessfully: true } openTask
                && openTask.Result.InputDeviceCount != getInputDeviceCount())
            {
                // A microphone was plugged in or removed while this one stayed open: reopen to pick up the change.
                _ = CloseAsync(openTask.Result);
            }

            if (openMicrophoneTask is null || openMicrophoneTask.IsFaulted || openMicrophoneTask.IsCanceled)
            {
                openMicrophoneTask = Task.Run(() => OpenMicrophoneDevice(openKind));
            }

            return openMicrophoneTask;
        }
    }

    private OpenMicrophone OpenMicrophoneDevice(string openKind)
    {
        int inputDeviceCount = getInputDeviceCount();
        if (inputDeviceCount == 0)
        {
            throw new MicrophoneUnavailableException("Pointling can't find a microphone. Plug one in or turn one on in Windows sound settings.");
        }

        Stopwatch openStopwatch = Stopwatch.StartNew();
        OpenMicrophone microphone = new(createWaveIn(), inputDeviceCount);
        microphone.WaveIn.DataAvailable += (_, waveInEventArgs) => HandleDataAvailable(microphone, waveInEventArgs);
        microphone.WaveIn.RecordingStopped += (_, _) =>
        {
            microphone.Stopped.TrySetResult();
            ForgetMicrophone(microphone); // Also when the driver stops on its own (unplugged): the next press reopens.
        };

        try
        {
            microphone.WaveIn.StartRecording();
        }
        catch (NAudio.MmException mmException)
        {
            microphone.WaveIn.Dispose();
            string? privacyMessage = MicrophonePrivacy.GetBlockedMessage();
            throw new MicrophoneUnavailableException(
                privacyMessage ?? $"Pointling couldn't open the microphone ({mmException.Result}). Another app may be using it exclusively.",
                mmException);
        }

        Console.WriteLine($"Microphone opened in {openStopwatch.ElapsedMilliseconds} ms kind={openKind}");
        return microphone;
    }

    private void HandleDataAvailable(OpenMicrophone microphone, WaveInEventArgs waveInEventArgs)
    {
        int sampleCount = waveInEventArgs.BytesRecorded / 2;
        float[] bufferSamples = new float[sampleCount];
        for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
        {
            bufferSamples[sampleIndex] = BitConverter.ToInt16(waveInEventArgs.Buffer, sampleIndex * 2) / 32768f;
        }

        Recording? recording;
        float[]? unsentPreRoll = null;
        lock (stateLock)
        {
            recording = microphone.Recording;
            if (recording is null)
            {
                // Idle but open: keep only the pre-roll, never more.
                microphone.PreRollBuffers.Enqueue(bufferSamples);
                int preRollSampleLimit = SpeechClip.SampleRateHertz * PreRollMilliseconds / 1000;
                while (microphone.PreRollBuffers.Sum(buffer => buffer.Length) - microphone.PreRollBuffers.Peek().Length >= preRollSampleLimit)
                {
                    microphone.PreRollBuffers.Dequeue();
                }

                return;
            }

            recording.Samples.AddRange(bufferSamples);
            if (recording.SinceStartAsync is { } sinceStartAsync)
            {
                // With the open line, this shows how much of the start of a press a cold device lost.
                Console.WriteLine($"Microphone first buffer {sinceStartAsync.ElapsedMilliseconds} ms after StartAsync kind={recording.OpenKind}");
                recording.SinceStartAsync = null;
            }
            recording.NextBuffer?.TrySetResult();
            if (recording != activeRecording) return; // An older recording's last buffers, after a newer press.
            (unsentPreRoll, recording.UnsentPreRoll) = (recording.UnsentPreRoll, null);
        }

        // Raised on this one capture thread, in order, so live transcription gets the pre-roll first.
        if (unsentPreRoll is not null) SamplesRecorded?.Invoke(unsentPreRoll);
        SamplesRecorded?.Invoke(bufferSamples);
        recording.AudioPowerLevel = SpeechClip.GetSmoothedAudioPowerLevel(bufferSamples, recording.AudioPowerLevel);
        AudioPowerLevelChanged?.Invoke(recording.AudioPowerLevel);
    }

    private OpenMicrophone? CurrentMicrophone()
    {
        lock (stateLock) return openMicrophoneTask is { IsCompletedSuccessfully: true } openTask ? openTask.Result : null;
    }

    private void ForgetMicrophone(OpenMicrophone microphone)
    {
        lock (stateLock)
        {
            if (openMicrophoneTask is { IsCompletedSuccessfully: true } openTask && openTask.Result == microphone) openMicrophoneTask = null;
        }
    }

    /// <summary>Closes an idle device after <paramref name="closeAfter"/>, unless a press comes first.</summary>
    private void CloseLater(OpenMicrophone microphone, TimeSpan closeAfter)
    {
        if (closeAfter == Timeout.InfiniteTimeSpan) return;
        CancellationTokenSource closeCancellation = new();
        lock (stateLock)
        {
            pendingClose?.Cancel();
            pendingClose = closeCancellation;
        }

        _ = Task.Delay(closeAfter, closeCancellation.Token).ContinueWith(_ => CloseIfStillIdle(microphone, closeCancellation),
            closeCancellation.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    /// <summary>The delayed close, unless a press came between the delay ending and this taking the lock.</summary>
    internal void CloseIfStillIdle(OpenMicrophone microphone, CancellationTokenSource closeCancellation)
    {
        lock (stateLock)
        {
            if (closeCancellation.IsCancellationRequested || microphone.Recording is not null) return;
            ForgetMicrophone(microphone);
        }

        _ = CloseAsync(microphone);
    }

    private async Task CloseAsync(OpenMicrophone microphone)
    {
        ForgetMicrophone(microphone); // A press from now on opens a new device.
        microphone.WaveIn.StopRecording();
        // The timeout guards a driver that never reports stopped.
        await Task.WhenAny(microphone.Stopped.Task, Task.Delay(TimeSpan.FromSeconds(1)));
        microphone.WaveIn.Dispose();
    }

    /// <summary>How long <see cref="WarmUpAsync"/> keeps the device open after launch (tests shorten it).</summary>
    internal TimeSpan StartupWarmWindow { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Startup (E12 T12.4): opens the device and keeps it open for <see cref="StartupWarmWindow"/>, so a press soon after launch
    /// records at once, and a later one pays a normal cold open (0.35–0.9 s) instead of the first-in-process one (about 1.3 s).
    /// Windows shows its microphone icon meanwhile; only the 0.3 s pre-roll is kept, in memory. A press in the window keeps the
    /// device (then the usual warm window applies); instant listening keeps it for good. Call on the UI thread.
    /// </summary>
    public async Task WarmUpAsync()
    {
        if (IsRecording || IsDeviceOpen) return;
        OpenMicrophone microphone;
        try
        {
            microphone = await GetOrOpenMicrophoneAsync(WarmUpOpenKind);
        }
        catch (MicrophoneUnavailableException microphoneUnavailableException)
        {
            Console.WriteLine($"Microphone warm-up: {microphoneUnavailableException.Message}"); // The next press shows it too.
            return;
        }

        if (IsRecording || KeepOpenAfterRecording == Timeout.InfiniteTimeSpan) return;
        CloseLater(microphone, StartupWarmWindow);
    }

    private async Task OpenInBackgroundAsync()
    {
        try
        {
            await GetOrOpenMicrophoneAsync(WarmUpOpenKind);
        }
        catch (MicrophoneUnavailableException microphoneUnavailableException)
        {
            Console.WriteLine($"Instant listening: {microphoneUnavailableException.Message}"); // The next press shows it too.
        }
    }

    public void Dispose()
    {
        lock (stateLock) pendingClose?.Cancel();
        if (CurrentMicrophone() is { } microphone) _ = CloseAsync(microphone);
    }
}

internal sealed class MicrophoneUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
