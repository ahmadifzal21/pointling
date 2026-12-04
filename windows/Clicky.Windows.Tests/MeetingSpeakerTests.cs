using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

/// <summary>
/// Speaker separation for meeting mode without the 29.6 MB CAM++ model: the filterbank against a kaldi-native-fbank reference,
/// the embedder against a tiny ONNX graph with CAM++'s input, output and metadata, and the clusterer with hand-made vectors.
/// </summary>
public sealed class MeetingSpeakerTests : IDisposable
{
    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "ClickyTests", "Speaker-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    // --- KaldiFbank ------------------------------------------------------------------------------------------------------

    [Fact]
    public void Fbank_MatchesKaldiNativeFbank_OnTheReferenceSignal()
    {
        CampPlusReference reference = CampPlusReference.Load();

        float[] features = KaldiFbank.Compute(reference.Samples, sampleScale: 1);

        Assert.Equal(reference.Features.Length, features.Length);
        float largestDifference = features.Zip(reference.Features, (actual, expected) => Math.Abs(actual - expected)).Max();
        Assert.True(largestDifference < 1e-5f, $"Largest log-mel difference {largestDifference}");
    }

    [Fact]
    public void Fbank_HasNoFramesUnder25Milliseconds_AndFloorsSilenceAtFloatEpsilon()
    {
        Assert.Equal(0, KaldiFbank.FrameCount(399));
        Assert.Empty(KaldiFbank.Compute(new float[399], 1));
        Assert.Equal(3, KaldiFbank.FrameCount(400 + 2 * 160 + 159));

        float[] silence = KaldiFbank.Compute(new float[400], 1);

        Assert.Equal(KaldiFbank.BinCount, silence.Length);
        Assert.All(silence, value => Assert.Equal(MathF.Log(1.1920929e-7f), value));
    }

    [Fact]
    public void Fbank_SubtractMean_CentresEachBinOverTheFrames()
    {
        float[] features = new float[2 * KaldiFbank.BinCount];
        features[0] = 1;
        features[KaldiFbank.BinCount] = 3;
        features[KaldiFbank.BinCount + 5] = 4;

        KaldiFbank.SubtractMean(features);

        Assert.Equal([-1f, 1f], [features[0], features[KaldiFbank.BinCount]]);
        Assert.Equal([-2f, 2f], [features[5], features[KaldiFbank.BinCount + 5]]);
        Assert.Equal(0f, features[1]);
    }

    // --- SpeakerEmbedder -------------------------------------------------------------------------------------------------

    /// <summary>A stand-in CAM++: "embedding" is each mel bin's largest value over the frames, so the features that went in show.</summary>
    private string WriteTinyModel(string fileName, params (string Key, string Value)[] metadata)
    {
        Directory.CreateDirectory(temporaryFolder);
        string modelFilePath = Path.Combine(temporaryFolder, fileName);
        File.WriteAllBytes(modelFilePath, TinyOnnx.ReduceMaxOverFrames(metadata));
        return modelFilePath;
    }

    private static float[] Normalised(float[] vector)
    {
        float length = MathF.Sqrt(vector.Sum(value => value * value));
        return [.. vector.Select(value => value / length)];
    }

    private static float[] LargestPerBin(float[] features) =>
        [.. Enumerable.Range(0, KaldiFbank.BinCount).Select(bin => features.Where((_, index) => index % KaldiFbank.BinCount == bin).Max())];

    [Fact]
    public void Embedder_SubtractsTheMeanAndKeepsSamplesInPlusMinusOne_WhenTheMetadataSaysSo()
    {
        using SpeakerEmbedder embedder = new(WriteTinyModel("campplus.onnx", ("normalize_samples", "1"), ("feature_normalize_type", "global-mean")));
        float[] samples = CampPlusReference.Load().Samples;

        float[]? embedding = embedder.Embed(samples);

        float[] features = KaldiFbank.Compute(samples, 1);
        KaldiFbank.SubtractMean(features);
        float[] expected = Normalised(LargestPerBin(features));
        Assert.NotNull(embedding);
        Assert.Equal(1, embedding.Sum(value => value * value), 4);
        Assert.All(embedding.Zip(expected), pair => Assert.Equal(pair.Second, pair.First, 5));
    }

