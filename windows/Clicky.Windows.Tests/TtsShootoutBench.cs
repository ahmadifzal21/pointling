using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Clicky.Windows.Voice;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using KokoroSharp;
using Clicky.Windows.Configuration;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;

namespace Clicky.Windows.Tests;

/// <summary>
/// TTS shoot-out (Dec 2026, Underdog Woof against Kokoro). Opt-in, local, no model calls. Two steps, each reading a run folder:
/// <list type="bullet">
/// <item>CLICKY_TTS_SHOOTOUT_RENDER=&lt;set folder&gt; (with sentences.json: [{id, text}]): renders every sentence the way Clicky speaks a
/// reply's first line (Kokoro v1.1-zh, the configured voice, PrepareForSpeech, the "phrase" first chunk, Clicky's pauses) into
/// &lt;set&gt;/kokoro/*.wav, and the timings into &lt;set&gt;/kokoro/timings.json. CLICKY_TTS_SHOOTOUT_ROUNDS repeats the timing (default 1).</item>
/// <item>CLICKY_TTS_SHOOTOUT_ASR=&lt;set folder&gt;: transcribes each &lt;set&gt;/&lt;system&gt;/*.wav with Parakeet TDT 0.6B v3 and Whisper small.en
/// (the app's two local recognizers) into &lt;set&gt;/&lt;system&gt;/asr.json. A system that has asr.json already is skipped.</item>
/// </list>
/// CLICKY_MODELS_FOLDER points at the models (default: the app's default folder).
/// </summary>
public sealed class TtsShootoutBench
{
    private sealed record Sentence(string Id, string Text);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    [Fact]
    public void RenderWithKokoro()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_TTS_SHOOTOUT_RENDER") is not { Length: > 0 } setFolder) return;
        ModelFileDownload.UseModelsFolder(Environment.GetEnvironmentVariable("CLICKY_MODELS_FOLDER"));
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("CLICKY_TTS_SHOOTOUT_ROUNDS"), out int r) ? r : 1;
        string voiceName = Environment.GetEnvironmentVariable("CLICKY_TTS_SHOOTOUT_VOICE") ?? "af_sol";
        Sentence[] sentences = JsonSerializer.Deserialize<Sentence[]>(File.ReadAllText(Path.Combine(setFolder, "sentences.json")), Json)!;
        string outFolder = Path.Combine(setFolder, "kokoro");
        Directory.CreateDirectory(outFolder);

        using Process process = Process.GetCurrentProcess();
        long workingSetBefore = process.WorkingSet64;
        long loadStart = Stopwatch.GetTimestamp();
        KokoroInference inference = KokoroLocalSpeaker.LoadModelFile(Path.Combine(KokoroV11Zh.FolderPath, "model.onnx"), spinning: false);
        KokoroVoice voice = KokoroV11Zh.ReadVoice(KokoroV11Zh.VoiceFilePath(voiceName));
        double loadMs = Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds;
        string langCode = KokoroLangCodeHelper.GetLangCode(voice);
        for (int warmUp = 0; warmUp < 3; warmUp++) inference.Synthesize(Tokenizer.Tokenize("Click the Save button at the top.", langCode), voice.Features, 1f);

        Dictionary<string, List<double>> firstChunkMs = [], totalMs = [];
        Dictionary<string, (double SpeechSeconds, double HeardSeconds, int Chunks)> audio = [];
        for (int round = 0; round < rounds; round++)
        {
            foreach (Sentence sentence in sentences)
            {
                long start = Stopwatch.GetTimestamp();
                int[] tokens = Tokenizer.Tokenize(KokoroLocalSpeaker.PrepareForSpeech(sentence.Text.Trim(), voice.Name), langCode);
                List<int[]> chunks = KokoroLocalSpeaker.SplitFirstLine(tokens, KokoroFirstChunk.Phrase, langCode);
                List<float> heard = [];
                int speechSamples = 0;
                double firstMs = double.NaN;
                foreach (int[] chunk in chunks)
                {
                    float[] samples = KokoroPlayback.PostProcessSamples(inference.Synthesize(chunk, voice.Features, 1f));
                    if (double.IsNaN(firstMs)) firstMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    heard.AddRange(samples);
                    speechSamples += samples.Length;
                    // Clicky's "relaxed" pauses after a chunk ending in punctuation (KokoroLocalSpeaker.PauseAfterPunctuation).
                    if (chunk != chunks[^1] && Tokenizer.PunctuationTokens.Contains(chunk.LastOrDefault(-1)))
                        heard.AddRange(new float[(int)(24000 * (Tokenizer.TokenToChar[chunk[^1]] == ',' ? 0.25 : 0.65))]);
                }
                (firstChunkMs.TryGetValue(sentence.Id, out List<double>? f) ? f : firstChunkMs[sentence.Id] = []).Add(firstMs);
                (totalMs.TryGetValue(sentence.Id, out List<double>? t) ? t : totalMs[sentence.Id] = []).Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                audio[sentence.Id] = (speechSamples / 24000.0, heard.Count / 24000.0, chunks.Count);
                if (round == rounds - 1) SaveWav([.. heard], Path.Combine(outFolder, sentence.Id + ".wav"));
            }
            Console.WriteLine($"Kokoro round {round + 1} of {rounds} done");
        }
        process.Refresh();
        inference.Release();

        var timings = new
        {
            system = $"Kokoro v1.1-zh {voiceName}",
            loadMs,
            peakWorkingSetMb = process.PeakWorkingSet64 / 1048576.0,
            workingSetBeforeMb = workingSetBefore / 1048576.0,
            items = sentences.ToDictionary(s => s.Id, s => new
            {
                firstAudioMs = firstChunkMs[s.Id],
                totalMs = totalMs[s.Id],
                speechSeconds = audio[s.Id].SpeechSeconds,
                heardSeconds = audio[s.Id].HeardSeconds,
                chunks = audio[s.Id].Chunks
            })
        };
        File.WriteAllText(Path.Combine(outFolder, "timings.json"), JsonSerializer.Serialize(timings, Json));
    }

    [Fact]
    public async Task TranscribeRenders()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_TTS_SHOOTOUT_ASR") is not { Length: > 0 } setFolder) return;
        ModelFileDownload.UseModelsFolder(Environment.GetEnvironmentVariable("CLICKY_MODELS_FOLDER"));
        using ParakeetTdtModel parakeet = new(ParakeetTranscriber.ModelFolderPath);
        using WhisperFactory whisperFactory = WhisperFactory.FromPath(Path.Combine(ModelFileDownload.ModelsFolderPath, "ggml-small.en.bin"));
        foreach (string systemFolder in Directory.GetDirectories(setFolder))
        {
            string asrFile = Path.Combine(systemFolder, "asr.json");
            if (File.Exists(asrFile)) continue;
            Dictionary<string, object> transcripts = [];
            foreach (string wavFile in Directory.GetFiles(systemFolder, "*.wav").Order())
            {
                float[] samples = Read16kMono(wavFile);
                string parakeetText = parakeet.TextOf(parakeet.Transcribe(samples).Select(token => token.Token));
                // As WhisperLocalTranscriber runs it: a fresh English processor, the clip padded with silence.
                List<string> segments = [];
                await using (WhisperProcessor processor = whisperFactory.CreateBuilder().WithLanguage("en").Build())
                    await foreach (SegmentData segment in processor.ProcessAsync(SpeechClip.PadWithSilenceForWhisper(samples)))
                        segments.Add(segment.Text);
                transcripts[Path.GetFileNameWithoutExtension(wavFile)] = new { parakeet = parakeetText, whisper = SpeechClip.CleanTranscript(segments) };
            }
            File.WriteAllText(asrFile, JsonSerializer.Serialize(transcripts, Json));
            Console.WriteLine($"Transcribed {transcripts.Count} clips in {systemFolder}");
        }
    }

    private static float[] Read16kMono(string wavFile)
    {
        using AudioFileReader reader = new(wavFile);
        ISampleProvider provider = reader.WaveFormat.Channels == 1 ? reader : new StereoToMonoSampleProvider(reader);
        if (provider.WaveFormat.SampleRate != 16000) provider = new WdlResamplingSampleProvider(provider, 16000);
        List<float> samples = [];
        float[] buffer = new float[16000];
        for (int read; (read = provider.Read(buffer, 0, buffer.Length)) > 0;) samples.AddRange(buffer.AsSpan(0, read));
        return [.. samples];
    }

    private static void SaveWav(float[] samples, string path)
    {
        using WaveFileWriter writer = new(path, new WaveFormat(24000, 16, 1));
        foreach (float sample in samples) writer.WriteSample(Math.Clamp(sample, -1f, 1f));
    }
}
