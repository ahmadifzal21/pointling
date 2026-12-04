using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingEchoGateTests
{
    private const int SampleRate = 16000;

    /// <summary>A voice-like signal: a 200 Hz tone whose loudness jumps every 100 ms (some stretches silent), from a seed.</summary>
    private static float[] Voice(int seed, double seconds)
    {
        Random random = new(seed);
        float[] samples = new float[(int)(seconds * SampleRate)];
        float loudness = 0;
        for (int index = 0; index < samples.Length; index++)
        {
            if (index % 1600 == 0) loudness = random.NextDouble() < 0.25 ? 0 : (float)random.NextDouble() * 0.5f;
            samples[index] = loudness * MathF.Sin(2 * MathF.PI * 200 * index / SampleRate);
        }
        return samples;
    }

    /// <summary>The PC plays <paramref name="samples"/> from <paramref name="startSeconds"/>, in 10 ms buffers as loopback delivers them.</summary>
    private static void Play(MeetingEchoGate gate, float[] samples, double startSeconds)
    {
        for (int offset = 0; offset < samples.Length; offset += 160)
            gate.AddOutput(TimeSpan.FromSeconds(startSeconds + offset / (double)SampleRate), samples[offset..Math.Min(offset + 160, samples.Length)]);
    }

    private static MeetingAudioPiece Mic(float[] samples, double startSeconds) =>
        new(MeetingChannel.Me, TimeSpan.FromSeconds(startSeconds), TimeSpan.FromSeconds(startSeconds + samples.Length / (double)SampleRate), samples);

    /// <summary>What the mic hears of <paramref name="played"/> through the speakers: quieter, 120 ms late, with a little room noise.</summary>
    private static float[] HeardThroughTheSpeakers(float[] played)
    {
        Random noise = new(7);
        int delay = (int)(0.12 * SampleRate);
        return [.. played.Select((_, index) => (index >= delay ? 0.3f * played[index - delay] : 0) + (float)(noise.NextDouble() - 0.5) * 0.002f)];
    }

    [Fact]
    public void AMicPieceThatFollowsWhatThePcPlayed_IsEcho_ButMyOwnVoiceOverTheCallIsNot()
    {
        using ConsoleCapture console = new();
        MeetingEchoGate gate = new();
        float[] call = Voice(seed: 1, seconds: 6);
        Play(gate, call, startSeconds: 5);

        Assert.True(gate.IsEcho(Mic(HeardThroughTheSpeakers(call)[..(4 * SampleRate)], startSeconds: 5)));
        Assert.False(gate.IsEcho(Mic(Voice(seed: 2, seconds: 4), startSeconds: 5.5))); // I talk while they talk, with headphones.
        Assert.Matches(@"Meeting echo check: 4\.0 s mic piece, loudness match (0\.9\d|1\.00): dropped as echo\.", console.Text);
        Assert.Matches(@"Meeting echo check: 4\.0 s mic piece, loudness match -?0\.\d\d: kept\.", console.Text);
    }

    [Fact]
    public void WithNothingPlayed_ATooShortPiece_OrASteadyHum_NothingIsEcho_AndNothingIsLogged()
    {
        using ConsoleCapture console = new();
        MeetingEchoGate gate = new();
        Play(gate, Voice(seed: 3, seconds: 2), startSeconds: -0.01); // The first buffer's start is before the clock: skipped.

        Assert.False(gate.IsEcho(Mic(Voice(seed: 4, seconds: 2), startSeconds: 30))); // The PC was silent then.
        Assert.False(gate.IsEcho(Mic(Voice(seed: 3, seconds: 0.1), startSeconds: 0))); // 100 ms: too short to judge.
        Assert.False(gate.IsEcho(Mic(new float[2 * SampleRate], startSeconds: 0))); // A flat line matches nothing.
        Assert.DoesNotContain("Meeting echo check", console.Text);
    }

    [Fact]
    public void OnlyTheLastMinuteOfOutputIsKept()
    {
        MeetingEchoGate gate = new();
        float[] call = Voice(seed: 5, seconds: 3);
        Play(gate, call, startSeconds: 0);
        Play(gate, Voice(seed: 6, seconds: 3), startSeconds: 60); // Takes the slots the first second's loudness used.

        Assert.False(gate.IsEcho(Mic(HeardThroughTheSpeakers(call), startSeconds: 0)));
    }

    [Theory]
    [InlineData("confirm the launch date for the dashboard", 10.4, true)] // Most of my words are theirs, at the same time.
    [InlineData("Can you confirm the launch date for the dashboard?", 14, false)] // The same words, 4 s later: I'm repeating it.
    [InlineData("the launch date", 10, true)]
    [InlineData("Launch date.", 10.2, true)] // The mic cut the echo into a two-word piece (the smoke test's "Hello everyone.").
    [InlineData("Launch Friday", 10.2, false)]
    [InlineData("Yes.", 10, false)] // A short line must match their whole line, not one word of it.
    [InlineData("...", 10, false)]
    public void AMeLine_IsAnEchoOfATheirLine_WhenItRepeatsTheirWords_WithinThreeSeconds(string mine, double atSeconds, bool isEcho)
    {
        MeetingLine theirs = new(TimeSpan.FromSeconds(10), "Speaker 1", "Yes. Can you confirm the launch date for the dashboard?");
        Assert.Equal(isEcho, MeetingEchoGate.IsEchoOf(new MeetingLine(TimeSpan.FromSeconds(atSeconds), "Me", mine), theirs));
    }

    [Fact]
    public void AOneWordLine_IsAnEcho_OnlyOfTheSameOneWordLine()
    {
        MeetingLine theirs = new(TimeSpan.Zero, "Speaker 1", "Okay, we're done");
        Assert.True(MeetingEchoGate.IsEchoOf(new MeetingLine(TimeSpan.Zero, "Me", "we're done"), theirs));
        Assert.False(MeetingEchoGate.IsEchoOf(new MeetingLine(TimeSpan.Zero, "Me", "okay"), theirs));
        Assert.True(MeetingEchoGate.IsEchoOf(new MeetingLine(TimeSpan.Zero, "Me", "okay"), theirs with { Text = "Okay." }));
        Assert.False(MeetingEchoGate.IsEchoOf(new MeetingLine(TimeSpan.Zero, "Me", "okay"), theirs with { Text = "No." }));
    }
}
