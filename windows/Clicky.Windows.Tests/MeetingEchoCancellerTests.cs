using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

/// <summary>
/// The echo canceller on synthetic rooms: speech-like sound played, heard back through a room's impulse response 187.5 ms
/// later (device buffering plus the speaker-to-mic path) with the mic's clock drifting, a talker of its own, and a little
/// noise. Sound is fed in 10 ms buffers stamped as the capture stamps them.
/// </summary>
public sealed class MeetingEchoCancellerTests
{
    private const int SampleRate = 16000;
    private const int Buffer = 160;
    private const int EchoDelay = 3000; // 187.5 ms: what this laptop's capture shows (171-213 ms) between the output and the mic.
    private static readonly int Latency = (int)(MeetingEchoCanceller.Latency.Ticks * SampleRate / TimeSpan.TicksPerSecond);

    /// <summary>
    /// Speech-like sound from a seed: noise tilted to the low frequencies like a voice, in 100-300 ms syllables of random
    /// loudness, a fifth of them silent.
    /// </summary>
    internal static float[] Talker(int seed, double seconds, float loudness = 0.1f)
    {
        Random random = new(seed);
        float[] samples = new float[(int)(seconds * SampleRate)];
        double low = 0, band = 0, envelope = 0, target = 0;
        int nextChange = 0;
        for (int index = 0; index < samples.Length; index++)
        {
            if (index == nextChange)
            {
                target = random.NextDouble() < 0.2 ? 0 : 0.3 + random.NextDouble();
                nextChange += (int)((0.1 + random.NextDouble() * 0.2) * SampleRate);
            }
            envelope += (target - envelope) * 0.005;
            double white = random.NextDouble() * 2 - 1;
            low += (white - low) * 0.3;
            band += (low - band) * 0.6;
            samples[index] = (float)(loudness * envelope * (band * 2 + white * 0.15));
        }
        return samples;
    }

    /// <summary>A room: a direct path after <paramref name="delay"/> samples, then reflections dying away (60 dB in 150 ms), at <paramref name="gain"/>.</summary>
    internal static float[] Room(int delay = EchoDelay, double gain = 0.5, int seed = 9)
    {
        Random random = new(seed);
        int tail = (int)(0.15 * SampleRate);
        float[] response = new float[delay + tail];
        response[delay] = 1;
        for (int index = 1; index < tail; index++)
            response[delay + index] = (float)((random.NextDouble() * 2 - 1) * 0.5 * Math.Exp(-6.9 * index / tail));
        double energy = response.Sum(value => value * (double)value);
        return [.. response.Select(value => (float)(value * gain / Math.Sqrt(energy)))];
    }

    /// <summary>What the mic hears of <paramref name="played"/> through <paramref name="room"/>, its clock <paramref name="drift"/> fast.</summary>
    internal static float[] Heard(float[] played, float[] room, double drift = 5e-6)
    {
        float[] stretched = new float[played.Length];
        for (int index = 0; index < played.Length; index++)
        {
            double source = index * (1 - drift);
            int whole = (int)source;
            double fraction = source - whole;
            stretched[index] = whole + 1 < played.Length ? (float)(played[whole] * (1 - fraction) + played[whole + 1] * fraction) : played[whole];
        }
        float[] heard = new float[played.Length];
        for (int tap = 0; tap < room.Length; tap++)
        {
            if (room[tap] == 0) continue;
            for (int index = tap; index < heard.Length; index++) heard[index] += room[tap] * stretched[index - tap];
        }
        return heard;
    }

    private static float[] Noise(int length, int seed = 3)
    {
        Random random = new(seed);
        return [.. Enumerable.Range(0, length).Select(_ => (float)(random.NextDouble() - 0.5) * 2e-4f)];
    }

    private static float[] Add(params float[][] signals) =>
        [.. Enumerable.Range(0, signals[0].Length).Select(index => signals.Sum(signal => signal[index]))];

    private static float[] Between(float[] samples, double fromSeconds, double toSeconds) =>
        [.. samples.Select((value, index) => index >= fromSeconds * SampleRate && index < toSeconds * SampleRate ? value : 0)];

