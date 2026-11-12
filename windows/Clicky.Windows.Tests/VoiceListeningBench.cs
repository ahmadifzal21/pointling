using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Channels;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Listening comparison, opt-in (CLICKY_LISTENING_BENCH=1; local Kokoro only, ~5 min): the same texts through the real speaker
/// (KokoroLocalSpeaker: its chunking, pauses, waiting-phrase queue and line starts) for each voice configuration, recorded by
/// a sound card stand-in that plays in real time, so a chunk that isn't ready in time is heard as silence, as in the app.
/// Writes bench/results/listening-*-{config}-{replies|transitions}.wav and a report of the technical measurements only.
/// English only: Clicky transcribes English (Whisper "en", Foundry's English model) and ships English Kokoro voices.
/// </summary>
[Collection(KokoroVoices.Collection)]
public sealed class VoiceListeningBench
{
    private sealed record Sample(string Name, (double AtMs, string Line)[] Lines);

    /// <summary>The same text for every configuration. Answer lines come in bursts, as the CLIs send them.</summary>
    private static readonly Sample[] Replies =
    [
        new("short reply", [(0, "on your taskbar, the start button is the Windows logo.")]),
        new("longer explanation", [(0, "in Excel, a pivot table sums your data by category."),
            (0, "select your table, then pick insert, and choose pivot table."), (0, "drag the region field to rows, and the sales field to values.")]),
        new("question", [(0, "do you want me to open the display settings for you?")]),
        new("numbers", [(0, "the total is $1,249.50, about 12.5% more than on March 3rd.")]),
        new("abbreviations", [(0, "e.g. the U.S. version of Word saves to OneDrive at 10:30 a.m. by default.")])
    ];

    /// <summary>From the key release: a slow answer whose first line arrives 2.4 s in; the waiting phrase is due at 2.0 s.</summary>
    private static readonly Sample[] Transitions =
    [
        new("silent wait (baseline)", [(2400, "on your taskbar, the start button is the Windows logo.")]),
        new("\"One moment.\"", [(2000, "One moment."), (2400, "on your taskbar, the start button is the Windows logo.")]),
        new("\"Let me check.\"", [(2000, "Let me check."), (2400, "on your taskbar, the start button is the Windows logo.")])
    ];

    /// <param name="V11Model">The Kokoro v1.1-zh model file to load instead of the app's v1.0, for its voices.</param>
    private sealed record Configuration(string Name, VoiceSettings Settings, string? V11Model = null);

    private static readonly Configuration[] SettingsConfigurations =
    [
        new("baseline", new VoiceSettings()), // Today's defaults: the rollback configuration.
        new("clause", new VoiceSettings { KokoroFirstChunk = KokoroFirstChunk.Clause }),
        new("clause-0.95", new VoiceSettings { KokoroFirstChunk = KokoroFirstChunk.Clause, KokoroSpeed = 0.95 })
    ];

    /// <summary>
    /// CLICKY_LISTENING_BENCH=models: today's voice against Kokoro v1.1-zh's English voices, all on today's settings.
    /// CLICKY_KOKORO_V11_DIR holds v1.1's model.onnx and af_maple/af_sol/bf_vale.bin (onnx-community, revision 6cc0f0d).
    /// </summary>
    private static Configuration[] ModelConfigurations()
    {
        string v11Folder = Environment.GetEnvironmentVariable("CLICKY_KOKORO_V11_DIR")
            ?? throw new InvalidOperationException("Set CLICKY_KOKORO_V11_DIR to the folder with v1.1's model.onnx and voices.");
        string[] v11Voices = ["af_maple", "af_sol", "bf_vale"];
        // The speaker finds voices by name in the voices folder beside the exe, as .npy: put v1.1's there for this run.
        foreach (string voiceName in v11Voices)
            KokoroV11Zh.ReadVoice(Path.Combine(v11Folder, $"{voiceName}.bin")).Export(Path.Combine(AppContext.BaseDirectory, "voices", $"{voiceName}.npy"));
        return [new("v1.0-af_heart (today)", new VoiceSettings()),
            .. v11Voices.Select(voiceName => new Configuration($"v1.1-{voiceName}", new VoiceSettings { KokoroVoice = voiceName },
                Path.Combine(v11Folder, "model.onnx")))];
    }

