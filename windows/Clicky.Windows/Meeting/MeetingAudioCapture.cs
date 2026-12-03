using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Meeting mode's ears, with no meeting plugin: the default microphone ("Me", <see cref="WasapiCapture"/>) and a loopback of the
/// default playback device ("Them", <see cref="WasapiLoopbackCapture"/>: everything the PC plays, so Zoom, Meet, Teams and
/// Slack alike), or the microphone and output chosen with <see cref="UseDevices"/> (a chosen device that isn't connected is
/// replaced by the default until it is back). When the call plays on another device (the one a meeting app's sound is on, see
/// <see cref="MeetingCallDevice"/>, else the default communications device), that one is looped back too, as <see cref="MeetingAudioSource.CallOutput"/>, and
/// followed if the app moves its sound. Each buffer becomes 16 kHz mono and is raised with its source and
/// the meeting time it arrived at; nothing is written to disk. A source's device is reopened when a Windows default of its
/// direction changes (any role), when its chosen device is plugged in, out or switched off, and when its capture stops with an
/// error. Whether the call is heard on headphones is worked out from the output it plays on (<see cref="CallHeardOn"/>).
/// Loopback sends nothing while nothing plays: consumers fill such gaps with
/// <see cref="MeetingChannelSegmenter.AppendSilenceUntil"/>, from the arrival times.
/// </summary>
internal sealed class MeetingAudioCapture : IDisposable
{
    private readonly Func<MeetingAudioSource, string?, (IWaveIn Capture, MeetingAudioEndpoint Endpoint)> openDevice;
    private readonly Func<Action<MeetingChannel>, Action<string>, IDisposable> watchDevices;
    private readonly Func<string, MeetingAudioEndpoint?> findDevice;
    private readonly TimeSpan restartDelay;
    private readonly Func<string?, string?> findCallDevice;
    private readonly TimeSpan callDeviceCheckInterval;
    private string? callDeviceId;
    private string? chosenMicrophoneId;
    private string? chosenOutputId;
    /// <summary>Sources whose chosen device isn't connected, with what the panel says about it.</summary>
    private readonly Dictionary<MeetingAudioSource, string> fallbacks = [];
    private readonly List<string> pendingNotes = [];
    private readonly Dictionary<MeetingAudioSource, MeetingAudioEndpoint> openedEndpoints = [];
    private MeetingCallHeardOn? reportedHeardOn;
    private Timer? callDeviceCheck;
    private readonly object stateLock = new();
    private readonly Dictionary<MeetingAudioSource, IWaveIn?> captures = [];
    private readonly HashSet<MeetingAudioSource> pendingRestarts = [];
    private readonly Stopwatch meetingClock = new();
    private IDisposable? defaultDeviceWatch;
    private bool isDisposed;

    public MeetingAudioCapture() : this(OpenDevice, AudioDeviceWatch.Start, MeetingAudioDevices.Find, TimeSpan.FromMilliseconds(500),
        MeetingCallDevice.FindOnThisPc, TimeSpan.FromSeconds(5))
    {
    }

    /// <summary>Takes the device opener and watch so tests can stand in for the sound card.</summary>
    /// <param name="openDevice">Opens a source on a device id (null: the source's Windows default) and says which device it is.</param>
    /// <param name="watchDevices">Calls back when a default device changes (with its channel) and when a device is added,
    /// removed or changes state (with its id).</param>
    /// <param name="findDevice">A device by id, in any state, or null when Windows doesn't know it.</param>
    /// <param name="restartDelay">Lets the several default-changed calls of one switch (one per role) settle, and keeps a device
    /// that fails at once from reopening in a tight loop.</param>
    /// <param name="findCallDevice">The device the call plays on now, given the output in use (null: the default); null when
    /// that output carries the call. Checked every <paramref name="callDeviceCheckInterval"/>; the call source reopens when it
    /// changes.</param>
    internal MeetingAudioCapture(Func<MeetingAudioSource, string?, (IWaveIn Capture, MeetingAudioEndpoint Endpoint)> openDevice,
        Func<Action<MeetingChannel>, Action<string>, IDisposable> watchDevices, Func<string, MeetingAudioEndpoint?> findDevice,
        TimeSpan restartDelay, Func<string?, string?> findCallDevice, TimeSpan callDeviceCheckInterval)
    {
        this.openDevice = openDevice;
        this.watchDevices = watchDevices;
        this.findDevice = findDevice;
        this.restartDelay = restartDelay;
        this.findCallDevice = findCallDevice;
        this.callDeviceCheckInterval = callDeviceCheckInterval;
    }

    /// <summary>
    /// Raised on a capture thread with each buffer as 16 kHz mono samples and the meeting time it arrived at (its end, give or
    /// take the device's buffering). Handlers should be quick: the next buffer waits.
    /// </summary>
    public event Action<MeetingAudioSource, float[], TimeSpan>? SamplesCaptured;

