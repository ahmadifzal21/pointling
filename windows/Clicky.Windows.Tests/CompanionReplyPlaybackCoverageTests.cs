using System.Threading.Channels;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Speaks each line as it is queued and says when it started, with a hook after each line.</summary>
file sealed class PlaybackLineSpeaker : ITextToSpeechSpeaker
{
    public List<string> SpokenTexts { get; } = [];
    public TaskCompletionSource FirstLineStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public event Action<string>? StatusChanged { add { } remove { } }
    public event Action? SoundStarted { add { } remove { } }
    public bool IsSpeaking => false;
    public void Prepare(VoiceSettings voiceSettings) { }
    public Task SpeakAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(cancellationToken))
            {
                SpokenTexts.Add(spokenLine.Text);
                spokenLine.OnStarted?.Invoke();
                FirstLineStarted.TrySetResult();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void StopSpeaking() { }
    public void Dispose() { }
}

/// <summary>Starts each line only when the test says, even after the turn was cancelled (as a line already playing would).</summary>
file sealed class HeldLineSpeaker : ITextToSpeechSpeaker
{
    public List<SpokenLine> QueuedLines { get; } = [];
    public event Action<string>? StatusChanged { add { } remove { } }
    public event Action? SoundStarted { add { } remove { } }
    public bool IsSpeaking => false;
    public void Prepare(VoiceSettings voiceSettings) { }
    public Task SpeakAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken)
    {
        await foreach (SpokenLine spokenLine in spokenLines.ReadAllAsync(CancellationToken.None)) QueuedLines.Add(spokenLine);
    }

    public void StopSpeaking() { }
    public void Dispose() { }
}

