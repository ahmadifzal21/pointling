namespace Clicky.Windows.Tests;

public class FirstClauseTimingTests
{
    // One token per character keeps the arithmetic visible.
    private static int Characters(string text) => text.Length;

    [Fact]
    public void AClauseBoundaryAfterEnoughTokens_IsAvailableBeforeTheLineCloses()
    {
        FirstClauseTiming.Result? result = FirstClauseTiming.Analyze(
            [(100, "```clicky\nsay(\"hi, "), (200, "click the blue button, "), (300, "then save.\")\n")], Characters);

        Assert.NotNull(result);
        Assert.Equal(100, result.FirstTextMs);
        Assert.Equal(200, result.ClauseMs); // "hi," is under 15 tokens; the second comma is the cut.
        Assert.Equal(300, result.LineMs);
        Assert.Equal("hi, click the blue button,", result.Clause);
    }

    [Fact]
    public void AShortLine_IsSpokenWhole_WhenItCloses()
    {
        FirstClauseTiming.Result? result = FirstClauseTiming.Analyze([(100, "say(\"top right"), (250, ".\")")], Characters);

        Assert.Equal((250.0, 250.0, "top right."), (result!.ClauseMs, result.LineMs, result.Clause));
    }

    [Fact]
    public void ALongLineWithoutPunctuation_IsCutAtTheLastWord_OnceItHasThirtyTokens()
    {
        FirstClauseTiming.Result? result = FirstClauseTiming.Analyze(
            [(100, "say(\"open the file menu and then cho"), (400, "ose save as.\")")], Characters);

        Assert.Equal((100.0, 400.0, "open the file menu and then"), (result!.ClauseMs, result.LineMs, result.Clause));
    }

    [Fact]
    public void AReplyWithoutASayLine_HasNoResult() =>
        Assert.Null(FirstClauseTiming.Analyze([(100, "just prose")], Characters));
}
