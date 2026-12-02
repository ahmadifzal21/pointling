using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Meeting mode's ears, with no meeting plugin: the default microphone ("Me", <see cref="WasapiCapture"/>) and a loopback of the
/// default playback device ("Them", <see cref="WasapiLoopbackCapture"/>: everything the PC plays, so Zoom, Meet, Teams and
/// Slack alike). Each buffer becomes 16 kHz mono and is raised with the meeting time it arrived at; nothing is written to disk.
/// A channel's device is reopened when the Windows default changes (any role) and when its capture stops with an error.
/// Loopback sends nothing while nothing plays: consumers fill such gaps with
/// <see cref="MeetingChannelSegmenter.AppendSilenceUntil"/>, from the arrival times.
/// </summary>
internal sealed class MeetingAudioCapture : IDisposable
{
    private readonly Func<MeetingChannel, IWaveIn> createCapture;
    private readonly Func<Action<MeetingChannel>, IDisposable> watchDefaultDevices;
    private readonly TimeSpan restartDelay;
    private readonly object stateLock = new();
    private readonly Dictionary<MeetingChannel, IWaveIn?> captures = [];
    private readonly HashSet<MeetingChannel> pendingRestarts = [];
    private readonly Stopwatch meetingClock = new();
    private IDisposable? defaultDeviceWatch;
    private bool isDisposed;

    public MeetingAudioCapture() : this(CreateDefaultDeviceCapture, DefaultAudioDeviceWatch.Start, TimeSpan.FromMilliseconds(500))
    {
    }

    /// <summary>Takes the device factory and the default-device watch so tests can stand in for the sound card.</summary>
    /// <param name="restartDelay">Lets the several default-changed calls of one switch (one per role) settle, and keeps a device
    /// that fails at once from reopening in a tight loop.</param>
    internal MeetingAudioCapture(Func<MeetingChannel, IWaveIn> createCapture, Func<Action<MeetingChannel>, IDisposable> watchDefaultDevices,
        TimeSpan restartDelay)
    {
        this.createCapture = createCapture;
        this.watchDefaultDevices = watchDefaultDevices;
        this.restartDelay = restartDelay;
    }

    /// <summary>
    /// Raised on a capture thread with each buffer as 16 kHz mono samples and the meeting time it arrived at (its end, give or
    /// take the device's buffering). Handlers should be quick: the next buffer waits.
    /// </summary>
    public event Action<MeetingChannel, float[], TimeSpan>? SamplesCaptured;

    /// <summary>Time since <see cref="StartAsync"/>, the clock every piece is stamped with.</summary>
    public TimeSpan MeetingTime => meetingClock.Elapsed;

    /// <summary>
    /// Opens both channels and starts the meeting clock. Runs on a worker thread: WASAPI's COM objects are made there (MTA), not on
    /// the UI thread. A channel whose device can't open is logged and opened again when a default device changes.
    /// </summary>
    public Task StartAsync() => Task.Run(() =>
    {
        lock (stateLock)
        {
            if (isDisposed || meetingClock.IsRunning) return;
            meetingClock.Start();
            defaultDeviceWatch = watchDefaultDevices(OnDefaultDeviceChanged);
            OpenChannel(MeetingChannel.Me, "started");
            OpenChannel(MeetingChannel.Them, "started");
        }
    });

    /// <summary>The default device for <paramref name="channel"/> changed: reopen it once the change settles.</summary>
    internal void OnDefaultDeviceChanged(MeetingChannel channel) => _ = ReopenLaterAsync(channel, null, "switched to the new default device");

    /// <summary>
    /// Reopens <paramref name="channel"/> after <see cref="restartDelay"/>. With <paramref name="failedCapture"/>, only if that capture is
    /// still the channel's (a device change may have replaced it already). Calls during the delay join the one pending reopen.
    /// </summary>
    private async Task ReopenLaterAsync(MeetingChannel channel, IWaveIn? failedCapture, string reason)
    {
        // Off the calling thread before taking the lock: a capture thread (or Windows' notification thread) can't wait on a
        // Dispose that is waiting for it to finish.
        await Task.Yield();
        lock (stateLock)
        {
            if (!pendingRestarts.Add(channel)) return;
        }
        await Task.Delay(restartDelay);
        lock (stateLock)
        {
            pendingRestarts.Remove(channel);
            if (isDisposed || failedCapture is not null && captures.GetValueOrDefault(channel) != failedCapture) return;
            CloseChannel(channel);
            OpenChannel(channel, reason);
        }
    }

    private void OpenChannel(MeetingChannel channel, string reason)
    {
        IWaveIn? capture = null;
        try
        {
            capture = createCapture(channel);
            MeetingAudioConverter converter = new(capture.WaveFormat);
            capture.DataAvailable += (_, dataEventArgs) =>
            {
                float[] samples = converter.Convert(dataEventArgs.Buffer, dataEventArgs.BytesRecorded);
                if (samples.Length > 0) SamplesCaptured?.Invoke(channel, samples, meetingClock.Elapsed);
            };
            IWaveIn openedCapture = capture;
            capture.RecordingStopped += (_, stoppedEventArgs) =>
            {
                if (stoppedEventArgs.Exception is null) return; // Stopped on purpose.
                Console.WriteLine($"Meeting capture: {channel} stopped ({stoppedEventArgs.Exception.Message}); reopening.");
                _ = ReopenLaterAsync(channel, openedCapture, "reopened after an error");
            };
            capture.StartRecording();
            captures[channel] = capture;
            WaveFormat format = capture.WaveFormat;
            Console.WriteLine($"Meeting capture: {channel} {reason}, {format.SampleRate} Hz {format.Channels} ch {format.BitsPerSample}-bit {format.Encoding}.");
        }
        catch (Exception exception)
        {
            capture?.Dispose();
            captures[channel] = null;
            Console.WriteLine($"Meeting capture: {channel} couldn't open ({exception.Message}); waiting for a default device change.");
        }
    }

    private void CloseChannel(MeetingChannel channel)
    {
        if (captures.GetValueOrDefault(channel) is not { } capture) return;
        captures[channel] = null;
        try
        {
            capture.StopRecording();
            capture.Dispose();
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting capture: {channel} didn't close cleanly ({exception.Message}).");
        }
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (isDisposed) return;
            isDisposed = true;
            defaultDeviceWatch?.Dispose();
            CloseChannel(MeetingChannel.Me);
            CloseChannel(MeetingChannel.Them);
            meetingClock.Stop();
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Opens the real default WASAPI devices; conversion, restarts and logging are tested with fake captures.")]
    internal static IWaveIn CreateDefaultDeviceCapture(MeetingChannel channel)
    {
        DataFlow flow = channel == MeetingChannel.Me ? DataFlow.Capture : DataFlow.Render;
        using MMDeviceEnumerator enumerator = new();
        MMDevice device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia); // Kept: the capture uses it until disposed.
        // Teams and other call apps play and record on the default communications device; when that's another device, warn.
        using MMDevice? communicationsDevice = enumerator.HasDefaultAudioEndpoint(flow, Role.Communications)
            ? enumerator.GetDefaultAudioEndpoint(flow, Role.Communications) : null;
        string warning = communicationsDevice is not null && communicationsDevice.ID != device.ID
            ? " (the default communications device is a different one, so a call app using it may not be heard)" : "";
        Console.WriteLine($"Meeting capture: {channel} on \"{device.FriendlyName}\"{warning}.");
        return channel == MeetingChannel.Me ? new WasapiCapture(device, true, 100) : new WasapiLoopbackCapture(device);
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
