using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;
using Clicky.Windows.Overlay;
using Path = System.Windows.Shapes.Path;

namespace Clicky.Windows.Tests;

/// <summary>
/// Every kind of mark the overlay draws (E11 T11.8-T11.10), the 3D figure card (T11.30) built from reply data, and the result
/// card the user can keep. The result card's Copy goes to a fake, so the user's clipboard is never touched.
/// </summary>
public sealed class OverlayDrawingCoverageTests
{
    // --- ScreenDrawingLayer --------------------------------------------------------------------------------------------

    [Fact]
    public void EachKindOfMark_DrawsItsShape() => StaTestThread.Run(() =>
    {
        Point from = new(100, 100), to = new(200, 140);
        Assert.IsType<Path>(DrawOne(new ScreenMark(ScreenMarkKind.Underline, [from, to])));
        Assert.IsType<Path>(DrawOne(new ScreenMark(ScreenMarkKind.Arrow, [from, to])));
        Assert.IsType<Path>(DrawOne(new ScreenMark(ScreenMarkKind.Arrow, [from, from]))); // Too short for a head: a plain stroke.
        Assert.IsType<Path>(DrawOne(new ScreenMark(ScreenMarkKind.Trace, [from, to, new Point(260, 100)])));

        Rectangle wash = Assert.IsType<Rectangle>(DrawOne(new ScreenMark(ScreenMarkKind.Highlight, [to, from])));
        Assert.Equal((106, 44), (wash.Width, wash.Height));
        Assert.Equal((97, 98), (Canvas.GetLeft(wash), Canvas.GetTop(wash)));

        Border label = Assert.IsType<Border>(DrawOne(new ScreenMark(ScreenMarkKind.Label, [from]) { Text = "tabs" }));
        Assert.Equal("tabs", ((TextBlock)label.Child).Text);
        Assert.Equal("", ((TextBlock)((Border)DrawOne(new ScreenMark(ScreenMarkKind.Label, [from]))).Child).Text);
        Assert.IsType<Border>(DrawOne(new ScreenMark(ScreenMarkKind.Figure3D, [from]) { Size = new Size(200, 150) }));
    });

    [Theory]
    [InlineData("up", 180)]
    [InlineData("Left", 90)]
    [InlineData("right", -90)]
    [InlineData("down", 0)]
    [InlineData("sideways", 0)]
    [InlineData(null, 0)]
    public void AScrollHint_PointsItsWay(string? direction, double angle) => StaTestThread.Run(() =>
    {
        Path chevrons = Assert.IsType<Path>(DrawOne(new ScreenMark(ScreenMarkKind.ScrollHint, [new Point(50, 60)]) { Direction = direction }));

        TransformGroup transforms = (TransformGroup)chevrons.RenderTransform;
        Assert.Equal(angle, transforms.Children.OfType<RotateTransform>().Single().Angle);
        Assert.Equal(3, ((GeometryGroup)chevrons.Data).Children.Count);
    });

    [Theory]
    [InlineData("Tip", "body", 2)]
    [InlineData("Tip", "", 1)]
    [InlineData("", "body", 1)]
    [InlineData(null, null, 0)]
    public void ACard_ShowsOnlyTheTitleAndBodyItHas(string? title, string? body, int lineCount) => StaTestThread.Run(() =>
    {
        Border card = Assert.IsType<Border>(DrawOne(new ScreenMark(ScreenMarkKind.Card, [new Point(10, 20)]) { Title = title, Text = body }));

        Assert.Equal(lineCount, ((StackPanel)card.Child).Children.Count);
    });

    [Theory]
    [InlineData("Box")]
    [InlineData("Underline")]
    [InlineData("Highlight")]
    [InlineData("Arrow")]
    [InlineData("Trace")]
    public void TwoPointMarks_WithOnePoint_DrawNothing(string kindName) => StaTestThread.Run(() =>
    {
        ScreenDrawingLayer layer = new();
        layer.Add(new ScreenMark(Enum.Parse<ScreenMarkKind>(kindName), [new Point(10, 10)]));
        layer.Add(new ScreenMark((ScreenMarkKind)99, [new Point(10, 10)])); // A kind this build doesn't know.

        Assert.False(layer.HasMarks);
        Assert.Empty(layer.Children);
    });

