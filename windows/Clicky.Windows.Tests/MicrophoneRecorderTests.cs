using System.Diagnostics;
using System.IO;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public class MicrophoneRecorderTests
{
    [Fact]
    public async Task NoInputDevices_ExplainsThatNoMicrophoneWasFound()
    {
        MicrophoneRecorder microphoneRecorder = new(() => new FakeWaveIn(), () => 0);

        MicrophoneUnavailableException exception = await Assert.ThrowsAsync<MicrophoneUnavailableException>(microphoneRecorder.StartAsync);

        Assert.Contains("can't find a microphone", exception.Message);
        Assert.Empty(await microphoneRecorder.StopAsync()); // The release after the failed press is a no-op.
        Assert.False(microphoneRecorder.IsRecording);
    }

    [Fact]
    public async Task DeviceThatFailsToOpen_IsDisposedAndReported()
    {
        FakeWaveIn fakeWaveIn = new() { StartFailure = NAudio.MmResult.AlreadyAllocated };
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1);

        MicrophoneUnavailableException exception = await Assert.ThrowsAsync<MicrophoneUnavailableException>(microphoneRecorder.StartAsync);

        Assert.True(fakeWaveIn.IsDisposed);
        Assert.IsType<NAudio.MmException>(exception.InnerException);
        // Either this PC's privacy switches are off, or the generic message names the driver error.
        Assert.True(exception.Message.Contains("AlreadyAllocated") || exception.Message.Contains(MicrophonePrivacy.FixInstructions));
    }

    [Fact]
    public async Task RecordedBuffers_ComeBackAsFloats_WithLevelsWhileRecordingAndZeroAtStop()
    {
        FakeWaveIn fakeWaveIn = new();
        int createdWaveInCount = 0;
        MicrophoneRecorder microphoneRecorder = new(() => { createdWaveInCount++; return fakeWaveIn; }, () => 1);
        List<double> audioPowerLevels = [];
        microphoneRecorder.AudioPowerLevelChanged += audioPowerLevels.Add;

        await microphoneRecorder.StartAsync();
        await microphoneRecorder.StartAsync(); // Already recording: ignored, no second device.
        Assert.True(microphoneRecorder.IsRecording);
        Assert.True(fakeWaveIn.IsStarted);
        fakeWaveIn.Feed([0.5f, -0.5f, 0.25f]);
        fakeWaveIn.Feed([0f, 0.1f]);
        float[] recordedSamples = await microphoneRecorder.StopAsync();

        Assert.Equal(1, createdWaveInCount);
        Assert.False(microphoneRecorder.IsRecording);
        Assert.True(fakeWaveIn.IsDisposed);
        Assert.Equal(5, recordedSamples.Length);
        Assert.Equal(0.5f, recordedSamples[0], 3);
        Assert.Equal(-0.5f, recordedSamples[1], 3);
        Assert.Equal(0.1f, recordedSamples[4], 3);
        Assert.Equal(3, audioPowerLevels.Count);
        Assert.True(audioPowerLevels[0] > 0);
        Assert.Equal(0, audioPowerLevels[^1]);
    }

    [Fact]
    public async Task EachRecording_StartsEmpty()
    {
        Queue<FakeWaveIn> fakeWaveIns = new([new FakeWaveIn(), new FakeWaveIn()]);
        FakeWaveIn? currentWaveIn = null;
        MicrophoneRecorder microphoneRecorder = new(() => currentWaveIn = fakeWaveIns.Dequeue(), () => 1);

        await microphoneRecorder.StartAsync();
        currentWaveIn!.Feed([0.5f, 0.5f]);
        await microphoneRecorder.StopAsync();
        await microphoneRecorder.StartAsync();
        currentWaveIn.Feed([0.25f]);

        Assert.Single(await microphoneRecorder.StopAsync());
    }

    [Fact]
    public async Task StopWithoutStart_ReturnsNothing()
    {
        MicrophoneRecorder microphoneRecorder = new(() => new FakeWaveIn(), () => 1);

        Assert.Empty(await microphoneRecorder.StopAsync());
    }

    [Fact]
    public async Task DriverThatNeverReportsStopped_StillReturnsAfterTheTimeout()
    {
        FakeWaveIn fakeWaveIn = new() { RaisesStoppedWhenStopped = false };
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1);
        await microphoneRecorder.StartAsync();
        fakeWaveIn.Feed([0.5f]);

        Stopwatch stopwatch = Stopwatch.StartNew();
        float[] recordedSamples = await microphoneRecorder.StopAsync();

        Assert.Single(recordedSamples);
        Assert.InRange(stopwatch.ElapsedMilliseconds, 900, 5000);
        Assert.True(fakeWaveIn.IsDisposed);
    }

    [Fact]
    public void ProductionDeviceFactory_Opens16KilohertzMonoPcm16_WithoutRecording()
    {
        using NAudio.Wave.IWaveIn productionWaveIn = MicrophoneRecorder.CreateDefaultMicrophoneWaveIn();

        Assert.Equal(16000, productionWaveIn.WaveFormat.SampleRate);
        Assert.Equal(1, productionWaveIn.WaveFormat.Channels);
        Assert.Equal(16, productionWaveIn.WaveFormat.BitsPerSample);
        Assert.Equal(50, ((NAudio.Wave.WaveInEvent)productionWaveIn).BufferMilliseconds);
        Assert.True(MicrophoneRecorder.GetDefaultInputDeviceCount() >= 0);
        Assert.False(new MicrophoneRecorder().IsRecording);
    }

    [Fact]
    public async Task KeptOpen_AFollowUpReusesTheDevice_WithThePreRollAndTheBufferAfterTheRelease()
    {
        FakeWaveIn fakeWaveIn = new();
        int createdWaveInCount = 0;
        MicrophoneRecorder microphoneRecorder = new(() => { createdWaveInCount++; return fakeWaveIn; }, () => 1)
        {
            KeepOpenAfterRecording = TimeSpan.FromMinutes(2)
        };

        await microphoneRecorder.StartAsync();
        fakeWaveIn.Feed([0.5f, 0.5f]);
        Task<float[]> firstStop = microphoneRecorder.StopAsync();
        fakeWaveIn.Feed([0.25f]); // The buffer that was in flight at the release still belongs to the recording.
        Assert.Equal(3, (await firstStop).Length);
        Assert.False(fakeWaveIn.IsDisposed);

        for (int bufferIndex = 0; bufferIndex < 20; bufferIndex++) fakeWaveIn.Feed(new float[800]); // 1 s idle, 50 ms buffers.
        Task secondStart = microphoneRecorder.StartAsync();
        Assert.True(secondStart.IsCompleted); // No device to open: recording starts at once.
        fakeWaveIn.Feed([0.1f]);
        Task<float[]> secondStop = microphoneRecorder.StopAsync();
        fakeWaveIn.Feed([0.1f]);
        float[] secondRecording = await secondStop;

        Assert.Equal(1, createdWaveInCount);
        int preRollSampleCount = secondRecording.Length - 2;
        Assert.InRange(preRollSampleCount, 16 * MicrophoneRecorder.PreRollMilliseconds, 16 * MicrophoneRecorder.PreRollMilliseconds + 800);
        Assert.False(fakeWaveIn.IsDisposed);
    }

    [Fact]
    public async Task InstantListening_OpensTheDeviceRightAway_AndTurningItOffClosesIt()
    {
        FakeWaveIn fakeWaveIn = new();
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1);

        microphoneRecorder.KeepOpenAfterRecording = Timeout.InfiniteTimeSpan;
        await WaitUntil(() => fakeWaveIn.IsStarted);
        Assert.False(fakeWaveIn.IsDisposed);

        microphoneRecorder.KeepOpenAfterRecording = TimeSpan.Zero;
        await WaitUntil(() => fakeWaveIn.IsDisposed);
    }

    [Fact]
    public async Task KeptOpen_ClosesAfterTheWindow()
    {
        FakeWaveIn fakeWaveIn = new();
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1) { KeepOpenAfterRecording = TimeSpan.FromMilliseconds(100) };

        await microphoneRecorder.StartAsync();
        await microphoneRecorder.StopAsync();
        Assert.False(fakeWaveIn.IsDisposed);

        await WaitUntil(() => fakeWaveIn.IsDisposed);
    }

    [Fact]
    public async Task OpeningTheDevice_DoesNotBlockTheCaller()
    {
        using ManualResetEventSlim openGate = new();
        FakeWaveIn fakeWaveIn = new() { StartGate = openGate };
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1);

        Task start = microphoneRecorder.StartAsync(); // waveInOpen takes 0.35–1.3 s on real hardware.

        Assert.False(start.IsCompleted);
        Assert.True(microphoneRecorder.IsRecording);
        openGate.Set();
        await start;
        Assert.True(fakeWaveIn.IsStarted);
    }

    [Fact]
    public async Task WarmUp_KeepsTheDeviceOpenForTheStartupWindow_ThenClosesIt()
    {
        FakeWaveIn fakeWaveIn = new();
        MicrophoneRecorder microphoneRecorder = new(() => fakeWaveIn, () => 1)
        {
            KeepOpenAfterRecording = TimeSpan.FromMinutes(2), StartupWarmWindow = TimeSpan.FromMilliseconds(200)
        };

        await microphoneRecorder.WarmUpAsync();

        Assert.True(fakeWaveIn.IsStarted);
        Assert.True(microphoneRecorder.IsDeviceOpen); // A press now records at once.
        await WaitUntil(() => fakeWaveIn.IsDisposed);
        Assert.False(microphoneRecorder.IsDeviceOpen);
    }

    [Fact]
    public async Task APressInTheStartupWindow_UsesTheWarmDevice_AndKeepsItPastTheWindow()
    {
        int createdWaveInCount = 0;
        FakeWaveIn fakeWaveIn = new();
        MicrophoneRecorder microphoneRecorder = new(() => { createdWaveInCount++; return fakeWaveIn; }, () => 1)
        {
            KeepOpenAfterRecording = TimeSpan.FromMinutes(2), StartupWarmWindow = TimeSpan.FromMilliseconds(200)
        };

        await microphoneRecorder.WarmUpAsync();
        Assert.True(microphoneRecorder.StartAsync().IsCompleted); // Already open: no wait.
        await Task.Delay(400); // Past the startup window: the press cancelled its close.

        Assert.Equal(1, createdWaveInCount);
        Assert.False(fakeWaveIn.IsDisposed);
    }

    [Fact]
    public async Task WarmUp_LeavesTheDeviceOpen_ForInstantListeningOrAPressThatTookIt()
    {
        FakeWaveIn instantWaveIn = new();
        MicrophoneRecorder instantRecorder = new(() => instantWaveIn, () => 1) { KeepOpenAfterRecording = Timeout.InfiniteTimeSpan };
        await instantRecorder.WarmUpAsync();
        Assert.False(instantWaveIn.IsDisposed);

        using ManualResetEventSlim openGate = new();
        FakeWaveIn pressedWaveIn = new() { StartGate = openGate };
        MicrophoneRecorder pressedRecorder = new(() => pressedWaveIn, () => 1) { KeepOpenAfterRecording = TimeSpan.FromMinutes(2) };
        Task warmUp = pressedRecorder.WarmUpAsync();
        Task press = pressedRecorder.StartAsync(); // Pressed while the warm-up was still opening the device.
        openGate.Set();
        await warmUp;
        await press;
        Assert.False(pressedWaveIn.IsDisposed);
        Assert.True(pressedRecorder.IsRecording);
    }

    [Fact]
    public async Task WarmUp_WithoutAMicrophone_IsQuiet()
    {
        MicrophoneRecorder microphoneRecorder = new(() => new FakeWaveIn(), () => 0);

        await microphoneRecorder.WarmUpAsync();

        Assert.False(microphoneRecorder.IsDeviceOpen);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "Timed out.");
            await Task.Delay(10);
        }
    }
}

