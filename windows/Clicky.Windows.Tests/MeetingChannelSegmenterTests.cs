using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingChannelSegmenterTests
{
    private const int FrameSamples = IMeetingSpeechDetector.ChunkSamples; // 32 ms.
    private const float Speech = 0.9f, Quiet = 0f;

    /// <summary>Hears each frame's first sample as its speech probability, so a test writes the probabilities into the audio.</summary>
    private sealed class ScriptedDetector : IMeetingSpeechDetector
    {
        public int Calls { get; private set; }

        public float SpeechProbability(ReadOnlySpan<float> chunk512)
        {
            Assert.Equal(FrameSamples, chunk512.Length);
            Calls++;
            return chunk512[0];
        }
    }

    [Fact]
    public void Append_EndsAShortYes416MillisecondsAfterIt_WithPaddingEitherSide()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Them);
        AppendFrames(segmenter, (20, Quiet), (10, Speech), (12, Quiet));
        Assert.Empty(pieces); // 384 ms of pause is not yet the end.
        AppendFrames(segmenter, (1, Quiet));

        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(MeetingChannel.Them, piece.Channel);
        Assert.Equal(At(15), piece.Start); // 160 ms before the first speech frame.
        Assert.Equal(At(35), piece.End); // 160 ms after the last.
        Assert.Equal(20 * FrameSamples, piece.Samples.Length);
        Assert.Equal(Speech, piece.Samples[5 * FrameSamples]);
        Assert.Equal(Quiet, piece.Samples[^1]);
        Assert.Equal(5 * FrameSamples, segmenter.HeldSampleCount); // The pause's last 160 ms lead into the next piece.
    }

    [Fact]
    public void Append_StartsSpeechAtHalf_AndKeepsItUntilUnder035()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (40, 0.49f)); // Never speech: only the padding is held.
        Assert.Equal(5 * FrameSamples, segmenter.HeldSampleCount);
        AppendFrames(segmenter, (1, 0.5f), (9, 0.35f), (12, 0.34f));
        Assert.Empty(pieces);
        AppendFrames(segmenter, (1, 0.34f));

        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(35), piece.Start);
        Assert.Equal(At(55), piece.End); // Ten speech frames: the 0.5 one and the nine at 0.35.
    }

    [Fact]
    public void Append_DropsUnder256MillisecondsOfSpeech()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (5, Quiet), (7, Speech), (20, Quiet));
        Assert.Empty(pieces);
        Assert.Equal(5 * FrameSamples, segmenter.HeldSampleCount);

        AppendFrames(segmenter, (8, Speech), (20, Quiet));
        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(32 - 5), piece.Start);
        Assert.Equal(At(40 + 5), piece.End);
    }

    [Fact]
    public void Append_CutsATenSecondRunOnAtItsLeastSpeechLikeFrameInTheLastTwoSeconds_AndCarriesTheRestOn()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (5, Quiet), (240, Speech), (1, 0.4f), (40, Speech), (1, 0.6f), (100, Speech));

        MeetingAudioPiece first = Assert.Single(pieces);
        Assert.Equal(TimeSpan.Zero, first.Start);
        Assert.Equal(At(286), first.End); // The 0.6 frame; the lower 0.4 one at 245 is outside the last 2 s of the 312 frames.
        Assert.Equal(286 * FrameSamples, first.Samples.Length);

        segmenter.Flush();
        Assert.Equal(2, pieces.Count);
        Assert.Equal(At(286), pieces[1].Start); // The rest starts the next piece, with no gap and no overlap.
        Assert.Equal(At(387), pieces[1].End);
    }

    [Fact]
    public void Append_TrimsARemainderWithoutSpeechAfterATenSecondCut_ToThePadding()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (5, Quiet), (297, Speech), (1, 0.1f), (9, 0.2f)); // The pause is 320 ms when the 10 s are up.

        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(302), piece.End);
        Assert.Equal(5 * FrameSamples, segmenter.HeldSampleCount);
        AppendFrames(segmenter, (20, Quiet));
        segmenter.Flush();
        Assert.Single(pieces);
    }

    [Fact]
    public void Append_HoldsAtMostOnePieceOfAudio_ThroughHalfAnHourOfTalkAndSilence()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Them);
        int mostHeldSamples = 0;
        float[] speechBuffer = Filled(1600, Speech), quietBuffer = Filled(1600, Quiet); // 100 ms buffers, as captured.
        for (int second = 0; second < 1800; second++)
        {
            // After a quiet second: phrases of 3 s with 1 s pauses, a minute-long run-on every 10 minutes, and silence for the
            // last five minutes.
            bool isSpeaking = second > 0 && second < 1500 && (second % 600 < 60 || second % 4 != 3);
            for (int buffer = 0; buffer < 10; buffer++)
            {
                segmenter.Append(isSpeaking ? speechBuffer : quietBuffer);
                mostHeldSamples = Math.Max(mostHeldSamples, segmenter.HeldSampleCount);
            }
        }

        Assert.InRange(mostHeldSamples, 300 * FrameSamples, (MeetingChannelSegmenter.MaxPieceFrames + 1) * FrameSamples);
        Assert.InRange(segmenter.HeldSampleCount, 0, 6 * FrameSamples); // Silence is let go as it comes.
        Assert.Equal(TimeSpan.FromMinutes(30), segmenter.AudioEnd);
        Assert.InRange(pieces.Count, 300, 400);
        Assert.All(pieces, piece => Assert.InRange(piece.End - piece.Start, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(10)));
        Assert.All(pieces.Zip(pieces.Skip(1)), pair => Assert.True(pair.First.End <= pair.Second.Start));
    }

    [Fact]
    public void AppendSilenceUntil_FillsALoopbackGapThroughTheDetector_SoTimesMatchTheMeetingClock()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, ScriptedDetector detector) = Create(MeetingChannel.Them);
        AppendFrames(segmenter, (20, Quiet), (40, Speech));
        segmenter.AppendSilenceUntil(TimeSpan.FromSeconds(10)); // Nothing played for 8.08 s, so no packets came.
        Assert.Equal(TimeSpan.FromSeconds(10), segmenter.AudioEnd);
        AppendFrames(segmenter, (40, Speech));
        segmenter.Flush();

        Assert.Equal(352, detector.Calls); // Every whole frame of the 11.28 s, the silence included.
        Assert.Equal(2, pieces.Count);
        Assert.Equal(At(15), pieces[0].Start);
        Assert.Equal(At(65), pieces[0].End);
        // 10 s is half-way through frame 312, which starts quiet; speech is heard from frame 313.
        Assert.Equal(At(308), pieces[1].Start);
        Assert.Equal(TimeSpan.FromSeconds(11.28), pieces[1].End);
    }

    [Fact]
    public void AppendSilenceUntil_IgnoresJitterAndPastTimes_AndHoldsNoMoreThanThePaddingOfALongGap()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Them);
        segmenter.Append(Filled(16000, Speech));
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(1199)); // A late packet, not a gap.
        Assert.Equal(TimeSpan.FromSeconds(1), segmenter.AudioEnd);
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.FromSeconds(1), segmenter.AudioEnd);
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(1200) + TimeSpan.FromTicks(624)); // Partial samples don't count.
        Assert.Equal(TimeSpan.FromMilliseconds(1200), segmenter.AudioEnd);

        segmenter.AppendSilenceUntil(TimeSpan.FromHours(2));
        Assert.Equal(TimeSpan.FromHours(2), segmenter.AudioEnd);
        Assert.InRange(segmenter.HeldSampleCount, 0, 6 * FrameSamples);
        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(TimeSpan.Zero, piece.Start);
        Assert.Equal(At(37), piece.End); // Frame 31 starts inside the second of speech; 160 ms after it.
    }

    [Fact]
    public void Flush_EmitsAPartialPieceWithItsLastPartialFrame_AndNothingWithoutSpeech()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces, _) = Create(MeetingChannel.Me);
        segmenter.Flush();
        segmenter.Append(Filled(5 * FrameSamples, Quiet));
        segmenter.Flush();
        Assert.Empty(pieces);
        Assert.Equal(0, segmenter.HeldSampleCount);

        segmenter.Append(Filled(20 * FrameSamples + 100, Speech));
        segmenter.Flush();
        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(5), piece.Start);
        Assert.Equal(At(25) + TimeSpan.FromTicks(100 * 625), piece.End);
        Assert.Equal(20 * FrameSamples + 100, piece.Samples.Length);

        segmenter.Append(Filled(FrameSamples, Speech)); // The timeline goes on after a flush.
        Assert.Equal(At(26) + TimeSpan.FromTicks(100 * 625), segmenter.AudioEnd);
    }

    [Fact]
    public void Flush_WithNobodyListening_StillLetsThePieceGo()
    {
        MeetingChannelSegmenter segmenter = new(MeetingChannel.Me, new ScriptedDetector());
        AppendFrames(segmenter, (10, Quiet), (20, Speech));
        segmenter.Flush();
        Assert.Equal(0, segmenter.HeldSampleCount);
    }

    [Fact]
    public void TheLoudnessFallback_HearsSpeechByLoudness()
    {
        MeetingChannelSegmenter segmenter = new(MeetingChannel.Me, new LoudnessSpeechDetector());
        List<MeetingAudioPiece> pieces = [];
        segmenter.PieceReady += pieces.Add;
        AppendFrames(segmenter, (10, 0f), (20, 0.1f), (13, 0f));

        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(5), piece.Start);
        Assert.Equal(At(35), piece.End);
    }

    [Fact]
    public void LoudnessDetector_IsSpeechAtThreeTimesTheQuietestChunk_AndNeverUnderTheMinimum()
    {
        LoudnessSpeechDetector detector = new();
        Assert.Equal(0, detector.SpeechProbability(Filled(FrameSamples, 0.001f))); // The room.
        Assert.Equal(1, detector.SpeechProbability(Filled(FrameSamples, 0.1f)));
        Assert.Equal(0, detector.SpeechProbability(Filled(FrameSamples, 0.004f))); // Over 3 × 0.001 but under the 0.005 minimum.
        Assert.Equal(1, detector.SpeechProbability(Filled(FrameSamples, 0.006f)));
    }

    private static (MeetingChannelSegmenter, List<MeetingAudioPiece>, ScriptedDetector) Create(MeetingChannel channel)
    {
        ScriptedDetector detector = new();
        MeetingChannelSegmenter segmenter = new(channel, detector);
        List<MeetingAudioPiece> pieces = [];
        segmenter.PieceReady += pieces.Add;
        return (segmenter, pieces, detector);
    }

    /// <summary>Appends runs of 32 ms frames of a steady value, in 50 ms buffers like the microphone's.</summary>
    private static void AppendFrames(MeetingChannelSegmenter segmenter, params (int Frames, float Level)[] runs)
    {
        float[] samples = runs.SelectMany(run => Enumerable.Repeat(run.Level, run.Frames * FrameSamples)).ToArray();
        for (int start = 0; start < samples.Length; start += 800) segmenter.Append(samples[start..Math.Min(samples.Length, start + 800)]);
    }

    private static float[] Filled(int count, float level) => Enumerable.Repeat(level, count).ToArray();

    private static TimeSpan At(int frame) => TimeSpan.FromTicks(frame * FrameSamples * 625L);
}
