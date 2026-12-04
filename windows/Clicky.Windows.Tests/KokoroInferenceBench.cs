using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Clicky.Windows.Voice;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Kokoro first-sound plan, step A. Opt-in (CLICKY_KOKORO_BENCH=1; local, no model calls, about 15 min): how long one Kokoro
/// inference takes on Clicky-style first chunks, per model file (the app's fp32, and kokoro-v1.0.fp16.onnx when it is in
/// %LOCALAPPDATA%\Clicky\models) and ONNX Runtime thread setting. Each cell: a fresh session, 3 warm-up runs, 30 timed runs.
/// Also profiles the baseline (slowest node types) and saves one WAV per model for a listening check.
/// Writes windows/bench/results/kokoro-*.md (and .wav).
/// </summary>
public sealed class KokoroInferenceBench
{
    private const int WarmUpRuns = 3, TimedRuns = 30;

    private static readonly string[] FirstChunks =
    [
        "It's right there.",
        "Click the Save button at the top.",
        "Click the blue Save button in the top right corner.",
        "Open the File menu, then choose Save As and pick a folder for the copy."
    ];

    private const string ListeningSentence = "Click the blue Save button in the top right corner, then pick a folder.";

    private sealed record ThreadSetting(string Name, Func<SessionOptions?> CreateOptions);

