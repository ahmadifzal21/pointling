using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// The last stretch of one audio source on the meeting clock, in memory only, so a line a cloud service sends back seconds
/// later can be matched to a voice (and a microphone line checked for echo) with the audio it came from. Nothing is written
/// to disk, and <see cref="Clear"/> wipes it when the meeting ends.
/// </summary>
internal sealed class MeetingAudioHistory
{
    private readonly float[] ring;
    private readonly object gate = new();

    /// <summary>The meeting-clock sample index one past the newest sample held.</summary>
    private long heldUntil;

    public MeetingAudioHistory(TimeSpan keep)
    {
        ring = new float[(int)(keep.TotalSeconds * SpeechClip.SampleRateHertz)];
    }

    /// <summary>Samples that began at <paramref name="start"/> on the meeting clock; a gap since the last ones reads as silence.</summary>
    public void Append(TimeSpan start, float[] samples)
    {
        long startIndex = SampleIndex(start);
        lock (gate)
        {
            for (long index = Math.Max(heldUntil, startIndex - ring.Length); index < startIndex; index++) ring[index % ring.Length] = 0;
            for (int offset = 0; offset < samples.Length; offset++)
            {
                long index = startIndex + offset;
                if (index >= 0) ring[index % ring.Length] = samples[offset];
            }
            heldUntil = Math.Max(heldUntil, startIndex + samples.Length);
        }
    }

    /// <summary>The audio between two meeting times, cut to what is still held; empty when none of it is.</summary>
    public float[] Slice(TimeSpan start, TimeSpan end)
    {
        lock (gate)
        {
            long from = Math.Max(Math.Max(SampleIndex(start), heldUntil - ring.Length), 0);
            long to = Math.Min(SampleIndex(end), heldUntil);
            if (to <= from) return [];
            float[] slice = new float[to - from];
            for (long index = from; index < to; index++) slice[index - from] = ring[index % ring.Length];
            return slice;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            Array.Clear(ring);
            heldUntil = 0;
        }
    }

    private static long SampleIndex(TimeSpan time) => (long)Math.Round(time.TotalSeconds * SpeechClip.SampleRateHertz);
}
