using System.Collections.Concurrent;
using Clicky.Windows.Meeting;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

public sealed class MeetingAudioCaptureTests
{
    private static readonly TimeSpan RestartDelay = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task StartAsync_OpensBothChannels_AndRaisesSixteenKilohertzMonoWithTheMeetingTime()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new();
        ConcurrentQueue<(MeetingAudioSource Source, float[] Samples, TimeSpan At)> captured = new();
        using (MeetingAudioCapture capture = devices.CreateCapture())
        {
            capture.SamplesCaptured += (source, samples, at) => captured.Enqueue((source, samples, at));
            await capture.StartAsync();
            await capture.StartAsync(); // A second start changes nothing.
            Assert.Equal(2, devices.Opened.Count);

            devices.Current(MeetingAudioSource.Output).Raise(MeetingAudioConverterTests.FloatBytes([.. Enumerable.Repeat(0.25f, 960)])); // 10 ms of 48 kHz stereo.
            devices.Current(MeetingAudioSource.Microphone).Raise(new byte[3]); // Less than a frame: nothing to raise.
            devices.Current(MeetingAudioSource.Microphone).Raise(MeetingAudioConverterTests.FloatBytes(0.5f));

            Assert.True(capture.MeetingTime > TimeSpan.Zero);
            Assert.Collection(captured,
                them =>
                {
                    Assert.Equal(MeetingAudioSource.Output, them.Source);
                    Assert.Equal(160, them.Samples.Length);
                    Assert.True(them.At <= capture.MeetingTime);
                },
                me => Assert.Equal((MeetingAudioSource.Microphone, 0.5f), (me.Source, Assert.Single(me.Samples))));
            Assert.Contains("Meeting capture: Me started, 16000 Hz 1 ch 32-bit IeeeFloat.", console.Text);
            Assert.Contains("Meeting capture: Them started, 48000 Hz 2 ch 32-bit IeeeFloat.", console.Text);
            Assert.Contains("Meeting capture: Them (call device) not needed, it is the same device.", console.Text);
        }