    private static readonly ThreadSetting[] ThreadSettings =
    [
        new("today (KokoroSharp 8/8)", () => null),
        new("intra 0 (ORT default)", () => new SessionOptions { InterOpNumThreads = 1 }),
        new("intra 2", () => new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 }),
        new("intra 4", () => new SessionOptions { IntraOpNumThreads = 4, InterOpNumThreads = 1 }),
        new("intra 6", () => new SessionOptions { IntraOpNumThreads = 6, InterOpNumThreads = 1 }),
        new("intra 8", () => new SessionOptions { IntraOpNumThreads = 8, InterOpNumThreads = 1 })
    ];

    private static readonly string ResultsFolder =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bench", "results"));

    [Fact]
    public void MeasureKokoroInferenceSpeed()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_BENCH") is not { Length: > 0 }) return;
        string fp32Model = Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx");
        string fp16Model = Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.fp16.onnx");
        Assert.True(File.Exists(fp32Model), $"Missing {fp32Model}: start Pointling once to download it.");
        KokoroVoice voice = KokoroVoiceManager.GetVoice("af_heart");
        string langCode = KokoroLangCodeHelper.GetLangCode(voice);
        int[][] chunkTokens = FirstChunks.Select(text => Tokenizer.Tokenize(text, langCode)).ToArray();
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmm}";
        Directory.CreateDirectory(ResultsFolder);

        StringBuilder report = new();
        report.AppendLine($"# Kokoro inference bench {DateTime.Now:yyyy-MM-dd HH:mm}").AppendLine();
        report.AppendLine($"{Environment.ProcessorCount} logical processors, power: {PowerLine()}. Voice af_heart. " +
                          $"Each cell: fresh session, {WarmUpRuns} warm-up runs, {TimedRuns} timed runs; ms of one Infer call.").AppendLine();
        report.AppendLine("Inputs: " + string.Join("; ", FirstChunks.Select((text, index) => $"{chunkTokens[index].Length} tokens \"{text}\""))).AppendLine();

        List<(string Name, string Path)> models = [("fp32", fp32Model)];
        string fp16Note = !File.Exists(fp16Model) ? "fp16 model not found: skipped." : InputSignatureMismatch(fp32Model, fp16Model);
        if (fp16Note.Length == 0) models.Add(("fp16", fp16Model)); else report.AppendLine(fp16Note).AppendLine();

        report.Append("| Model | Threads |");
        foreach (int[] tokens in chunkTokens) report.Append($" {tokens.Length} tok median / p90 / max |");
        report.AppendLine().AppendLine("|---|---|" + string.Concat(Enumerable.Repeat("---|", chunkTokens.Length)));
        foreach ((string modelName, string modelPath) in models)
        {
            foreach (ThreadSetting setting in ThreadSettings)
            {
                GC.Collect();
                using KokoroModel model = new(modelPath, setting.CreateOptions());
                report.Append($"| {modelName} | {setting.Name} |");
                foreach (int[] tokens in chunkTokens)
                {
                    for (int run = 0; run < WarmUpRuns; run++) model.Infer(tokens, voice.Features);
                    List<double> runMs = [];
                    for (int run = 0; run < TimedRuns; run++)
                    {
                        long start = Stopwatch.GetTimestamp();
                        model.Infer(tokens, voice.Features);
                        runMs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                    runMs.Sort();
                    report.Append($" {runMs[runMs.Count / 2]:F0} / {runMs[(int)(runMs.Count * 0.9)]:F0} / {runMs[^1]:F0} |");
                }
                report.AppendLine();
                Console.WriteLine($"{modelName} {setting.Name} done");
            }

            using KokoroModel listeningModel = new(modelPath);
            SaveWav(listeningModel.Infer(Tokenizer.Tokenize(ListeningSentence, langCode), voice.Features),
                Path.Combine(ResultsFolder, $"kokoro-{stamp}-{modelName}.wav"));
        }

        report.AppendLine().AppendLine(ProfileBaseline(fp32Model, chunkTokens[2], voice));
        string resultsFile = Path.Combine(ResultsFolder, $"kokoro-{stamp}.md");
        File.WriteAllText(resultsFile, report.ToString());
        Console.WriteLine(report);
        Console.WriteLine($"Bench results: {resultsFile}");
    }

    /// <summary>
    /// As the app runs it: one inference after a quiet pause (2 s), today's threads and ORT's default alternating run by run so
    /// clock and heat drift hit both equally. Opt-in with CLICKY_KOKORO_IDLE_BENCH=1 (about 5 min). Appends to bench/results/kokoro-idle-*.md.
    /// </summary>
    [Fact]
    public void CompareThreadSettingsWhenIdle()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_IDLE_BENCH") is not { Length: > 0 }) return;
        string modelPath = Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx");
        KokoroVoice voice = KokoroVoiceManager.GetVoice("af_heart");
        int[][] chunkTokens = FirstChunks.Take(3).Select(text => Tokenizer.Tokenize(text, KokoroLangCodeHelper.GetLangCode(voice))).ToArray();
        (string Name, KokoroModel Model)[] settings =
        [
            ("today (KokoroSharp 8/8)", new KokoroModel(modelPath)),
            ("intra 0 (ORT default)", new KokoroModel(modelPath, new SessionOptions { InterOpNumThreads = 1 }))
        ];
        Dictionary<(string, int), List<double>> runMs = [];
        foreach ((string _, KokoroModel model) in settings)
            foreach (int[] tokens in chunkTokens) model.Infer(tokens, voice.Features);
        for (int round = 0; round < 15; round++)
            foreach (int[] tokens in chunkTokens)
                foreach ((string name, KokoroModel model) in settings)
                {
                    Thread.Sleep(2000);
                    long start = Stopwatch.GetTimestamp();
                    model.Infer(tokens, voice.Features);
                    double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    (runMs.TryGetValue((name, tokens.Length), out List<double>? list) ? list : runMs[(name, tokens.Length)] = []).Add(elapsedMs);
                }
        foreach ((string _, KokoroModel model) in settings) model.Dispose();

        StringBuilder report = new($"# Kokoro idle A/B {DateTime.Now:yyyy-MM-dd HH:mm}\n\nPower: {PowerLine()}. fp32, af_heart; " +
                                   "one Infer after a 2 s pause, settings alternating, 15 runs each.\n\n| Threads |");
        foreach (int[] tokens in chunkTokens) report.Append($" {tokens.Length} tok median / p90 / max |");
        report.AppendLine().AppendLine("|---|" + string.Concat(Enumerable.Repeat("---|", chunkTokens.Length)));
        foreach ((string name, KokoroModel _) in settings)
        {
            report.Append($"| {name} |");
            foreach (int[] tokens in chunkTokens)
            {
                List<double> sorted = [.. runMs[(name, tokens.Length)].Order()];
                report.Append($" {sorted[sorted.Count / 2]:F0} / {sorted[(int)(sorted.Count * 0.9)]:F0} / {sorted[^1]:F0} |");
            }
            report.AppendLine();
        }
        Directory.CreateDirectory(ResultsFolder);
        File.WriteAllText(Path.Combine(ResultsFolder, $"kokoro-idle-{DateTime.Now:yyyyMMdd-HHmm}.md"), report.ToString());
        Console.WriteLine(report);
    }

    /// <summary>
    /// #48: ORT spin-waiting on against off, through the app's own loader, for the v1.0 model (af_heart) and the v1.1 one
    /// (af_sol, when downloaded). Sound check first: 10 fixed lines rendered both ways, the largest sample difference (≤ 1e-4
    /// means the voice is unchanged). Then one first-sized chunk with 0, 6 and 12 busy threads: 2 warm-ups, then 7 runs per
    /// setting, alternating, 300 ms apart so one session's spinning has stopped before the other runs. Opt-in with
    /// CLICKY_KOKORO_SPIN_BENCH=1 (about 6 min). Writes bench/results/kokoro-spin-*.md.
    /// </summary>
    [Fact]
    public void CompareSpinWaitingUnderLoad()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_SPIN_BENCH") is not { Length: > 0 }) return;
        string[] soundLines =
        [
            "It's right there.", "Click the Save button at the top.", "Open the File menu, then choose Save As.",
            "That's the settings gear, in the top right corner.", "Sure, one moment.", "The total comes to $1249.50.",
            "Press Control and C to copy it.", "You'll find it under View, then Zoom.", "No, that one's the trash can.",
            "Drag the slider to the left to make it quieter."
        ];
        const string timedLine = "Click the blue Save button in the top right corner.";
        List<(string Model, string Path, KokoroVoice Voice)> models =
            [("v1.0", Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx"), KokoroVoiceManager.GetVoice("af_heart"))];
        string v11Model = Path.Combine(KokoroV11Zh.FolderPath, "model.onnx");
        if (File.Exists(v11Model) && File.Exists(KokoroV11Zh.VoiceFilePath("af_sol")))
            models.Add(("v1.1", v11Model, KokoroV11Zh.ReadVoice(KokoroV11Zh.VoiceFilePath("af_sol"))));

        StringBuilder report = new($"# Kokoro spin-waiting A/B {DateTime.Now:yyyy-MM-dd HH:mm}\n\n{Environment.ProcessorCount} logical processors, " +
                                   $"power: {PowerLine()}. ms of one synthesis of \"{timedLine}\"; median / max of 7 per cell.\n\n" +
                                   "| Model | Voice | Max sample diff, 10 lines | Busy threads | Spin on | Spin off | On ÷ off |\n|---|---|---|---|---|---|---|\n");
        foreach ((string modelName, string modelPath, KokoroVoice voice) in models)
        {
            string langCode = KokoroLangCodeHelper.GetLangCode(voice);
            KokoroInference spinOn = KokoroLocalSpeaker.LoadModelFile(modelPath, spinning: true);
            KokoroInference spinOff = KokoroLocalSpeaker.LoadModelFile(modelPath, spinning: false);
            try
            {
                double maxDiff = 0;
                foreach (string line in soundLines)
                {
                    int[] lineTokens = Tokenizer.Tokenize(KokoroLocalSpeaker.PrepareForSpeech(line, voice.Name), langCode);
                    float[] on = spinOn.Synthesize(lineTokens, voice.Features, 1f), off = spinOff.Synthesize(lineTokens, voice.Features, 1f);
                    maxDiff = on.Length != off.Length ? double.PositiveInfinity : Math.Max(maxDiff, on.Zip(off, (a, b) => Math.Abs(a - b)).Max());
                }

                int[] tokens = Tokenizer.Tokenize(timedLine, langCode);
                foreach (int busyThreadCount in new[] { 0, 6, 12 })
                {
                    using CancellationTokenSource stopBusy = new();
                    Thread[] busyThreads = [.. Enumerable.Range(0, busyThreadCount).Select(_ => new Thread(() =>
                    {
                        double value = 1;
                        while (!stopBusy.IsCancellationRequested) value = Math.Sqrt(value + 1);
                    }) { IsBackground = true })];
                    foreach (Thread busyThread in busyThreads) busyThread.Start();
                    List<double> onMs = [], offMs = [];
                    for (int run = 0; run < 9; run++)
                        foreach ((KokoroInference inference, List<double> times) in new[] { (spinOn, onMs), (spinOff, offMs) })
                        {
                            Thread.Sleep(300);
                            long start = Stopwatch.GetTimestamp();
                            inference.Synthesize(tokens, voice.Features, 1f);
                            if (run >= 2) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        }
                    stopBusy.Cancel();
                    foreach (Thread busyThread in busyThreads) busyThread.Join();
                    onMs.Sort();
                    offMs.Sort();
                    report.AppendLine($"| {modelName} ({tokens.Length} tok) | {voice.Name} | {maxDiff:G3} | {busyThreadCount} | {onMs[3]:F0} / {onMs[^1]:F0} | " +
                                      $"{offMs[3]:F0} / {offMs[^1]:F0} | {onMs[3] / offMs[3]:F2} |");
                    Console.WriteLine($"{modelName} busy {busyThreadCount} done");
                }
            }
            finally
            {
                spinOn.Release();
                spinOff.Release();
            }
        }
        Directory.CreateDirectory(ResultsFolder);
        string resultsFile = Path.Combine(ResultsFolder, $"kokoro-spin-{DateTime.Now:yyyyMMdd-HHmm}.md");
        File.WriteAllText(resultsFile, report.ToString());
        Console.WriteLine(report);
        Console.WriteLine($"Bench results: {resultsFile}");
    }

    /// <summary>
    /// Kokoro first-sound plan, item 1: the first chunk capped at 30 (today), 20 or 15 tokens. Per cap and line: how the line is
    /// split, the first chunk's synthesis time (median of 5, the app's thread setting), and a WAV of the whole line as the app
    /// plays it (chunks back to back, KokoroSharp's pause after punctuation) for a listening check. Opt-in with
    /// CLICKY_KOKORO_CHUNK_BENCH=1 (about 1 min). Writes bench/results/kokoro-chunks-*.md and .wav.
    /// </summary>
    [Fact]
    public void CompareFirstChunkCaps()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_CHUNK_BENCH") is not { Length: > 0 }) return;
        string[] lines =
        [
            "the Windows start button is at the bottom, in the taskbar.",
            "click the X at the top right corner of the window.",
            "this is VS Code, with your heyclicky project open."
        ];
        KokoroVoice voice = KokoroVoiceManager.GetVoice("af_heart");
        using KokoroModel model = new(Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx"), new SessionOptions { InterOpNumThreads = 1 });
        PauseAfterSegmentStrategy pauses = new();
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmm}";
        Directory.CreateDirectory(ResultsFolder);
        StringBuilder report = new($"# Kokoro first-chunk caps {DateTime.Now:yyyy-MM-dd HH:mm}\n\nPower: {PowerLine()}. First-chunk synth: median of 5 " +
                                   "after a warm-up, one session with the app's threads. Chunks shown as phonemes; | marks a cut.\n\n");
        report.AppendLine("| Line | Cap | Chunks (tokens) | First chunk synth ms | Mid-line stall ms | Split | WAV |").AppendLine("|---|---|---|---|---|---|---|");
        model.Infer(Tokenizer.Tokenize("Warming up the voice.", KokoroLangCodeHelper.GetLangCode(voice)), voice.Features);
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            int[] tokens = Tokenizer.Tokenize(lines[lineIndex], KokoroLangCodeHelper.GetLangCode(voice));
            foreach (int cap in new[] { 30, 20, 15 })
            {
                List<int[]> chunks = SegmentationSystem.SplitToSegments(tokens, new DefaultSegmentationConfig { MaxFirstSegmentLength = cap });
                List<double> firstChunkMs = [];
                for (int run = 0; run < 5; run++)
                {
                    long start = Stopwatch.GetTimestamp();
                    model.Infer(chunks[0], voice.Features);
                    firstChunkMs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                // Replays the app's timeline: chunk k is ready once chunks 0..k are synthesized one after another; playback starts
                // when chunk 0 is ready, and if a chunk isn't ready when the audio before it ends, the app plays silence (a stall).
                List<float> lineSamples = [];
                double readyAtMs = 0, audioEndMs = double.NaN, stallMs = 0;
                foreach (int[] chunk in chunks)
                {
                    long start = Stopwatch.GetTimestamp();
                    float[] samples = KokoroPlayback.PostProcessSamples(model.Infer(chunk, voice.Features));
                    readyAtMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    int pauseSamples = chunk.Length > 0 && Tokenizer.PunctuationTokens.Contains(chunk[^1])
                        ? (int)(24000 * pauses[Tokenizer.TokenToChar[chunk[^1]]]) : 0;
                    if (double.IsNaN(audioEndMs)) audioEndMs = readyAtMs;
                    else if (readyAtMs > audioEndMs) { stallMs += readyAtMs - audioEndMs; audioEndMs = readyAtMs; }
                    audioEndMs += (samples.Length + pauseSamples) / 24.0;
                    lineSamples.AddRange(samples);
                    lineSamples.AddRange(new float[pauseSamples]);
                }
                string wav = $"kokoro-chunks-{stamp}-line{lineIndex + 1}-cap{cap}.wav";
                SaveWav([.. lineSamples], Path.Combine(ResultsFolder, wav));
                string split = string.Join(" | ", chunks.Select(chunk => new string(chunk.Select(token => Tokenizer.TokenToChar[token]).ToArray())));
                report.AppendLine($"| {lineIndex + 1}: {lines[lineIndex]} | {cap} | {string.Join(" + ", chunks.Select(chunk => chunk.Length))} | " +
                                  $"{firstChunkMs.Order().ElementAt(2):F0} | {stallMs:F0} | {split} | {wav} |");
            }
        }
        File.WriteAllText(Path.Combine(ResultsFolder, $"kokoro-chunks-{stamp}.md"), report.ToString());
        Console.WriteLine(report);
    }

    /// <summary>
    /// Pacing listening check: one voice turn (a filler, then a two-line answer) chunked as the app chunks it, at three pause
    /// levels (seconds after the filler / a comma / a sentence end). Opt-in with CLICKY_KOKORO_PACING_BENCH=1 (under a minute).
    /// Writes bench/results/kokoro-pacing-*.wav.
    /// </summary>
    [Fact]
    public void RenderPacingSamples()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_PACING_BENCH") is not { Length: > 0 }) return;
        (string Name, double AfterFiller, double Comma, double SentenceEnd)[] levels =
            [("today", 0.2, 0.1, 0.5), ("relaxed", 0.5, 0.25, 0.65), ("very-relaxed", 0.7, 0.35, 0.8)];
        string[] answerLines = ["on your taskbar, the start button is the Windows logo.", "click it, and the start menu opens."];
        KokoroVoice voice = KokoroVoiceManager.GetVoice("af_heart");
        string langCode = KokoroLangCodeHelper.GetLangCode(voice);
        using KokoroModel model = new(Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx"), new SessionOptions { InterOpNumThreads = 1 });
        float[] Render(int[] tokens) => KokoroPlayback.PostProcessSamples(model.Infer(tokens, voice.Features));
        float[] filler = Render(Tokenizer.Tokenize("mm, let me look.", langCode));
        // The app's chunks: the first answer line with the quick 30-token cap, the next with KokoroSharp's default.
        List<int[]> chunks = [.. SegmentationSystem.SplitToSegments(Tokenizer.Tokenize(answerLines[0], langCode), new DefaultSegmentationConfig { MaxFirstSegmentLength = 30 }),
                              .. SegmentationSystem.SplitToSegments(Tokenizer.Tokenize(answerLines[1], langCode), new DefaultSegmentationConfig())];
        List<(float[] Samples, char? EndsWith)> renderedChunks = [.. chunks.Select(chunk => (Render(chunk),
            chunk.Length > 0 && Tokenizer.PunctuationTokens.Contains(chunk[^1]) ? Tokenizer.TokenToChar[chunk[^1]] : (char?)null))];
        Directory.CreateDirectory(ResultsFolder);
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmm}";
        foreach ((string name, double afterFiller, double comma, double sentenceEnd) in levels)
        {
            List<float> turn = [.. filler, .. new float[(int)(24000 * afterFiller)]];
            foreach ((float[] samples, char? endsWith) in renderedChunks)
            {
                turn.AddRange(samples);
                double pause = endsWith switch { ',' => comma, null => 0, _ => sentenceEnd };
                turn.AddRange(new float[(int)(24000 * pause)]);
            }
            SaveWav([.. turn], Path.Combine(ResultsFolder, $"kokoro-pacing-{stamp}-{name}.wav"));
        }
        Console.WriteLine($"Pacing samples: kokoro-pacing-{stamp}-*.wav; chunks: " +
                          string.Join(" | ", chunks.Select(chunk => new string(chunk.Select(token => Tokenizer.TokenToChar[token]).ToArray()))));
    }

    /// <summary>
    /// Filler listening test (reports/Natural sounding Kokoro fillers.md): each variant renders two fillers, each followed by
    /// 0.5 s and the same answer line as the app plays it. A today; B new text with real "…" and a long hum, speed 0.88,
    /// cleaned up; B2 the same ending in commas; C the hum and the phrase rendered apart (0.78 / 0.93) with 200 ms between;
    /// D rendered inside a longer sentence and cut at the pause after the phrase. Opt-in with CLICKY_KOKORO_FILLER_BENCH=1.
    /// Writes bench/results/kokoro-filler-*-{variant}.wav.
    /// </summary>
    [Fact]
    public void RenderFillerVariants()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_KOKORO_FILLER_BENCH") is not { Length: > 0 }) return;
        KokoroVoice voice = KokoroVoiceManager.GetVoice("af_heart");
        string langCode = KokoroLangCodeHelper.GetLangCode(voice);
        using KokoroModel model = new(Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.0.onnx"), new SessionOptions { InterOpNumThreads = 1 });
        const string Hum = "[hmm](/hˈʌmm/)", Mmm = "[mmm](/mmm/)";

        // Text -> phonemes with KokoroSharp's G2P, then "~" becomes a real ellipsis token (its tokenizer turns "…" into ".").
        int[] Tokens(string text)
        {
            string phonemes = string.Join("… ", text.Split('~').Select(part => part.Trim()).Where(part => part.Length > 0)
                .Select(part => Tokenizer.Phonemize(part, langCode).Trim().TrimEnd('.')));
            if (text.TrimEnd().EndsWith('~')) phonemes += "…";
            return Tokenizer.TokenizePhonemes(phonemes.ToCharArray());
        }
        float[] Render(string text, float speed = 1) => KokoroPlayback.PostProcessSamples(model.Infer(Tokens(text), voice.Features, speed));
        float[] Silence(double seconds) => new float[(int)(24000 * seconds)];

        float[] answer = [.. Render("on your taskbar,"), .. Silence(0.25), .. Render("the start button is the Windows logo."), .. Silence(0.65)];
        (string Name, Func<int, float[]> Filler)[] variants =
        [
            ("A-today", phrase => Render(phrase == 0 ? "mm, let me look." : "hmm, let me check.")),
            ("B-new-text-slower", phrase => Clean(Render(phrase == 0 ? $"{Hum}~ let's see~" : $"{Mmm}, let me look~", 0.88f))),
            ("B2-comma-endings", phrase => Clean(Render(phrase == 0 ? $"{Hum}, let's see," : $"{Mmm}, let me look,", 0.88f))),
            ("C-hum-then-phrase", phrase => Clean([.. Clean(Render(phrase == 0 ? $"{Hum}~" : $"{Mmm}~", 0.78f)), .. Silence(0.2),
                                                   .. Clean(Render(phrase == 0 ? "let's see~" : "let me look~", 0.93f))])),
            ("D-cut-from-sentence", phrase =>
            {
                string filler = phrase == 0 ? $"{Hum}~ let's see~" : $"{Mmm}, let me look~";
                float[] alone = Clean(Render(filler, 0.9f)); // Where the filler should end: its length said on its own.
                return Clean(CutAtQuietestPointNear(Render($"{filler} the start button is down in the taskbar, near the left edge of your screen.", 0.9f),
                    alone.Length));
            })
        ];
        Directory.CreateDirectory(ResultsFolder);
        string stamp = $"{DateTime.Now:yyyyMMdd-HHmm}";
        StringBuilder phonemes = new();
        foreach ((string name, Func<int, float[]> filler) in variants)
        {
            float[] first = filler(0), second = filler(1);
            SaveWav([.. first, .. Silence(0.5), .. answer, .. Silence(1.0), .. second, .. Silence(0.5), .. answer],
                Path.Combine(ResultsFolder, $"kokoro-filler-{stamp}-{name}.wav"));
            phonemes.AppendLine($"{name}: fillers {first.Length / 24.0:F0} ms and {second.Length / 24.0:F0} ms");
        }
        phonemes.AppendLine($"B phonemes: {new string(Tokens($"{Hum}~ let's see~").Select(token => Tokenizer.TokenToChar[token]).ToArray())}");
        Console.WriteLine($"Filler samples kokoro-filler-{stamp}-*.wav\n{phonemes}");
    }

    /// <summary>Trims silence below −50 dBFS (keeping 30 ms), fades in 10 ms and out 60 ms, and sets the level 2 dB below the answer.</summary>
    private static float[] Clean(float[] samples)
    {
        const float Floor = 0.00316f; // −50 dBFS
        int first = Array.FindIndex(samples, sample => Math.Abs(sample) > Floor), last = Array.FindLastIndex(samples, sample => Math.Abs(sample) > Floor);
        if (first < 0) return samples;
        int start = Math.Max(0, first - 720), end = Math.Min(samples.Length, last + 720); // 30 ms either side.
        float[] clean = samples[start..end];
        int fadeIn = Math.Min(240, clean.Length), fadeOut = Math.Min(1440, clean.Length);
        for (int index = 0; index < clean.Length; index++)
        {
            float gain = 0.794f; // −2 dB
            if (index < fadeIn) gain *= index / (float)fadeIn;
            if (index >= clean.Length - fadeOut) gain *= (clean.Length - 1 - index) / (float)fadeOut;
            clean[index] *= gain;
        }
        return clean;
    }

    /// <summary>
    /// The audio up to the quietest 10 ms window between 300 ms before and 400 ms after <paramref name="expectedEnd"/>: inside a
    /// sentence Kokoro runs the filler into the next words without a clear pause, so the cut goes at the deepest dip there.
    /// </summary>
    private static float[] CutAtQuietestPointNear(float[] samples, int expectedEnd)
    {
        const int Window = 240;
        int from = Math.Max(0, expectedEnd - 7200) / Window, to = Math.Min(samples.Length - Window, expectedEnd + 9600) / Window;
        int quietest = Enumerable.Range(from, Math.Max(1, to - from))
            .MinBy(window => samples.AsSpan(window * Window, Window).ToArray().Sum(sample => sample * sample));
        return samples[..((quietest + 1) * Window)];
    }

    /// <summary>Empty when the fp16 file takes the same inputs as the fp32 one (KokoroModel.Infer feeds tokens, style, speed by name).</summary>
    private static string InputSignatureMismatch(string fp32Model, string fp16Model)
    {
        static string Signature(string path)
        {
            using InferenceSession session = new(path);
            return string.Join(", ", session.InputMetadata.Select(input =>
                $"{input.Key}:{input.Value.ElementType.Name}[{string.Join(",", input.Value.Dimensions)}]"));
        }
        string fp32Inputs = Signature(fp32Model), fp16Inputs = Signature(fp16Model);
        return fp32Inputs == fp16Inputs ? "" : $"fp16 skipped: its inputs ({fp16Inputs}) differ from fp32's ({fp32Inputs}).";
    }

    /// <summary>The slowest node types over 10 runs of the baseline (ORT writes the profile when the session is disposed).</summary>
    private static string ProfileBaseline(string modelPath, int[] tokens, KokoroVoice voice)
    {
        string prefix = Path.Combine(Path.GetTempPath(), $"kokoro-profile-{Guid.NewGuid():N}");
        using (KokoroModel model = new(modelPath, new SessionOptions
               {
                   EnableMemoryPattern = true, InterOpNumThreads = 8, IntraOpNumThreads = 8, EnableProfiling = true, ProfileOutputPathPrefix = prefix
               }))
        {
            for (int run = 0; run < 13; run++) model.Infer(tokens, voice.Features);
        }
        string? profileFile = Directory.EnumerateFiles(Path.GetTempPath(), Path.GetFileName(prefix) + "*.json").FirstOrDefault();
        if (profileFile is null) return "Profile: ORT wrote no profile file.";
        using JsonDocument profile = JsonDocument.Parse(File.ReadAllText(profileFile));
        List<(string OpName, double Microseconds)> nodes = profile.RootElement.EnumerateArray()
            .Where(entry => entry.TryGetProperty("cat", out JsonElement category) && category.GetString() == "Node" &&
                            entry.GetProperty("name").GetString()!.EndsWith("_kernel_time", StringComparison.Ordinal))
            .Select(entry => (entry.GetProperty("args").GetProperty("op_name").GetString()!, entry.GetProperty("dur").GetDouble()))
            .ToList();
        File.Delete(profileFile);
        double total = nodes.Sum(node => node.Microseconds);
        StringBuilder text = new($"Profile, fp32 at today's 8/8, {tokens.Length} tokens, 13 runs (first 3 are warm-up): kernel time by op type.\n\n");
        text.AppendLine("| Op | ms per run | Share |").AppendLine("|---|---|---|");
        foreach (var group in nodes.GroupBy(node => node.OpName).Select(group => (Op: group.Key, Us: group.Sum(node => node.Microseconds)))
                     .OrderByDescending(group => group.Us).Take(10))
            text.AppendLine($"| {group.Op} | {group.Us / 13 / 1000:F1} | {100 * group.Us / total:F0} % |");
        return text.ToString();
    }

    private static void SaveWav(float[] samples, string path)
    {
        using WaveFileWriter writer = new(path, WaveFormat.CreateIeeeFloatWaveFormat(24000, 1));
        writer.WriteSamples(samples, 0, samples.Length);
    }

    private static string PowerLine()
    {
        try
        {
            using Process powercfg = Process.Start(new ProcessStartInfo("powercfg", "/getactivescheme") { RedirectStandardOutput = true, UseShellExecute = false })!;
            string scheme = powercfg.StandardOutput.ReadToEnd().Trim();
            return $"{(System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus)} power, {scheme[(scheme.IndexOf('(') + 1)..].TrimEnd(')')} scheme";
        }
        catch (Exception exception)
        {
            return $"unknown ({exception.Message})";
        }
    }
}
