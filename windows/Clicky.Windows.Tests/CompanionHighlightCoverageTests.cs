using Clicky.Windows.Automation;
using System.Windows;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>A mouse hook the test can fire.</summary>
file sealed class HighlightFiringMouse : IMouseEventSource
{
    public event Action<LowLevelMouseEvent>? MouseEventObserved;
    public void Fire(LowLevelMouseEventKind kind, int x, int y, long milliseconds) => MouseEventObserved?.Invoke(new LowLevelMouseEvent(kind, x, y, milliseconds));
    public IDisposable Acquire() => new HighlightLease();
}

file sealed class HighlightLease : IDisposable
{
    public void Dispose() { }
}

/// <summary>E11 T11.23: the highlighter's hook path, its dwell and spacing rules, and reading the text under the stroke.</summary>
public sealed class CompanionHighlightCoverageTests
{
    private static readonly PixelRect Monitor = new(0, 0, 1920, 1080);

    [Fact]
    public void HookMoves_CountOnlyWhileTalking_AndClicksNeverDo() => StaTestThread.Run(() =>
    {
        HighlightFiringMouse mouse = new();
        HighlightGesture gesture = new(mouse, _ => { }, () => { });
        mouse.Fire(LowLevelMouseEventKind.Move, 10, 10, 0); // Before the talk key: ignored.

        gesture.Begin();
        mouse.Fire(LowLevelMouseEventKind.Move, 100, 100, 0);
        mouse.Fire(LowLevelMouseEventKind.LeftDown, 900, 900, 5); // A click isn't part of the stroke.
        mouse.Fire(LowLevelMouseEventKind.Move, 200, 100, 10);
        HighlightStroke stroke = gesture.End()!;

        Assert.Equal([new Point(100, 100), new Point(200, 100)], stroke.Points);
        Assert.Null(gesture.End()); // Already ended.
    });

    [Fact]
    public void ALongRest_IsOneDwell_AndTinyMovesAddNoPoints() => StaTestThread.Run(() =>
    {
        HighlightGesture gesture = new(new HighlightFiringMouse(), _ => { }, () => { });
        gesture.Begin();
        gesture.AddMoveForTest(new Point(100, 100), 0);
        gesture.AddMoveForTest(new Point(140, 100), 10);
        gesture.AddMoveForTest(new Point(141, 100), 400); // Under 1.5 px from the last point, and a dwell.
        gesture.AddMoveForTest(new Point(140, 101), 800); // Still resting: no second dwell.
        HighlightStroke stroke = gesture.End()!;

        Assert.Equal(new Point(140, 100), Assert.Single(stroke.Dwells));
        Assert.Equal([new Point(100, 100), new Point(140, 100)], stroke.Points);
    });

    [Fact]
    public void AStrokeThatBarelyMoves_IsDescribedAsPointing() =>
        Assert.Equal("pointed at the center area",
            HighlightGesture.Describe(new HighlightStroke([new Point(950, 530), new Point(960, 540)], []), Monitor));

    [Fact]
    public async Task TheTextUnderTheStroke_IsTrimmedAndCapped_AndReadAtTheLastDwell()
    {
        HighlightStroke stroke = new([new Point(100, 100), new Point(300, 200)], [new Point(150, 120), new Point(250, 180)]);
        Point? readAt = null;

        string? text = await HighlightGesture.ReadTextUnderAsync(stroke, point => { readAt = point; return "  Save as  "; }, TimeSpan.FromSeconds(5));

        Assert.Equal("Save as", text);
        Assert.Equal(new Point(250, 180), readAt);
        string? longText = await HighlightGesture.ReadTextUnderAsync(stroke, _ => new string('x', 200), TimeSpan.FromSeconds(5));
        Assert.Equal(new string('x', 160) + "…", longText);
    }

    [Theory]
    [InlineData("482913", null)] // A one-time code.
    [InlineData(" 1234 ", null)]
    [InlineData("4111 1111 1111 1111", null)] // A card number, spaced...
    [InlineData("Card 4111-1111-1111-1111 ends", null)] // ...or dashed, inside other text.
    [InlineData("123", "123")]
    [InlineData("123456789", "123456789")]
    [InlineData("Order 482913 shipped", "Order 482913 shipped")]
    [InlineData("+1 555 123 4567", "+1 555 123 4567")]
    public async Task ACodeOrCardNumberUnderTheStroke_IsNotRead(string controlText, string? expected) =>
        Assert.Equal(expected, await HighlightGesture.ReadTextUnderAsync(new HighlightStroke([new Point(1, 1), new Point(50, 50)], []),
            _ => controlText, TimeSpan.FromSeconds(5)));

    [Fact]
    public async Task ARead_WhileTheLastOneStillHangs_IsSkipped()
    {
        UiaReadOperation operation = new("Highlight text");
        using ManualResetEventSlim release = new();
        HighlightStroke stroke = new([new Point(1, 1), new Point(50, 50)], []);
        try
        {
            Assert.Null(await HighlightGesture.ReadTextUnderAsync(stroke, _ => { release.Wait(TimeSpan.FromSeconds(10)); return "late"; },
                TimeSpan.FromMilliseconds(20), operation));
            bool asked = false;
            Assert.Null(await HighlightGesture.ReadTextUnderAsync(stroke, _ => { asked = true; return "Save"; }, TimeSpan.FromSeconds(5), operation));
            Assert.False(asked);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task WithoutADwell_TheStrokesCenterIsRead()
    {
        Point? readAt = null;

        await HighlightGesture.ReadTextUnderAsync(new HighlightStroke([new Point(100, 100), new Point(300, 200)], []),
            point => { readAt = point; return null; }, TimeSpan.FromSeconds(5));

        Assert.Equal(new Point(200, 150), readAt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task NoControlOrBlankText_GivesNull(string? controlText) =>
        Assert.Null(await HighlightGesture.ReadTextUnderAsync(new HighlightStroke([new Point(1, 1), new Point(50, 50)], []),
            _ => controlText, TimeSpan.FromSeconds(5)));

    [Fact]
    public async Task AFailingRead_GivesNull() =>
        Assert.Null(await HighlightGesture.ReadTextUnderAsync(new HighlightStroke([new Point(1, 1), new Point(50, 50)], []),
            _ => throw new InvalidOperationException("element not available"), TimeSpan.FromSeconds(5)));

    [Fact]
    public async Task ASlowRead_IsGivenUpOnAtTheTimeLimit()
    {
        using ManualResetEventSlim release = new();
        try
        {
            string? text = await HighlightGesture.ReadTextUnderAsync(new HighlightStroke([new Point(1, 1), new Point(50, 50)], []),
                _ => { release.Wait(TimeSpan.FromSeconds(5)); return "too late"; }, TimeSpan.FromMilliseconds(20));

            Assert.Null(text);
        }
        finally
        {
            release.Set();
        }
    }
}
