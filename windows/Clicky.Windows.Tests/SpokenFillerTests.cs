using Clicky.Windows.Companion;

namespace Clicky.Windows.Tests;

public class SpokenFillerTests
{
    [Fact]
    public async Task AFillerSaidBeforeTheReply_IsSpokenFirst_AndTheReplyFollowsIt()
    {
        KokoroLocalSpeakerTests.RecordingFallbackSpeaker speaker = new();
        int speechStartingCount = 0;
        bool firstLineStarted = false;
        ReplyPlayback playback = new(speaker, () => speechStartingCount++, _ => { }, (_, _) => { }, CancellationToken.None);
        playback.FirstLineStarted += () => firstLineStarted = true;

        Assert.True(playback.SayFiller("mm, let me look."));
        Assert.Equal(0, speechStartingCount); // The filler isn't the reply: "responding" and "first line" wait for the real line.
        playback.AddText("```clicky\nsay(\"over there.\")\nseen(\"x\")\n```");
        playback.Finish("");
        // The speaker records a line's text just before it raises the line's start, so wait for both.
        await WaitUntil(() => speaker.SpokenTexts.Count == 2 && Volatile.Read(ref firstLineStarted));

        Assert.Equal(["mm, let me look.", "over there."], speaker.SpokenTexts);
        Assert.Equal(1, speechStartingCount);
        Assert.Equal("over there.", playback.VisibleText); // Not shown, not in history.
    }

    [Fact]
    public void NoFiller_OnceTheReplyIsSpeaking_OrAfterTheTurnEnded_OrWithoutASpeaker()
    {
        ReplyPlayback speaking = new(new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(), () => { }, _ => { }, (_, _) => { }, CancellationToken.None);
        speaking.AddText("```clicky\nsay(\"over there.\")\n");
        ReplyPlayback ended = new(new KokoroLocalSpeakerTests.RecordingFallbackSpeaker(), () => { }, _ => { }, (_, _) => { }, CancellationToken.None);
        ended.Stop();
        ReplyPlayback silent = new(null, () => { }, _ => { }, (_, _) => { }, CancellationToken.None);

        Assert.False(speaking.SayFiller("mm, let me look."));
        Assert.False(ended.SayFiller("mm, let me look."));
        Assert.False(silent.SayFiller("mm, let me look."));
    }

    [Fact]
    public void Fillers_Rotate()
    {
        string[] said = [.. Enumerable.Range(0, SpokenFillers.Phrases.Count).Select(_ => SpokenFillers.Next())];

        Assert.Equal(SpokenFillers.Phrases.Order(), said.Order());
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 500 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }
}
