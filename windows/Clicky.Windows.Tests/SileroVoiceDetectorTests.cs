using System.IO;
using System.Net.Http;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// The real 2.2 MB Silero VAD model from the models folder, served through the download seam so the pinned hash is checked
/// against it, on silence and on speech from Windows' offline synthesizer (no recordings of people).
/// </summary>
public sealed class SileroVoiceDetectorTests : IDisposable
{
    private const int ChunkSamples = IMeetingSpeechDetector.ChunkSamples;

    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "ClickyTests", "Silero-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    private static byte[] CachedModelBytes
    {
        get
        {
            string modelFilePath = Path.Combine(ModelFileDownload.ModelsFolderPath, SileroVoiceDetector.ModelFileName);
            Assert.True(File.Exists(modelFilePath), $"{modelFilePath} is missing. Download {SileroVoiceDetector.ModelDownloadUrl} there, then rerun.");
            return File.ReadAllBytes(modelFilePath);
        }
    }

    private async Task<SileroVoiceDetector> LoadFromFakeServerAsync(MeetingSpeakerTests.OneFileServer server, List<string> statuses) =>
        await SileroVoiceDetector.LoadAsync(Path.Combine(temporaryFolder, "models", SileroVoiceDetector.ModelFileName),
            "https://example.test/silero_vad.onnx", SileroVoiceDetector.ModelSha256, new HttpClient(server), statuses.Add, CancellationToken.None);

    [Fact]
    public async Task LoadAsync_DownloadsOnce_ChecksThePinnedHash_AndHearsSpeechButNotSilence()
    {
        MeetingSpeakerTests.OneFileServer server = new(CachedModelBytes);
        List<string> statuses = [];
        (await LoadFromFakeServerAsync(server, statuses)).Dispose();
        using SileroVoiceDetector detector = await LoadFromFakeServerAsync(server, statuses);

        Assert.Equal(["https://example.test/silero_vad.onnx"], server.RequestedUrls);
        Assert.Contains("Downloading voice activity model: 100%", statuses);
        Assert.Equal(["Loading voice activity model...", "Voice activity model ready.", "Loading voice activity model...", "Voice activity model ready."],
            statuses.TakeLast(4));

        IMeetingSpeechDetector speechStream = detector.CreateStream(), silenceStream = detector.CreateStream();
        float[] speech = VoiceTestAudio.SynthesizedSpeech;
        float loudest = 0;
        for (int start = 0; start + ChunkSamples <= speech.Length; start += ChunkSamples)
            loudest = Math.Max(loudest, speechStream.SpeechProbability(speech.AsSpan(start, ChunkSamples)));
        float quietest = Enumerable.Range(0, 30).Max(_ => silenceStream.SpeechProbability(new float[ChunkSamples]));

        Assert.True(loudest > 0.8f, $"Speech peaked at {loudest}");
        Assert.True(quietest < 0.1f, $"Silence peaked at {quietest}"); // Its own stream: the speech stream's state doesn't leak in.
    }

    [Fact]
    public async Task LoadAsync_DeletesAFileWithTheWrongHash()
    {
        string modelFilePath = Path.Combine(temporaryFolder, SileroVoiceDetector.ModelFileName);
        Directory.CreateDirectory(temporaryFolder);
        File.WriteAllBytes(modelFilePath, [1, 2, 3]);

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => SileroVoiceDetector.LoadAsync(modelFilePath,
            "https://example.test/unused", SileroVoiceDetector.ModelSha256, new HttpClient(new MeetingSpeakerTests.OneFileServer([])), _ => { },
            CancellationToken.None));

        Assert.Equal($"{SileroVoiceDetector.ModelFileName} doesn't match its expected hash.", exception.Message);
        Assert.False(File.Exists(modelFilePath)); // Downloaded again next time, instead of being loaded.
    }

    [Fact]
    public async Task Segmenter_WithSilero_GivesAShortYesItsOwnPiece_WellUnderASecondAfterIt()
    {
        using SileroVoiceDetector detector = await LoadFromFakeServerAsync(new MeetingSpeakerTests.OneFileServer(CachedModelBytes), []);
        MeetingChannelSegmenter segmenter = new(MeetingChannel.Them, detector.CreateStream());
        List<(MeetingAudioPiece Piece, TimeSpan HeardAt)> pieces = [];
        segmenter.PieceReady += piece => pieces.Add((piece, segmenter.AudioEnd));
        float[] yes = VoiceTestAudio.Synthesize("Yes.");
        float[] audio = [.. new float[16000], .. yes, .. new float[3 * 16000]];
        for (int start = 0; start < audio.Length; start += 1600) segmenter.Append(audio[start..Math.Min(audio.Length, start + 1600)]);

        (MeetingAudioPiece piece, TimeSpan heardAt) = Assert.Single(pieces); // Before any flush.
        TimeSpan yesEnd = TimeSpan.FromSeconds((16000 + yes.Length) / 16000.0);
        Assert.InRange(piece.Start, TimeSpan.FromSeconds(0.8), yesEnd);
        Assert.True(heardAt <= yesEnd + TimeSpan.FromSeconds(0.6), $"The piece came at {heardAt}, the yes ended at {yesEnd}.");
    }
}