    [Fact]
    public void ARingBoxOrArrow_CarriesItsNameJustOutsideIt() => StaTestThread.Run(() =>
    {
        Assert.Equal(new Point(116, 116), NameTagSpot(new ScreenMark(ScreenMarkKind.Ring, [new Point(100, 100)]) { Radius = 20, Text = "gear" }));
        Assert.Equal(new Point(16, 28), NameTagSpot(new ScreenMark(ScreenMarkKind.Arrow, [new Point(10, 20), new Point(90, 80)]) { Text = "this" }));
        Assert.Equal(new Point(96, 84), NameTagSpot(new ScreenMark(ScreenMarkKind.Box, [new Point(90, 20), new Point(10, 80)]) { Text = "panel" }));

        ScreenDrawingLayer layer = new();
        layer.Add(new ScreenMark(ScreenMarkKind.Ring, [new Point(100, 100)]) { Radius = 20, Text = "  " });
        layer.Add(new ScreenMark(ScreenMarkKind.Card, [new Point(100, 100)]) { Text = "a card's body is not a name tag" });
        Assert.Equal(2, layer.Children.Count);
    });

    [Fact]
    public void Remove_TakesAwayOnlyThatKind() => StaTestThread.Run(() =>
    {
        ScreenDrawingLayer layer = new();
        layer.Add(new ScreenMark(ScreenMarkKind.TargetRing, [new Point(50, 50)]) { Radius = 20 });
        layer.Add(new ScreenMark(ScreenMarkKind.Underline, [new Point(10, 10), new Point(60, 10)]));

        layer.Remove(ScreenMarkKind.TargetRing);

        Assert.IsType<Path>(Assert.Single(layer.Children));
        layer.Remove(ScreenMarkKind.Underline);
        Assert.False(layer.HasMarks);
    });

    [Fact]
    public void TheHighlightTrail_ReusesOneLine_AndClearingTwiceIsHarmless() => StaTestThread.Run(() =>
    {
        ScreenDrawingLayer layer = new();
        layer.ClearHighlightTrail();

        layer.SetHighlightTrail([new Point(1, 1), new Point(5, 5)]);
        Polyline trail = Assert.IsType<Polyline>(Assert.Single(layer.Children));
        layer.SetHighlightTrail([new Point(1, 1), new Point(5, 5), new Point(9, 2)]);
        Assert.Same(trail, Assert.Single(layer.Children));
        Assert.Equal(3, trail.Points.Count);

        layer.ClearHighlightTrail();
        layer.ClearHighlightTrail();
        Assert.Empty(layer.Children);
    });

    [Fact]
    public void ShortTraces_AreKeptAsTheyAre()
    {
        Assert.Empty(ScreenDrawingLayer.SmoothPoints([]));
        Assert.Equal([new Point(1, 2), new Point(3, 4)], ScreenDrawingLayer.SmoothPoints([new Point(1, 2), new Point(3, 4)]));
        List<Point> underline = ScreenDrawingLayer.UnderlinePoints(new Point(0, 10), new Point(100, 10), seed: 3);
        Assert.Equal(25, underline.Count);
        Assert.All(underline, point => Assert.InRange(point.Y, 8.6, 11.4)); // A gentle wave, never far from the line.
    }

