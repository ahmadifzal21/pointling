using System.Windows;
using Clicky.Windows.Automation;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Clicky.Windows.ScreenCapture;

namespace Clicky.Windows.Tests;

public sealed class ControlRefTests
{
    [Theory]
    [InlineData("point")]
    [InlineData("click")]
    [InlineData("hover")]
    [InlineData("ring")]
    public void NamedReference_PreservesTheLabelWithoutBecomingANumber(string callName)
    {
        ProgramCall call = Parse($"{callName}(ref=\"e7\", \"Save\")");

        Dictionary<string, object?> reference = Assert.IsType<Dictionary<string, object?>>(call.Arguments[0]);
        Assert.Equal("e7", reference["ref"]);
        Assert.Equal("Save", call.Label);
        Assert.Null(call.Number(0));
        Assert.True(ControlReferenceResolver.HasReference(call));
    }

    [Theory]
    [InlineData("point(ref")]
    [InlineData("point(ref=")]
    [InlineData("point(ref=\"")]
    [InlineData("point(ref=\"e7")]
    [InlineData("point(ref=\"e7\"")]
    [InlineData("point(ref=\"e7\", \"Sa")]
    public void NamedReference_RemainsIncompleteWhileStreaming(string text) =>
        Assert.Equal(ProgramParseOutcome.Incomplete, ProgramCallParser.TryParse(text, 0, out _, out _));

    [Theory]
    [InlineData("trace([12")]
    [InlineData("trace([tru")]
    public void NamedArgumentLookahead_PreservesIncompleteNestedValues(string text) =>
        Assert.Equal(ProgramParseOutcome.Incomplete, ProgramCallParser.TryParse(text, 0, out _, out _));

    [Fact]
    public void StreamingReference_EmitsExactlyOnceWhenTheCallCompletes()
    {
        ReplyProgramReader reader = new();
        const string reply = "```clicky\npoint(ref=\"e7\", \"save button\")\nring(ref='e8', 'Cancel')\n```";
        List<ProgramCall> calls = [];
        foreach (char character in reply) calls.AddRange(reader.Add(character.ToString()));
        calls.AddRange(reader.Finish());

        Assert.Equal(["point", "ring"], calls.Select(call => call.Name));
        Assert.Equal(["save button", "Cancel"], calls.Select(call => call.Label));
        Assert.All(calls, call => Assert.True(ControlReferenceResolver.HasReference(call)));
        Assert.Equal("", reader.VisibleText);
    }

    [Theory]
    [InlineData("point(ref=7, 100, 200)")]
    [InlineData("point(ref=null, 100, 200)")]
    [InlineData("point(ref=true, 100, 200)")]
    [InlineData("point(ref=[\"e7\"], 100, 200)")]
    [InlineData("point(ref={value: \"e7\"}, 100, 200)")]
    [InlineData("point(ref=\"e7\", ref=\"e8\", 100, 200)")]
    [InlineData("point(ref=\"e7\", ref=\"e7\")")]
    [InlineData("point(ref=alert(1), 100, 200)")]
    [InlineData("point(target=\"e7\", 100, 200)")]
    [InlineData("point(ref:\"e7\", 100, 200)")]
    [InlineData("point({ref: \"e7\"}, 100, 200)")]
    [InlineData("say(ref=\"e7\")")]
    public void InvalidNamedReferences_AreRejectedWithoutPixelFallback(string text)
    {
        Assert.Equal(ProgramParseOutcome.Invalid, ProgramCallParser.TryParse(text, 0, out ProgramCall? call, out _));
        Assert.Null(call);
        var reply = ReplyProgramReader.ReadAll("```clicky\n" + text + "\nsay(\"still here\")\n```");
        Assert.Equal("say", Assert.Single(reply.Calls).Name);
        Assert.Equal("still here", reply.VisibleText);
    }

    [Fact]
    public void ReferenceResolution_UsesOnlyTheCurrentTurnSnapshot()
    {
        ProgramCall call = Parse("click(ref=\"e7\", \"Save\")");
        Rect expectedBounds = new(-1820.5, 200.25, 144, 32);
        UiaOutlineSnapshot originalTurn = Snapshot(("e7", expectedBounds));
        UiaOutlineSnapshot laterTurn = Snapshot(("e8", new Rect(90, 90, 20, 20)));

        Assert.True(ControlReferenceResolver.TryResolve(call, originalTurn, out Rect bounds));
        Assert.Equal(expectedBounds, bounds);
        Assert.False(ControlReferenceResolver.TryResolve(call, laterTurn, out _));
        Assert.False(ControlReferenceResolver.TryResolve(call, null, out _));
        Assert.False(ControlReferenceResolver.TryResolve(Parse("point(ref=\"e999\")"), originalTurn, out _));
    }

