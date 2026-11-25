using Clicky.Windows.Voice;
using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Tests;

/// <summary>The rule cleanup, the transcript's phrase bookkeeping and the live-text accumulator, at their edges.</summary>
public sealed class VoiceDictationTextCoverageTests
{
    [Fact]
    public void ScratchThat_AtTheVeryStart_LeavesOnlyWhatFollows()
    {
        Assert.Equal("Hello there", DictationRuleCleanup.Clean("scratch that hello there"));
    }

    [Theory]
    [InlineData(new string[0], null, 0)]
    [InlineData(new[] { "period" }, '.', 1)] // Nothing after it: still the command.
    [InlineData(new[] { "period", "of", "time" }, null, 0)] // "a period of time" is the noun.
    [InlineData(new[] { "Full", "stop.", "next" }, '.', 2)]
    [InlineData(new[] { "full", "house" }, null, 0)]
    [InlineData(new[] { "question", "mark?" }, '?', 2)]
    [InlineData(new[] { "question", "everything" }, null, 0)]
    [InlineData(new[] { "exclamation", "mark" }, '!', 2)]
    [InlineData(new[] { "exclamation", "point", "wow" }, '!', 2)]
    [InlineData(new[] { "exclamation", "marks" }, null, 0)]
    [InlineData(new[] { "comma", "comma", "question", "mark", "works" }, '?', 4)] // Several: the last mark wins.
    public void LeadingSpokenMark_ReadsEachSpokenPunctuation(string[] words, char? expectedMark, int expectedWordCount)
    {
        Assert.Equal(expectedMark, DictationRuleCleanup.LeadingSpokenMark(words, out int wordCount));
        Assert.Equal(expectedWordCount, wordCount);
    }

    [Fact]
    public void ASpokenMarkAfterAPause_WithNothingAfterIt_EndsThePhraseBefore_AndLeavesNoPhrase()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("what is happening");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("what is happening question mark");

        Assert.Null(transcript.TakePhraseToPolish(atPause: true));
        Assert.Equal("What is happening?", transcript.SettledText);
        Assert.False(transcript.HasPendingWords);
    }

    [Fact]
    public void APhraseOfOnlyFillers_SettlesNothing_AndTheWordsAfterItMakeTheNextPhrase()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("um uh");
        Assert.Null(transcript.TakePhraseToPolish(atPause: true));

        transcript.SetHeardText("um uh hello there");
        Assert.Equal("Hello there", transcript.TakePhraseToPolish(atPause: true));
        transcript.CompletePhrase("");
        Assert.Equal("", transcript.SettledText); // An empty correction settles nothing.
        Assert.False(transcript.IsPhraseInFlight);
    }

    // BUG: a filler the speech model ended with a full stop leaves that stop at the start of the cleaned text.
    [Fact]
    public void AFillerEndedWithAFullStop_LeavesTheStopBehind()
    {
        Assert.Equal(". Hello there.", DictationRuleCleanup.Clean("Um. Hello there."));
    }

    // BUG: an empty closing transcript (the notepad passes "" when it fails) wipes words heard live while no phrase has
    // settled, so the notepad says "Didn't hear anything." although it showed them.
    [Fact]
    public void AnEmptyHeardText_WipesUnsettledLiveWords()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("hello there");

        transcript.SetHeardText("");

        Assert.Equal("", transcript.Text);
    }

    [Fact]
    public void CompletePhrase_WithNoPhraseOut_IsIgnored()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("hello");

        transcript.CompletePhrase("Something else.");

        Assert.Equal("", transcript.SettledText);
        Assert.Equal("Hello", transcript.Text);
    }

    [Fact]
    public void AShorterHeardText_DoesNotCutSettledWords()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("one two three");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);

        transcript.SetHeardText("one");
        transcript.SetHeardText("one two three four");

        Assert.Equal("four", transcript.PendingText);
    }

    [Fact]
    public void Align_GivesAPhraseTheMarkTheTranscriptHas_AndCapitalisesTheNextAfterASentenceEnd()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("hi sarah we meet");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("hi sarah we meet the team today");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("Hi Sarah, we meet. The team today.");

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("Hi sarah we meet. The team today.", transcript.SettledText);
    }

    /// <summary>Hears <paramref name="heardSoFar"/>, takes the phrase at a pause and settles it as <paramref name="corrected"/> (default: as taken).</summary>
    private static void Settle(DictationTranscript transcript, string heardSoFar, string? corrected = null)
    {
        transcript.SetHeardText(heardSoFar);
        string phrase = transcript.TakePhraseToPolish(atPause: true)!;
        transcript.CompletePhrase(corrected ?? phrase);
    }

    [Fact]
    public void Align_KeepsAnIAtTheStartOfTheNextPhrase_AndSkipsFillersToFindItsHeardCase()
    {
        DictationTranscript transcript = new();
        Settle(transcript, "so then", "So then.");
        Settle(transcript, "so then um i think");
        transcript.SetHeardText("so then um i think, Yes. it works. Fine. ok. Done.");

        transcript.AlignSentenceEndsWithHeardText();

        // The transcript is punctuated but has no end after "then": the "." goes, "I" keeps its capital, "think" gets its comma.
        Assert.Equal("So then I think,", transcript.SettledText);
    }

    [Fact]
    public void Align_LowersTheNextPhrase_WhenTheTranscriptRunsOn()
    {
        DictationTranscript transcript = new();
        Settle(transcript, "do you understand", "Do you understand?");
        Settle(transcript, "do you understand the intent");
        transcript.SetHeardText("do you understand the intent. ok.");

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("Do you understand the intent.", transcript.SettledText);
    }

    [Fact]
    public void Align_LeavesAPhraseStartingWithANonLetter_AsItIs()
    {
        DictationTranscript transcript = new();
        Settle(transcript, "call me", "Call me.");
        Settle(transcript, "call me 5 times.");

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("Call me 5 times.", transcript.SettledText);
    }

    [Fact]
    public void Align_APhraseEndingInFillers_TakesNoMarkFromThem()
    {
        DictationTranscript transcript = new();
        Settle(transcript, "hello there um uh er", "Hello there.");

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("Hello there.", transcript.SettledText); // The last phrase: nothing follows, so its "." stays.
    }

    [Fact]
    public void Align_AnUnpunctuatedTranscript_KeepsTheModelsMarks()
    {
        DictationTranscript transcript = new();
        Settle(transcript, "first part", "First part.");
        Settle(transcript, "first part second part");

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("First part. Second part", transcript.SettledText);
    }

    [Fact]
    public void Align_ASpokenMarkInTheTranscript_DoesNotCountAsTheSpeechModelsOwnPunctuation()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("is it ready question mark.");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);

        transcript.AlignSentenceEndsWithHeardText();

        Assert.Equal("Is it ready?", transcript.SettledText);
    }

    [Fact]
    public void PendingWordsAfterASettledLineBreak_StartWithACapital()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("dear sam new line");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("dear sam new line thanks for coming");

        Assert.Equal("Dear sam thanks for coming", transcript.Text);
    }

    [Fact]
    public void NullTextFromTheSpeechModel_ClearsAPartial_AndAddsNothingToAFinal()
    {
        LiveTextAccumulator text = new();
        text.Apply(SpeechSegmentKind.Final, "Hello");
        text.Apply(SpeechSegmentKind.Partial, "wor");

        Assert.True(text.Apply(SpeechSegmentKind.Partial, null));
        Assert.Equal("Hello", text.Text);
        Assert.False(text.Apply(SpeechSegmentKind.Final, null));
        Assert.Equal("Hello", text.Text);
    }
}
