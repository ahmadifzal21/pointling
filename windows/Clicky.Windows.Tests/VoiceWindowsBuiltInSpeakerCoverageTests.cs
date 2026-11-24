using System.IO;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>The Windows voice fallback with its synthesis and sound card faked: nothing is played aloud.</summary>
public sealed class VoiceWindowsBuiltInSpeakerCoverageTests
{
    /// <summary>A sound card that "plays" until stopped, or to the end at once when <see cref="FinishesAtOnce"/>.</summary>
    private sealed class FakeSoundCard : IWavePlayer
    {
        public bool FinishesAtOnce { get; init; }
        public IWaveProvider? Source { get; private set; }
        public bool IsDisposed { get; private set; }
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; } = 1;
        public WaveFormat OutputWaveFormat => Source!.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;
        public void Init(IWaveProvider waveProvider) => Source = waveProvider;

        public void Play()
        {
            PlaybackState = PlaybackState.Playing;
            if (FinishesAtOnce) Stop();
        }

        public void Stop()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }

        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Dispose() => IsDisposed = true;
    }

    private sealed class Harness
    {
        public List<string> SynthesizedTexts { get; } = [];
        public List<FakeSoundCard> SoundCards { get; } = [];
        public Func<string, Task<WaveStream>>? Synthesize { get; set; }
        public bool SoundCardsFinishAtOnce { get; set; } = true;
        public WindowsBuiltInSpeaker Speaker { get; }

        public Harness() => Speaker = new WindowsBuiltInSpeaker(text =>
        {
            SynthesizedTexts.Add(text);
            return Synthesize?.Invoke(text) ?? Task.FromResult(Wave());
        }, () =>
        {
            FakeSoundCard soundCard = new() { FinishesAtOnce = SoundCardsFinishAtOnce };
            SoundCards.Add(soundCard);
            return soundCard;
        });
    }

    private static WaveStream Wave() => new RawSourceWaveStream(new MemoryStream(new byte[3200]), new WaveFormat(16000, 16, 1));

    private static ChannelReader<SpokenLine> Lines(params SpokenLine[] spokenLines)
    {
        Channel<SpokenLine> channel = Channel.CreateUnbounded<SpokenLine>();
        foreach (SpokenLine spokenLine in spokenLines) channel.Writer.TryWrite(spokenLine);
        channel.Writer.TryComplete();
        return channel.Reader;
    }

    [Fact]
    public async Task EachLine_IsSynthesizedAndPlayed_InTurn_AndALineThatOnlyPointsJustStarts()
    {
        Harness harness = new();
        List<string> started = [];
        int soundStartedCount = 0;
        harness.Speaker.SoundStarted += () => soundStartedCount++;

        await harness.Speaker.SpeakLinesAsync(Lines(
            new SpokenLine("One.", () => started.Add("one")),
            new SpokenLine("  ", () => started.Add("point")),
            new SpokenLine(""),
            new SpokenLine("Two.", () => started.Add("two")),
            new SpokenLine("Three.")), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["one", "point", "two"], started);
        Assert.Equal(["One.", "Two.", "Three."], harness.SynthesizedTexts);
        Assert.Equal(3, soundStartedCount);
        Assert.All(harness.SoundCards, soundCard => Assert.True(soundCard.IsDisposed));
        Assert.False(harness.Speaker.IsSpeaking);
    }

    [Fact]
    public async Task SpeakAsync_SaysTheText_WithNobodyListeningForTheSound()
    {
        Harness harness = new();
        harness.Speaker.Prepare(new VoiceSettings()); // Nothing to load.
        harness.Speaker.StatusChanged += IgnoreStatus;
        harness.Speaker.StatusChanged -= IgnoreStatus;

        await harness.Speaker.SpeakAsync("Hello.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["Hello."], harness.SynthesizedTexts);
        Assert.IsType<RawSourceWaveStream>(Assert.Single(harness.SoundCards).Source);
    }

    private static void IgnoreStatus(string status)
    {
    }

    [Fact]
    public async Task AStopWhileSynthesizing_PlaysNothing_AndDropsTheLinesAfter()
    {
        Harness harness = new();
        TaskCompletionSource<WaveStream> synthesis = new();
        harness.Synthesize = text => text == "One." ? synthesis.Task : Task.FromResult(Wave());

        Task speech = harness.Speaker.SpeakLinesAsync(Lines(new SpokenLine("One."), new SpokenLine("Two.")), CancellationToken.None);
        harness.Speaker.StopSpeaking();
        synthesis.SetResult(Wave());
        await speech.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(harness.SoundCards);
        Assert.Equal(["One."], harness.SynthesizedTexts);
    }

    [Fact]
    public async Task ACancelWhileSynthesizing_PlaysNothing()
    {
        Harness harness = new();
        TaskCompletionSource<WaveStream> synthesis = new();
        harness.Synthesize = _ => synthesis.Task;
        using CancellationTokenSource cancellation = new();

        Task speech = harness.Speaker.SpeakAsync("One.", cancellation.Token);
        cancellation.Cancel();
        synthesis.SetResult(Wave());
        await speech.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(harness.SoundCards);
    }

    [Fact]
    public async Task ACancel_StopsTheLinePlaying_OrTheWaitForTheNextLine()
    {
        Harness harness = new() { SoundCardsFinishAtOnce = false };
        using CancellationTokenSource playingCancellation = new();
        Task playing = harness.Speaker.SpeakAsync("A long line.", playingCancellation.Token);
        Assert.True(harness.Speaker.IsSpeaking);
        playingCancellation.Cancel();
        await playing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(PlaybackState.Stopped, harness.SoundCards[0].PlaybackState);
        Assert.False(harness.Speaker.IsSpeaking);

        Channel<SpokenLine> laterLines = Channel.CreateUnbounded<SpokenLine>();
        using CancellationTokenSource waitingCancellation = new();
        Task waiting = harness.Speaker.SpeakLinesAsync(laterLines.Reader, waitingCancellation.Token);
        waitingCancellation.Cancel();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ANewReply_StopsTheOnePlaying_AndKeepsItsOwnSoundCard()
    {
        Harness harness = new() { SoundCardsFinishAtOnce = false };
        Task firstReply = harness.Speaker.SpeakAsync("First reply.", CancellationToken.None);

        Task secondReply = harness.Speaker.SpeakAsync("Second reply.", CancellationToken.None);
        await firstReply.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(harness.Speaker.IsSpeaking); // The second reply's sound card is still the current one.
        Assert.Equal(PlaybackState.Stopped, harness.SoundCards[0].PlaybackState);
        Assert.Equal(PlaybackState.Playing, harness.SoundCards[1].PlaybackState);
        harness.Speaker.Dispose();
        await secondReply.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(harness.Speaker.IsSpeaking);
    }

    [Fact]
    public async Task WindowsSynthesis_GivesWaveAudio_WithoutPlayingIt()
    {
        using WindowsBuiltInSpeaker speaker = new(); // Opens no sound device until it speaks.

        using WaveStream synthesizedWave = await WindowsBuiltInSpeaker.SynthesizeAsync("Hello.");

        Assert.True(synthesizedWave.WaveFormat.SampleRate > 0);
        Assert.True(synthesizedWave.Length > 0);
        Assert.False(speaker.IsSpeaking);
    }
}
