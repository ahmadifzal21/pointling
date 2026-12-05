namespace Clicky.Windows.Meeting;

/// <summary>Hears speech in one channel's 16 kHz audio, a 32 ms chunk at a time, in order (it may keep state between chunks).</summary>
internal interface IMeetingSpeechDetector
{
    const int ChunkSamples = 512; // 32 ms: the chunk Silero VAD takes at 16 kHz.

    /// <returns>How likely the chunk is speech, 0..1.</returns>
    float SpeechProbability(ReadOnlySpan<float> chunk512);
}

/// <summary>
/// The fallback when Silero VAD can't load: a chunk is speech (1) when its loudness is at least three times the quietest
/// chunk so far (the room), and never under a fixed minimum, else not (0).
/// </summary>
internal sealed class LoudnessSpeechDetector : IMeetingSpeechDetector
{
    private const float MinimumQuietLoudness = 0.005f;
    private float noiseFloor = float.MaxValue;

    public float SpeechProbability(ReadOnlySpan<float> chunk512)
    {
        double sumOfSquares = 0;
        foreach (float sample in chunk512) sumOfSquares += sample * sample;
        float loudness = (float)Math.Sqrt(sumOfSquares / chunk512.Length);
        noiseFloor = Math.Min(noiseFloor, loudness);
        return loudness >= Math.Max(MinimumQuietLoudness, noiseFloor * 3) ? 1 : 0;
    }
}