/// <summary>Reads Console.Out, so it runs alone: no other test may log a microphone line meanwhile.</summary>
[Collection(nameof(AppShellLoggingCoverageTests))]
public sealed class MicrophoneRecorderLogLineTests
{
    [Fact]
    public async Task OpenLines_NameWhatOpenedTheDevice_AndEachRecordingLogsItsFirstBufferOnce()
    {
        StringWriter capturedConsole = new();
        TextWriter originalConsoleOut = Console.Out;
        Console.SetOut(TextWriter.Synchronized(capturedConsole));
        try
        {
            FakeWaveIn warmedWaveIn = new();
            using MicrophoneRecorder warmedRecorder = new(() => warmedWaveIn, () => 1);
            await warmedRecorder.WarmUpAsync();
            await warmedRecorder.StartAsync(MicrophoneRecorder.DictationOpenKind); // Already open: no second open line.
            warmedWaveIn.Feed([0.1f]);
            warmedWaveIn.Feed([0.2f]);
            await warmedRecorder.StopAsync();

            FakeWaveIn coldWaveIn = new();
            using MicrophoneRecorder coldRecorder = new(() => coldWaveIn, () => 1);
            await coldRecorder.StartAsync();
            coldWaveIn.Feed([0.1f]);
            await coldRecorder.StopAsync();
        }
        finally
        {
            Console.SetOut(originalConsoleOut);
        }

        string[] microphoneLines = capturedConsole.ToString().Split(Environment.NewLine).Where(line => line.StartsWith("Microphone ")).ToArray();
        Assert.Collection(microphoneLines,
            line => Assert.Matches(@"^Microphone opened in \d+ ms kind=warmup$", line),
            line => Assert.Matches(@"^Microphone first buffer \d+ ms after StartAsync kind=dictation$", line),
            line => Assert.Matches(@"^Microphone opened in \d+ ms kind=ptt$", line),
            line => Assert.Matches(@"^Microphone first buffer \d+ ms after StartAsync kind=ptt$", line));
    }
}