    [Fact]
    public void AStroke_DrawsItselfOn_ThenBecomesAPlainLine() => StaTestThread.Run(() =>
    {
        // A short underline draws on in the minimum 0.2 s of real animation time. WPF only runs animations for something it
        // renders, so the layer sits in a small window far off every screen.
        ScreenDrawingLayer layer = new();
        Window host = new()
        {
            Content = layer, Width = 40, Height = 40, Left = -20000, Top = -20000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false
        };
        host.Show();
        try
        {
            layer.Add(new ScreenMark(ScreenMarkKind.Underline, [new Point(0, 0), new Point(10, 0)]));
            Path stroke = Assert.IsType<Path>(Assert.Single(layer.Children));
            Assert.NotNull(stroke.StrokeDashArray);

            Assert.True(DrawingPump.Until(() => stroke.StrokeDashArray is null, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            host.Close();
        }
    });

    private static UIElement DrawOne(ScreenMark mark)
    {
        ScreenDrawingLayer layer = new();
        layer.Add(mark);
        Assert.True(layer.HasMarks);
        return Assert.Single(layer.Children.Cast<UIElement>());
    }

    private static Point NameTagSpot(ScreenMark mark)
    {
        ScreenDrawingLayer layer = new();
        layer.Add(mark);
        Assert.Equal(2, layer.Children.Count);
        UIElement nameTag = layer.Children[1];
        Assert.Equal(mark.Text, ((TextBlock)((Border)nameTag).Child).Text);
        layer.Remove(ScreenMarkKind.Label); // The tag is its own label mark.
        Assert.Single(layer.Children);
        return new Point(Canvas.GetLeft(nameTag), Canvas.GetTop(nameTag));
    }

    // --- Figure3DCard --------------------------------------------------------------------------------------------------

    [Fact]
    public void AFigureWithNoParts_IsAnEmptyMinimumSizeViewAtItsAnchor() => StaTestThread.Run(() =>
    {
        Border card = (Border)Figure3DCard.Create(new ScreenMark(ScreenMarkKind.Figure3D, [new Point(30, 40)]));

        StackPanel content = (StackPanel)card.Child;
        Viewport3D viewport = Assert.IsType<Viewport3D>(Assert.Single(content.Children));
        Assert.Equal((160, 120), (viewport.Width, viewport.Height));
        Assert.Empty(Shapes(viewport).Children);
        Assert.IsNotType<RotateTransform3D>(Shapes(viewport).Transform); // Not turning.
        Assert.Equal((30, 40), (Canvas.GetLeft(card), Canvas.GetTop(card)));
    });

    [Fact]
    public void AFigure_ShowsItsTitlePartsAndLegend_AndSpins() => StaTestThread.Run(() =>
    {
        object?[] parts =
        [
            new Dictionary<string, object?> { ["shape"] = "box", ["label"] = "base", ["color"] = "#FF0000" },
            new Dictionary<string, object?> { ["shape"] = "sphere", ["at"] = new object?[] { 0.0, 2.0, 0.0 }, ["label"] = "  " },
            new Dictionary<string, object?> { ["shape"] = "teapot" }, // Not a shape: dropped.
            "not a part"
        ];
        ScreenMark mark = new(ScreenMarkKind.Figure3D, [new Point(0, 0)])
        {
            Title = "A ball on a box",
            Size = new Size(400, 300),
            Payload = new object?[] { "ignored", parts, new Dictionary<string, object?> { ["spin"] = true } }
        };

        StackPanel content = (StackPanel)((Border)Figure3DCard.Create(mark)).Child;

        Assert.Equal("A ball on a box", ((TextBlock)content.Children[0]).Text);
        Viewport3D viewport = (Viewport3D)content.Children[1];
        Assert.Equal((400, 300), (viewport.Width, viewport.Height));
        Assert.Equal(2, Shapes(viewport).Children.Count);
        Assert.IsType<RotateTransform3D>(Shapes(viewport).Transform);
        WrapPanel legend = (WrapPanel)content.Children[2];
        StackPanel entry = (StackPanel)Assert.Single(legend.Children)!;
        Assert.Equal("base", ((TextBlock)entry.Children[1]).Text);
        Assert.Equal(Colors.Red, ((SolidColorBrush)((Border)entry.Children[0]).Background).Color);
    });

    [Fact]
    public void SpinMustBeTrue_AndAtMostFortyPartsAreBuilt() => StaTestThread.Run(() =>
    {
        object?[] parts = Enumerable.Range(0, 50).Select(index => (object?)new Dictionary<string, object?> { ["at"] = new object?[] { (double)index % 5, 0.0, 0.0 } }).ToArray();
        ScreenMark mark = new(ScreenMarkKind.Figure3D, [new Point(0, 0)])
        {
            Payload = new object?[] { parts, new Dictionary<string, object?> { ["spin"] = "yes" } }
        };

        Viewport3D viewport = (Viewport3D)((StackPanel)((Border)Figure3DCard.Create(mark)).Child).Children[0];

        Assert.Equal(40, Shapes(viewport).Children.Count);
        Assert.IsNotType<RotateTransform3D>(Shapes(viewport).Transform); // Not turning.
    });

    [Theory]
    [InlineData(-3.0, 0.0)] // Straight down: turned over rather than about a zero axis.
    [InlineData(3.0, 3.0)] // Straight up: already along +y.
    public void AnArrowAlongTheYAxis_RunsFromItsStartToItsEnd(double endY, double expectedTop) => StaTestThread.Run(() =>
    {
        GeometryModel3D model = Figure3DCard.BuildModel(Figure3DCard.ReadPart(new()
        {
            ["shape"] = "arrow", ["from"] = new object?[] { 0.0, 0.0, 0.0 }, ["to"] = new object?[] { 0.0, endY, 0.0 }
        })!);

        Rect3D bounds = model.Bounds;
        Assert.Equal(Math.Min(0, endY), bounds.Y, 3);
        Assert.Equal(expectedTop, bounds.Y + bounds.SizeY, 3);
    });

    [Fact]
    public void MissingOrTinySizes_FallBack() => StaTestThread.Run(() =>
    {
        Figure3DCard.Part cube = Figure3DCard.ReadPart(new() { ["size"] = new object?[] { 3.0 } })!; // No shape: a box.
        Assert.Equal("box", cube.Shape);
        Rect3D cubeBounds = Figure3DCard.BuildModel(cube).Bounds;
        Assert.Equal((3, 3, 3), (cubeBounds.SizeX, cubeBounds.SizeY, cubeBounds.SizeZ));

        Rect3D sphereBounds = Figure3DCard.BuildModel(Figure3DCard.ReadPart(new() { ["shape"] = "sphere", ["size"] = new object?[] { 0.001 } })!).Bounds;
        Assert.Equal(1, sphereBounds.SizeX, 3); // A unit sphere, not a speck.
    });

    // WPF's ColorConverter also reads "ContextColor <uri> ..." and opens that colour profile (a \\server\share path would send
    // the user's Windows login hash). Only hex and named colours are read; anything else is the default, and nothing is opened.
    [Fact]
    public void AContextColor_IsNeverOpened_AndFallsBackToTheDefault() => StaTestThread.Run(() =>
    {
        string missingProfile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "OverlayDrawingCoverageTests-" + Guid.NewGuid().ToString("N"), "missing.icc");
        Color fallback = Figure3DCard.ReadColor(null);

        Assert.Equal(fallback, Figure3DCard.ReadPart(new() { ["shape"] = "box", ["color"] = $"ContextColor {new Uri(missingProfile).AbsoluteUri} 1.0,0.5,0.5,0.5" })!.Color);
        Assert.Equal(fallback, Figure3DCard.ReadColor(@"ContextColor file://attacker/share/x.icc 1,0,0,0"));
        Assert.Equal(fallback, Figure3DCard.ReadColor("sc#1,0,0,0"));
        Assert.Equal(fallback, Figure3DCard.ReadColor("#12345")); // Five digits isn't a hex colour.
        Assert.Equal(Colors.Red, Figure3DCard.ReadColor(" red "));
        Assert.Equal(Color.FromArgb(0x80, 0x11, 0x22, 0x33), Figure3DCard.ReadColor("#80112233"));
        Assert.Equal(Color.FromRgb(0xFF, 0x00, 0x00), Figure3DCard.ReadColor("#F00"));
    });

    private static Model3DGroup Shapes(Viewport3D viewport) =>
        (Model3DGroup)((Model3DGroup)((ModelVisual3D)viewport.Children[0]).Content).Children[2];

    // --- ResultCardWindow ----------------------------------------------------------------------------------------------

    [Fact]
    public void AResultCard_SitsInTheBottomRightCorner_AndCloseClosesIt() => StaTestThread.Run(() =>
    {
        ResultCardWindow card = ShowHidden(() => ResultCardWindow.Show("A command", "dir /s"));
        try
        {
            DrawingPump.Drain();
            Rect workArea = SystemParameters.WorkArea;
            Assert.InRange(card.Left, workArea.Right - card.ActualWidth - 9, workArea.Right - card.ActualWidth - 7); // Within a device pixel.
            Assert.InRange(card.Top, workArea.Bottom - card.ActualHeight - 9, workArea.Bottom - card.ActualHeight - 7);
            Assert.Equal(["Copy", "Close"], Buttons(card).Select(button => (string)button.Content));
            Assert.Contains(Descendants<TextBlock>(card), text => text.Text == "A command");

            Click(Buttons(card)[1]);
            Assert.False(card.IsVisible);
        }
        finally
        {
            card.Close();
        }
    });

    [Theory]
    [InlineData(true, "Copied")]
    [InlineData(false, "Copy")]
    public void Copy_SaysCopiedOnlyWhenItWorked(bool copySucceeds, string buttonText) => StaTestThread.Run(() =>
    {
        List<string> copied = [];
        ResultCardWindow card = ShowHidden(() => ResultCardWindow.Show("", "git status", null, null, text => { copied.Add(text); return copySucceeds; }));
        try
        {
            Button copyButton = Buttons(card)[0];
            Click(copyButton);

            Assert.Equal(["git status"], copied);
            Assert.Equal(buttonText, copyButton.Content);
            Assert.DoesNotContain(Descendants<TextBlock>(card), text => text.FontSize == 14); // No title line for an empty title.
        }
        finally
        {
            card.Close();
        }
    });

    [Fact]
    public void AnAction_GetsItsOwnButton_WhichActsThenCloses() => StaTestThread.Run(() =>
    {
        ResultCardWindow labelOnly = ShowHidden(() => ResultCardWindow.Show("Open this link?", "https://example.com", "Open", null, _ => true));
        Assert.Equal(2, Buttons(labelOnly).Count); // A label with nothing to do gets no button.
        labelOnly.Close();

        int actionCount = 0;
        ResultCardWindow card = ShowHidden(() => ResultCardWindow.Show("Open this link?", "https://example.com", "Open", () => actionCount++, _ => true));
        try
        {
            Assert.Equal(["Open", "Copy", "Close"], Buttons(card).Select(button => (string)button.Content));
            Click(Buttons(card)[0]);
            Assert.Equal(1, actionCount);
            Assert.False(card.IsVisible);
        }
        finally
        {
            card.Close();
        }
    });

    [Fact]
    public void AQuestionCard_HasAButtonPerAnswer_EachActingThenClosing() => StaTestThread.Run(() =>
    {
        List<string> answers = [];
        ResultCardWindow card = ShowHidden(() => ResultCardWindow.ShowQuestion("Take notes?", "Nothing is recorded yet.",
            [("Start notes", () => answers.Add("start")), ("Not now", () => answers.Add("later"))]));
        try
        {
            Assert.Equal(["Start notes", "Not now"], Buttons(card).Select(button => (string)button.Content));
            Click(Buttons(card)[1]);
            Assert.Equal(["later"], answers);
            Assert.False(card.IsVisible);
        }
        finally
        {
            card.Close();
        }
    });

    [Fact]
    public void ANewCard_ReplacesTheOld_AndAStaleCardClosingLaterForgetsNothing() => StaTestThread.Run(() =>
    {
        ResultCardWindow first = ShowHidden(() => ResultCardWindow.Show("first", "1", null, null, _ => true));
        ResultCardWindow second = ShowHidden(() => ResultCardWindow.Show("second", "2", null, null, _ => true));
        Assert.False(first.IsVisible);
        Assert.True(second.IsVisible);

        // A card that refused to close stays up when the next one arrives; when it does close, the newest card is still the one
        // a further result replaces.
        System.ComponentModel.CancelEventHandler refuse = (_, cancelEventArgs) => cancelEventArgs.Cancel = true;
        second.Closing += refuse;
        ResultCardWindow third = ShowHidden(() => ResultCardWindow.Show("third", "3", null, null, _ => true));
        Assert.True(second.IsVisible);
        second.Closing -= refuse;
        second.Close();

        ResultCardWindow fourth = ShowHidden(() => ResultCardWindow.Show("fourth", "4", null, null, _ => true));
        Assert.False(third.IsVisible);
        fourth.Close();
    });

    /// <summary>Shows a card made invisible before its first render, so nothing flashes on the user's screen.</summary>
    private static ResultCardWindow ShowHidden(Func<ResultCardWindow> show)
    {
        ResultCardWindow card = show();
        card.Opacity = 0;
        return card;
    }

    private static List<Button> Buttons(ResultCardWindow card) => Descendants<Button>(card).ToList();

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }
}

file static class DrawingPump
{
    public static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    /// <summary>Pumps the dispatcher (animations run on real time) until the condition holds or the timeout passes.</summary>
    public static bool Until(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) return false;
            DispatcherFrame frame = new();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        return true;
    }
}