        Assert.All(devices.Opened, device => Assert.True(device.IsDisposed && device.StopCount == 1));
        Assert.True(devices.WatchDisposed);
    }

    [Fact]
    public async Task ACallDeviceOtherThanTheDefaultOutput_IsLoopedBackToo_AndReopensWithTheOutputs()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new() { CallDeviceDiffers = true };
        ConcurrentQueue<MeetingAudioSource> sources = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        capture.SamplesCaptured += (source, _, _) => sources.Enqueue(source);
        await capture.StartAsync();
        Assert.Equal(3, devices.Opened.Count);
        Assert.Contains("Meeting capture: Them (call device) started, 44100 Hz 2 ch 32-bit IeeeFloat.", console.Text);

        devices.Current(MeetingAudioSource.CallOutput).Raise(MeetingAudioConverterTests.FloatBytes([.. Enumerable.Repeat(0.1f, 882)]));
        Assert.Equal([MeetingAudioSource.CallOutput], sources);
        Assert.Equal(MeetingChannel.Them, MeetingAudioSource.CallOutput.Channel());

        FakeCapture oldCallOutput = devices.Current(MeetingAudioSource.CallOutput);
        devices.CallDeviceDiffers = false; // The user made the headset the default for everything.
        devices.ChangeDefault(MeetingChannel.Them);
        await WaitUntilAsync(() => devices.Opened.Count == 4 && oldCallOutput.IsDisposed);
        Assert.Contains("Meeting capture: Them (call device) not needed, it is the same device.", console.Text);
        Assert.False(devices.Current(MeetingAudioSource.Microphone).IsDisposed); // Only the changed direction reopens.
    }

    [Fact]
    public async Task TheCallSource_FollowsTheMeetingAppsDevice_WhenItMoves_AndAFailedCheckIsLogged()
    {
        using ConsoleCapture console = new();
        string? callDevice = null;
        bool checkFails = false;
        FakeDevices devices = new();
        MeetingAudioCapture capture = devices.CreateCapture(_ => checkFails ? throw new InvalidOperationException("audio service") : callDevice);
        await capture.StartAsync();
        Assert.Equal(2, devices.Opened.Count);

        capture.CheckCallDevice(); // Still on the default output: nothing reopens.
        await Task.Delay(50);
        Assert.Equal(2, devices.Opened.Count);

        callDevice = "laptop speakers"; // Teams started the call on its own speaker setting.
        capture.CheckCallDevice();
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        await WaitUntilAsync(() => console.Text.Contains("Meeting capture: Them (call device) followed the meeting app to its device"));

        checkFails = true;
        capture.CheckCallDevice();
        Assert.Contains("Meeting capture: couldn't check where the call plays (InvalidOperationException).", console.Text);

        checkFails = false;
        callDevice = "headset";
        capture.Dispose();
        capture.CheckCallDevice(); // After the meeting: nothing reopens.
        await Task.Delay(50);
        Assert.Equal(3, devices.Opened.Count);
    }

    [Fact]
    public async Task DefaultDeviceChange_ReopensThatChannelOnce_AfterTheChangeSettles()
    {
        FakeDevices devices = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        FakeCapture oldSpeaker = devices.Current(MeetingAudioSource.Output);

        devices.ChangeDefault(MeetingChannel.Them); // Windows calls once per role.
        devices.ChangeDefault(MeetingChannel.Them);
        devices.ChangeDefault(MeetingChannel.Them);
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        await Task.Delay(RestartDelay * 5);

        Assert.Equal(3, devices.Opened.Count);
        Assert.True(oldSpeaker.IsDisposed);
        Assert.NotSame(oldSpeaker, devices.Current(MeetingAudioSource.Output));
        Assert.False(devices.Current(MeetingAudioSource.Microphone).IsDisposed);
        oldSpeaker.Raise(MeetingAudioConverterTests.FloatBytes([.. Enumerable.Repeat(0.1f, 960)])); // With no SamplesCaptured handler, a late buffer is dropped quietly.
    }

    [Fact]
    public async Task ACaptureThatStopsWithAnError_IsReopened_ButOneStoppedOnPurposeOrAlreadyReplacedIsNot()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();

        devices.Current(MeetingAudioSource.Microphone).Stop(null);
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(2, devices.Opened.Count);

        FakeCapture failedMicrophone = devices.Current(MeetingAudioSource.Microphone);
        failedMicrophone.Stop(new InvalidOperationException("device unplugged"));
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        Assert.True(failedMicrophone.IsDisposed);
        Assert.Contains("Meeting capture: Me stopped (device unplugged); reopening.", console.Text);
        await WaitUntilAsync(() => console.Text.Contains("Meeting capture: Me reopened after an error"));

        // A device change already replaced this capture by the time its error reopen comes due.
        FakeCapture replacedSpeaker = devices.Current(MeetingAudioSource.Output);
        devices.ChangeDefault(MeetingChannel.Them);
        await WaitUntilAsync(() => devices.Opened.Count == 4);
        replacedSpeaker.Stop(new InvalidOperationException("late error"));
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(4, devices.Opened.Count);
    }

    [Fact]
    public async Task AChannelThatCantOpen_IsLogged_AndOpensOnTheNextDefaultDeviceChange()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new() { FailNextOpen = { [MeetingAudioSource.Microphone] = new InvalidOperationException("no microphone") } };
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        Assert.Single(devices.Opened);
        Assert.Contains("Meeting capture: Me couldn't open (no microphone); waiting for a default device change.", console.Text);

        devices.ChangeDefault(MeetingChannel.Me);
        await WaitUntilAsync(() => devices.Opened.Count == 2);
        await WaitUntilAsync(() => console.Text.Contains("Meeting capture: Me switched to the new default device"));
    }

    [Fact]
    public async Task ADeviceInAFormatItCantRead_IsClosed_AndOneThatFailsToStopIsLogged()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new() { FormatOf = { [MeetingAudioSource.Output] = new WaveFormat(48000, 8, 2) } };
        MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        Assert.True(devices.Opened.Single(device => device.Source == MeetingAudioSource.Output).IsDisposed);
        Assert.Contains("Meeting capture: Them couldn't open (Meeting capture can't read", console.Text);

        devices.Current(MeetingAudioSource.Microphone).FailStop = true;
        capture.Dispose();
        capture.Dispose();
        Assert.Contains("Meeting capture: Me didn't close cleanly (stop failed).", console.Text);
    }

    [Fact]
    public async Task Dispose_CancelsAPendingReopen_AndAStartAfterDisposeOpensNothing()
    {
        FakeDevices devices = new();
        MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        devices.ChangeDefault(MeetingChannel.Them);
        capture.Dispose();
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(2, devices.Opened.Count);

        MeetingAudioCapture disposedFirst = devices.CreateCapture();
        disposedFirst.Dispose();
        await disposedFirst.StartAsync();
        Assert.Equal(2, devices.Opened.Count);
    }

    [Fact]
    public void TheRealDevicesAreOnlyOpenedByStart()
    {
        using MeetingAudioCapture capture = new();
        Assert.Equal(TimeSpan.Zero, capture.MeetingTime);
    }

    [Fact]
    public async Task ChosenDevices_AreOpened_AndAMissingOneFallsBackToTheDefault_UntilItIsBack()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new()
        {
            Known =
            {
                ["jabra"] = new MeetingAudioEndpoint("jabra", "Jabra Evolve", FormFactor: 5, IsActive: false),
                ["usb speakers"] = new MeetingAudioEndpoint("usb speakers", "USB speakers", FormFactor: 1),
            }
        };
        ConcurrentQueue<string> notes = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        capture.DeviceNote += notes.Enqueue;
        capture.UseDevices("jabra", "usb speakers"); // Before the start: only kept.
        Assert.Empty(devices.Opened);

        await capture.StartAsync();
        Assert.Null(devices.Current(MeetingAudioSource.Microphone).DeviceId);
        Assert.Equal("usb speakers", devices.Current(MeetingAudioSource.Output).DeviceId);
        Assert.Equal("usb speakers", devices.LastOutputInUse); // The call device is looked for beside the chosen output.
        const string missing = "The chosen microphone, \"Jabra Evolve\", isn't connected: using the Windows default until it's back.";
        Assert.Equal([missing], notes);
        Assert.Equal(missing, capture.DeviceProblem);
        Assert.Contains("Meeting capture: " + missing, console.Text);

        devices.ChangeDefault(MeetingChannel.Me); // Still missing: the new default is followed, and nothing is said again.
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        devices.ChangeDevice("someone else's device");
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(3, devices.Opened.Count);
        Assert.Single(notes);

        devices.Known["jabra"] = devices.Known["jabra"] with { IsActive = true }; // Plugged back in.
        devices.ChangeDevice("jabra");
        await WaitUntilAsync(() => devices.Opened.Count == 4);
        Assert.Equal("jabra", devices.Current(MeetingAudioSource.Microphone).DeviceId);
        await WaitUntilAsync(() => notes.Count == 2);
        Assert.Contains("Meeting capture: Me followed the chosen device", console.Text);
        Assert.Equal("Back on the chosen microphone, \"Jabra Evolve\".", notes.Last());
        Assert.Null(capture.DeviceProblem);
    }

    [Fact]
    public async Task APickDuringTheMeeting_ReopensJustThatChannel_AndADeviceNoLongerOnThePcSaysSo()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        FakeCapture microphone = devices.Current(MeetingAudioSource.Microphone);

        devices.LastOutputInUse = "not asked yet";
        capture.UseDevices(null, "removed dock");
        // The call device is looked for beside the default output, which is the one in use, even if it reopens first.
        await WaitUntilAsync(() => devices.LastOutputInUse is null && console.Text.Contains("Meeting capture: Them switched to the chosen device"));
        Assert.Equal("The chosen output is no longer on this PC: using the Windows default.", capture.DeviceProblem);
        Assert.Null(devices.Current(MeetingAudioSource.Output).DeviceId);
        Assert.False(microphone.IsDisposed);

        capture.UseDevices(null, "removed dock"); // The same choice: nothing reopens.
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(3, devices.Opened.Count);

        capture.UseDevices(null, null); // Back to the default: nothing is missing any more.
        await WaitUntilAsync(() => devices.Opened.Count == 4);
        Assert.Null(capture.DeviceProblem);
        Assert.DoesNotContain("Back on", console.Text);
    }

    [Fact]
    public async Task TheCallIsHeardOn_TheCallDeviceWhenThereIsOne_ElseTheOutput_AndEachChangeIsRaised()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new() { Known = { ["call device"] = new MeetingAudioEndpoint("call device", "Headphones (Buds Pro)", FormFactor: 3) } };
        ConcurrentQueue<MeetingCallHeardOn> heard = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        capture.CallHeardOnChanged += heard.Enqueue;
        Assert.Equal(new MeetingCallHeardOn(MeetingOutputKind.Unknown, null), capture.CallHeardOn);

        await capture.StartAsync();
        MeetingCallHeardOn speakers = new(MeetingOutputKind.Speakers, "default speakers");
        Assert.Equal([speakers], heard);
        Assert.Equal(speakers, capture.CallHeardOn);
        Assert.Contains("Meeting capture: the call is heard on \"default speakers\": speakers.", console.Text);

        devices.CallDeviceDiffers = true; // The meeting app plays on the earbuds.
        devices.ChangeDefault(MeetingChannel.Them);
        MeetingCallHeardOn headphones = new(MeetingOutputKind.Headphones, "Headphones (Buds Pro)");
        await WaitUntilAsync(() => heard.Count == 2);
        await Task.Delay(RestartDelay * 5);
        Assert.Equal([speakers, headphones], heard);
        Assert.True(capture.CallHeardOn.OnHeadphones);

        FakeDevices noOutput = new() { FailNextOpen = { [MeetingAudioSource.Output] = new InvalidOperationException("no output") } };
        using MeetingAudioCapture silent = noOutput.CreateCapture();
        MeetingCallHeardOn? silentHeard = null;
        silent.CallHeardOnChanged += heardOn => silentHeard = heardOn;
        await silent.StartAsync();
        Assert.Equal(new MeetingCallHeardOn(MeetingOutputKind.Unknown, null), silentHeard);
        Assert.Contains("Meeting capture: no output is open, so whether the call is heard on headphones isn't known.", console.Text);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeDevices
    {
        public List<FakeCapture> Opened { get; } = [];
        public Dictionary<MeetingAudioSource, Exception> FailNextOpen { get; } = [];
        public Dictionary<MeetingAudioSource, WaveFormat> FormatOf { get; } = new()
        {
            [MeetingAudioSource.Microphone] = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1),
            [MeetingAudioSource.Output] = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2),
            [MeetingAudioSource.CallOutput] = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2),
        };
        /// <summary>Whether the default communications output is another device than the default output.</summary>
        public bool CallDeviceDiffers { get; set; }
        public bool WatchDisposed { get; private set; }
        private Action<MeetingChannel>? defaultDeviceChanged;

        /// <summary>The devices Windows knows, by id; a chosen device is opened only when it is here and active.</summary>
        public Dictionary<string, MeetingAudioEndpoint> Known { get; } = [];
        /// <summary>The output the call device was last chosen against (null: the default).</summary>
        public string? LastOutputInUse { get; set; }
        private Action<string>? deviceChanged;

        public MeetingAudioCapture CreateCapture(Func<string?, string?>? findCallDevice = null) =>
            new(Open, Watch, id => Known.GetValueOrDefault(id), RestartDelay, findCallDevice ?? FindCallDevice, Timeout.InfiniteTimeSpan); // Tests check the device by hand.

        public void ChangeDevice(string deviceId) => deviceChanged!(deviceId);

        private string? FindCallDevice(string? outputInUse)
        {
            LastOutputInUse = outputInUse;
            return CallDeviceDiffers ? "call device" : null;
        }

        public FakeCapture Current(MeetingAudioSource source)
        {
            lock (Opened) return Opened.Last(device => device.Source == source);
        }

        public void ChangeDefault(MeetingChannel channel) => defaultDeviceChanged!(channel);

        /// <summary>A null id opens the default: "default mic" or "default speakers" (Speakers form factor).</summary>
        private (IWaveIn, MeetingAudioEndpoint) Open(MeetingAudioSource source, string? deviceId)
        {
            if (FailNextOpen.Remove(source, out Exception? failure)) throw failure;
            FakeCapture device = new(source, FormatOf[source]) { DeviceId = deviceId };
            lock (Opened) Opened.Add(device);
            string id = deviceId ?? (source == MeetingAudioSource.Microphone ? "default mic" : "default speakers");
            return (device, Known.GetValueOrDefault(id) ?? new MeetingAudioEndpoint(id, id, FormFactor: 1));
        }

        private IDisposable Watch(Action<MeetingChannel> changed, Action<string> deviceChanged)
        {
            defaultDeviceChanged = changed;
            this.deviceChanged = deviceChanged;
            return new Disposal(() => WatchDisposed = true);
        }
    }

    private sealed class Disposal(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeCapture(MeetingAudioSource source, WaveFormat waveFormat) : IWaveIn
    {
        public MeetingAudioSource Source { get; } = source;
        public string? DeviceId { get; init; }
        public WaveFormat WaveFormat { get; set; } = waveFormat;
        public bool IsDisposed { get; private set; }
        public int StopCount { get; private set; }
        public bool FailStop { get; set; }

        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;

        public void StartRecording() { }

        public void StopRecording()
        {
            StopCount++;
            if (FailStop) throw new InvalidOperationException("stop failed");
            Stop(null);
        }

        public void Raise(byte[] bytes) => DataAvailable?.Invoke(this, new WaveInEventArgs(bytes, bytes.Length));

        public void Stop(Exception? exception) => RecordingStopped?.Invoke(this, new StoppedEventArgs(exception));

        public void Dispose() => IsDisposed = true;
    }
}
