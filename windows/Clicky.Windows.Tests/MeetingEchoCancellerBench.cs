using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in measurements of <see cref="MeetingEchoCanceller"/> on this PC's real speakers and microphone. Recording writes the
/// capture's buffers (exactly as the meeting controller receives them, with their arrival times) into a folder under the test
/// results or temp folder, never anywhere the app looks; replaying feeds them through the canceller as the controller would.
/// </summary>
public sealed class MeetingEchoCancellerBench(ITestOutputHelper output)
{
    /// <summary>
    /// CLICKY_ECHO_RECORD=recording.wav, CLICKY_ECHO_OUT=folder (default %TEMP%\clicky-echo; audible, as long as the recording):
    /// opens the meeting capture, plays the recording through the default output and keeps every buffer of every source with
    /// its arrival time, in <c>chunks.csv</c> and one <c>.f32</c> file per source.
    /// </summary>
    [Fact]
    public async Task RecordTheEchoOfARecording()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_ECHO_RECORD") is not { Length: > 0 } recordingPath) return;
        string folder = Environment.GetEnvironmentVariable("CLICKY_ECHO_OUT") ?? Path.Combine(Path.GetTempPath(), "clicky-echo");
        Directory.CreateDirectory(folder);
        List<(MeetingAudioSource Source, TimeSpan ArrivedAt, float[] Samples)> chunks = [];
        using (MeetingAudioCapture capture = new())
        {
            capture.SamplesCaptured += (source, samples, arrivedAt) => { lock (chunks) chunks.Add((source, arrivedAt, samples)); };
            await capture.StartAsync();
            await Task.Delay(2000);
            using WaveFileReader reader = new(recordingPath);
            using WaveOutEvent player = new();
            player.Init(reader);
            player.Play();
            while (player.PlaybackState == PlaybackState.Playing) await Task.Delay(100);
            await Task.Delay(2000);
        }
        lock (chunks) EchoRecording.Save(folder, chunks);
        output.WriteLine($"{chunks.Count} buffers in {folder}");
    }

    /// <summary>
    /// CLICKY_ECHO_REPLAY=folder (from <see cref="RecordTheEchoOfARecording"/>): feeds the recorded buffers through the meeting's
    /// Me path (canceller, Silero pauses, the echo gate, Whisper base.en) with the canceller off and on, and reports the echo
    /// attenuation while the output plays, the canceller's CPU time and every "Me" line. CLICKY_ECHO_NEAR=clip.wav (16 kHz
    /// mono) mixes a talker into the mic digitally from 10 s on, at CLICKY_ECHO_NEAR_GAIN (default 0.3), and reports each run's
    /// word error rate against the same clip transcribed alone. Writes the processed mic as wav files into the folder.
    /// </summary>
    [Fact]
    public async Task ReplayARecordedEchoThroughTheCanceller()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_ECHO_REPLAY") is not { Length: > 0 } folder) return;
        using ConsoleCapture console = new();
        List<(MeetingAudioSource Source, TimeSpan ArrivedAt, float[] Samples)> chunks = EchoRecording.Load(folder);
        float[]? near = Environment.GetEnvironmentVariable("CLICKY_ECHO_NEAR") is { Length: > 0 } nearPath ? ReadWav(nearPath) : null;
        float nearGain = float.Parse(Environment.GetEnvironmentVariable("CLICKY_ECHO_NEAR_GAIN") ?? "0.3", CultureInfo.InvariantCulture);
        const int nearStart = 10 * 16000;
        using SileroVoiceDetector silero = await SileroVoiceDetector.LoadAsync(_ => { }, CancellationToken.None);
        using WhisperLocalTranscriber whisper = new();
        whisper.Prepare(new Clicky.Windows.Configuration.VoiceSettings { WhisperModel = "base.en" });
        await whisper.LoadTask;

        MeetingEchoGate gate = new();
        foreach ((MeetingAudioSource source, TimeSpan arrivedAt, float[] samples) in chunks.Where(chunk => chunk.Source != MeetingAudioSource.Microphone))
            gate.AddOutput(arrivedAt - TimeSpan.FromSeconds(samples.Length / 16000.0), samples);
        (_, TimeSpan firstArrival, float[] firstMic) = chunks.First(chunk => chunk.Source == MeetingAudioSource.Microphone);
        TimeSpan micStart = firstArrival - TimeSpan.FromSeconds(firstMic.Length / 16000.0);
        string? cleanText = null;
        if (near is not null)
        {
            // The talker alone, on the same timeline and cut the same way: what the canceller should leave intact.
            float[] alone = new float[chunks.Where(chunk => chunk.Source == MeetingAudioSource.Microphone).Sum(chunk => chunk.Samples.Length)];
            Array.Copy(near, 0, alone, nearStart, Math.Min(near.Length, alone.Length - nearStart));
            cleanText = string.Join(" ", await TranscribeAsync(Pieces(silero, alone, micStart), whisper, gate: null));
        }
        foreach (bool isOn in new[] { false, true })
        {
            MeetingEchoCanceller canceller = new() { Enabled = isOn };
            List<float> raw = [], processed = [];
            long cancellerTicks = 0;
            foreach ((MeetingAudioSource source, TimeSpan arrivedAt, float[] samples) in chunks)
            {
                TimeSpan start = arrivedAt - TimeSpan.FromSeconds(samples.Length / 16000.0);
                if (source != MeetingAudioSource.Microphone)
                {
                    long before = Stopwatch.GetTimestamp();
                    canceller.AddReference(source, start, samples);
                    cancellerTicks += Stopwatch.GetTimestamp() - before;
                    continue;
                }
                float[] mic = [.. samples];
                for (int index = 0; index < mic.Length && near is not null; index++)
                {
                    int nearIndex = raw.Count + index - nearStart;
                    if (nearIndex >= 0 && nearIndex < near.Length) mic[index] += nearGain * near[nearIndex];
                }
                raw.AddRange(mic);
                long started = Stopwatch.GetTimestamp();
                processed.AddRange(canceller.Process(start, mic));
                cancellerTicks += Stopwatch.GetTimestamp() - started;
            }
            int latency = (int)(MeetingEchoCanceller.Latency.Ticks / 625);
            float[] cleaned = [.. processed.Skip(latency)];
            WriteWav(Path.Combine(folder, isOn ? "mic-cancelled.wav" : "mic-raw.wav"), cleaned);
            double seconds = raw.Count / 16000.0;
            output.WriteLine($"Canceller {(isOn ? "on" : "off")}: {Stopwatch.GetElapsedTime(0, cancellerTicks).TotalMilliseconds / seconds:F2} ms CPU per second of audio.");
            if (isOn) output.WriteLine("Echo attenuation per second (raw mic over processed, dB, seconds where the mic is 10 dB over its floor): " +
                string.Join(" ", Attenuations([.. raw], cleaned).Select(value => value.ToString("F0", CultureInfo.InvariantCulture))));
            List<string> lines = await TranscribeAsync(Pieces(silero, cleaned, micStart), whisper, gate);
            output.WriteLine($"{lines.Count} Me lines ({console.Text.Split("dropped as echo").Length - 1} pieces dropped by the echo gate so far):");
            foreach (string line in lines) output.WriteLine("  " + line);
            if (cleanText is not null)
                output.WriteLine($"Word error rate against the talker alone: {WordErrorRate(cleanText, string.Join(" ", lines)):P1}");
        }
        if (cleanText is not null) output.WriteLine("Talker alone: " + cleanText);
        foreach (string line in console.Text.Split('\n').Where(line => line.Contains("echo canceller"))) output.WriteLine(line.Trim());
    }

    private static List<MeetingAudioPiece> Pieces(SileroVoiceDetector silero, float[] samples, TimeSpan start)
    {
        MeetingChannelSegmenter segmenter = new(MeetingChannel.Me, silero.CreateStream());
        List<MeetingAudioPiece> pieces = [];
        segmenter.PieceReady += pieces.Add;
        segmenter.AppendSilenceUntil(start);
        for (int offset = 0; offset < samples.Length; offset += 1600) segmenter.Append(samples[offset..Math.Min(offset + 1600, samples.Length)]);
        segmenter.Flush();
        return pieces;
    }

    /// <summary>Each piece's words, after the echo gate as the meeting runs it (pieces it drops are left out).</summary>
    private static async Task<List<string>> TranscribeAsync(List<MeetingAudioPiece> pieces, WhisperLocalTranscriber whisper, MeetingEchoGate? gate)
    {
        List<string> lines = [];
        foreach (MeetingAudioPiece piece in pieces)
            if (gate?.IsEcho(piece) != true && await whisper.TranscribeAsync(piece.Samples, CancellationToken.None) is { Length: > 0 } text)
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"{piece.Start.TotalSeconds:F1}s {text}"));
        return lines;
    }

    /// <summary>Raw over processed energy per second, where the raw mic is at least 10 dB over its quietest second.</summary>
    private static List<double> Attenuations(float[] raw, float[] processed)
    {
        double Energy(float[] samples, int second) => samples.Skip(second * 16000).Take(16000).Sum(sample => sample * (double)sample) / 16000;
        int seconds = Math.Min(raw.Length, processed.Length) / 16000;
        double floor = Enumerable.Range(0, seconds).Select(second => Energy(raw, second)).Where(energy => energy > 0).DefaultIfEmpty(1e-12).Min();
        return [.. Enumerable.Range(0, seconds).Where(second => Energy(raw, second) > 10 * floor)
            .Select(second => 10 * Math.Log10(Energy(raw, second) / Math.Max(Energy(processed, second), 1e-15)))];
    }

    internal static double WordErrorRate(string reference, string hypothesis)
    {
        string[] Words(string text) => [.. System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9']+").Select(match => match.Value)];
        string[] expected = Words(System.Text.RegularExpressions.Regex.Replace(reference, @"\d+\.\ds ", "")), actual = Words(System.Text.RegularExpressions.Regex.Replace(hypothesis, @"\d+\.\ds ", ""));
        int[] previous = [.. Enumerable.Range(0, actual.Length + 1)], current = new int[actual.Length + 1];
        for (int row = 1; row <= expected.Length; row++)
        {
            current[0] = row;
            for (int column = 1; column <= actual.Length; column++)
                current[column] = Math.Min(Math.Min(previous[column] + 1, current[column - 1] + 1), previous[column - 1] + (expected[row - 1] == actual[column - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[actual.Length] / (double)Math.Max(1, expected.Length);
    }

    private static float[] ReadWav(string path)
    {
        using WaveFileReader reader = new(path);
        ISampleProvider provider = reader.ToSampleProvider();
        Assert.Equal(16000, provider.WaveFormat.SampleRate);
        List<float> samples = [];
        float[] buffer = new float[16000];
        for (int read; (read = provider.Read(buffer, 0, buffer.Length)) > 0;) samples.AddRange(buffer.Take(read));
        return [.. samples];
    }

    private static void WriteWav(string path, float[] samples)
    {
        using WaveFileWriter writer = new(path, WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        writer.WriteSamples(samples, 0, samples.Length);
    }
}

/// <summary>A recorded capture session: every buffer with its source and arrival time.</summary>
internal static class EchoRecording
{
    public static void Save(string folder, List<(MeetingAudioSource Source, TimeSpan ArrivedAt, float[] Samples)> chunks)
    {
        Dictionary<MeetingAudioSource, FileStream> files = MeetingAudioSources.All.ToDictionary(source => source,
            source => File.Create(Path.Combine(folder, source + ".f32")));
        try
        {
            File.WriteAllLines(Path.Combine(folder, "chunks.csv"), chunks.Select(chunk =>
                string.Create(CultureInfo.InvariantCulture, $"{chunk.Source},{chunk.ArrivedAt.Ticks},{chunk.Samples.Length}")));
            foreach (var chunk in chunks) files[chunk.Source].Write(MemoryMarshal.AsBytes(chunk.Samples.AsSpan()));
        }
        finally
        {
            foreach (FileStream file in files.Values) file.Dispose();
        }
    }

    public static List<(MeetingAudioSource Source, TimeSpan ArrivedAt, float[] Samples)> Load(string folder)
    {
        Dictionary<MeetingAudioSource, FileStream> files = MeetingAudioSources.All.ToDictionary(source => source,
            source => File.OpenRead(Path.Combine(folder, source + ".f32")));
        try
        {
            List<(MeetingAudioSource, TimeSpan, float[])> chunks = [];
            foreach (string line in File.ReadAllLines(Path.Combine(folder, "chunks.csv")))
            {
                string[] parts = line.Split(',');
                MeetingAudioSource source = Enum.Parse<MeetingAudioSource>(parts[0]);
                float[] samples = new float[int.Parse(parts[2], CultureInfo.InvariantCulture)];
                files[source].ReadExactly(MemoryMarshal.AsBytes(samples.AsSpan()));
                chunks.Add((source, TimeSpan.FromTicks(long.Parse(parts[1], CultureInfo.InvariantCulture)), samples));
            }
            return chunks;
        }
        finally
        {
            foreach (FileStream file in files.Values) file.Dispose();
        }
    }
}
