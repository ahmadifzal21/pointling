using Clicky.Windows.ScreenCapture;

namespace Clicky.Windows.Tests;

public sealed class ScreenTextReaderTests
{
    [Fact]
    public void FormatContextLine_NumbersScreensInCaptureOrder()
    {
        Assert.Equal("[screen text] screen 1: File Edit View · screen 2: Inbox (3)",
            ScreenTextReader.FormatContextLine([["File", "Edit", "View"], ["Inbox (3)"]]));
    }

    [Fact]
    public void FormatContextLine_SingleScreenStillSaysScreenOne()
    {
        Assert.Equal("[screen text] screen 1: Hello", ScreenTextReader.FormatContextLine([["Hello"]]));
    }

    [Fact]
    public void FormatContextLine_SkipsEmptyScreensButKeepsTheirNumbers()
    {
        Assert.Equal("[screen text] screen 2: Error 404",
            ScreenTextReader.FormatContextLine([[], ["Error 404"], ["   ", ""]]));
    }

    [Fact]
    public void FormatContextLine_AllEmptyIsNull()
    {
        Assert.Null(ScreenTextReader.FormatContextLine([[], [" \t "]]));
        Assert.Null(ScreenTextReader.FormatContextLine([]));
    }

    [Fact]
    public void FormatContextLine_CollapsesWhitespace()
    {
        Assert.Equal("[screen text] screen 1: Save as PDF now",
            ScreenTextReader.FormatContextLine([["  Save \t as\n", "PDF   now  "]]));
    }

    [Fact]
    public void FormatContextLine_CapsAtTheLimitWithEllipsis()
    {
        string line = ScreenTextReader.FormatContextLine([[new string('a', 10_000)]])!;
        Assert.Equal("[screen text] ".Length + ScreenTextReader.MaximumScreenTextCharacters + 1, line.Length);
        Assert.EndsWith("a…", line);
    }

    [Fact]
    public void FormatContextLine_CapNeverSplitsAnEmoji()
    {
        // "screen 1: " is 10 characters, so the emoji's high surrogate lands on the last kept character.
        string line = ScreenTextReader.FormatContextLine([[new string('a', ScreenTextReader.MaximumScreenTextCharacters - 11) + "😀" + new string('b', 50)]])!;
        Assert.EndsWith("a…", line);
        Assert.DoesNotContain('\uD83D', line);
    }

    [Fact]
    public async Task ReadContextLineAsync_NoCapturesIsNull()
    {
        Assert.Null(await ScreenTextReader.ReadContextLineAsync([]));
    }
}