    /// <summary>Time since <see cref="StartAsync"/>, the clock every piece is stamped with.</summary>
    public TimeSpan MeetingTime => meetingClock.Elapsed;

    /// <summary>
    /// Where the call is heard: the device the meeting app plays on when that one is looped back on its own, else the "Them"
    /// output; Unknown with no name until one opens. Its <see cref="MeetingCallHeardOn.OnHeadphones"/> is the echo canceller's
    /// switch: needed unless true.
    /// </summary>
    public MeetingCallHeardOn CallHeardOn
    {
        get
        {
            lock (stateLock) return reportedHeardOn ?? new MeetingCallHeardOn(MeetingOutputKind.Unknown, null);
        }
    }

    /// <summary>
    /// Raised when <see cref="CallHeardOn"/> changes: once at start, then whenever an output reopens on another kind of device.
    /// Raised on a worker thread, outside the capture's lock.
    /// </summary>
    public event Action<MeetingCallHeardOn>? CallHeardOnChanged;

    /// <summary>A line for the panel when a chosen device is missing (the default is used) or back. Raised on a worker thread.</summary>
    public event Action<string>? DeviceNote;

    /// <summary>What is wrong with the chosen devices now (null: nothing), for the panel's status once the meeting starts.</summary>
    public string? DeviceProblem
    {
        get
        {
            lock (stateLock) return fallbacks.Count == 0 ? null : string.Join(" ", fallbacks.Values);
        }
    }

    /// <summary>
    /// The microphone and output to hear (null: the Windows default), from the settings. Before <see cref="StartAsync"/> they are
    /// simply kept; during the meeting a changed one reopens just its channel.
    /// </summary>
    public void UseDevices(string? microphoneId, string? outputId)
    {
        bool microphoneChanged, outputChanged;
        lock (stateLock)
        {
            microphoneChanged = microphoneId != chosenMicrophoneId;
            outputChanged = outputId != chosenOutputId;
            chosenMicrophoneId = microphoneId;
            chosenOutputId = outputId;
            if (!meetingClock.IsRunning) return;
        }
        // The call device is chosen against the output in use, so it is checked again with the output.
        foreach (MeetingAudioSource source in MeetingAudioSources.All.Where(source => source.Channel() == MeetingChannel.Me ? microphoneChanged : outputChanged))
            _ = ReopenLaterAsync(source, null, "switched to the chosen device");
    }

    /// <summary>
    /// Opens every source and starts the meeting clock. Runs on a worker thread: WASAPI's COM objects are made there (MTA), not
    /// on the UI thread. A source whose device can't open is logged and opened again when a default device changes.
    /// </summary>
    public Task StartAsync() => Task.Run(() =>
    {
        lock (stateLock)
        {
            if (isDisposed || meetingClock.IsRunning) return;
            meetingClock.Start();
            defaultDeviceWatch = watchDevices(OnDefaultDeviceChanged, OnDeviceChanged);
            foreach (MeetingAudioSource source in MeetingAudioSources.All) OpenSource(source, "started");
            callDeviceCheck = new Timer(_ => CheckCallDevice(), null, callDeviceCheckInterval, callDeviceCheckInterval);
        }
        RaiseChanges();
    });

    /// <summary>The meeting app moved its sound (or started it on another device): the call source follows.</summary>
    internal void CheckCallDevice()
    {
        string? deviceNow;
        try
        {
            deviceNow = findCallDevice(OutputInUse);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting capture: couldn't check where the call plays ({exception.GetType().Name}).");
            return;
        }
        lock (stateLock)
        {
            if (isDisposed || deviceNow == callDeviceId) return;
            callDeviceId = deviceNow;
        }
        _ = ReopenLaterAsync(MeetingAudioSource.CallOutput, null, "followed the meeting app to its device");
    }

    /// <summary>A default device for <paramref name="channel"/> changed: reopen its sources once the change settles.</summary>
    internal void OnDefaultDeviceChanged(MeetingChannel channel)
    {
        foreach (MeetingAudioSource source in MeetingAudioSources.All.Where(source => source.Channel() == channel))
            _ = ReopenLaterAsync(source, null, "switched to the new default device");
    }

    /// <summary>
    /// A device was added, removed, enabled or disabled: a channel whose chosen device it is reopens, onto it when it is back
    /// or onto the default when it went. Windows' thread must return quickly, so the chosen ids are read without the lock.
    /// </summary>
    internal void OnDeviceChanged(string deviceId)
    {
        foreach (MeetingAudioSource source in MeetingAudioSources.All
            .Where(source => deviceId == (source.Channel() == MeetingChannel.Me ? chosenMicrophoneId : chosenOutputId)))
            _ = ReopenLaterAsync(source, null, "followed the chosen device");
    }

