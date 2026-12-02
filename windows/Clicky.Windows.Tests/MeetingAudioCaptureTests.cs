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
        ConcurrentQueue<(MeetingChannel Channel, float[] Samples, TimeSpan At)> captured = new();
        using (MeetingAudioCapture capture = devices.CreateCapture())
        {
            capture.SamplesCaptured += (channel, samples, at) => captured.Enqueue((channel, samples, at));
            await capture.StartAsync();
            await capture.StartAsync(); // A second start changes nothing.
            Assert.Equal(2, devices.Opened.Count);

            devices.Current(MeetingChannel.Them).Raise(MeetingAudioConverterTests.FloatBytes([.. Enumerable.Repeat(0.25f, 960)])); // 10 ms of 48 kHz stereo.
            devices.Current(MeetingChannel.Me).Raise(new byte[3]); // Less than a frame: nothing to raise.
            devices.Current(MeetingChannel.Me).Raise(MeetingAudioConverterTests.FloatBytes(0.5f));

            Assert.True(capture.MeetingTime > TimeSpan.Zero);
            Assert.Collection(captured,
                them =>
                {
                    Assert.Equal(MeetingChannel.Them, them.Channel);
                    Assert.Equal(160, them.Samples.Length);
                    Assert.True(them.At <= capture.MeetingTime);
                },
                me => Assert.Equal((MeetingChannel.Me, 0.5f), (me.Channel, Assert.Single(me.Samples))));
            Assert.Contains("Meeting capture: Me started, 16000 Hz 1 ch 32-bit IeeeFloat.", console.Text);
            Assert.Contains("Meeting capture: Them started, 48000 Hz 2 ch 32-bit IeeeFloat.", console.Text);
        }

        Assert.All(devices.Opened, device => Assert.True(device.IsDisposed && device.StopCount == 1));
        Assert.True(devices.WatchDisposed);
    }

    [Fact]
    public async Task DefaultDeviceChange_ReopensThatChannelOnce_AfterTheChangeSettles()
    {
        FakeDevices devices = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        FakeCapture oldSpeaker = devices.Current(MeetingChannel.Them);

        devices.ChangeDefault(MeetingChannel.Them); // Windows calls once per role.
        devices.ChangeDefault(MeetingChannel.Them);
        devices.ChangeDefault(MeetingChannel.Them);
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        await Task.Delay(RestartDelay * 5);

        Assert.Equal(3, devices.Opened.Count);
        Assert.True(oldSpeaker.IsDisposed);
        Assert.NotSame(oldSpeaker, devices.Current(MeetingChannel.Them));
        Assert.False(devices.Current(MeetingChannel.Me).IsDisposed);
        oldSpeaker.Raise(MeetingAudioConverterTests.FloatBytes([.. Enumerable.Repeat(0.1f, 960)])); // With no SamplesCaptured handler, a late buffer is dropped quietly.
    }

    [Fact]
    public async Task ACaptureThatStopsWithAnError_IsReopened_ButOneStoppedOnPurposeOrAlreadyReplacedIsNot()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new();
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();

        devices.Current(MeetingChannel.Me).Stop(null);
        await Task.Delay(RestartDelay * 5);
        Assert.Equal(2, devices.Opened.Count);

        FakeCapture failedMicrophone = devices.Current(MeetingChannel.Me);
        failedMicrophone.Stop(new InvalidOperationException("device unplugged"));
        await WaitUntilAsync(() => devices.Opened.Count == 3);
        Assert.True(failedMicrophone.IsDisposed);
        Assert.Contains("Meeting capture: Me stopped (device unplugged); reopening.", console.Text);
        Assert.Contains("Meeting capture: Me reopened after an error", console.Text);

        // A device change already replaced this capture by the time its error reopen comes due.
        FakeCapture replacedSpeaker = devices.Current(MeetingChannel.Them);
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
        FakeDevices devices = new() { FailNextOpen = { [MeetingChannel.Me] = new InvalidOperationException("no microphone") } };
        using MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        Assert.Single(devices.Opened);
        Assert.Contains("Meeting capture: Me couldn't open (no microphone); waiting for a default device change.", console.Text);

        devices.ChangeDefault(MeetingChannel.Me);
        await WaitUntilAsync(() => devices.Opened.Count == 2);
        Assert.Contains("Meeting capture: Me switched to the new default device", console.Text);
    }

    [Fact]
    public async Task ADeviceInAFormatItCantRead_IsClosed_AndOneThatFailsToStopIsLogged()
    {
        using ConsoleCapture console = new();
        FakeDevices devices = new() { FormatOf = { [MeetingChannel.Them] = new WaveFormat(48000, 8, 2) } };
        MeetingAudioCapture capture = devices.CreateCapture();
        await capture.StartAsync();
        Assert.True(devices.Opened.Single(device => device.Channel == MeetingChannel.Them).IsDisposed);
        Assert.Contains("Meeting capture: Them couldn't open (Meeting capture can't read", console.Text);

        devices.Current(MeetingChannel.Me).FailStop = true;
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

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 200 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeDevices
    {
        public List<FakeCapture> Opened { get; } = [];
        public Dictionary<MeetingChannel, Exception> FailNextOpen { get; } = [];
        public Dictionary<MeetingChannel, WaveFormat> FormatOf { get; } = new()
        {
            [MeetingChannel.Me] = WaveFormat.CreateIeeeFloatWaveFormat(16000, 1),
            [MeetingChannel.Them] = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2),
        };
        public bool WatchDisposed { get; private set; }
        private Action<MeetingChannel>? defaultDeviceChanged;

        public MeetingAudioCapture CreateCapture() => new(Open, Watch, RestartDelay);

        public FakeCapture Current(MeetingChannel channel)
        {
            lock (Opened) return Opened.Last(device => device.Channel == channel);
        }

        public void ChangeDefault(MeetingChannel channel) => defaultDeviceChanged!(channel);

        private IWaveIn Open(MeetingChannel channel)
        {
            if (FailNextOpen.Remove(channel, out Exception? failure)) throw failure;
            FakeCapture device = new(channel, FormatOf[channel]);
            lock (Opened) Opened.Add(device);
            return device;
        }

        private IDisposable Watch(Action<MeetingChannel> changed)
        {
            defaultDeviceChanged = changed;
            return new Disposal(() => WatchDisposed = true);
        }
    }

    private sealed class Disposal(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeCapture(MeetingChannel channel, WaveFormat waveFormat) : IWaveIn
    {
        public MeetingChannel Channel { get; } = channel;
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
