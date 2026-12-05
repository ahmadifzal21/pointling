using Clicky.Windows.Companion;

namespace Clicky.Windows.Tests;

/// <summary>Every path of the reply-program reading: <see cref="ProgramCall"/>, <see cref="ProgramCallParser"/> and <see cref="ReplyProgramReader"/>.</summary>
public sealed class CompanionProgramCoverageTests
{
    /// <summary>A value whose ToString gives null, as a careless type can.</summary>
    private sealed class NullDescribedValue
    {
        public override string? ToString() => null;
    }

    [Fact]
    public void ProgramCall_ReadsTextNumbersAndArrays_ByArgumentType()
    {
        ProgramCall call = new("mark", ["word", 2.5, true, null, new object?[] { 1.0, "skipped", new object?[] { 2.0 } }, "3.5"]);

        Assert.Equal("word", call.Text(0));
        Assert.Equal("2.5", call.Text(1));
        Assert.Null(call.Text(2));
        Assert.Null(call.Text(9));
        Assert.Null(call.Number(0));
        Assert.Equal(2.5, call.Number(1));
        Assert.Null(call.Number(2));
        Assert.Equal(3.5, call.Number(5));
        Assert.Null(call.Number(9));
        Assert.Equal([1.0, 2.0], call.Numbers(4));
        Assert.Null(call.Numbers(0));
        Assert.Null(call.Numbers(9));
        Assert.Equal([2.5], call.LeadingNumbers(1));
        Assert.Equal("word", call.Label);
    }

    [Fact]
    public void ProgramCall_DescribesEveryArgumentKind()
    {
        ProgramCall call = new("mark", ["word", 2.5, true, false, null, new object?[] { 1.0, "s" },
            new Dictionary<string, object?> { ["color"] = "red", ["size"] = 3.0 }, 7, new NullDescribedValue()]);

        Assert.Equal("""mark("word", 2.5, true, false, null, [1, "s"], {color: "red", size: 3}, 7, )""", call.ToString());
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("say")]
    [InlineData("say  ")]
    [InlineData("say(")]
    [InlineData("say(1 ")]
    [InlineData("say(tru")]
    [InlineData("say(\"\\u12")]
    [InlineData("say([")]
    [InlineData("say([1 ")]
    [InlineData("say({")]
    [InlineData("say({\"ke")]
    [InlineData("say({key")]
    [InlineData("say({key ")]
    [InlineData("say({key: ")]
    [InlineData("say({key: 1 ")]
    public void Parser_IsIncomplete_WhenTheTextStopsInsideACall(string partial) =>
        Assert.Equal(ProgramParseOutcome.Incomplete, ProgramCallParser.TryParse(partial, 0, out _, out _));

    [Theory]
    [InlineData("1say()")]
    [InlineData("say x")]
    [InlineData("say(1 x)")]
    [InlineData("say(@)")]
    [InlineData("say(maybe)")]
    [InlineData("say(\"\\uZZZZ\")")]
    [InlineData("say(1.2.3)")]
    [InlineData("say([1 x])")]
    [InlineData("say({1: 2})")]
    [InlineData("say({key 1})")]
    [InlineData("say({key: @})")]
    [InlineData("say({key: 1 x})")]
    public void Parser_IsInvalid_ForTextThatIsNotACall(string text) =>
        Assert.Equal(ProgramParseOutcome.Invalid, ProgramCallParser.TryParse(text, 0, out _, out _));

    [Fact]
    public void Parser_ReadsEscapesKeywordsEmptyContainersAndATrailingSemicolonAfterATab()
    {
        // ‮ (a right-to-left override) is an invisible format character: dropped.
        string text = "card(\"a\\tb\\r\\u0041\\u202E\\x\", false, undefined, [], {}, {'quoted': 1, plain: [2]})\t;";
        Assert.Equal(ProgramParseOutcome.Complete, ProgramCallParser.TryParse(text, 0, out ProgramCall? call, out int end));

        Assert.Equal(text.Length, end);
        Assert.Equal("a\tbAx", call!.Text(0));
        Assert.Equal(false, call.Arguments[1]);
        Assert.Null(call.Arguments[2]);
        Assert.Empty(Assert.IsType<object?[]>(call.Arguments[3]));
        Assert.Empty(Assert.IsType<Dictionary<string, object?>>(call.Arguments[4]));
        Dictionary<string, object?> options = Assert.IsType<Dictionary<string, object?>>(call.Arguments[5]);
        Assert.Equal(1.0, options["quoted"]);
        Assert.Equal([2.0], Assert.IsType<object?[]>(options["plain"]).Cast<double>());
    }

    [Fact]
    public void Parser_StopsBeforeANewlineSemicolon_ButTakesOneOnTheSameLine()
    {
        Assert.Equal(ProgramParseOutcome.Complete, ProgramCallParser.TryParse("clear()\n;", 0, out _, out int endBeforeNewline));
        Assert.Equal(7, endBeforeNewline);
        Assert.Equal(ProgramParseOutcome.Complete, ProgramCallParser.TryParse("clear()  ;", 0, out _, out int endAfterSemicolon));
        Assert.Equal(10, endAfterSemicolon);
    }

