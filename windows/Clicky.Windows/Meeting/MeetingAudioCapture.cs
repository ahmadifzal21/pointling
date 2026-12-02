using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Meeting mode's ears, with no meeting plugin: the default microphone ("Me", <see cref="WasapiCapture"/>) and a loopback of the
/// default playback device ("Them", <see cref="WasapiLoopbackCapture"/>: everything the PC plays, so Zoom, Meet, Teams and
/// Slack alike). When the call plays on another device (the one a meeting app's sound is on, see <see cref="MeetingCallDevice"/>,
/// else the default communications device), that one is looped back too, as <see cref="MeetingAudioSource.CallOutput"/>, and
/// followed if the app moves its sound. Each buffer becomes 16 kHz mono and is raised with its source and
/// the meeting time it arrived at; nothing is written to disk. A source's device is reopened when a Windows default of its
/// direction changes (any role) and when its capture stops with an error.
/// Loopback sends nothing while nothing plays: consumers fill such gaps with
/// <see cref="MeetingChannelSegmenter.AppendSilenceUntil"/>, from the arrival times.
/// </summary>
internal sealed class MeetingAudioCapture : IDisposable
{
    private readonly Func<MeetingAudioSource, IWaveIn?> createCapture;
    private readonly Func<Action<MeetingChannel>, IDisposable> watchDefaultDevices;
    private readonly TimeSpan restartDelay;
    private readonly Func<string?>? findCallDevice;
    private readonly TimeSpan callDeviceCheckInterval;
    private string? callDeviceId;
    private Timer? callDeviceCheck;
    private readonly object stateLock = new();
    private readonly Dictionary<MeetingAudioSource, IWaveIn?> captures = [];
    private readonly HashSet<MeetingAudioSource> pendingRestarts = [];
    private readonly Stopwatch meetingClock = new();
    private IDisposable? defaultDeviceWatch;
    private bool isDisposed;

    public MeetingAudioCapture() : this(CreateDefaultDeviceCapture, DefaultAudioDeviceWatch.Start, TimeSpan.FromMilliseconds(500),
        MeetingCallDevice.FindOnThisPc, TimeSpan.FromSeconds(5))
    {
    }

    /// <summary>
    /// Takes the device factory and the default-device watch so tests can stand in for the sound card. The factory returns null
    /// for a source that isn't needed now (the call device when it is the default output).
    /// </summary>
    /// <param name="restartDelay">Lets the several default-changed calls of one switch (one per role) settle, and keeps a device
    /// that fails at once from reopening in a tight loop.</param>
    /// <param name="findCallDevice">The device the call plays on now (null: the default output carries it), checked every
    /// <paramref name="callDeviceCheckInterval"/>; the call source reopens when it changes. Null checks nothing.</param>
    internal MeetingAudioCapture(Func<MeetingAudioSource, IWaveIn?> createCapture, Func<Action<MeetingChannel>, IDisposable> watchDefaultDevices,
        TimeSpan restartDelay, Func<string?>? findCallDevice = null, TimeSpan callDeviceCheckInterval = default)
    {
        this.createCapture = createCapture;
        this.watchDefaultDevices = watchDefaultDevices;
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
    /// Opens every source and starts the meeting clock. Runs on a worker thread: WASAPI's COM objects are made there (MTA), not
    /// on the UI thread. A source whose device can't open is logged and opened again when a default device changes.
    /// </summary>
    public Task StartAsync() => Task.Run(() =>
    {
        lock (stateLock)
        {
            if (isDisposed || meetingClock.IsRunning) return;
            meetingClock.Start();
            defaultDeviceWatch = watchDefaultDevices(OnDefaultDeviceChanged);
            foreach (MeetingAudioSource source in MeetingAudioSources.All) OpenSource(source, "started");
            if (findCallDevice is null) return;
            callDeviceId = findCallDevice();
            callDeviceCheck = new Timer(_ => CheckCallDevice(), null, callDeviceCheckInterval, callDeviceCheckInterval);
        }
    });

    /// <summary>The meeting app moved its sound (or started it on another device): the call source follows.</summary>
    internal void CheckCallDevice()
    {
        string? deviceNow;
        try
        {
            deviceNow = findCallDevice!();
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
    }

    private void OpenSource(MeetingAudioSource source, string reason)
    {
        IWaveIn? capture = null;
        try
        {
            capture = createCapture(source);
            if (capture is null)
            {
                captures[source] = null;
                Console.WriteLine($"Meeting capture: {source.Describe()} not needed, it is the same device.");
                return;
            }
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
            Console.WriteLine($"Meeting capture: {source.Describe()} couldn't open ({exception.Message}); waiting for a default device change.");
        }
    }

    private void CloseSource(MeetingAudioSource source)
    {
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

    [ExcludeFromCodeCoverage(Justification = "Opens the real default WASAPI devices; conversion, restarts and logging are tested with fake captures.")]
    internal static IWaveIn? CreateDefaultDeviceCapture(MeetingAudioSource source)
    {
        using MMDeviceEnumerator enumerator = new();
        if (source == MeetingAudioSource.Microphone)
        {
            MMDevice microphone = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); // Kept: the capture uses it until disposed.
            // Call apps record from the default communications microphone; when that's another device, warn.
            using MMDevice? callMicrophone = enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : null;
            string warning = callMicrophone is not null && callMicrophone.ID != microphone.ID
                ? $" (call apps may record from \"{callMicrophone.FriendlyName}\": set it as the default microphone too)" : "";
            Console.WriteLine($"Meeting capture: Me on \"{microphone.FriendlyName}\"{warning}.");
            return new WasapiCapture(microphone, true, 100);
        }
        MMDevice output;
        if (source == MeetingAudioSource.CallOutput)
        {
            // The device a meeting app plays the call on, when that isn't the default output.
            if (MeetingCallDevice.FindOnThisPc() is not { } callDeviceId) return null;
            output = enumerator.GetDevice(callDeviceId);
        }
        else output = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        Console.WriteLine($"Meeting capture: {source.Describe()} on \"{output.FriendlyName}\".");
        return new WasapiLoopbackCapture(output);
    }

    /// <summary>Calls back with the channel whose default device changed, for every role (console, multimedia, communications).</summary>
    [ExcludeFromCodeCoverage(Justification = "Registers with the real Windows audio endpoint notifications; the reopen it triggers is tested through OnDefaultDeviceChanged.")]
    private sealed class DefaultAudioDeviceWatch : IMMNotificationClient, IDisposable
    {
        private readonly MMDeviceEnumerator enumerator = new();
        private readonly Action<MeetingChannel> defaultDeviceChanged;

        private DefaultAudioDeviceWatch(Action<MeetingChannel> defaultDeviceChanged)
        {
            this.defaultDeviceChanged = defaultDeviceChanged;
            enumerator.RegisterEndpointNotificationCallback(this);
        }

        public static IDisposable Start(Action<MeetingChannel> defaultDeviceChanged) => new DefaultAudioDeviceWatch(defaultDeviceChanged);

        // Windows calls these on its own thread and they must return quickly: the reopen runs later, on the thread pool.
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) =>
            defaultDeviceChanged(flow == DataFlow.Capture ? MeetingChannel.Me : MeetingChannel.Them);

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }

        public void OnDeviceAdded(string pwstrDeviceId) { }

        public void OnDeviceRemoved(string deviceId) { }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void Dispose()
        {
            enumerator.UnregisterEndpointNotificationCallback(this);
            enumerator.Dispose();
        }
    }
}