    /// <summary>
    /// The chosen output when it is connected, null when the default output is used. Asked of Windows, not of the output source:
    /// the call source can reopen before the output does.
    /// </summary>
    private string? OutputInUse => chosenOutputId is not null && findDevice(chosenOutputId) is { IsActive: true } ? chosenOutputId : null;

    /// <summary>
    /// Reopens <paramref name="source"/> after <see cref="restartDelay"/>. With <paramref name="failedCapture"/>, only if that capture is
    /// still the source's (a device change may have replaced it already). Calls during the delay join the one pending reopen.
    /// </summary>
    private async Task ReopenLaterAsync(MeetingAudioSource source, IWaveIn? failedCapture, string reason)
    {
        // Off the calling thread before taking the lock: a capture thread (or Windows' notification thread) can't wait on a
        // Dispose that is waiting for it to finish.
        await Task.Yield();
        lock (stateLock)
        {
            if (!pendingRestarts.Add(source)) return;
        }
        await Task.Delay(restartDelay);
        lock (stateLock)
        {
            pendingRestarts.Remove(source);
            if (isDisposed || failedCapture is not null && captures.GetValueOrDefault(source) != failedCapture) return;
            CloseSource(source);
            OpenSource(source, reason);
        }
        RaiseChanges();
    }

    /// <summary>
    /// The device to open <paramref name="source"/> on: null for the Windows default; the chosen device when it is connected,
    /// else the default with a note; for the call source, the meeting app's device (null: not needed).
    /// </summary>
    private string? DeviceFor(MeetingAudioSource source)
    {
        if (source == MeetingAudioSource.CallOutput) return callDeviceId = findCallDevice(OutputInUse);
        string? chosenId = source == MeetingAudioSource.Microphone ? chosenMicrophoneId : chosenOutputId;
        string what = source == MeetingAudioSource.Microphone ? "microphone" : "output";
        MeetingAudioEndpoint? chosen = chosenId is null ? null : findDevice(chosenId);
        if (chosenId is null || chosen is { IsActive: true })
        {
            if (fallbacks.Remove(source) && chosen is not null) Note($"Back on the chosen {what}, \"{chosen.Name}\".");
            return chosenId;
        }
        string problem = chosen is null
            ? $"The chosen {what} is no longer on this PC: using the Windows default."
            : $"The chosen {what}, \"{chosen.Name}\", isn't connected: using the Windows default until it's back.";
        if (fallbacks.TryAdd(source, problem)) Note(problem);
        return null;
    }

    private void Note(string note)
    {
        Console.WriteLine($"Meeting capture: {note}");
        pendingNotes.Add(note);
    }

    /// <summary>Raises the device notes and a change in where the call is heard, outside the lock.</summary>
    private void RaiseChanges()
    {
        string[] notes;
        MeetingCallHeardOn? heardOnChange = null;
        lock (stateLock)
        {
            notes = [.. pendingNotes];
            pendingNotes.Clear();
            MeetingAudioEndpoint? heardOnDevice = openedEndpoints.GetValueOrDefault(MeetingAudioSource.CallOutput)
                ?? openedEndpoints.GetValueOrDefault(MeetingAudioSource.Output);
            MeetingCallHeardOn heardOn = new(heardOnDevice is null ? MeetingOutputKind.Unknown : MeetingAudioDevices.Classify(heardOnDevice), heardOnDevice?.Name);
            if (heardOn != reportedHeardOn) reportedHeardOn = heardOnChange = heardOn;
        }
        foreach (string note in notes) DeviceNote?.Invoke(note);
        if (heardOnChange is null) return;
        Console.WriteLine(heardOnChange.DeviceName is null
            ? "Meeting capture: no output is open, so whether the call is heard on headphones isn't known."
            : $"Meeting capture: the call is heard on \"{heardOnChange.DeviceName}\": {heardOnChange.Kind.ToString().ToLowerInvariant()}.");
        CallHeardOnChanged?.Invoke(heardOnChange);
    }

