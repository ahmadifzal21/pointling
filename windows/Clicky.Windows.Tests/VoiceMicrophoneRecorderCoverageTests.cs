using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The recorder's device lifetime around a warm or reopened device, with fake sound cards.</summary>
public sealed class VoiceMicrophoneRecorderCoverageTests
{
    private sealed class FakeSoundCard
    {
        public List<FakeWaveIn> Opened { get; } = [];
        public int InputDeviceCount { get; set; } = 1;
        public ManualResetEventSlim? StartGate { get; init; }

        public MicrophoneRecorder CreateRecorder() => new(() =>
        {
            FakeWaveIn waveIn = new() { StartGate = StartGate };
            lock (Opened) Opened.Add(waveIn);
            return waveIn;
        }, () => InputDeviceCount);
    }

    [Fact]
    public async Task MicrophonePluggedInWhileTheDeviceStaysOpen_ReopensOnTheNextPress_AndTheOldDevicesLastBufferStaysWithItsRecording()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();
        recorder.KeepOpenAfterRecording = TimeSpan.FromMinutes(1);
        List<float[]> liveBuffers = [];
        recorder.SamplesRecorded += liveBuffers.Add;

        await recorder.StartAsync();
        soundCard.Opened[0].Feed([0.5f]);
        Task<float[]> firstStop = recorder.StopAsync(); // Waits for the buffer that holds the audio up to the release.
        soundCard.InputDeviceCount = 2; // A headset is plugged in.
        await recorder.StartAsync();
        soundCard.Opened[0].Feed([0.25f]); // The old device's last buffer arrives after the new press.