    [Theory]
    [MemberData(nameof(InvalidBounds))]
    public void ReferenceResolution_RejectsEmptyOrNonfiniteBounds(Rect invalidBounds)
    {
        Assert.False(ControlReferenceResolver.TryResolve(ReferenceCall("ring", "e7"), Snapshot(("e7", invalidBounds)), out _));
    }

    public static IEnumerable<object[]> InvalidBounds()
    {
        yield return [Rect.Empty];
        yield return [new Rect(1, 2, 0, 10)];
        yield return [new Rect(1, 2, 10, 0)];
        yield return [new Rect(double.NaN, 2, 10, 10)];
        yield return [new Rect(1, double.PositiveInfinity, 10, 10)];
        yield return [new Rect(1, 2, double.PositiveInfinity, 10)];
        yield return [new Rect(double.MaxValue, 2, double.MaxValue, 10)];
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7.0)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("E7")]
    [InlineData("e999")]
    public void InvalidReferenceArguments_StayReferencesAndCannotFallBackToPixels(object? reference)
    {
        ProgramCall call = ReferenceCall("ring", reference);
        UiaOutlineSnapshot outline = Snapshot(("e7", new Rect(10, 20, 30, 40)));

        Assert.True(ControlReferenceResolver.HasReference(call));
        Assert.False(ControlReferenceResolver.TryResolve(call, outline, out _));
        Assert.Null(ScreenMarkBuilder.FromCall(call, Captures, outline));
    }

    [Fact]
    public void DuplicateReferenceArguments_DoNotResolveOrUseLeadingPixels()
    {
        ProgramCall call = new("ring", [100.0, 200.0, 30.0,
            new Dictionary<string, object?> { ["ref"] = "e7" },
            new Dictionary<string, object?> { ["ref"] = "e8" }]);
        UiaOutlineSnapshot outline = Snapshot(("e7", new Rect(10, 20, 30, 40)), ("e8", new Rect(50, 60, 30, 40)));

        Assert.True(ControlReferenceResolver.HasReference(call));
        Assert.False(ControlReferenceResolver.TryResolve(call, outline, out _));
        Assert.Null(ScreenMarkBuilder.FromCall(call, Captures, outline));
    }

    [Fact]
    public void ReferenceRing_OutlinesExactPhysicalBoundsWithoutCaptureScaling()
    {
        Rect bounds = new(-1850.5, -100.25, 160.5, 35.75);
        ProgramCall call = Parse("ring(ref=\"e7\", \"Save\")") with { ScreenNumber = 99 };

        ScreenMark mark = ScreenMarkBuilder.FromCall(call, [], Snapshot(("e7", bounds)))!;

        Assert.NotNull(mark);
        Assert.Equal(ScreenMarkKind.Box, mark.Kind);
        Assert.Equal([bounds.TopLeft, bounds.BottomRight], mark.Points);
        Assert.Equal("Save", mark.Text);
    }

    [Fact]
    public void PixelCallsAndLegacyPointTags_KeepTheirExistingCoordinatesAndScaling()
    {
        ProgramCall call = Parse("ring(100, 50, 20, \"gear\")");
        Assert.False(ControlReferenceResolver.HasReference(call));
        ScreenMark mark = ScreenMarkBuilder.FromCall(call, Captures, Snapshot(("e7", new Rect(1, 2, 3, 4))))!;
        Assert.Equal(ScreenMarkKind.Ring, mark.Kind);
        Assert.Equal(new Point(200, 100), mark.Anchor);
        Assert.Equal(40, mark.Radius);
        Assert.Equal("gear", mark.Text);

        ProgramCall point = ReplyProgramReader.ReadAll("Save here. [POINT:400,300:Save:screen2]").Calls.Last();
        Assert.Equal("point", point.Name);
        Assert.Equal([400.0, 300.0], point.LeadingNumbers());
        Assert.Equal(2, point.ScreenNumber);
        Assert.False(ControlReferenceResolver.HasReference(point));
    }

    private static ProgramCall Parse(string text)
    {
        Assert.Equal(ProgramParseOutcome.Complete, ProgramCallParser.TryParse(text, 0, out ProgramCall? call, out _));
        return call!;
    }

    private static ProgramCall ReferenceCall(string name, object? reference) =>
        new(name, [100.0, 200.0, 30.0, new Dictionary<string, object?> { ["ref"] = reference }, "Save"]);

    private static UiaOutlineSnapshot Snapshot(params (string Reference, Rect Bounds)[] controls) =>
        new("[controls]", controls.ToDictionary(control => control.Reference, control => control.Bounds, StringComparer.Ordinal));

    private static readonly CompanionScreenCapture[] Captures =
    [
        new([0xFF, 0xD8], "screen", true,
            new DisplayMonitor("D", new PixelRect(0, 0, 2560, 1600), new PixelRect(0, 0, 2560, 1600), 96, 96, true),
            1280, 800, ScreenCaptureMethod.WindowsGraphicsCapture, TimeSpan.Zero)
    ];
}
