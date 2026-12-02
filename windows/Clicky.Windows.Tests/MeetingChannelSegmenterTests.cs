using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class MeetingChannelSegmenterTests
{
    private const int FrameSamples = ParakeetLiveTranscription.FrameSamples; // 30 ms.
    private const float Speech = 0.1f, Quiet = 0f;

    [Fact]
    public void Append_CutsAPieceInTheMiddleOfEachPause_WithTimesFromTheMeetingStart()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Them);
        AppendFrames(segmenter, (20, Quiet), (40, Speech), (30, Quiet), (40, Speech));

        MeetingAudioPiece first = Assert.Single(pieces);
        Assert.Equal(MeetingChannel.Them, first.Channel);
        Assert.Equal(At(10), first.Start); // 0.3 s of the quiet before the first word is kept.
        Assert.Equal(At(70), first.End); // Mid-pause: 20 quiet frames seen, the cut is 10 frames in.
        Assert.Equal(60 * FrameSamples, first.Samples.Length);
        Assert.Equal(Speech, first.Samples[^(11 * FrameSamples)]);
        Assert.Equal(Quiet, first.Samples[^1]);

        segmenter.Flush();
        Assert.Equal(2, pieces.Count);
        Assert.Equal(At(80), pieces[1].Start);
        Assert.Equal(At(130), pieces[1].End);
        Assert.Equal(50 * FrameSamples, pieces[1].Samples.Length);
    }

    [Fact]
    public void Append_CutsARunOnAtItsQuietestMomentInTheLastTwoSecondsBeforeTwentySeconds()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (20, Quiet), (630, Speech), (1, 0.02f), (200, Speech));

        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(At(10), piece.Start);
        Assert.Equal(At(650), piece.End); // The dip at frame 650, 640 frames into the 667-frame (20 s) piece.
        Assert.Equal(640 * FrameSamples, piece.Samples.Length);
    }

    [Fact]
    public void Append_EmitsAWordTooShortForAPauseCutAtTheLimit_WithoutTheQuietAfterIt()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Me);
        AppendFrames(segmenter, (20, Quiet), (5, Speech), (700, Quiet));

        MeetingAudioPiece piece = Assert.Single(pieces); // At 667 frames, FindCut ends it without a speech check.
        Assert.Equal(At(10), piece.Start);
        Assert.Equal(At(35), piece.End); // The word's 5 frames, with 0.3 s either side.
        Assert.Equal(25 * FrameSamples, piece.Samples.Length);
    }

    [Fact]
    public void Append_HoldsAtMostOnePieceOfAudio_ThroughHalfAnHourOfTalkAndSilence()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Them);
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

        Assert.InRange(mostHeldSamples, 600 * FrameSamples, (ParakeetLiveTranscription.MaxPieceFrames + 1) * FrameSamples);
        Assert.InRange(segmenter.HeldSampleCount, 0, 11 * FrameSamples); // Silence is let go as it comes.
        Assert.Equal(TimeSpan.FromMinutes(30), segmenter.AudioEnd);
        Assert.InRange(pieces.Count, 300, 400);
        Assert.All(pieces, piece => Assert.InRange(piece.End - piece.Start, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(20)));
        Assert.All(pieces.Zip(pieces.Skip(1)), pair => Assert.True(pair.First.End <= pair.Second.Start));
    }

    [Fact]
    public void AppendSilenceUntil_FillsALoopbackGap_SoTimesMatchTheMeetingClock()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Them);
        AppendFrames(segmenter, (20, Quiet), (40, Speech));
        segmenter.AppendSilenceUntil(TimeSpan.FromSeconds(10)); // Nothing played for 8.2 s, so no packets came.
        Assert.Equal(TimeSpan.FromSeconds(10), segmenter.AudioEnd);
        AppendFrames(segmenter, (40, Speech));
        segmenter.Flush();

        Assert.Equal(2, pieces.Count);
        Assert.Equal(At(10), pieces[0].Start);
        Assert.Equal(At(70), pieces[0].End);
        Assert.Equal(TimeSpan.FromSeconds(9.69), pieces[1].Start); // 0.3 s before the 30 ms frame the speech starts in.
        Assert.Equal(TimeSpan.FromSeconds(11.2), pieces[1].End);
    }

    [Fact]
    public void AppendSilenceUntil_IgnoresJitterAndPastTimes_AndHoldsNoMoreThanAFewFramesOfALongGap()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Them);
        segmenter.Append(Filled(10 * FrameSamples, Quiet)); // The room first: quiet is measured against the quietest moment.
        segmenter.Append(Filled(16000 - 10 * FrameSamples, Speech));
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(1199)); // A late packet, not a gap.
        Assert.Equal(TimeSpan.FromSeconds(1), segmenter.AudioEnd);
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(500));
        Assert.Equal(TimeSpan.FromSeconds(1), segmenter.AudioEnd);
        segmenter.AppendSilenceUntil(TimeSpan.FromMilliseconds(1200) + TimeSpan.FromTicks(624)); // Partial samples don't count.
        Assert.Equal(TimeSpan.FromMilliseconds(1200), segmenter.AudioEnd);

        segmenter.AppendSilenceUntil(TimeSpan.FromHours(2));
        Assert.Equal(TimeSpan.FromHours(2), segmenter.AudioEnd);
        Assert.InRange(segmenter.HeldSampleCount, 0, 11 * FrameSamples);
        MeetingAudioPiece piece = Assert.Single(pieces);
        Assert.Equal(TimeSpan.FromSeconds(1.32), piece.End); // The pause after the second of speech.
    }

    [Fact]
    public void Flush_EmitsAPartialPieceWithItsLastPartialFrame_AndNothingWhenThereIsNoSound()
    {
        (MeetingChannelSegmenter segmenter, List<MeetingAudioPiece> pieces) = Create(MeetingChannel.Me);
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
        MeetingChannelSegmenter segmenter = new(MeetingChannel.Me);
        AppendFrames(segmenter, (10, Quiet), (20, Speech));
        segmenter.Flush();
        Assert.Equal(0, segmenter.HeldSampleCount);
    }

    private static (MeetingChannelSegmenter, List<MeetingAudioPiece>) Create(MeetingChannel channel)
    {
        MeetingChannelSegmenter segmenter = new(channel);
        List<MeetingAudioPiece> pieces = [];
        segmenter.PieceReady += pieces.Add;
        return (segmenter, pieces);
    }

    /// <summary>Appends runs of 30 ms frames of a steady level, in 50 ms buffers like the microphone's.</summary>
    private static void AppendFrames(MeetingChannelSegmenter segmenter, params (int Frames, float Level)[] runs)
    {
        float[] samples = runs.SelectMany(run => Enumerable.Repeat(run.Level, run.Frames * FrameSamples)).ToArray();
        for (int start = 0; start < samples.Length; start += 800) segmenter.Append(samples[start..Math.Min(samples.Length, start + 800)]);
    }

    private static float[] Filled(int count, float level) => Enumerable.Repeat(level, count).ToArray();

    private static TimeSpan At(int frame) => TimeSpan.FromMilliseconds(frame * 30);
}
