using System.Runtime.InteropServices;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Cuts one meeting channel's 16 kHz mono audio into utterance pieces at pauses, with the dictation notepad's rules
/// (<see cref="ParakeetLiveTranscription.FindCut"/> on 30 ms loudness frames, quiet from
/// <see cref="ParakeetLiveTranscription.QuietLoudness"/>). Unlike a dictation, a meeting runs for hours, so only the piece in
/// progress is held: audio and loudness frames before each cut are let go (at most a 20 s piece, about 1.3 MB), while a sample
/// count keeps every piece's Start and End measured from the meeting start. Append and AppendSilenceUntil may be called from
/// any thread; <see cref="PieceReady"/> is raised under the segmenter's lock, in order, so its handler should only queue the piece.
/// </summary>
internal sealed class MeetingChannelSegmenter(MeetingChannel channel)
{
    private const int FrameSamples = ParakeetLiveTranscription.FrameSamples;
    private const int EdgeFrames = ParakeetLiveTranscription.PauseFrames / 2; // 0.3 s kept before the first and after the last sound.
    private const long TicksPerSample = TimeSpan.TicksPerSecond / SpeechClip.SampleRateHertz; // 625, exact.

    /// <summary>A shorter gap between a channel's audio and the clock is capture jitter, not missing audio, and is not filled.</summary>
    internal static readonly TimeSpan MinimumSilenceGap = TimeSpan.FromMilliseconds(200);

    private static readonly float[] SilentFrame = new float[FrameSamples];

    private readonly object audioLock = new();
    private readonly List<float> audio = []; // The piece in progress, from pieceStartSample.
    private readonly List<float> frameLoudness = []; // One per whole 30 ms frame of audio.
    private long pieceStartSample; // Samples of this channel before audio[0], since the meeting start.
    private float noiseFloor = float.MaxValue;

    public event Action<MeetingAudioPiece>? PieceReady;

    /// <summary>How far this channel's audio reaches, from the meeting start.</summary>
    public TimeSpan AudioEnd
    {
        get { lock (audioLock) return TimeAt(pieceStartSample + audio.Count); }
    }

    /// <summary>Samples held for the piece in progress (bounded by the 20 s piece limit).</summary>
    internal int HeldSampleCount
    {
        get { lock (audioLock) return audio.Count; }
    }

    public void Append(float[] samples16k)
    {
        lock (audioLock) AppendLocked(samples16k);
    }

    /// <summary>
    /// Fills the channel with quiet up to <paramref name="meetingTime"/>, so a loopback that sent nothing while nothing played (or a
    /// device restart) keeps its timestamps on the meeting clock, in step with the other channel. Call it with the start time of
    /// the next buffer before appending it. Gaps under <see cref="MinimumSilenceGap"/> are ignored: the quiet can only be added,
    /// never taken back, so filling every bit of jitter would push the channel ahead of the clock.
    /// </summary>
    public void AppendSilenceUntil(TimeSpan meetingTime)
    {
        lock (audioLock)
        {
            long missingSamples = meetingTime.Ticks / TicksPerSample - (pieceStartSample + audio.Count);
            if (missingSamples * TicksPerSample < MinimumSilenceGap.Ticks) return;
            while (missingSamples > 0)
            {
                // A frame at a time, so a long gap never allocates its length and pauses are cut as they would be live.
                int count = (int)Math.Min(missingSamples, FrameSamples);
                AppendLocked(SilentFrame.AsSpan(0, count));
                missingSamples -= count;
            }
        }
    }

    /// <summary>At the meeting end: emits what is left as a last piece, if it holds any sound.</summary>
    public void Flush()
    {
        lock (audioLock) EmitPiece(frameLoudness.Count, audio.Count, ParakeetLiveTranscription.QuietLoudness(noiseFloor));
    }

    private void AppendLocked(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            audio.Add(sample);
            if (audio.Count < (frameLoudness.Count + 1) * FrameSamples) continue;
            double sumOfSquares = 0;
            foreach (float frameSample in CollectionsMarshal.AsSpan(audio)[^FrameSamples..]) sumOfSquares += frameSample * frameSample;
            float loudness = (float)Math.Sqrt(sumOfSquares / FrameSamples);
            frameLoudness.Add(loudness);
            noiseFloor = Math.Min(noiseFloor, loudness);
            CutAtPause();
        }
    }

    /// <summary>Checked after every frame, so a cut lands where the dictation's (checked per 50 ms buffer) would.</summary>
    private void CutAtPause()
    {
        float quietLoudness = ParakeetLiveTranscription.QuietLoudness(noiseFloor);
        if (ParakeetLiveTranscription.FindCut(frameLoudness, 0, quietLoudness) is { } cutFrame)
        {
            EmitPiece(cutFrame, cutFrame * FrameSamples, quietLoudness);
        }
        else if (frameLoudness.Count > EdgeFrames && frameLoudness.TrueForAll(loudness => loudness < quietLoudness))
        {
            // Quiet before anyone speaks is let go as it comes, so a piece's Start is when the speaking began and a long
            // silence is never held or decoded.
            DropFront(1, FrameSamples);
        }
    }

    /// <summary>Emits the first <paramref name="sampleCount"/> held samples as a piece, if they hold a sound, then lets them go.</summary>
    private void EmitPiece(int frameCount, int sampleCount, float quietLoudness)
    {
        int lastLoudFrame = frameCount - 1;
        while (lastLoudFrame >= 0 && frameLoudness[lastLoudFrame] < quietLoudness) lastLoudFrame--;
        if (lastLoudFrame >= 0)
        {
            // A word too short for FindCut's pause rule is only cut at the 20 s limit; the quiet after it is left out.
            int pieceSampleCount = Math.Min(sampleCount, (lastLoudFrame + 1 + EdgeFrames) * FrameSamples);
            PieceReady?.Invoke(new MeetingAudioPiece(channel, TimeAt(pieceStartSample), TimeAt(pieceStartSample + pieceSampleCount),
                audio.GetRange(0, pieceSampleCount).ToArray()));
        }
        DropFront(frameCount, sampleCount);
    }

    private void DropFront(int frameCount, int sampleCount)
    {
        audio.RemoveRange(0, sampleCount);
        frameLoudness.RemoveRange(0, frameCount);
        pieceStartSample += sampleCount;
    }

    private static TimeSpan TimeAt(long sample) => TimeSpan.FromTicks(sample * TicksPerSample);
}
