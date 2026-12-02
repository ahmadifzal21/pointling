using System.Runtime.InteropServices;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Cuts one meeting channel's 16 kHz mono audio into utterance pieces where a speech detector (Silero VAD, or loudness as a
/// fallback) stops hearing a voice, on 32 ms frames, so a short "yes" is its own piece about 0.4 s after it ends. A meeting runs
/// for hours, so only the piece in progress is held: frames before each cut are let go (at most a 10 s piece, about 640 KB),
/// while a sample count keeps every piece's Start and End measured from the meeting start. Append and AppendSilenceUntil may be
/// called from any thread; <see cref="PieceReady"/> is raised under the segmenter's lock, in order, so its handler should only
/// queue the piece.
/// </summary>
internal sealed class MeetingChannelSegmenter(MeetingChannel channel, IMeetingSpeechDetector detector)
{
    private const int FrameSamples = IMeetingSpeechDetector.ChunkSamples; // 32 ms.
    private const float SpeechStartProbability = 0.5f; // Silero's own default threshold.
    private const float SpeechContinueProbability = 0.35f; // 0.15 under the start, as Silero's get_speech_timestamps: a soft syllable doesn't end the speech.
    private const int EndPauseFrames = 13; // 416 ms without speech ends a piece: a reply shows quickly, a breath mid-sentence doesn't cut it.
    private const int PaddingFrames = 5; // 160 ms kept before the first and after the last speech frame, so word edges aren't clipped.
    private const int MinimumSpeechFrames = 8; // 256 ms: a shorter blip (a click, a cough) is dropped rather than transcribed.
    internal const int MaxPieceFrames = 312; // 10 s: keeps each decode short and the transcript live during a long turn.
    private const int CutSearchFrames = 62; // 2 s: a long piece is cut at its least speech-like frame in this window, not mid-word.
    private const long TicksPerSample = TimeSpan.TicksPerSecond / SpeechClip.SampleRateHertz; // 625, exact.

    /// <summary>A shorter gap between a channel's audio and the clock is capture jitter, not missing audio, and is not filled.</summary>
    internal static readonly TimeSpan MinimumSilenceGap = TimeSpan.FromMilliseconds(200);

    private static readonly float[] SilentFrame = new float[FrameSamples];

    private readonly object audioLock = new();
    private readonly List<float> audio = []; // The piece in progress, from pieceStartSample.
    private readonly List<(float Probability, bool IsSpeech)> frames = []; // One per whole frame of audio.
    private long pieceStartSample; // Samples of this channel before audio[0], since the meeting start.
    private bool isSpeaking; // The hysteresis state, carried across pieces.

    public event Action<MeetingAudioPiece>? PieceReady;

    /// <summary>How far this channel's audio reaches, from the meeting start.</summary>
    public TimeSpan AudioEnd
    {
        get { lock (audioLock) return TimeAt(pieceStartSample + audio.Count); }
    }

    /// <summary>Samples held for the piece in progress (bounded by the 10 s piece limit).</summary>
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
                // A frame at a time, so a long gap never allocates its length and the detector hears it as it would live.
                int count = (int)Math.Min(missingSamples, FrameSamples);
                AppendLocked(SilentFrame.AsSpan(0, count));
                missingSamples -= count;
            }
        }
    }

    /// <summary>At the meeting end: emits what is left as a last piece, if it holds enough speech.</summary>
    public void Flush()
    {
        lock (audioLock) EmitPiece(frames.Count, audio.Count);
    }

    private void AppendLocked(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
        {
            audio.Add(sample);
            if (audio.Count < (frames.Count + 1) * FrameSamples) continue;
            float probability = detector.SpeechProbability(CollectionsMarshal.AsSpan(audio)[^FrameSamples..]);
            isSpeaking = probability >= (isSpeaking ? SpeechContinueProbability : SpeechStartProbability);
            frames.Add((probability, isSpeaking));
            CutAfterFrame();
        }
    }

    private void CutAfterFrame()
    {
        int lastSpeechFrame = frames.FindLastIndex(frame => frame.IsSpeech);
        if (lastSpeechFrame < 0)
        {
            // Audio before anyone speaks is let go as it comes, so a piece's Start is when the speaking began.
            if (frames.Count > PaddingFrames) DropFront(frames.Count - PaddingFrames, (frames.Count - PaddingFrames) * FrameSamples);
        }
        else if (frames.Count - 1 - lastSpeechFrame >= EndPauseFrames)
        {
            // The last PaddingFrames of the pause stay as the lead-in of the next piece (EndPauseFrames >= 2 × PaddingFrames).
            EmitPiece(frames.Count - PaddingFrames, (frames.Count - PaddingFrames) * FrameSamples);
        }
        else if (frames.Count >= MaxPieceFrames)
        {
            int quietestFrame = frames.Count - 1;
            for (int frame = frames.Count - CutSearchFrames; frame < frames.Count; frame++)
                if (frames[frame].Probability < frames[quietestFrame].Probability) quietestFrame = frame;
            EmitPiece(quietestFrame, quietestFrame * FrameSamples);
            CutAfterFrame(); // A remainder without speech is trimmed to the padding.
        }
    }

    /// <summary>Emits the first <paramref name="sampleCount"/> held samples as a piece, if they hold enough speech, then lets them go.</summary>
    private void EmitPiece(int frameCount, int sampleCount)
    {
        int speechFrames = 0, lastSpeechFrame = -1;
        for (int frame = 0; frame < frameCount; frame++)
        {
            if (!frames[frame].IsSpeech) continue;
            speechFrames++;
            lastSpeechFrame = frame;
        }
        if (speechFrames >= MinimumSpeechFrames)
        {
            int pieceSampleCount = Math.Min(sampleCount, (lastSpeechFrame + 1 + PaddingFrames) * FrameSamples);
            PieceReady?.Invoke(new MeetingAudioPiece(channel, TimeAt(pieceStartSample), TimeAt(pieceStartSample + pieceSampleCount),
                audio.GetRange(0, pieceSampleCount).ToArray()));
        }
        DropFront(frameCount, sampleCount);
    }

    private void DropFront(int frameCount, int sampleCount)
    {
        audio.RemoveRange(0, sampleCount);
        frames.RemoveRange(0, frameCount);
        pieceStartSample += sampleCount;
    }

    private static TimeSpan TimeAt(long sample) => TimeSpan.FromTicks(sample * TicksPerSample);
}
