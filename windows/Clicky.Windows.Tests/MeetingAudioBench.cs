using System.Collections.Concurrent;
using System.IO;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>Opt-in checks of meeting mode on the real sound devices. Nothing here writes audio anywhere.</summary>
public sealed class MeetingAudioBench(ITestOutputHelper output)
{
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
}