    [Fact]
    public void Embedder_ScalesSamplesBy32768AndSkipsTheMean_WhenTheMetadataSaysSo()
    {
        using SpeakerEmbedder embedder = new(WriteTinyModel("kaldi-range.onnx", ("normalize_samples", "0")));
        float[] samples = CampPlusReference.Load().Samples;

        float[]? embedding = embedder.Embed(samples);

        float[] expected = Normalised(LargestPerBin(KaldiFbank.Compute(samples, 32768)));
        Assert.All(embedding!.Zip(expected), pair => Assert.Equal(pair.Second, pair.First, 5));
    }

    [Fact]
    public void Embedder_DefaultsToPlusMinusOneWithoutTheMean_AndGivesNothingUnderHalfASecond()
    {
        using SpeakerEmbedder embedder = new(WriteTinyModel("no-metadata.onnx"));
        float[] samples = CampPlusReference.Load().Samples;

        Assert.Null(embedder.Embed(new float[SpeakerEmbedder.MinimumSamples - 1]));
        float[] expected = Normalised(LargestPerBin(KaldiFbank.Compute(samples, 1)));
        Assert.All(embedder.Embed(samples)!.Zip(expected), pair => Assert.Equal(pair.Second, pair.First, 5));
    }

    [Fact]
    public void Embedder_RefusesAFeatureNormalisationItDoesNotKnow()
    {
        string modelFilePath = WriteTinyModel("other.onnx", ("feature_normalize_type", "per-utterance-variance"));

        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => new SpeakerEmbedder(modelFilePath));