    /// <summary>
    /// Feeds the played sound (as loopback buffers, skipped where <paramref name="isPlaying"/> says nothing played) and the mic
    /// in 10 ms buffers, interleaved as the two capture threads deliver them, and returns the processed mic lined up with its
    /// input.
    /// </summary>
    private static float[] Run(MeetingEchoCanceller canceller, float[] played, float[] mic, Func<int, bool>? isPlaying = null,
        MeetingAudioSource source = MeetingAudioSource.Output, float[]? alsoPlayed = null, Action<int>? atBuffer = null)
    {
        List<float> processed = [];
        for (int offset = 0; offset + Buffer <= mic.Length; offset += Buffer)
        {
            atBuffer?.Invoke(offset);
            TimeSpan start = TimeSpan.FromSeconds(offset / (double)SampleRate);
            if (isPlaying?.Invoke(offset) ?? true) canceller.AddReference(source, start, played[offset..(offset + Buffer)]);
            if (alsoPlayed is not null) canceller.AddReference(MeetingAudioSource.CallOutput, start, alsoPlayed[offset..(offset + Buffer)]);
            processed.AddRange(canceller.Process(start, mic[offset..(offset + Buffer)]));
        }
        return [.. processed.Skip(Latency), .. new float[Latency]];
    }

    private static double Energy(float[] samples, int from, int to)
    {
        double sum = 0;
        for (int index = from; index < to; index++) sum += samples[index] * (double)samples[index];
        return sum;
    }

    /// <summary>Echo attenuation (dB) of each half second between the two times.</summary>
    private static double[] Attenuation(float[] mic, float[] processed, double fromSeconds, double toSeconds) =>
        [.. Enumerable.Range(0, (int)((toSeconds - fromSeconds) * 2)).Select(half => (int)(fromSeconds * SampleRate) + half * SampleRate / 2)
            .Select(start => 10 * Math.Log10(Energy(mic, start, start + SampleRate / 2) / (Energy(processed, start, start + SampleRate / 2) + 1e-15)))];

    private static double Median(double[] values) => values.Order().ElementAt(values.Length / 2);

    /// <summary>How much of <paramref name="wanted"/> is in <paramref name="processed"/> against everything else, in dB.</summary>
    private static double SignalToDistortion(float[] wanted, float[] processed, double fromSeconds, double toSeconds)
    {
        int from = (int)(fromSeconds * SampleRate), to = (int)(toSeconds * SampleRate);
        double error = 0;
        for (int index = from; index < to; index++) error += (processed[index] - wanted[index]) * (double)(processed[index] - wanted[index]);
        return 10 * Math.Log10(Energy(wanted, from, to) / (error + 1e-15));
    }

    [Fact]
    public void TheCallFromTheSpeakers_IsTakenOutOfTheMic_WithinTwoSeconds()
    {
        using ConsoleCapture console = new();
        float[] call = Talker(seed: 1, seconds: 8);
        float[] mic = Add(Heard(call, Room()), Noise(call.Length));
        MeetingEchoCanceller canceller = new();

        float[] processed = Run(canceller, call, mic);

        double[] attenuation = Attenuation(mic, processed, 2, 8);
        Assert.True(attenuation.Min() >= 15, string.Join(" ", attenuation));
        Assert.True(Median(attenuation) >= 25, string.Join(" ", attenuation));
        Assert.InRange(canceller.DelaySamples, EchoDelay - MeetingEchoCanceller.MarginSamples - 64, EchoDelay - MeetingEchoCanceller.MarginSamples + 64);
        Assert.Matches(@"Meeting echo canceller: the mic hears the sound output 1[89]\d ms behind\.", console.Text);
    }

    [Fact]
    public void MyVoiceOverTheCall_IsKept_AndAfterTheCallStops_PassesUntouched()
    {
        float[] call = Between(Talker(seed: 1, seconds: 12), 0, 10);
        float[] me = Between(Talker(seed: 2, seconds: 12), 4, 12);
        float[] heardCall = Heard(call, Room());
        float[] mic = Add(heardCall, me, Noise(call.Length));

        float[] processed = Run(new MeetingEchoCanceller(), call, mic, offset => offset < 10 * SampleRate);

        // Talking over the call: the echo goes, my voice stays (the echo is only about 5 dB under it here).
        double before = SignalToDistortion(me, mic, 5, 10), after = SignalToDistortion(me, processed, 5, 10);
        Assert.True(after >= 12 && after >= before + 8, $"{before:F1} dB before, {after:F1} dB after");
        // Once the room has gone quiet, nothing is touched.
        Assert.True(SignalToDistortion(mic, processed, 10.6, 11.9) > 40, $"{SignalToDistortion(mic, processed, 10.6, 11.9):F1} dB");
    }