/// <summary>The pacer's less common paths: marks with no line, steps, seen notes, spreads, late marks and cancellation.</summary>
public sealed class CompanionReplyPlaybackCoverageTests
{
    [Fact]
    public void WithAVoice_TheBubbleShowsEachLineWhenItStartsPlaying_AndNotOnceTheTurnIsCancelled() => StaTestThread.Run(() =>
    {
        List<string> shownTexts = [];
        HeldLineSpeaker speaker = new();
        using CancellationTokenSource turn = new();
        ReplyPlayback playback = CreatePlayback(speaker, [], turn.Token, shownTexts: shownTexts);

        playback.AddText("first line. second sentence.\nthird line.\nlast line.\n");
        playback.Finish("");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());
        Assert.Equal([""], shownTexts); // Written, queued, not yet heard.

        speaker.QueuedLines[0].OnStarted!();
        speaker.QueuedLines[1].OnStarted!();
        speaker.QueuedLines[2].OnStarted!();
        Assert.Equal(["", "first line.", "first line. second sentence.", "first line. second sentence.\nthird line."], shownTexts);

        turn.Cancel();
        speaker.QueuedLines[3].OnStarted!();
        Assert.Equal(4, shownTexts.Count);
        Assert.Equal("first line. second sentence.\nthird line.\nlast line.", playback.VisibleText);

        List<string> silentTexts = []; // No voice: nothing to wait for, so each line shows as it arrives.
        CreatePlayback(null, [], CancellationToken.None, shownTexts: silentTexts).AddText("first line.\n");
        Assert.Equal(["first line."], silentTexts);
    });

    private static ReplyPlayback CreatePlayback(ITextToSpeechSpeaker? speaker, List<string> performedCalls,
        CancellationToken cancellationToken, Action<ProgramCall>? afterPerform = null, List<string>? shownTexts = null) =>
        new(speaker, () => { }, text => shownTexts?.Add(text), (call, lineIndex) =>
        {
            performedCalls.Add($"{call.Name}@{lineIndex}");
            afterPerform?.Invoke(call);
        }, cancellationToken);

    [Fact]
    public void MarksWithNothingToSay_ArePerformedWhenTheReplyEnds_UnlessTheTurnWasCancelled() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        ReplyPlayback playback = CreatePlayback(null, performedCalls, CancellationToken.None);
        playback.Finish("```\nring(1, 2, 3)\npoint(4, 5, \"x\")\n```");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());
        Assert.Equal(["ring@0", "point@0"], performedCalls);
        Assert.True(playback.HasMarks);

        List<string> cancelledCalls = [];
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        ReplyPlayback cancelledPlayback = CreatePlayback(null, cancelledCalls, cancelled.Token);
        cancelledPlayback.Finish("```\nring(1, 2, 3)\n```");
        Assert.Empty(cancelledCalls);
    });

    [Fact]
    public void StepsAndSeenNotes_WithoutTheirArgument_AreIgnored()
    {
        ReplyPlayback playback = CreatePlayback(null, [], CancellationToken.None);
        playback.Finish("```\nstep(\"two\")\nseen(\"\")\nseen()\nseen(\"in Word\")\n```");
        Assert.Null(playback.Step);
        Assert.Equal("\n[seen: in Word]", playback.HistoryText);

        ReplyPlayback numberedPlayback = CreatePlayback(null, [], CancellationToken.None);
        numberedPlayback.Finish("```\nstep(3)\n```");
        Assert.Equal(3, numberedPlayback.Step);
    }

    [Fact]
    public void EveryLabelledMarkKind_IsNamedInTheHistory_OnceEach() => StaTestThread.Run(() =>
    {
        ReplyPlayback playback = CreatePlayback(new PlaybackLineSpeaker(), [], CancellationToken.None);
        playback.Finish("""
            ```
            say("here")
            point(1, 1, "a")
            click(1, 1, 2, 2, "b")
            hover(1, 1, 2, 2, "c")
            ring(1, 1, 1, "d")
            box(1, 1, 2, 2, "e")
            underline(1, 1, 2, "f")
            highlight(1, 1, 2, 2, "g")
            arrow(1, 1, 2, 2, "not named")
            ring(1, 1, 1, "")
            ring(1, 1, 1)
            point(5, 5, "a")
            copy("not a mark")
            ```
            """);
        Assert.Equal("here\n[showed: a, b, c, d, e, f, g]", playback.HistoryText);
        Assert.True(playback.HasMarks);
    });

    [Fact]
    public void ACopyAlone_IsNotAMark()
    {
        ReplyPlayback playback = CreatePlayback(null, [], CancellationToken.None);
        playback.Finish("```\ncopy(\"text\")\n```");
        Assert.False(playback.HasMarks);
    }

    [Fact]
    public void AMarkArrivingAfterItsLineStartedPlaying_IsPerformedAtOnce() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        PlaybackLineSpeaker speaker = new();
        ReplyPlayback playback = CreatePlayback(speaker, performedCalls, CancellationToken.None);

        playback.AddText("```\nsay(\"look\")\n");
        StaTestThread.WaitFor(speaker.FirstLineStarted.Task);
        Assert.Equal(["look"], speaker.SpokenTexts);
        Assert.Empty(performedCalls);
        playback.AddText("ring(1, 2, 3)\n");

        Assert.Equal(["ring@0"], performedCalls);
        playback.Finish("");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());
    });

    [Fact]
    public void SeveralMarksOnOneLine_AreSpreadAcrossIt_InOrder() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        ReplyPlayback playback = CreatePlayback(new PlaybackLineSpeaker(), performedCalls, CancellationToken.None);

        playback.Finish("```\nsay(\"look\")\nring(1, 2, 3)\nbox(1, 2, 3, 4)\narrow(1, 2, 3, 4)\n```");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());

        Assert.Equal(["ring@0", "box@0", "arrow@0"], performedCalls);
    });

    [Fact]
    public void CancellingDuringASpread_DropsTheMarksStillWaiting() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        using CancellationTokenSource turnCancellation = new();
        ReplyPlayback playback = CreatePlayback(new PlaybackLineSpeaker(), performedCalls, turnCancellation.Token,
            afterPerform: _ => turnCancellation.Cancel());

        playback.Finish("```\nsay(\"look\")\nring(1, 2, 3)\nbox(1, 2, 3, 4)\n```");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());

        Assert.Equal(["ring@0"], performedCalls);
    });

    [Fact]
    public void CancellingDuringASilentReadingTime_StopsBeforeTheNextLine() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        using CancellationTokenSource turnCancellation = new();
        ReplyPlayback playback = CreatePlayback(null, performedCalls, turnCancellation.Token, afterPerform: _ => turnCancellation.Cancel());

        playback.Finish("```\nsay(\"one\")\nring(1, 2, 3)\nsay(\"two\")\nbox(1, 2, 3, 4)\n```");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());

        Assert.Equal(["ring@0"], performedCalls);
        Assert.Equal(2, playback.LineCount);
    });

    [Fact]
    public void ACancelledTurn_ShowsAndQueuesNothing() => StaTestThread.Run(() =>
    {
        List<string> shownTexts = [];
        PlaybackLineSpeaker speaker = new();
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        ReplyPlayback playback = CreatePlayback(speaker, [], cancelled.Token, shownTexts: shownTexts);

        playback.AddText("hello there.\n");

        Assert.Empty(shownTexts);
        Assert.False(playback.HasStartedSpeaking);
        Assert.False(playback.SayFiller("one sec."));
        Assert.Empty(speaker.SpokenTexts);
    });

    [Fact]
    public void AFiller_IsOnlySaidBeforeTheReply_WithASpeaker_WhileTheTurnIsOpen() => StaTestThread.Run(() =>
    {
        Assert.False(CreatePlayback(null, [], CancellationToken.None).SayFiller("one sec."));

        PlaybackLineSpeaker speaker = new();
        ReplyPlayback playback = CreatePlayback(speaker, [], CancellationToken.None);
        Assert.True(playback.SayFiller("one sec."));
        playback.AddText("it's here.\n");
        Assert.False(playback.SayFiller("again."));
        playback.Finish("");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());
        Assert.Equal(["one sec.", "it's here."], speaker.SpokenTexts);

        ReplyPlayback finishedPlayback = CreatePlayback(new PlaybackLineSpeaker(), [], CancellationToken.None);
        finishedPlayback.Finish("");
        Assert.False(finishedPlayback.SayFiller("late."));
    });

    [Fact]
    public void ASecondSentenceOfAProseLine_IsSpokenSeparately_ButCountsAsTheSameLine() => StaTestThread.Run(() =>
    {
        List<string> performedCalls = [];
        PlaybackLineSpeaker speaker = new();
        ReplyPlayback playback = CreatePlayback(speaker, performedCalls, CancellationToken.None);

        playback.Finish("It's the save button. Click it now. [POINT:5,5:save]");
        StaTestThread.WaitFor(playback.WaitUntilPlayedAsync());

        Assert.Equal(["It's the save button.", "Click it now."], speaker.SpokenTexts);
        Assert.Equal(1, playback.LineCount);
        Assert.Equal("It's the save button. Click it now.", playback.LastLineText);
        Assert.Equal(["point@0"], performedCalls);
    });
}
