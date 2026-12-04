using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>Opt-in checks of meeting mode on the real model and the real sound devices. Nothing here writes audio anywhere.</summary>
public sealed class MeetingAudioBench(ITestOutputHelper output)
{
    /// <summary>
    /// How long Parakeet takes on meeting pieces, and whether the two channels should decode in parallel. Loads the model the
    /// app downloaded (twice, for the parallel run: one model runs one decode at a time). Speech is the JFK clip, repeated for
    /// the 15 s piece. Run with
    /// <c>$env:CLICKY_MEETING_BENCH=1; dotnet test Clicky.Windows.Tests --filter FullyQualifiedName~MeetingAudioBench.MeasureParakeet --logger "console;verbosity=detailed"</c>.
    /// </summary>
    [Fact]
    public async Task MeasureParakeetDecodeTimesForMeetingPieces()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_MEETING_BENCH") != "1") return;
        string modelFolder = ParakeetTranscriber.ModelFolderPath;
        Assert.True(File.Exists(Path.Combine(modelFolder, "encoder-model.int8.onnx")), $"No Parakeet model in {modelFolder}: start Pointling with it once.");
        float[] jfk = await LiveWhisperTranscriptionTests.DownloadJfkSampleAsync();
        float[] speech = [.. jfk, .. jfk];

        long memoryBefore = Process.GetCurrentProcess().WorkingSet64;
        using ParakeetTdtModel meModel = ParakeetTranscriber.CreateModel(modelFolder);
        meModel.Transcribe(new float[SpeechClip.SampleRateHertz]); // First-run setup, as the app pays it at load.
        long memoryOneModel = Process.GetCurrentProcess().WorkingSet64;
        output.WriteLine($"Environment.ProcessorCount {Environment.ProcessorCount}; one model loaded: +{(memoryOneModel - memoryBefore) / 1048576} MB");

        foreach (int seconds in new[] { 2, 5, 15 })
        {
            float[] piece = speech[..(seconds * SpeechClip.SampleRateHertz)];
            meModel.Transcribe(piece);
            List<double> times = [];
            for (int run = 0; run < 5; run++) times.Add(Time(() => meModel.Transcribe(piece)));
            output.WriteLine($"{seconds,2} s piece: median {Median(times):0} ms (runs {string.Join(", ", times.Select(time => time.ToString("0")))}): " +
                meModel.TextOf(meModel.Transcribe(piece).Select(token => token.Token)));
        }

        using ParakeetTdtModel themModel = ParakeetTranscriber.CreateModel(modelFolder);
        themModel.Transcribe(new float[SpeechClip.SampleRateHertz]);
        output.WriteLine($"second model loaded: +{(Process.GetCurrentProcess().WorkingSet64 - memoryOneModel) / 1048576} MB");
        foreach (int seconds in new[] { 2, 5, 15 })
        {
            float[] mePiece = speech[..(seconds * SpeechClip.SampleRateHertz)];
            float[] themPiece = speech[(3 * SpeechClip.SampleRateHertz)..((3 + seconds) * SpeechClip.SampleRateHertz)];
            List<double> serial = [], parallel = [];
            meModel.Transcribe(mePiece); // Each model's first decode at a new length is slow; not what a meeting sees.
            themModel.Transcribe(themPiece);
            for (int run = 0; run < 5; run++)
            {
                serial.Add(Time(() => { meModel.Transcribe(mePiece); themModel.Transcribe(themPiece); }));
                parallel.Add(Time(() => Parallel.Invoke(() => meModel.Transcribe(mePiece), () => themModel.Transcribe(themPiece))));
            }
            output.WriteLine($"two {seconds,2} s pieces: serial median {Median(serial):0} ms, parallel (two models) median {Median(parallel):0} ms");
        }
    }

    /// <summary>
    /// Opens the default microphone and the default speaker's loopback for about 5 s and reports the device formats and the 16 kHz
    /// samples that arrive. For the second half it plays digital silence (inaudible), since loopback sends nothing while nothing
    /// plays. Samples are counted, never kept. Run with
    /// <c>$env:CLICKY_MEETING_CAPTURE=1; dotnet test Clicky.Windows.Tests --filter FullyQualifiedName~MeetingAudioBench.Capture --logger "console;verbosity=detailed"</c>.
    /// </summary>
    [Fact]
    public async Task CaptureBothChannelsForFiveSeconds()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_MEETING_CAPTURE") != "1") return;
        ConcurrentDictionary<MeetingAudioSource, ChannelTally> tallies = new();
        using ConsoleCapture console = new();
        using (MeetingAudioCapture capture = new())
        {
            capture.SamplesCaptured += (channel, samples, at) =>
            {
                ChannelTally tally = tallies.GetOrAdd(channel, _ => new ChannelTally());
                lock (tally) tally.Add(samples, at);
            };
            await capture.StartAsync();
            await Task.Delay(2500);
            Dictionary<MeetingAudioSource, long> beforeSilence = tallies.ToDictionary(pair => pair.Key, pair => pair.Value.Samples);
            using (WaveOutEvent silentPlayer = new())
            {
                silentPlayer.Init(new SilenceProvider(new WaveFormat(48000, 16, 2)));
                silentPlayer.Play();
                await Task.Delay(2500);
            }
            foreach (MeetingAudioSource channel in MeetingAudioSources.All)
            {
                if (!tallies.TryGetValue(channel, out ChannelTally? tally))
                {
                    output.WriteLine($"{channel}: no samples");
                    continue;
                }
                output.WriteLine($"{channel}: {tally.Buffers} buffers, {tally.Samples} samples ({beforeSilence.GetValueOrDefault(channel)} before the silent playback), " +
                    $"{tally.Samples / (tally.Last - tally.First + tally.FirstBufferLength).TotalSeconds:0} samples/s from {tally.First.TotalSeconds:0.00} s to {tally.Last.TotalSeconds:0.00} s, " +
                    $"buffer {tally.SmallestBuffer}-{tally.LargestBuffer} samples, peak {tally.Peak:0.000}");
            }
        }
        output.WriteLine(console.Text);
        Assert.True(tallies.ContainsKey(MeetingAudioSource.Microphone), "No microphone samples.");
        Assert.True(tallies.ContainsKey(MeetingAudioSource.Output), "No loopback samples, even with silence playing.");
    }

    private sealed class ChannelTally
    {
        public int Buffers, SmallestBuffer = int.MaxValue, LargestBuffer;
        public long Samples;
        public TimeSpan First, Last, FirstBufferLength;
        public float Peak;

        public void Add(float[] samples, TimeSpan at)
        {
            if (Buffers++ == 0) (First, FirstBufferLength) = (at, TimeSpan.FromSeconds(samples.Length / 16000.0));
            Last = at;
            Samples += samples.Length;
            SmallestBuffer = Math.Min(SmallestBuffer, samples.Length);
            LargestBuffer = Math.Max(LargestBuffer, samples.Length);
            Peak = Math.Max(Peak, samples.Max(Math.Abs));
        }
    }

    private static double Time(Action action)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
}