        Assert.Contains("per-utterance-variance", exception.Message);
    }

    /// <summary>Serves one file's bytes and counts the requests.</summary>
    internal sealed class OneFileServer(byte[] fileBytes) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileBytes) });
        }
    }

    [Fact]
    public async Task Embedder_LoadAsync_DownloadsOnce_ChecksTheHash_AndLoads()
    {
        byte[] modelBytes = TinyOnnx.ReduceMaxOverFrames([("feature_normalize_type", "global-mean")]);
        string sha256 = Convert.ToHexString(SHA256.HashData(modelBytes)).ToLowerInvariant();
        OneFileServer server = new(modelBytes);
        string modelFilePath = Path.Combine(temporaryFolder, "models", SpeakerEmbedder.ModelFileName);
        List<string> statuses = [];

        using (SpeakerEmbedder embedder = await SpeakerEmbedder.LoadAsync(modelFilePath, "https://example.test/campplus.onnx", sha256,
                   new HttpClient(server), statuses.Add, CancellationToken.None))
            Assert.NotNull(embedder.Embed(CampPlusReference.Load().Samples));
        using (await SpeakerEmbedder.LoadAsync(modelFilePath, "https://example.test/campplus.onnx", sha256, new HttpClient(server), statuses.Add, CancellationToken.None))
        {
        }

        Assert.Equal(["https://example.test/campplus.onnx"], server.RequestedUrls);
        Assert.Contains("Downloading speaker model: 100%", statuses);
        Assert.Equal(["Loading speaker model...", "Speaker model ready.", "Loading speaker model...", "Speaker model ready."], statuses.TakeLast(4));
    }

    [Fact]
    public async Task Embedder_LoadAsync_DeletesAFileWithTheWrongHash()
    {
        string modelFilePath = WriteTinyModel(SpeakerEmbedder.ModelFileName);

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => SpeakerEmbedder.LoadAsync(modelFilePath,
            "https://example.test/unused", SpeakerEmbedder.ModelSha256, new HttpClient(new OneFileServer([])), _ => { }, CancellationToken.None));

        Assert.Equal($"{SpeakerEmbedder.ModelFileName} doesn't match its expected hash.", exception.Message);
        Assert.False(File.Exists(modelFilePath)); // Downloaded again next time, instead of being loaded.
    }

    // --- SpeakerClusterer ------------------------------------------------------------------------------------------------

    private static float[] AtAngle(double degrees) => [(float)Math.Cos(degrees * Math.PI / 180), (float)Math.Sin(degrees * Math.PI / 180)];

    private const double Long = 3; // Seconds: enough speech to found a speaker.

    [Fact]
    public void Clusterer_WithTheExpectedCountReached_AnyNewSoundingVoiceIsTheClosest_AClearlyNewOneMarkedUncertain_AndTheScreenChecked()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new() { ExpectedSpeakers = 2 };
        int checks = 0;
        clusterer.VoiceBeyondExpected += () => checks++;

        Assert.Equal(1, clusterer.Assign(AtAngle(0), Long));
        Assert.Equal(2, clusterer.Assign(AtAngle(120), Long)); // Clearly new, but still within the expected two.
        Assert.Equal(new SpeakerAssignment(1), clusterer.Classify(AtAngle(60), Long)); // 0.50 from both: no third speaker.
        Assert.Contains("all expected speakers found, labelled closest, Speaker 1.", console.Text);
        Assert.Equal(0, checks);
        Assert.Equal(new SpeakerAssignment(1, 0), clusterer.Classify(AtAngle(250), Long)); // -0.34 and -0.64: a guess, checked on screen.
        Assert.Equal(new SpeakerAssignment(1, 1), clusterer.Classify(AtAngle(245), Long));
        Assert.Equal(2, checks);
        Assert.Equal(2, clusterer.SpeakerCount);
        Assert.Contains("clearly new but all expected speakers found, labelled closest for now (uncertain), Speaker 1.", console.Text);

        clusterer.ExpectedSpeakers = 0; // Unknown again: new-sounding voices found speakers as before.
        Assert.Equal(3, clusterer.Assign(AtAngle(60), Long));
        clusterer.ExpectedSpeakers = -2;
        Assert.Equal(0, clusterer.ExpectedSpeakers);
    }

    [Fact]
    public void Clusterer_AtTheEnd_AGuessGoesToTheClosestSpeaker_WhenNobodyJoined()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new() { ExpectedSpeakers = 2 };
        clusterer.Assign(AtAngle(0), Long);
        clusterer.Assign(AtAngle(180), Long);
        clusterer.Assign(AtAngle(10), Long);
        Assert.Equal(new SpeakerAssignment(1, 0), clusterer.Classify(AtAngle(80), Long)); // Unlike both: a guess.

        clusterer.Regroup();

        Assert.Equal([1], clusterer.UncertainFinalSpeakers); // cos 80° = 0.17 to the first, -0.17 to the second.
        clusterer.Clear();
        Assert.Empty(clusterer.UncertainFinalSpeakers);
    }

    [Fact]
    public void Clusterer_AtTheEnd_GuessesFoundANewSpeaker_WhenTheScreenShowedSomeoneJoined()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new() { ExpectedSpeakers = 2 };
        clusterer.Assign(AtAngle(0), Long);
        clusterer.Assign(AtAngle(180), Long);
        clusterer.Classify(AtAngle(90), Long); // Unlike both.
        clusterer.Classify(AtAngle(95), Long); // The same newcomer again.
        clusterer.ExpectedSpeakers = 3; // The meeting window then showed one more person.

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 }, clusterer.Regroup());
        Assert.Equal([3, 3], clusterer.UncertainFinalSpeakers);
    }

    [Fact]
    public void Clusterer_AtTheEnd_MergesDownToTheExpectedCount_ClosestFirst()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        clusterer.Assign(AtAngle(0), Long);
        clusterer.Assign(AtAngle(60), Long); // 0.50 alike: two speakers, as nobody said how many there are.
        clusterer.Assign(AtAngle(180), Long);
        clusterer.ExpectedSpeakers = 2;

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, clusterer.Regroup());
        Assert.Contains("Speaker 2 merged into Speaker 1 (centroids 0.50 alike enough, to reach 2 speakers).", console.Text);
    }

    [Fact]
    public void Clusterer_NeverMergesTwoEstablishedClearlyDifferentSpeakers_EvenToReachTheCount()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        clusterer.Assign(AtAngle(0), SpeakerClusterer.EstablishedSpeakerSeconds);
        clusterer.Assign(AtAngle(90), 40);
        clusterer.Assign(AtAngle(95), 30); // The second speaker reaches a minute over two pieces.
        clusterer.ExpectedSpeakers = 1; // Set after both spoke: the count was corrected late.

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 }, clusterer.Regroup());
    }

    [Fact]
    public void Clusterer_MergesAClearlyDifferentSpeakerWhoSaidLittle_ToReachTheCount()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        clusterer.Assign(AtAngle(0), SpeakerClusterer.EstablishedSpeakerSeconds);
        clusterer.Assign(AtAngle(90), Long); // A stray voice print, not a person who spoke a minute.
        clusterer.ExpectedSpeakers = 1; // Set after both spoke: the count was corrected late.

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1 }, clusterer.Regroup());
    }

    [Fact]
    public void Clusterer_JoinsASimilarVoice_StartsANewSpeakerForADifferentOne_AndGivesShortPiecesThePreviousSpeaker()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new(similarityThreshold: 0.8f);

        Assert.Equal(1, clusterer.Assign(null, 0.3)); // Too short, and nobody has spoken yet.
        Assert.Equal(1, clusterer.Assign(AtAngle(0), Long));
        Assert.Equal(1, clusterer.Assign(AtAngle(30), Long)); // cos 30° = 0.87.
        Assert.Equal(2, clusterer.Assign(AtAngle(90), Long));
        Assert.Equal(2, clusterer.Assign(null, 0.3));
        Assert.Equal(1, clusterer.Assign(AtAngle(10), Long));
        Assert.Equal(2, clusterer.SpeakerCount);
        Assert.Equal(1, clusterer.Assign(null, 0.3));

        // Only the similarity scores are logged, for calibrating the thresholds on real calls.
        Assert.Contains("Meeting speakers: 3.0 s piece, best 0.87 (Speaker 1): joined, Speaker 1.", console.Text);
        Assert.Contains("Meeting speakers: 3.0 s piece, best 0.26 (Speaker 1): new, Speaker 2.", console.Text);
        Assert.Contains("Meeting speakers: 3.0 s piece, best 1.00 (Speaker 1), next 0.17: joined, Speaker 1.", console.Text);
    }

    [Fact]
    public void Clusterer_MovesASpeakersCentroidTowardsItsNewUtterances_WeightedByLength()
    {
        SpeakerClusterer clusterer = new(similarityThreshold: 0.8f);
        clusterer.Assign(AtAngle(0), Long);
        clusterer.Assign(AtAngle(36), Long); // cos 0.81: joins, and the centroid moves to 18°.
        // 53.1° is cos 0.60 from the first utterance, a new speaker against it alone, but cos 0.82 from the moved centroid.
        Assert.Equal(1, clusterer.Assign(AtAngle(53.1), Long));

        SpeakerClusterer weighted = new(similarityThreshold: 0.8f);
        weighted.Assign(AtAngle(0), 3);
        weighted.Assign(AtAngle(36), 9); // Three times the speech: the centroid moves to 27°, not 18°.
        Assert.Equal(1, weighted.Assign(AtAngle(63), Long)); // cos 36° = 0.81 from 27°; from 18° it would be cos 45° = 0.71.
    }

    [Fact]
    public void Clusterer_AShortPieceWithAnInBetweenScore_IsLabelledClosest_WithoutFoundingOrMovingASpeaker()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new(similarityThreshold: 0.8f, newSpeakerThreshold: 0.35f);
        clusterer.Assign(AtAngle(0), Long);

        Assert.Equal(1, clusterer.Assign(AtAngle(50), 1.0)); // cos 0.64, from 1 s: in between, so labelled closest.
        Assert.Equal(1, clusterer.SpeakerCount);
        Assert.Contains("Meeting speakers: 1.0 s piece, best 0.64 (Speaker 1): short, labelled closest, Speaker 1.", console.Text);
        // Had the short piece moved the centroid (towards 12.5°), 40° would join it at cos 0.89; it is still at 0° (cos 0.77).
        Assert.Equal(2, clusterer.Assign(AtAngle(40), SpeakerClusterer.MinimumNewSpeakerSeconds));
        Assert.Equal(3, clusterer.Assign(AtAngle(130), 1.0)); // Unlike everyone (cos 0 at best): new, however short.
        Assert.Equal(3, clusterer.SpeakerCount);
    }

    [Fact]
    public void Clusterer_Enroll_AlwaysStartsANewSpeaker_AndTheEndNeverMergesTwoTheServiceToldApart()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new() { ExpectedSpeakers = 1 };

        Assert.Equal(1, clusterer.Enroll(AtAngle(0), Long));
        Assert.Equal(2, clusterer.Enroll(AtAngle(5), Long)); // Sounds the same, but the service says it's someone else.
        Assert.Equal(2, clusterer.Classify(null, 0.3).Speaker); // A line too short to compare follows the last speaker.

        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2 }, clusterer.Regroup());
        Assert.Contains("Speaker 2 from the service's own labels.", console.Text);
    }

    [Fact]
    public void Clusterer_AVoiceCheckSpeakerMergedWithAServiceSpeaker_StaysApartFromTheServicesOthers()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new(similarityThreshold: 0.8f);
        clusterer.Assign(AtAngle(0), Long); // A local gap-fill piece: the voice check's own speaker.
        clusterer.Enroll(AtAngle(8), Long);
        clusterer.Enroll(AtAngle(20), Long);

        // Speaker 2 joins Speaker 1 (cos 8° 0.99); the merged speaker is then the service's, so it never takes Speaker 3 (cos 0.95).
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, clusterer.Regroup());
    }

    [Fact]
    public void Clusterer_Regroup_MergesSpeakersWhoseCentroidsConverged_AndRenumbersInOrderOfAppearance()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new(similarityThreshold: 0.8f);
        Assert.Equal([1, 2, 3, 2, 1], new[] { 0.0, 45, 120, 40, 20 }.Select(angle => clusterer.Assign(AtAngle(angle), Long)));

        // Speaker 1 ends at 10°, speaker 2 at 42.5°: cos 0.84, one person whose voice print was still settling.
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, clusterer.Regroup());
        Assert.Contains("Meeting speakers: Speaker 2 merged into Speaker 1 (centroids 0.84 alike).", console.Text);

        Assert.Empty(new SpeakerClusterer().Regroup());
        SpeakerClusterer alone = new();
        alone.Assign(AtAngle(0), Long);
        Assert.Equal(new Dictionary<int, int> { [1] = 1 }, alone.Regroup());
    }

    [Fact]
    public void Clusterer_Merge_TheUsersSamePerson_JoinsTheCentroids_SoTheirVoiceLandsOnTheKeptSpeaker_AndTheNumberIsNotReused()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        Assert.Equal(1, clusterer.Assign(AtAngle(0), Long));
        Assert.Equal(2, clusterer.Assign(AtAngle(55), Long)); // cos 0.57 from a long piece: founds a speaker.

        clusterer.Merge(2, 1);

        Assert.Equal(1, clusterer.SpeakerCount);
        Assert.Equal(1, clusterer.Assign(null, 0.3)); // The last speaker was 2: a short piece now follows the kept one.
        Assert.Equal(1, clusterer.Assign(AtAngle(55), Long)); // The centroid is at 27.5° now: cos 0.89.
        clusterer.ExpectedSpeakers = 2; // One speaker of two found: a clearly new voice still founds one...
        Assert.Equal(3, clusterer.Assign(AtAngle(180), Long)); // ...numbered past the merged one.
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, clusterer.Regroup());
        Assert.Contains("Meeting speakers: Speaker 2 merged into Speaker 1 by the user.", console.Text);
    }

    [Fact]
    public void Clusterer_Merge_KeepsAServiceSpeakerTheService_FollowsEarlierMerges_AndFoundsNumbersNotYetFounded()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        Assert.Equal(1, clusterer.Enroll(AtAngle(0), Long));
        Assert.Equal(2, clusterer.Assign(AtAngle(100), Long)); // The voice check's own speaker.
        Assert.Equal(3, clusterer.Enroll(AtAngle(95), Long));
        clusterer.Merge(1, 2); // Speaker 2 (now at 50°) is the service's: it never takes Speaker 3 at the end (cos 45° 0.71).
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, clusterer.Regroup());

        SpeakerClusterer shortPieces = new();
        Assert.Equal(1, shortPieces.Assign(null, 0.3)); // A first speaker heard only in short pieces: no voice print.
        shortPieces.Merge(1, 3); // Speakers 2 and 3 are founded without one too...
        shortPieces.Merge(3, 2); // ...and 1, merged into 3, follows 3 into 2.
        Assert.Equal(1, shortPieces.SpeakerCount);
        Assert.Equal(2, shortPieces.Assign(null, 0.3));
        Assert.Equal(4, shortPieces.Assign(AtAngle(0), Long)); // No voice print to compare with: a new speaker.
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 1, [4] = 2 }, shortPieces.Regroup());

        SpeakerClusterer intoUnfounded = new();
        Assert.Equal(1, intoUnfounded.Assign(AtAngle(0), Long));
        intoUnfounded.Merge(1, 2); // Speaker 2, founded by the merge, takes Speaker 1's voice.
        Assert.Equal(2, intoUnfounded.Assign(AtAngle(10), Long));
    }

    [Fact]
    public void Clusterer_Separate_FoundsTheUsersSomeoneElse_WhoTakesThatVoice_AndTheEndNeverMergesThemBack_EvenToReachTheCount()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        Assert.Equal(1, clusterer.Assign(AtAngle(0), Long));
        Assert.Equal(1, clusterer.Assign(AtAngle(30), Long)); // cos 0.87: joined, but the user says it was someone else.

        Assert.Equal(2, clusterer.Separate(AtAngle(30), Long, apartFrom: 1));
        Assert.Equal(2, clusterer.Assign(AtAngle(30), Long)); // 1.0 against Speaker 1's 0.97 (at 15°).
        Assert.Equal(3, clusterer.Enroll(AtAngle(22), Long));
        clusterer.ExpectedSpeakers = 1;

        // Speaker 3 joins Speaker 1 (cos 7°); Speakers 1 and 2 (cos 15°) stay two, whatever the count says.
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 1 }, clusterer.Regroup());
        Assert.Contains("Meeting speakers: a 3.0 s line of Speaker 1 is someone else (user): Speaker 2.", console.Text);
    }

    [Fact]
    public void Clusterer_Separate_StaysApartThroughALaterMerge_AndWorksWithoutAVoicePrint()
    {
        using ConsoleCapture console = new();
        SpeakerClusterer clusterer = new();
        Assert.Equal(1, clusterer.Assign(AtAngle(0), Long));
        Assert.Equal(2, clusterer.Separate(AtAngle(10), Long, apartFrom: 1));
        Assert.Equal(3, clusterer.Enroll(AtAngle(20), Long));
        clusterer.Merge(1, 3); // Speaker 3 (now at 10°, like Speaker 2) is the one Speaker 2 was told apart from.
        Assert.Equal(new Dictionary<int, int> { [1] = 2, [2] = 1, [3] = 2 }, clusterer.Regroup());

        SpeakerClusterer shortLine = new();
        Assert.Equal(1, shortLine.Assign(null, 0.3));
        Assert.Equal(2, shortLine.Separate(null, 0.3, apartFrom: 1));
        Assert.Equal(3, shortLine.Assign(AtAngle(0), Long));
        shortLine.ExpectedSpeakers = 1; // Too many, but speakers without a voice print can't be compared: none is merged.
        Assert.Equal(new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 }, shortLine.Regroup());
        Assert.Contains("a 0.3 s line of Speaker 1 is someone else (user): Speaker 2, no voice print.", console.Text);
    }

    [Fact]
    public void Clusterer_Clear_StartsANewMeeting()
    {
        SpeakerClusterer clusterer = new();
        clusterer.Assign(AtAngle(0), Long);
        clusterer.Assign(AtAngle(180), Long);
        clusterer.Clear();

        Assert.Equal(0, clusterer.SpeakerCount);
        Assert.Equal(1, clusterer.Assign(null, 0.3));
        Assert.Equal(1, clusterer.Assign(AtAngle(180), Long));
        Assert.Equal(1, clusterer.SpeakerCount);
    }

    // --- Fixtures --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// MeetingFixtures/campplus-reference.bin (145 KB), made 2 Dec 2026 by a throwaway Python script with kaldi-native-fbank 1.23.3,
    /// onnxruntime 1.32 and the real CAM++ model: 1.5 s of a deterministic voice-like signal (a vibrato 140 Hz tone with 11
    /// harmonics, a 2.5 Hz envelope, LCG noise), its 148×80 filterbank (3D-Speaker's options, samples in ±1), and the
    /// L2-normalised embedding of the mean-subtracted features. Layout: int32 sample, frame and embedding counts, then float32s.
    /// </summary>
    internal sealed record CampPlusReference(float[] Samples, float[] Features, float[] Embedding)
    {
        public static CampPlusReference Load([CallerFilePath] string testSourcePath = "")
        {
            using BinaryReader reader = new(File.OpenRead(Path.Combine(Path.GetDirectoryName(testSourcePath)!, "MeetingFixtures", "campplus-reference.bin")));
            int sampleCount = reader.ReadInt32(), frameCount = reader.ReadInt32(), embeddingLength = reader.ReadInt32();
            float[] Read(int count) => [.. Enumerable.Range(0, count).Select(_ => reader.ReadSingle())];
            return new CampPlusReference(Read(sampleCount), Read(frameCount * KaldiFbank.BinCount), Read(embeddingLength));
        }
    }

    /// <summary>ONNX protobuf written by hand (field numbers from onnx.proto), so no model is downloaded.</summary>
    private static class TinyOnnx
    {
        public static byte[] ReduceMaxOverFrames((string Key, string Value)[] metadata)
        {
            const int floatType = 1, intAttribute = 2, intsAttribute = 7;
            byte[] node = Message(1,
            [
                .. Text(1, "x"), .. Text(2, "embedding"), .. Text(4, "ReduceMax"),
                .. Message(5, [.. Text(1, "axes"), .. Varint(20, intsAttribute), .. Varint(8, 1)]),
                .. Message(5, [.. Text(1, "keepdims"), .. Varint(20, intAttribute), .. Varint(3, 0)]),
            ]);
            byte[] graph = [.. node, .. Text(2, "tiny-campplus"), .. Message(11, ValueInfo("x", floatType)), .. Message(12, ValueInfo("embedding", floatType))];
            return
            [
                .. Varint(1, 7), .. Message(8, Varint(2, 13)), .. Message(7, graph),
                .. metadata.SelectMany(entry => Message(14, [.. Text(1, entry.Key), .. Text(2, entry.Value)])),
            ];
        }

        private static byte[] ValueInfo(string name, int elementType) => [.. Text(1, name), .. Message(2, Message(1, Varint(1, elementType)))];

        private static byte[] Message(int field, byte[] content) => [.. VarintBytes((ulong)(field << 3 | 2)), .. VarintBytes((ulong)content.Length), .. content];

        private static byte[] Text(int field, string value) => Message(field, Encoding.UTF8.GetBytes(value));

        private static byte[] Varint(int field, long value) => [.. VarintBytes((ulong)(field << 3)), .. VarintBytes((ulong)value)];

        private static byte[] VarintBytes(ulong value)
        {
            List<byte> bytes = [];
            for (; value >= 0x80; value >>= 7) bytes.Add((byte)(value | 0x80));
            bytes.Add((byte)value);
            return [.. bytes];
        }
    }
}