    [Fact]
    public void ALouderAndMovedEcho_IsRelearnt_AndAnEchoThatStops_IsNoLongerSubtracted()
    {
        float[] call = Talker(seed: 1, seconds: 15);
        float[] first = Heard(call, Room()), louder = Heard(call, Room(EchoDelay + 40, gain: 1, seed: 4));
        float[] mic = Add([.. first.Select((value, index) => index < 5 * SampleRate ? value : index < 10 * SampleRate ? louder[index] : 0)], Noise(call.Length));
        float[] me = Between(Talker(seed: 2, seconds: 15), 10, 15); // Headphones on: only my voice from 10 s.
        mic = Add(mic, me);

        float[] processed = Run(new MeetingEchoCanceller(), call, mic);

        double[] relearnt = Attenuation(mic, processed, 7, 10); // The volume turned up and the speaker moved at 5 s.
        Assert.True(Median(relearnt) >= 15, string.Join(" ", relearnt));
        Assert.True(SignalToDistortion(me, processed, 11, 15) >= 12, $"{SignalToDistortion(me, processed, 11, 15):F1} dB");
    }

    [Fact]
    public void WhenNothingPlays_TheMicPassesUnchanged_OnlyLater()
    {
        float[] mic = Talker(seed: 2, seconds: 3);
        float[] processed = Run(new MeetingEchoCanceller(), new float[mic.Length], mic, _ => false);

        for (int index = 0; index < mic.Length - Latency; index++) Assert.Equal(mic[index], processed[index], 1e-6f);
    }

    [Fact]
    public void SwitchedOff_TheMicPassesThroughWithTheSameLag_AndSwitchedBackOn_ItLearnsAgain()
    {
        using ConsoleCapture console = new();
        float[] call = Talker(seed: 1, seconds: 12);
        float[] mic = Add(Heard(call, Room()), Noise(call.Length));
        MeetingEchoCanceller canceller = new();
        Assert.True(canceller.Enabled);

        float[] processed = Run(canceller, call, mic, atBuffer: offset =>
        {
            if (offset == 4 * SampleRate) canceller.Enabled = false; // Headphones plugged in.
            if (offset == 6 * SampleRate) canceller.Enabled = true;
        });

        Assert.True(Median(Attenuation(mic, processed, 2, 4)) >= 20, string.Join(" ", Attenuation(mic, processed, 2, 4)));
        for (int index = 4 * SampleRate + Latency; index < 6 * SampleRate; index++) Assert.Equal(mic[index], processed[index], 1e-6f);
        Assert.True(Median(Attenuation(mic, processed, 9, 12)) >= 20, string.Join(" ", Attenuation(mic, processed, 9, 12)));
    }

    [Fact]
    public void AMutedMic_IsLeftSilent_AndTeachesTheFilterNothing()
    {
        float[] call = Talker(seed: 1, seconds: 8);
        float[] mic = [.. Add(Heard(call, Room()), Noise(call.Length)).Select((value, index) => index >= 4 * SampleRate && index < 6 * SampleRate ? 0 : value)];

        float[] processed = Run(new MeetingEchoCanceller(), call, mic);

        Assert.True(Energy(processed, 4 * SampleRate + Latency, 6 * SampleRate - Latency) < 1e-12, $"{Energy(processed, 4 * SampleRate + Latency, 6 * SampleRate - Latency)}");
        Assert.True(Attenuation(mic, processed, 6.1, 7.1).Min() >= 15, string.Join(" ", Attenuation(mic, processed, 6.1, 7.1))); // No relearning after unmuting.
    }

