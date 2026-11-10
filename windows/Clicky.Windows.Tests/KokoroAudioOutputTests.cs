using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

public class KokoroAudioOutputTests
{
    private static readonly WaveFormat SpeechFormat = new(24000, 16, 1);

    [Fact]
    public async Task TheDeviceIsOpenedOnce_AndKeptForTheNextReply()
    {
        List<KokoroLocalSpeakerTests.FakeWavePlayer> createdPlayers = [];
        using KokoroAudioOutput output = new(() => { var player = new KokoroLocalSpeakerTests.FakeWavePlayer(); createdPlayers.Add(player); return player; },
            SpeechFormat, () => "speakers");

        KokoroAudioOutput.Device first = await output.GetOrOpenAsync();
        KokoroAudioOutput.Device second = await output.GetOrOpenAsync();

        Assert.Same(first, second);
        Assert.Single(createdPlayers);
    }

    [Fact]
    public async Task ANewDefaultDevice_IsFollowed()
    {
        string deviceId = "speakers";
        List<KokoroLocalSpeakerTests.FakeWavePlayer> createdPlayers = [];
        using KokoroAudioOutput output = new(() => { var player = new KokoroLocalSpeakerTests.FakeWavePlayer(); createdPlayers.Add(player); return player; },
            SpeechFormat, () => deviceId);

        KokoroAudioOutput.Device speakers = await output.GetOrOpenAsync();
        deviceId = "headphones";
        KokoroAudioOutput.Device headphones = await output.GetOrOpenAsync();

        Assert.NotSame(speakers, headphones);
        Assert.Equal("headphones", headphones.DeviceId);
        Assert.Equal(2, createdPlayers.Count);
        Assert.Equal(PlaybackState.Stopped, createdPlayers[0].PlaybackState); // The old device was closed.
    }

    [Fact]
    public async Task AnOlderReplyStopping_DoesNotStopTheNewerReply()
    {
        using KokoroAudioOutput output = new(() => new KokoroLocalSpeakerTests.FakeWavePlayer(), SpeechFormat, () => "speakers");
        KokoroAudioOutput.Device device = await output.GetOrOpenAsync();
        BufferedWaveProvider olderReply = new(SpeechFormat), newerReply = new(SpeechFormat);

        device.Play(olderReply);
        device.Play(newerReply);
        device.Stop(olderReply);

        Assert.Equal(PlaybackState.Playing, device.Player.PlaybackState);
        device.Stop(newerReply);
        Assert.Equal(PlaybackState.Stopped, device.Player.PlaybackState);
    }

    [Fact]
    public async Task ADeviceThatFailsToOpen_IsTriedAgainNextTime()
    {
        int attempts = 0;
        using KokoroAudioOutput output = new(() =>
        {
            attempts++;
            return attempts == 1 ? new ThrowingWavePlayer() : new KokoroLocalSpeakerTests.FakeWavePlayer();
        }, SpeechFormat, () => "speakers");

        await Assert.ThrowsAsync<NAudio.MmException>(output.GetOrOpenAsync);
        await output.GetOrOpenAsync();

        Assert.Equal(2, attempts);
    }

    private sealed class ThrowingWavePlayer : IWavePlayer
    {
        public PlaybackState PlaybackState => PlaybackState.Stopped;
        public float Volume { get; set; }
        public WaveFormat OutputWaveFormat => SpeechFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) => throw new NAudio.MmException(NAudio.MmResult.BadDeviceId, "waveOutOpen");
        public void Play() { }
        public void Stop() { }
        public void Pause() { }
        public void Dispose() { }
    }
}