    private void OpenSource(MeetingAudioSource source, string reason)
    {
        IWaveIn? capture = null;
        try
        {
            string? deviceId = DeviceFor(source);
            if (source == MeetingAudioSource.CallOutput && deviceId is null)
            {
                captures[source] = null;
                Console.WriteLine($"Meeting capture: {source.Describe()} not needed, it is the same device.");
                return;
            }
            (capture, MeetingAudioEndpoint endpoint) = openDevice(source, deviceId);
            openedEndpoints[source] = endpoint;
            MeetingAudioConverter converter = new(capture.WaveFormat);
            capture.DataAvailable += (_, dataEventArgs) =>
            {
                float[] samples = converter.Convert(dataEventArgs.Buffer, dataEventArgs.BytesRecorded);
                if (samples.Length > 0) SamplesCaptured?.Invoke(source, samples, meetingClock.Elapsed);
            };
            IWaveIn openedCapture = capture;
            capture.RecordingStopped += (_, stoppedEventArgs) =>
            {
                if (stoppedEventArgs.Exception is null) return; // Stopped on purpose.
                Console.WriteLine($"Meeting capture: {source.Describe()} stopped ({stoppedEventArgs.Exception.Message}); reopening.");
                _ = ReopenLaterAsync(source, openedCapture, "reopened after an error");
            };
            capture.StartRecording();
            captures[source] = capture;
            WaveFormat format = capture.WaveFormat;
            Console.WriteLine($"Meeting capture: {source.Describe()} {reason}, {format.SampleRate} Hz {format.Channels} ch {format.BitsPerSample}-bit {format.Encoding}.");
        }
        catch (Exception exception)
        {
            capture?.Dispose();
            captures[source] = null;
            openedEndpoints.Remove(source);
            Console.WriteLine($"Meeting capture: {source.Describe()} couldn't open ({exception.Message}); waiting for a default device change.");
        }
    }

    private void CloseSource(MeetingAudioSource source)
    {
        openedEndpoints.Remove(source);
        if (captures.GetValueOrDefault(source) is not { } capture) return;
        captures[source] = null;
        try
        {
            capture.StopRecording();
            capture.Dispose();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting capture: {source.Describe()} didn't close cleanly ({exception.Message}).");
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (isDisposed) return;
            isDisposed = true;
            callDeviceCheck?.Dispose();
            defaultDeviceWatch?.Dispose();
            foreach (MeetingAudioSource source in MeetingAudioSources.All) CloseSource(source);
            meetingClock.Stop();
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Opens real WASAPI devices; the device choice, conversion, restarts and logging are tested with fake captures.")]
    internal static (IWaveIn Capture, MeetingAudioEndpoint Endpoint) OpenDevice(MeetingAudioSource source, string? deviceId)
    {
        using MMDeviceEnumerator enumerator = new();
        DataFlow flow = source == MeetingAudioSource.Microphone ? DataFlow.Capture : DataFlow.Render;
        // Kept: the capture uses it until disposed.
        MMDevice device = deviceId is null ? enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia) : enumerator.GetDevice(deviceId);
        if (source == MeetingAudioSource.Microphone)
        {
            // Call apps record from the default communications microphone; when that's another device, warn.
            using MMDevice? callMicrophone = enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : null;
            string warning = callMicrophone is not null && callMicrophone.ID != device.ID
                ? $" (call apps may record from \"{callMicrophone.FriendlyName}\": set it as the default microphone too)" : "";
            Console.WriteLine($"Meeting capture: Me on \"{device.FriendlyName}\"{warning}.");
            return (new WasapiCapture(device, true, 100), MeetingAudioDevices.Read(device));
        }
        Console.WriteLine($"Meeting capture: {source.Describe()} on \"{device.FriendlyName}\".");
        return (new WasapiLoopbackCapture(device), MeetingAudioDevices.Read(device));
    }

    /// <summary>
    /// Calls back with the channel whose default device changed, for every role (console, multimedia, communications), and with
    /// the id of a device that was added, removed or changed state.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Registers with the real Windows audio endpoint notifications; the reopens it triggers are tested through OnDefaultDeviceChanged and OnDeviceChanged.")]
    private sealed class AudioDeviceWatch : IMMNotificationClient, IDisposable
    {
        private readonly MMDeviceEnumerator enumerator = new();
        private readonly Action<MeetingChannel> defaultDeviceChanged;
        private readonly Action<string> deviceChanged;

        private AudioDeviceWatch(Action<MeetingChannel> defaultDeviceChanged, Action<string> deviceChanged)
        {
            this.defaultDeviceChanged = defaultDeviceChanged;
            this.deviceChanged = deviceChanged;
            enumerator.RegisterEndpointNotificationCallback(this);
        }

        public static IDisposable Start(Action<MeetingChannel> defaultDeviceChanged, Action<string> deviceChanged) =>
            new AudioDeviceWatch(defaultDeviceChanged, deviceChanged);

        // Windows calls these on its own thread and they must return quickly: the reopen runs later, on the thread pool.
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) =>
            defaultDeviceChanged(flow == DataFlow.Capture ? MeetingChannel.Me : MeetingChannel.Them);

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => deviceChanged(deviceId);

        public void OnDeviceAdded(string pwstrDeviceId) => deviceChanged(pwstrDeviceId);

        public void OnDeviceRemoved(string deviceId) => deviceChanged(deviceId);

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void Dispose()
        {
            enumerator.UnregisterEndpointNotificationCallback(this);
            enumerator.Dispose();
        }
    }
}