        Assert.Equal(2, soundCard.Opened.Count);
        Assert.True(soundCard.Opened[0].IsDisposed);
        Assert.True(soundCard.Opened[1].IsStarted);
        Assert.Equal([0.5f, 0.25f], (await firstStop).Select(sample => (float)Math.Round(sample, 2)));
        Assert.Single(liveBuffers); // The late buffer belongs to the old recording, so live transcription never sees it.
        Task<float[]> secondStop = recorder.StopAsync();
        soundCard.Opened[1].Feed([0.1f]);
        Assert.Single(await secondStop);
        recorder.Dispose();
    }

    [Fact]
    public async Task InstantListening_KeepsThePreRoll_EvenWithNobodyListeningLive()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();

        recorder.KeepOpenAfterRecording = Timeout.InfiniteTimeSpan; // Opens the device now.
        await recorder.StartAsync();
        Task<float[]> firstStop = recorder.StopAsync();
        soundCard.Opened[0].Feed([0.9f]);
        await firstStop;
        await recorder.WarmUpAsync(); // Already open: nothing to warm up.
        soundCard.Opened[0].Feed([0.5f, 0.5f]); // Idle but open: kept as pre-roll.
        await recorder.StartAsync();
        soundCard.Opened[0].Feed([0.25f]);
        Task<float[]> secondStop = recorder.StopAsync();
        soundCard.Opened[0].Feed([0.1f]);

        Assert.Equal(4, (await secondStop).Length);
        Assert.Single(soundCard.Opened);
        Assert.True(recorder.IsDeviceOpen); // Instant listening keeps it.
    }

    [Fact]
    public async Task InstantListening_SendsThePreRollToLiveTranscriptionFirst()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();
        List<int> liveBufferLengths = [];
        recorder.KeepOpenAfterRecording = Timeout.InfiniteTimeSpan;
        await recorder.StartAsync();
        Task<float[]> firstStop = recorder.StopAsync();
        soundCard.Opened[0].Feed([0.9f]);
        await firstStop;
        recorder.SamplesRecorded += samples => liveBufferLengths.Add(samples.Length);

        soundCard.Opened[0].Feed([0.5f, 0.5f]); // Said just before the press.
        await recorder.StartAsync();
        soundCard.Opened[0].Feed([0.25f]);

        Assert.Equal([2, 1], liveBufferLengths);
        Task<float[]> secondStop = recorder.StopAsync();
        soundCard.Opened[0].Feed([0.1f]);
        Assert.Equal(4, (await secondStop).Length);
    }

    [Fact]
    public async Task WarmUpDuringARecording_LeavesTheRecordingsDevice()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();

        await recorder.StartAsync();
        await recorder.WarmUpAsync();

        Assert.Single(soundCard.Opened);
        Assert.True(recorder.IsRecording);
        await recorder.StopAsync();
        Assert.True(soundCard.Opened[0].IsDisposed);
    }

    [Fact]
    public async Task InstantListeningWithoutAMicrophone_WaitsForTheNextPress()
    {
        FakeSoundCard soundCard = new() { InputDeviceCount = 0 };
        MicrophoneRecorder recorder = soundCard.CreateRecorder();

        recorder.KeepOpenAfterRecording = Timeout.InfiniteTimeSpan;

        await Assert.ThrowsAsync<MicrophoneUnavailableException>(recorder.StartAsync);
        Assert.False(recorder.IsDeviceOpen);
        Assert.Empty(soundCard.Opened);
    }

    [Fact]
    public async Task ChangingTheWarmWindowAgain_ReplacesThePendingClose()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();
        recorder.KeepOpenAfterRecording = TimeSpan.FromMinutes(1);
        await recorder.StartAsync();
        Task<float[]> stop = recorder.StopAsync();
        soundCard.Opened[0].Feed([0.5f]);
        await stop;

        recorder.KeepOpenAfterRecording = TimeSpan.FromMinutes(2); // Cancels the one-minute close, schedules a new one.

        Assert.True(recorder.IsDeviceOpen);
        Assert.False(soundCard.Opened[0].IsDisposed);
        recorder.Dispose(); // Closes the warm device now.
        Assert.True(soundCard.Opened[0].IsDisposed);
        Assert.False(recorder.IsDeviceOpen);
    }

    [Fact]
    public void Dispose_WithNoDeviceOpen_DoesNothing()
    {
        FakeSoundCard soundCard = new();
        MicrophoneRecorder recorder = soundCard.CreateRecorder();

        recorder.Dispose();

        Assert.Empty(soundCard.Opened);
    }

    // A release while the device is still opening (a quick tap) leaves the device to the next press, which records on it; the
    // device closes at that press's release.
    [Fact]
    public void TapThenPressWhileTheDeviceOpens_LeavesTheDeviceToTheSecondPress() => StaTestThread.Run(() =>
    {
        using ManualResetEventSlim openGate = new(false);
        FakeSoundCard soundCard = new() { StartGate = openGate };
        MicrophoneRecorder recorder = soundCard.CreateRecorder();

        Task firstPress = recorder.StartAsync();
        Task<float[]> tapRelease = recorder.StopAsync();
        Task secondPress = recorder.StartAsync();
        openGate.Set();
        StaTestThread.WaitFor(firstPress);
        StaTestThread.WaitFor(tapRelease);
        StaTestThread.WaitFor(secondPress);
        soundCard.Opened[0].Feed([0.5f]);
        Task<float[]> secondRelease = recorder.StopAsync();
        StaTestThread.WaitFor(secondRelease);

        Assert.Single(soundCard.Opened);
        Assert.True(soundCard.Opened[0].IsDisposed);
        Assert.Empty(tapRelease.Result);
        Assert.Equal(0.5f, Assert.Single(secondRelease.Result), 0.001f); // Through 16-bit PCM: 0.49997.
    });

    [Fact]
    public void DelayedClose_SkipsADeviceAPressReachedFirst_AndClosesAnIdleOne()
    {
        // The press can land after the close delay ends but before the close takes the lock; these are the two ways it shows.
        MicrophoneRecorder recorder = new FakeSoundCard().CreateRecorder();
        (MicrophoneRecorder.OpenMicrophone Microphone, List<string> Stops) Device()
        {
            FakeWaveIn waveIn = new();
            List<string> stops = [];
            waveIn.RecordingStopped += (_, _) => stops.Add("stopped");
            return (new MicrophoneRecorder.OpenMicrophone(waveIn, inputDeviceCount: 1), stops);
        }

        using CancellationTokenSource cancelledByAPress = new();
        cancelledByAPress.Cancel();
        var cancelled = Device();
        recorder.CloseIfStillIdle(cancelled.Microphone, cancelledByAPress);

        var recording = Device();
        recording.Microphone.Recording = new MicrophoneRecorder.Recording([]);
        using CancellationTokenSource stillDue = new();
        recorder.CloseIfStillIdle(recording.Microphone, stillDue);

        var idle = Device();
        recorder.CloseIfStillIdle(idle.Microphone, stillDue);

        Assert.Empty(cancelled.Stops);
        Assert.Empty(recording.Stops);
        Assert.Equal(["stopped"], idle.Stops);
    }
}