    private static List<string> Feed(ReplyProgramReader reader, params string[] deltas)
    {
        List<string> calls = [];
        foreach (string delta in deltas) calls.AddRange(reader.Add(delta).Select(call => call.ToString()));
        calls.AddRange(reader.Finish().Select(call => call.ToString()));
        return calls;
    }

    [Fact]
    public void Reader_InAFence_SkipsALineStartingWithOneBacktick_AndWaitsOnAShortOne()
    {
        ReplyProgramReader reader = new();
        Assert.Empty(reader.Add("```clicky\n`"));
        Assert.Equal(["say(\"after\")"], Feed(reader, "x` is not code\nsay(\"after\")\n```"));
    }

    [Fact]
    public void Reader_WaitsForTheClosingFenceLine_ThenLeavesTheFence()
    {
        ReplyProgramReader reader = new();
        Assert.Equal(["say(\"in\")"], reader.Add("```\nsay(\"in\")\n```").Select(call => call.ToString()));
        Assert.Equal(["say(\"out\")"], Feed(reader, " \nout\n"));
    }

    [Fact]
    public void Reader_AFenceClosedAtTheVeryEnd_IsConsumed()
    {
        (IReadOnlyList<ProgramCall> calls, string visibleText) = ReplyProgramReader.ReadAll("```\nsay(\"hi\")\n```");
        Assert.Equal(["say(\"hi\")"], calls.Select(call => call.ToString()));
        Assert.Equal("hi", visibleText);
    }

    [Fact]
    public void Reader_DropsACallStillOpenWhenTheReplyEnds()
    {
        (IReadOnlyList<ProgramCall> calls, _) = ReplyProgramReader.ReadAll("```\nsay(\"done\")\nring(12, 30");
        Assert.Equal(["say(\"done\")"], calls.Select(call => call.ToString()));
    }

    [Fact]
    public void Reader_SkipsACommentThatEndsTheReply_AndWaitsOnOneStillStreaming()
    {
        ReplyProgramReader reader = new();
        Assert.Empty(reader.Add("```\n// still being writ"));
        Assert.Equal(["say(\"next\")"], Feed(reader, "ten\nsay(\"next\")\n# the end"));
    }

    [Fact]
    public void Reader_ABareLineWithAComment_GoesBackToProseOnTheNextLine()
    {
        Assert.Equal(["say(\"code\")", "say(\"plain words.\")"],
            Feed(new ReplyProgramReader(), "say(\"code\") # a note\nplain words."));
    }

    [Fact]
    public void Reader_TabbedProse_WithBackticksOrUnknownNames_IsSpoken()
    {
        Assert.Equal(["say(\"`code` is a word.\")", "say(\"fetch(it) now.\")", "say(\"say hello.\")"],
            Feed(new ReplyProgramReader(), "\t`code` is a word.\n", "fetch(it) now.\n", "say hello."));
    }

    [Fact]
    public void Reader_WaitsWhileALineStartIsAmbiguous()
    {
        ReplyProgramReader reader = new();
        Assert.Empty(reader.Add("  "));
        Assert.Empty(reader.Add("``"));
        Assert.Empty(reader.Add("`clicky"));
        Assert.Equal(["say(\"in\")"], Feed(reader, "\nsay(\"in\")\n```"));

        ReplyProgramReader bareLineReader = new();
        Assert.Empty(bareLineReader.Add("say  "));
        Assert.Equal(["say(\"spaced\")"], Feed(bareLineReader, "(\"spaced\")\n"));
    }

    [Fact]
    public void Reader_AnUnclosedFenceLineAtTheEnd_IsReadAsAFence()
    {
        (IReadOnlyList<ProgramCall> calls, string visibleText) = ReplyProgramReader.ReadAll("words.\n```clicky");
        Assert.Equal(["say(\"words.\")"], calls.Select(call => call.ToString()));
        Assert.Equal("words.", visibleText);
    }

    [Fact]
    public void Reader_IgnoresEmptySaysAndAnInvalidScreen()
    {
        (IReadOnlyList<ProgramCall> calls, string visibleText) = ReplyProgramReader.ReadAll(
            "```\nscreen(2)\nsay(\"\")\nsay()\nring(1, 2, 3)\nscreen(0)\nring(4, 5, 6)\nscreen(\"x\")\nsay(\"ok\")\n```");

        Assert.Equal("ok", visibleText);
        Assert.Equal([("ring", (int?)2), ("ring", null), ("say", null)], calls.Select(call => (call.Name, call.ScreenNumber)));
    }

    [Fact]
    public void Reader_AReplyOfOneWord_IsProse() =>
        Assert.Equal(["say(\"hello\")"], ReplyProgramReader.ReadAll("hello").Calls.Select(call => call.ToString()));

    [Fact]
    public void Reader_AnyCallNameIsReadInsideAFence()
    {
        (IReadOnlyList<ProgramCall> calls, _) = ReplyProgramReader.ReadAll("```\nmade_up(1)\n```");
        Assert.Equal(["made_up(1)"], calls.Select(call => call.ToString()));
    }
}
