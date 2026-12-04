using System.Diagnostics;
using System.IO;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Windows.Media.SpeechSynthesis;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// The real CAM++ model (downloaded into the models folder on first run) on synthetic voices: Windows' installed English
/// voices and Kokoro's English voices. Opt-in, local, a few minutes; audio stays in memory:
/// <c>$env:CLICKY_SPEAKER_LIVE=1; dotnet test --filter Category=LiveSpeaker --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Category", "LiveSpeaker")]
public sealed class MeetingSpeakerLiveTests(ITestOutputHelper output)
{
    private static bool IsEnabled => Environment.GetEnvironmentVariable("CLICKY_SPEAKER_LIVE") == "1";

    private static readonly string[] Sentences =
    [
        "Thanks everyone for joining, let's get started with the quarterly numbers.",
        "I think the release can go out on Friday if the tests pass.",
        "Could you share your screen so we can all see the design?",
        "We spoke to the customer yesterday and they were happy with the change.",
        "The budget is tight this month, so let's keep the travel to a minimum.",
        "Sorry, I was on mute. I agree with what Sarah said about the timeline.",
        "Let me check with the team and get back to you by the end of the day.",
        "The new dashboard loads much faster now, about twice as fast as before.",
    ];

    [Fact]
    public async Task RealModel_MatchesThePythonReference_AndTimesEachPieceLength()
    {
        if (!IsEnabled) return;
        using SpeakerEmbedder embedder = await SpeakerEmbedder.LoadAsync(output.WriteLine, CancellationToken.None);
        MeetingSpeakerTests.CampPlusReference reference = MeetingSpeakerTests.CampPlusReference.Load();

        float[] features = KaldiFbank.Compute(reference.Samples, 1);
        float largestFeatureDifference = features.Zip(reference.Features, (actual, expected) => Math.Abs(actual - expected)).Max();
        float similarityToReference = SpeakerClusterer.Cosine(embedder.Embed(reference.Samples)!, reference.Embedding);
        output.WriteLine($"fbank largest difference {largestFeatureDifference:E2}; embedding cosine to Python {similarityToReference:F7}");
        Assert.True(similarityToReference > 0.9999f);

        foreach (int seconds in new[] { 2, 5, 15 })
        {
            float[] piece = [.. Enumerable.Range(0, seconds * 16000).Select(index => reference.Samples[index % reference.Samples.Length])];
            for (int warmUp = 0; warmUp < 2; warmUp++) embedder.Embed(piece);
            List<double> milliseconds = [];
            for (int run = 0; run < 10; run++)
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                embedder.Embed(piece);
                milliseconds.Add(stopwatch.Elapsed.TotalMilliseconds);
            }
            milliseconds.Sort();
            output.WriteLine($"Embed {seconds,2} s: median {milliseconds[5]:F1} ms, min {milliseconds[0]:F1}, max {milliseconds[^1]:F1}");
        }
    }

    /// <summary>Six voices that are clearly different people; a meeting of them must come out as exactly six speakers.</summary>
    private static readonly string[] DistinctVoices =
        ["Windows Microsoft David", "Windows Microsoft Hazel", "Kokoro am_adam", "Kokoro af_heart", "Kokoro bm_george", "Kokoro bf_emma"];

    private sealed record Clip(string Voice, int Sentence, float[] Embedding, float[] TelephoneEmbedding);

    [Fact]
    public async Task SameVoiceClipsClusterTogether_AndDifferentVoicesApart()
    {
        if (!IsEnabled) return;
        using SpeakerEmbedder embedder = await SpeakerEmbedder.LoadAsync(output.WriteLine, CancellationToken.None);
        List<Clip> clips = [];
        foreach ((string voice, float[][] sentences) in await SynthesizeAllVoicesAsync())
            for (int sentence = 0; sentence < sentences.Length; sentence++)
                clips.Add(new Clip(voice, sentence, embedder.Embed(sentences[sentence])!, embedder.Embed(Telephone(sentences[sentence], sentence))!));
        List<string> voices = [.. clips.Select(clip => clip.Voice).Distinct()];
        output.WriteLine($"{clips.Count} clips, {voices.Count} voices");

        List<float> same = [], different = [], sameAcrossTelephone = [];
        for (int first = 0; first < clips.Count; first++)
            for (int second = first + 1; second < clips.Count; second++)
            {
                bool isSameVoice = clips[first].Voice == clips[second].Voice;
                (isSameVoice ? same : different).Add(SpeakerClusterer.Cosine(clips[first].Embedding, clips[second].Embedding));
                if (isSameVoice) sameAcrossTelephone.Add(SpeakerClusterer.Cosine(clips[first].Embedding, clips[second].TelephoneEmbedding));
            }
        output.WriteLine($"same voice, pairs:              {Describe(same)}");
        output.WriteLine($"same voice, clean vs telephone: {Describe(sameAcrossTelephone)}");
        output.WriteLine($"different voice, pairs:         {Describe(different)}");
        output.WriteLine("most alike different voices (cosine of their means):");
        Dictionary<string, float[]> means = voices.ToDictionary(voice => voice, voice => Sum(clips.Where(clip => clip.Voice == voice).Select(clip => clip.Embedding)));
        foreach ((string first, string second, float similarity) in voices.SelectMany((first, index) => voices.Skip(index + 1)
                     .Select(second => (first, second, SpeakerClusterer.Cosine(means[first], means[second])))).OrderByDescending(pair => pair.Item3).Take(10))
            output.WriteLine($"  {similarity:F3}  {first} / {second}");

        // Simulated meetings: 2, 4 or 6 random voices take turns, each saying its 8 sentences, in a random order.
        Random random = new(20261202);
        List<(int Size, Clip[] Order)> meetings = [];
        foreach (int size in new[] { 2, 4, 6 })
            for (int meeting = 0; meeting < 300; meeting++)
            {
                string[] meetingVoices = [.. voices.OrderBy(_ => random.Next()).Take(size)];
                meetings.Add((size, [.. clips.Where(clip => meetingVoices.Contains(clip.Voice)).OrderBy(_ => random.Next())]));
            }
        foreach (float threshold in new[] { 0.45f, 0.5f, 0.55f, 0.6f, 0.65f, 0.7f, 0.75f })
        {
            string line = $"threshold {threshold:F2}: same pairs under {Percent(same, value => value < threshold)}, " +
                $"telephone same pairs under {Percent(sameAcrossTelephone, value => value < threshold)}, different pairs over {Percent(different, value => value >= threshold)}";
            foreach (bool telephone in new[] { false, true })
                foreach (int size in new[] { 2, 4, 6 })
                {
                    var results = meetings.Where(meeting => meeting.Size == size).Select(meeting =>
                    {
                        SpeakerClusterer clusterer = new(threshold);
                        int[] labels = [.. meeting.Order.Select(clip => clusterer.Assign(telephone ? clip.TelephoneEmbedding : clip.Embedding, SpeakerClusterer.MinimumNewSpeakerSeconds))];
                        string[] spokenBy = [.. meeting.Order.Select(clip => clip.Voice)];
                        return (Live: Accuracy(spokenBy, labels), Speakers: clusterer.SpeakerCount);
                    }).ToList();
                    line += $"\n    {(telephone ? "telephone" : "clean    ")} {size} voices: labels right {results.Average(result => result.Live):P1}, " +
                        $"meetings all right {results.Count(result => result.Live == 1) * 100.0 / results.Count:F0} %, " +
                        $"speakers found {results.Average(result => result.Speakers):F2}";
                }
            output.WriteLine(line);
        }

        // A fixed meeting of clearly different voices, taking turns: each must get its own number, every time.
        string[] distinctVoices = [.. DistinctVoices.Where(voices.Contains)];
        Assert.True(distinctVoices.Length >= 4, $"Only {distinctVoices.Length} of the voices are installed.");
        Clip[] turns = [.. clips.Where(clip => distinctVoices.Contains(clip.Voice)).OrderBy(clip => clip.Sentence).ThenBy(clip => Array.IndexOf(distinctVoices, clip.Voice))];
        SpeakerClusterer meetingOfDistinctVoices = new();
        int[] assigned = [.. turns.Select(clip => meetingOfDistinctVoices.Assign(clip.Embedding, SpeakerClusterer.MinimumNewSpeakerSeconds))];
        Assert.Equal(distinctVoices.Length, meetingOfDistinctVoices.SpeakerCount);
        Assert.Equal(1.0, Accuracy([.. turns.Select(clip => clip.Voice)], assigned));
    }

    private static string Percent(List<float> values, Func<float, bool> isCounted) => $"{values.Count(isCounted) * 100.0 / values.Count:F2} %";

    /// <summary>
    /// The share of utterances labelled right, after matching each speaker number to at most one voice (the pairs that share
    /// the most utterances first): a voice split over two numbers, or two voices under one number, loses the smaller part.
    /// </summary>
    private static double Accuracy(string[] spokenBy, int[] labels)
    {
        var overlaps = spokenBy.Zip(labels).GroupBy(pair => pair).Select(group => (Voice: group.Key.First, Label: group.Key.Second, Count: group.Count()))
            .OrderByDescending(overlap => overlap.Count);
        HashSet<string> matchedVoices = [];
        HashSet<int> matchedLabels = [];
        int right = 0;
        foreach (var overlap in overlaps)
        {
            if (matchedVoices.Contains(overlap.Voice) || matchedLabels.Contains(overlap.Label)) continue;
            matchedVoices.Add(overlap.Voice);
            matchedLabels.Add(overlap.Label);
            right += overlap.Count;
        }
        return right / (double)spokenBy.Length;
    }

    /// <summary>A phone-like copy: through 8 kHz sampling and back (no sound over 4 kHz), half as loud, with a little hiss.</summary>
    private static float[] Telephone(float[] samples16k, int seed)
    {
        float[] narrowband = To16k(new WdlResamplingSampleProvider(new ArraySampleProvider(samples16k, 16000), 8000));
        Random random = new(seed);
        return [.. narrowband.Select(sample => 0.5f * sample + 0.003f * (float)(random.NextDouble() - 0.5))];
    }

    private static float[] Sum(IEnumerable<float[]> embeddings)
    {
        float[]? sum = null;
        foreach (float[] embedding in embeddings)
        {
            sum ??= new float[embedding.Length];
            for (int index = 0; index < embedding.Length; index++) sum[index] += embedding[index];
        }
        return sum!;
    }

    private static string Describe(List<float> values)
    {
        List<float> sorted = [.. values.Order()];
        float At(double fraction) => sorted[(int)Math.Round(fraction * (sorted.Count - 1))];
        return $"n {sorted.Count}, min {sorted[0]:F3}, p1 {At(0.01):F3}, p5 {At(0.05):F3}, median {At(0.5):F3}, p95 {At(0.95):F3}, p99 {At(0.99):F3}, max {sorted[^1]:F3}";
    }

    // --- Synthetic voices, kept in memory only ---------------------------------------------------------------------------

    private async Task<List<(string Voice, float[][] Sentences)>> SynthesizeAllVoicesAsync()
    {
        List<(string Voice, float[][] Sentences)> voices = [];
        foreach (VoiceInformation voice in SpeechSynthesizer.AllVoices.Where(voice => voice.Language.StartsWith("en", StringComparison.Ordinal)))
        {
            using SpeechSynthesizer synthesizer = new() { Voice = voice };
            List<float[]> sentences = [];
            foreach (string sentence in Sentences)
            {
                using SpeechSynthesisStream stream = await synthesizer.SynthesizeTextToStreamAsync(sentence);
                MemoryStream wave = new();
                await stream.AsStreamForRead().CopyToAsync(wave);
                wave.Position = 0;
                using WaveFileReader reader = new(wave);
                sentences.Add(To16k(reader.ToSampleProvider()));
            }
            voices.Add(("Windows " + voice.DisplayName, [.. sentences]));
        }

        string kokoroModelPath = Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx");
        if (!File.Exists(kokoroModelPath)) output.WriteLine($"No {kokoroModelPath}: Windows voices only.");
        else
        {
            using KokoroModel kokoro = new(kokoroModelPath, new SessionOptions { InterOpNumThreads = 1 });
            foreach (string voiceName in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "voices"), "*.npy")
                         .Select(path => Path.GetFileNameWithoutExtension(path)).Where(name => name[0] is 'a' or 'b'))
            {
                KokoroVoice voice = KokoroVoiceManager.GetVoice(voiceName);
                string langCode = KokoroLangCodeHelper.GetLangCode(voice);
                voices.Add(("Kokoro " + voiceName, [.. Sentences.Select(sentence =>
                    To16k(new ArraySampleProvider(kokoro.Infer(Tokenizer.Tokenize(sentence, langCode), voice.Features), 24000)))]));
            }
        }
        return voices;
    }

    private static float[] To16k(ISampleProvider source)
    {
        ISampleProvider mono = source.WaveFormat.Channels == 1 ? source : new StereoToMonoSampleProvider(source);
        WdlResamplingSampleProvider resampled = new(mono, 16000);
        List<float> samples = [];
        float[] buffer = new float[16000];
        int read;
        while ((read = resampled.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.AsSpan(0, read));
        return [.. samples];
    }

    private sealed class ArraySampleProvider(float[] samples, int sampleRate) : ISampleProvider
    {
        private int position;

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            int read = Math.Min(count, samples.Length - position);
            Array.Copy(samples, position, buffer, offset, read);
            position += read;
            return read;
        }
    }
}