    [Fact]
    public void TheCallDevice_AndTheSoundOutput_AreTakenOutTogether()
    {
        float[] call = Talker(seed: 1, seconds: 8), alert = Talker(seed: 5, seconds: 8, loudness: 0.05f);
        float[] mic = Add(Heard(Add(call, alert), Room()), Noise(call.Length)); // Both from the same speakers.

        float[] processed = Run(new MeetingEchoCanceller(), alert, mic, alsoPlayed: call);

        Assert.True(Median(Attenuation(mic, processed, 3, 8)) >= 20, string.Join(" ", Attenuation(mic, processed, 3, 8)));
    }

    [Fact]
    public void PausesInTheOutput_JitteryStamps_AndARestartedDevice_AreFollowed()
    {
        using ConsoleCapture console = new();
        // The call pauses for a second at 4 s (loopback sends nothing, and resumes on a stamp a few ms out); at 8.5 s the output
        // device restarts and its sound reaches the mic 100 ms later than before.
        float[] call = Between(Talker(seed: 1, seconds: 14), 0, 4).Zip(Between(Talker(seed: 1, seconds: 14), 5, 14), (a, b) => a + b).ToArray();
        float[] before = Heard(call, Room()), after = Heard(call, Room(EchoDelay + 1600));
        float[] mic = Add([.. before.Select((value, index) => index < 8.5 * SampleRate ? value : after[index])], Noise(call.Length));
        MeetingEchoCanceller canceller = new();
        List<float> processed = [];
        Random jitter = new(8);
        for (int offset = 0; offset + Buffer <= mic.Length; offset += Buffer)
        {
            TimeSpan start = TimeSpan.FromSeconds(offset / (double)SampleRate + (jitter.NextDouble() - 0.5) * 0.006);
            if (offset < 4 * SampleRate || offset >= 5 * SampleRate) canceller.AddReference(MeetingAudioSource.Output, start, call[offset..(offset + Buffer)]);
            processed.AddRange(canceller.Process(start, mic[offset..(offset + Buffer)]));
        }
        float[] lined = [.. processed.Skip(Latency), .. new float[Latency]];

        Assert.True(Median(Attenuation(mic, lined, 6, 8.5)) >= 15, string.Join(" ", Attenuation(mic, lined, 6, 8.5)));
        Assert.True(Median(Attenuation(mic, lined, 10.5, 14)) >= 15, string.Join(" ", Attenuation(mic, lined, 10.5, 14)));
        Assert.Matches(@"hears the sound output 2[89]\d ms behind", console.Text);
    }

    [Fact]
    public void WithHeadphones_NoEchoIsFound_AndOnlyTheCallsFirstTwoSecondsTurnTheMicDown()
    {
        using ConsoleCapture console = new();
        float[] call = Talker(seed: 1, seconds: 10);
        float[] me = Talker(seed: 2, seconds: 10);
        MeetingEchoCanceller canceller = new();

        float[] processed = Run(canceller, call, Add(me, Noise(me.Length)));

        Assert.True(Energy(processed, SampleRate / 2, 3 * SampleRate / 2) < Energy(me, SampleRate / 2, 3 * SampleRate / 2) / 1000, "not turned down");
        Assert.True(SignalToDistortion(me, processed, 3, 10) >= 15, $"{SignalToDistortion(me, processed, 3, 10):F1} dB");
        Assert.Equal(0, canceller.DelaySamples);
        Assert.DoesNotContain("hears the sound output", console.Text);
    }

    [Fact]
    public void AnEchoAtTheVeryEndOfTheSearch_IsNotTrusted()
    {
        using ConsoleCapture console = new();
        float[] call = Talker(seed: 1, seconds: 5);
        float[] mic = Add(Heard(call, Room(delay: MeetingEchoCanceller.MaxLagSamples)), Noise(call.Length));
        MeetingEchoCanceller canceller = new();

        Run(canceller, call, mic);

        Assert.Equal(0, canceller.DelaySamples);
        Assert.DoesNotContain("hears the sound output", console.Text);
    }

    [Fact]
    public void BuffersStampedBeforeTheMeetingClock_AreTakenFromWhereTheClockStarts()
    {
        MeetingEchoCanceller canceller = new();
        canceller.AddReference(MeetingAudioSource.Output, TimeSpan.FromMilliseconds(-5), Talker(seed: 1, seconds: 0.01));
        float[] processed = canceller.Process(TimeSpan.FromMilliseconds(-5), Talker(seed: 2, seconds: 0.5));

        Assert.Equal(8000, processed.Length);
    }
}