    private static readonly string ResultsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "results"));

    [Fact]
    public async Task RecordEveryConfiguration()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LISTENING_BENCH") is not { Length: > 0 } benchSet) return;
        Configuration[] configurations = benchSet == "models" ? ModelConfigurations() : SettingsConfigurations;
        Directory.CreateDirectory(ResultsFolder);
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmm}";
        StringBuilder report = new($"# Listening comparison {DateTime.Now:yyyy-MM-dd HH:mm}\n\n");
        report.AppendLine("Technical measurements only; how it sounds is for the listener. Kokoro-82M fp32 on the CPU, run in the " +
                          "test host (about 1.4x slower than the app, so times and stalls are pessimistic). TTFA = first answer audio after its " +
                          "first line arrived. Silences = quiet stretches of 150 ms or more after the first sound (intended: 0.25 s after a comma, " +
                          "0.65 s after a sentence, 0.5 s after a waiting phrase; anything longer is the next chunk not being ready).").AppendLine();
        foreach ((string configName, VoiceSettings settings, string? v11Model) in configurations)
        {
            report.AppendLine($"## {configName}: voice {settings.KokoroVoice}, model {(v11Model is null ? "v1.0 (app)" : "v1.1-zh fp32")}, " +
                              $"speed {settings.KokoroSpeed}, first chunk {settings.KokoroFirstChunk}").AppendLine();
            report.AppendLine("| Sample | TTFA ms | Answer starts (from release) | Length s | Silences ≥ 150 ms (s) |").AppendLine("|---|---|---|---|---|");
            RealtimeRecordingPlayer recorder = new();
            using KokoroLocalSpeaker speaker = await CreateSpeakerAsync(recorder, settings, v11Model);
            // CLICKY_LISTENING_TEXT: just that one line per configuration, instead of the standard set.
            (string, Sample[])[] sampleSets = Environment.GetEnvironmentVariable("CLICKY_LISTENING_TEXT") is { Length: > 0 } oneLine
                ? [("line", [new Sample("line", [(0, oneLine)])])]
                : [("replies", Replies), ("transitions", Transitions)];
            foreach ((string fileKind, Sample[] samples) in sampleSets)
            {
                List<float> file = [];
                foreach (Sample sample in samples)
                {
                    (float[] audio, double ttfaMs, double answerStartMs) = await RecordAsync(speaker, recorder, sample);
                    file.AddRange(audio);
                    file.AddRange(new float[24000 * 3 / 2]);
                    string silences = string.Join(", ", QuietStretches(audio, fromSample: (int)(24 * (sample.Lines[0].AtMs + 1))).Select(stretch => $"{stretch:0.00}"));
                    report.AppendLine($"| {sample.Name} | {ttfaMs:F0} | {answerStartMs / 1000:F2} s | {audio.Length / 24000.0:F1} | {silences} |");
                }
                SaveWav([.. file], Path.Combine(ResultsFolder, $"listening-{stamp}-{configName}-{fileKind}.wav"));
            }
            report.AppendLine();
        }
        File.WriteAllText(Path.Combine(ResultsFolder, $"listening-{stamp}.md"), report.ToString());
        Console.WriteLine(report);
    }

    private static async Task<KokoroLocalSpeaker> CreateSpeakerAsync(RealtimeRecordingPlayer recorder, VoiceSettings settings, string? v11Model)
    {
        string modelPath = v11Model ?? Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx");
        KokoroLocalSpeaker speaker = new((_, _) => Task.FromResult(modelPath), v11Model is null ? KokoroInference.Load : KokoroV11Zh.Load, () => recorder,
            new KokoroLocalSpeakerTests.RecordingFallbackSpeaker()) { PrerenderedLines = SpokenFillers.Phrases };
        TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        speaker.StatusChanged += status => { if (status == "Voice model ready.") ready.TrySetResult(); };
        speaker.Prepare(settings);
        await ready.Task.WaitAsync(TimeSpan.FromMinutes(2));
        return speaker;
    }

    /// <summary>
    /// Plays one sample as a turn does: the speaker starts with the first line written (ReplyPlayback), later lines join its
    /// queue when they "arrive". Returns the audio aligned to the release, the TTFA of the first answer line, and when it began.
    /// </summary>
    private static async Task<(float[] Audio, double TtfaMs, double AnswerStartMs)> RecordAsync(KokoroLocalSpeaker speaker, RealtimeRecordingPlayer recorder, Sample sample)
    {
        Channel<SpokenLine> lines = Channel.CreateUnbounded<SpokenLine>();
        Stopwatch release = Stopwatch.StartNew();
        double answerArrivedMs = sample.Lines.First(line => !SpokenFillers.Phrases.Contains(line.Line)).AtMs;
        double answerStartedMs = double.NaN;
        recorder.Clock = release;
        Task? speech = null;
        foreach ((double atMs, string text) in sample.Lines)
        {
            double waitMs = atMs - release.Elapsed.TotalMilliseconds;
            if (waitMs > 0) await Task.Delay(TimeSpan.FromMilliseconds(waitMs));
            bool isAnswer = !SpokenFillers.Phrases.Contains(text);
            lines.Writer.TryWrite(new SpokenLine(text, isAnswer && double.IsNaN(answerStartedMs)
                ? () => { if (double.IsNaN(answerStartedMs)) answerStartedMs = release.Elapsed.TotalMilliseconds; } : null));
            speech ??= speaker.SpeakLinesAsync(lines.Reader, CancellationToken.None);
        }
        lines.Writer.TryComplete();
        await speech!.WaitAsync(TimeSpan.FromMinutes(1));
        float[] audio = recorder.TakeRecording();
        int firstSound = Array.FindIndex(audio, value => Math.Abs(value) > 0.01f);
        int lastSound = Array.FindLastIndex(audio, value => Math.Abs(value) > 0.01f);
        audio = lastSound > 0 ? audio[..Math.Min(audio.Length, lastSound + 4800)] : audio;
        // The answer's own first audio: its line start fires as playback reaches its first queued sample.
        double answerAudioMs = double.IsNaN(answerStartedMs) ? firstSound / 24.0 : answerStartedMs;
        return (audio, answerAudioMs - answerArrivedMs, answerAudioMs);
    }

    /// <summary>Lengths in seconds of the quiet stretches (≥ 150 ms below −40 dBFS) between sounds, from <paramref name="fromSample"/>.</summary>
    private static IEnumerable<double> QuietStretches(float[] audio, int fromSample)
    {
        const int Window = 240; // 10 ms
        int quietWindows = 0;
        bool heardSound = false;
        for (int start = Math.Max(0, fromSample); start + Window <= audio.Length; start += Window)
        {
            double rms = Math.Sqrt(audio.AsSpan(start, Window).ToArray().Average(value => value * value));
            if (rms > 0.01)
            {
                if (heardSound && quietWindows >= 15) yield return quietWindows / 100.0;
                heardSound = true;
                quietWindows = 0;
            }
            else if (heardSound) quietWindows++;
        }
    }

    private static void SaveWav(float[] samples, string path)
    {
        using WaveFileWriter writer = new(path, WaveFormat.CreateIeeeFloatWaveFormat(24000, 1));
        writer.WriteSamples(samples, 0, samples.Length);
    }

    /// <summary>
    /// Stands in for the sound card at real-time pace: from Play, it reads as much audio as has had time to play (10 ms steps),
    /// so a chunk that isn't queued in time becomes silence, as on a real device. The recording is aligned to <see cref="Clock"/>.
    /// </summary>
    private sealed class RealtimeRecordingPlayer : IWavePlayer
    {
        private readonly object gate = new();
        private readonly List<float> recording = [];
        private IWaveProvider? source;
        private volatile bool isPlaying;
        private Task playing = Task.CompletedTask;

        public Stopwatch Clock { get; set; } = Stopwatch.StartNew();
        public PlaybackState PlaybackState => isPlaying ? PlaybackState.Playing : PlaybackState.Stopped;
        public float Volume { get; set; } = 1;
        public WaveFormat OutputWaveFormat => source!.WaveFormat;
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) => source = waveProvider;

        public void Play()
        {
            if (isPlaying) return;
            isPlaying = true;
            double startedAtMs = Clock.Elapsed.TotalMilliseconds;
            lock (gate)
                if (recording.Count == 0) recording.AddRange(new float[(int)(startedAtMs * 24)]); // Silence from the release.
            playing = Task.Run(() =>
            {
                WaveFormat format = source!.WaveFormat;
                Stopwatch played = Stopwatch.StartNew();
                long bytesRead = 0;
                byte[] buffer = new byte[format.AverageBytesPerSecond];
                while (isPlaying)
                {
                    long due = (long)(played.Elapsed.TotalSeconds * format.AverageBytesPerSecond) / format.BlockAlign * format.BlockAlign;
                    int count = (int)Math.Min(buffer.Length, due - bytesRead);
                    if (count > 0)
                    {
                        int read = source.Read(buffer, 0, count);
                        bytesRead += read;
                        lock (gate) recording.AddRange(ToFloats(buffer, read, format));
                    }
                    Thread.Sleep(10);
                }
            });
        }

        public void Stop()
        {
            isPlaying = false;
            playing.Wait();
        }

        public void Pause() => Stop();
        public void Dispose() => Stop();

        public float[] TakeRecording()
        {
            lock (gate)
            {
                float[] taken = [.. recording];
                recording.Clear();
                return taken;
            }
        }

        private static IEnumerable<float> ToFloats(byte[] buffer, int count, WaveFormat format) => format.Encoding == WaveFormatEncoding.IeeeFloat
            ? Enumerable.Range(0, count / 4).Select(index => BitConverter.ToSingle(buffer, index * 4))
            : Enumerable.Range(0, count / 2).Select(index => BitConverter.ToInt16(buffer, index * 2) / 32768f);
    }
}
