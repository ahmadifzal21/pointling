using System.Globalization;
using System.Text.RegularExpressions;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Without headphones the microphone also hears the call from the speakers, and those words would come back as "Me". Two
/// checks catch that echo:
/// <list type="number">
/// <item><see cref="IsEcho"/>, before decoding: a mic piece whose loudness rises and falls with what the PC was playing (20 ms
/// frames, the mic up to 400 ms behind) is the call coming back, and is dropped. With headphones the mic doesn't hear the
/// call, the two don't move together, and nothing is dropped; the same goes for Clicky's own voice on the speakers.</item>
/// <item><see cref="IsEchoOf"/>, after decoding: a "Me" line saying a "Them" line's words within 3 s.</item>
/// </list>
/// Only the output's loudness per 20 ms is kept, for the last minute, in memory; never any audio.
/// </summary>
internal sealed class MeetingEchoGate(float echoCorrelation = MeetingEchoGate.DefaultEchoCorrelation)
{
    /// <summary>
    /// The loudness correlation from which a mic piece counts as echo. A starting point from synthetic tests (an echo alone scores
    /// about 0.9 and up, two independent voices about 0); real speaker-mode calls' logged scores should set it.
    /// </summary>
    public const float DefaultEchoCorrelation = 0.6f;

    internal const int FrameSamples = 320; // 20 ms at 16 kHz.
    internal static readonly TimeSpan EchoTextWindow = TimeSpan.FromSeconds(3);
    private const int HistoryFrames = 3000; // 60 s, longer than any piece.
    private const int EarliestLagFrames = -5; // The two channels' clocks can be 100 ms apart either way (device buffering).
    private const int LatestLagFrames = 20; // Speaker to mic plus buffering: up to 400 ms behind.
    private const int MinimumFrames = 10; // Under 200 ms, two loudness curves match by chance.
    private const double SilentOutputLoudness = 0.001; // About -60 dBFS: the PC played nothing.
    private const long TicksPerSample = TimeSpan.TicksPerSecond / SpeechClip.SampleRateHertz;

    private readonly Lock gate = new();
    private readonly double[] outputEnergy = new double[HistoryFrames]; // Sum of squares per frame, every output source added.
    private readonly long[] frameInSlot = [.. Enumerable.Repeat(-1L, HistoryFrames)];

    /// <summary>A buffer the PC played (any output source), starting at <paramref name="start"/> on the meeting clock.</summary>
    public void AddOutput(TimeSpan start, float[] samples)
    {
        long firstSample = start.Ticks / TicksPerSample;
        lock (gate)
            for (int index = 0; index < samples.Length; index++)
            {
                long sample = firstSample + index;
                if (sample < 0) continue; // Before the meeting clock started.
                long frame = sample / FrameSamples;
                int slot = (int)(frame % HistoryFrames);
                if (frameInSlot[slot] != frame) (frameInSlot[slot], outputEnergy[slot]) = (frame, 0);
                outputEnergy[slot] += samples[index] * samples[index];
            }
    }

    /// <summary>Whether a mic piece is the call (or anything else the PC played) coming back through the speakers.</summary>
    public bool IsEcho(MeetingAudioPiece microphonePiece)
    {
        int frameCount = microphonePiece.Samples.Length / FrameSamples;
        if (frameCount < MinimumFrames) return false;
        double[] microphone = new double[frameCount];
        for (int frame = 0; frame < frameCount; frame++)
            microphone[frame] = Loudness(SumOfSquares(microphonePiece.Samples.AsSpan(frame * FrameSamples, FrameSamples)));
        long firstFrame = microphonePiece.Start.Ticks / TicksPerSample / FrameSamples;
        double bestCorrelation = double.NegativeInfinity;
        lock (gate)
            for (int lag = EarliestLagFrames; lag <= LatestLagFrames; lag++)
            {
                double[] output = [.. Enumerable.Range(0, frameCount).Select(frame => Loudness(OutputEnergy(firstFrame + frame - lag)))];
                if (output.Max() < SilentOutputLoudness) continue;
                double correlation = Correlation(microphone, output);
                if (correlation > bestCorrelation) bestCorrelation = correlation; // A flat curve's NaN never wins.
            }
        if (double.IsNegativeInfinity(bestCorrelation)) return false; // The PC played nothing then, or the mic heard a steady hum.
        bool isEcho = bestCorrelation >= echoCorrelation;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Meeting echo check: {frameCount * FrameSamples / (double)SpeechClip.SampleRateHertz:F1} s mic piece, loudness match {bestCorrelation:F2}: {(isEcho ? "dropped as echo" : "kept")}."));
        return isEcho;
    }

    /// <summary>
    /// Whether "Me" line <paramref name="mine"/> repeats "Them" line <paramref name="theirs"/>: within 3 s, and at least 60 % of
    /// its words are theirs (so both words of a two-word line: the mic often cuts the echo into short pieces, like "Hello
    /// everyone."). A one-word line must be their whole line, so a "yes" isn't taken for an echo of any sentence with a "yes" in it.
    /// </summary>
    public static bool IsEchoOf(MeetingLine mine, MeetingLine theirs)
    {
        if ((mine.Start - theirs.Start).Duration() > EchoTextWindow) return false;
        string[] myWords = Words(mine.Text);
        List<string> theirWords = [.. Words(theirs.Text)];
        if (myWords.Length <= 1) return myWords.Length == 1 && theirWords is [var only] && only == myWords[0];
        int shared = myWords.Count(theirWords.Remove); // Each of their words matches once.
        return shared >= 0.6 * myWords.Length;
    }

    private static string[] Words(string text) => [.. Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}']+").Select(match => match.Value)];

    private double OutputEnergy(long frame) =>
        frame >= 0 && frameInSlot[frame % HistoryFrames] == frame ? outputEnergy[frame % HistoryFrames] : 0;

    private static double SumOfSquares(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float sample in samples) sum += sample * sample;
        return sum;
    }

    private static double Loudness(double sumOfSquares) => Math.Sqrt(sumOfSquares / FrameSamples);

    /// <summary>Pearson correlation; NaN when either curve is flat.</summary>
    internal static double Correlation(double[] first, double[] second)
    {
        double firstMean = first.Average(), secondMean = second.Average();
        double covariance = 0, firstVariance = 0, secondVariance = 0;
        for (int index = 0; index < first.Length; index++)
        {
            double firstDeviation = first[index] - firstMean, secondDeviation = second[index] - secondMean;
            covariance += firstDeviation * secondDeviation;
            firstVariance += firstDeviation * firstDeviation;
            secondVariance += secondDeviation * secondDeviation;
        }
        return covariance / Math.Sqrt(firstVariance * secondVariance);
    }
}
