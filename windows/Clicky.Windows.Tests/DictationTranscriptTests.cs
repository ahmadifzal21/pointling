using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class DictationTranscriptTests
{
    [Fact]
    public void WordsHeard_ArePendingAndRuleCleaned_UntilAPause()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("hi sarah um i wanted to follow up");

        Assert.Null(transcript.TakePhraseToPolish(atPause: false)); // No sentence end, short: wait for a pause.
        Assert.Equal("", transcript.SettledText);
        Assert.Equal("Hi sarah I wanted to follow up", transcript.PendingText);
        Assert.Equal("Hi sarah I wanted to follow up", transcript.TakePhraseToPolish(atPause: true));
    }

    [Fact]
    public void APolishedPhrase_Settles_AndLaterWordsStayPending()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("meet on monday no tuesday");
        string phrase = transcript.TakePhraseToPolish(atPause: true)!;
        transcript.SetHeardText("meet on monday no tuesday and bring the slides");

        Assert.Null(transcript.TakePhraseToPolish(atPause: true)); // One phrase with the model at a time.
        transcript.CompletePhrase("Meet on Tuesday,");

        Assert.Equal("Meet on Tuesday,", transcript.SettledText);
        Assert.Equal("and bring the slides", transcript.PendingText); // Continues the sentence: no capital.
        Assert.Equal("Meet on Tuesday, and bring the slides", transcript.Text);
        Assert.Equal("and bring the slides", transcript.TakePhraseToPolish(atPause: true)); // Carries on the sentence.
        Assert.NotNull(phrase);
    }

    [Fact]
    public void ASentenceEnd_OrALongRun_MakesAPhraseReadyWithoutAPause()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("Hello there. how are");
        Assert.Equal("Hello there.", transcript.TakePhraseToPolish(atPause: false));
        transcript.CompletePhrase("Hello there.");

        transcript.SetHeardText("Hello there. " + string.Join(" ", Enumerable.Repeat("word", DictationTranscript.MaxPhraseWords + 3)));
        string? longPhrase = transcript.TakePhraseToPolish(atPause: false);
        Assert.Equal(DictationTranscript.MaxPhraseWords, longPhrase!.Split(' ').Length);
    }

    [Fact]
    public void APhraseCarryingOnASentence_KeepsItsSmallLetter_EvenWhenTheModelCapitalisesIt()
    {
        // 13 Nov test: "…seeing if the" | "Dictation works properly in this."
        DictationTranscript transcript = new();
        transcript.SetHeardText("I'm testing this and seeing if the");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("I'm testing this and seeing if the dictation works");

        Assert.Equal("dictation works", transcript.TakePhraseToPolish(atPause: true));
        transcript.CompletePhrase("Dictation works.");
        Assert.Equal("I'm testing this and seeing if the dictation works.", transcript.Text);
    }

    [Fact]
    public void SentenceEnds_FollowTheClosingTranscript_NotWhereAPauseCutThePhrase()
    {
        // 13 Nov test: a pause cut "Do you understand the intent" and the model ended the first half with "?".
        DictationTranscript transcript = new();
        transcript.SetHeardText("do you understand emotions do you understand");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("Do you understand emotions? Do you understand?");
        transcript.SetHeardText("do you understand emotions do you understand the intent of Sarah");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("The intent of Sarah.");

        transcript.SetHeardText("Do you understand emotions? Do you understand the intent of Sarah");
        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("Do you understand emotions? Do you understand the intent of Sarah.", transcript.Text);
    }

    [Fact]
    public void ASentenceEndTheTranscriptHas_IsAddedAtTheCut_AndTheNextPhraseGetsItsCapital()
    {
        // 13 Nov test: "…at the really exciting do you understand questions?" lost the transcript's "exciting."
        DictationTranscript transcript = new();
        transcript.SetHeardText("at the really exciting");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("At the really exciting");
        transcript.SetHeardText("at the really exciting do you understand questions");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("do you understand questions?");

        transcript.SetHeardText("At the really exciting. Do you understand questions?");
        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("At the really exciting. Do you understand questions?", transcript.Text);
    }

    [Fact]
    public void AQuestionTheTranscriptHeard_ReplacesTheModelsFullStop()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("what does it mean");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("What does it mean.");
        transcript.SetHeardText("What does it mean? i see");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("I see.");

        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("What does it mean? I see.", transcript.Text);
    }

    [Fact]
    public void ASpokenExclamationMarkAtTheCut_IsNotTakenAway()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("so exciting exclamation mark");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("So exciting!");
        transcript.SetHeardText("so exciting exclamation mark we did it");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("We did it.");

        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("So exciting! We did it.", transcript.Text);
    }

    [Fact]
    public void SpokenPunctuationAfterAPause_EndsThePhraseBefore()
    {
        // 13 Nov test: "what is happening" | pause | "period comma comma works properly comma why…" lost every comma.
        DictationTranscript transcript = new();
        transcript.SetHeardText("what is happening");
        transcript.CompletePhrase(transcript.TakePhraseToPolish(atPause: true)!);
        transcript.SetHeardText("what is happening comma comma works properly comma why");

        Assert.Equal("works properly, why", transcript.TakePhraseToPolish(atPause: true));
        Assert.Equal("What is happening,", transcript.SettledText);
        transcript.CompletePhrase("works properly, why");
        Assert.Equal("What is happening, works properly, why", transcript.Text);
    }

    [Fact]
    public void WhenTheUserSpeaksThePunctuation_TheModelsMarksAtACutStay()
    {
        // 13 Nov test: Nemotron wrote no marks of its own, so "questions?" lost its "?".
        DictationTranscript transcript = new();
        transcript.SetHeardText("do you understand questions");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("Do you understand questions?");
        transcript.SetHeardText("do you understand questions do you understand the intent question mark");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("Do you understand the intent?");

        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("Do you understand questions? Do you understand the intent?", transcript.Text);
    }

    [Fact]
    public void ACommaTheTranscriptHasAtTheCut_ReplacesTheModelsMark()
    {
        // 13 Nov test: "I am not so sure, but better" came out "I am not so sure but better", and a spoken
        // "what does it mean comma and…" came out "What does it mean and…".
        DictationTranscript transcript = new();
        transcript.SetHeardText("I am not so sure,");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("I am not so sure.");
        transcript.SetHeardText("I am not so sure, but better than ever. What does it mean comma");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("But better than ever. What does it mean?");
        transcript.SetHeardText("I am not so sure, but better than ever. What does it mean comma and I am asking");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("And I am asking.");

        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("I am not so sure, but better than ever. What does it mean, and I am asking.", transcript.Text);
    }

    [Fact]
    public void ARealSentenceEndAtTheCut_StaysAndKeepsItsCapital()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("is this working");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("Is this working?");
        transcript.SetHeardText("is this working Sarah said yes");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("Sarah said yes.");

        transcript.SetHeardText("Is this working? Sarah said yes.");
        transcript.AlignSentenceEndsWithHeardText();
        Assert.Equal("Is this working? Sarah said yes.", transcript.Text);
    }

    [Fact]
    public void ABacklog_GoesToTheModelInPhrasesOfAtMostMaxWords_EndingAtASentenceEnd()
    {
        DictationTranscript transcript = new();
        string longRun = string.Join(" ", Enumerable.Repeat("word", 20)) + " done. " + string.Join(" ", Enumerable.Repeat("more", 30));
        transcript.SetHeardText(longRun);

        Assert.Equal(21, transcript.TakePhraseToPolish(atPause: true)!.Split(' ').Length); // Up to "done."
        transcript.CompletePhrase("Words done.");
        Assert.Equal(DictationTranscript.MaxPhraseWords, transcript.TakePhraseToPolish(atPause: true)!.Split(' ').Length);
    }

    [Fact]
    public void FillerOnlyWords_SettleWithoutGoingToTheModel()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("um uh");
        Assert.Null(transcript.TakePhraseToPolish(atPause: true));
        Assert.False(transcript.HasPendingWords);
        Assert.Equal("", transcript.Text);
    }

    [Fact]
    public void AShorterTextFromTheModel_DoesNotCutSettledWords()
    {
        DictationTranscript transcript = new();
        transcript.SetHeardText("one two three four");
        transcript.TakePhraseToPolish(atPause: true);
        transcript.CompletePhrase("One, two, three, four.");
        transcript.SetHeardText("one two");

        Assert.Equal("One, two, three, four.", transcript.Text);
    }
}

public sealed class DictationCorrectionGuardTests
{
    [Theory]
    // Cleanups: words removed, re-punctuated, re-cased, numbers as digits, contractions and small grammar words (13 Nov test).
    [InlineData("You taking it wrong", "You're taking it wrong.")]
    [InlineData("This really exciting", "This is really exciting.")]
    [InlineData("Hi Sarah, I wanted to follow up on the meeting we had on Tuesday, no Wednesday", "Hi Sarah, I wanted to follow up on the meeting we had on Wednesday.")]
    [InlineData("also please book the room for three people actually four people", "Also, please book the room for 4 people.")]
    [InlineData("can you send me the final numbers by Friday", "<think>\n\n</think>\n\nCan you send me the final numbers by Friday?")]
    // A small word heard earlier can be added again ("the" before "mat").
    [InlineData("the cat sat on mat", "The cat sat on the mat.")]
    public void Cleanups_AreAccepted(string phrase, string output) => Assert.NotNull(DictationCorrectionGuard.Accept(phrase, output));

    [Theory]
    // Answered the question (probe: qwen2.5-0.5b and 1.5b).
    [InlineData("what is the capital of France", "Paris")]
    [InlineData("what is the capital of France", "The capital of France is Paris.")]
    // Flipped the meaning (probe: qwen2.5-1.5b, qwen3.5-2b).
    [InlineData("we had on Tuesday, no Wednesday", "we had on Tuesday, not Wednesday.")]
    // A negative contraction or an inserted "not" flips the meaning.
    [InlineData("I can do it", "I can't do it.")]
    [InlineData("the meeting is on monday", "The meeting is not on Monday.")]
    // A small word tacked on at the end changes the sentence (13 Nov test: "The intent?" -> "The intent is?").
    [InlineData("The intent?", "The intent is?")]
    // Made up from the prompt's examples (13 Nov test).
    [InlineData("The intent", "The intent is to know the closing time of a shop.")]
    // Chatted instead of cleaning.
    [InlineData("please book the room", "Sure, I can help you with that! How many rooms would you like to reserve?")]
    [InlineData("please book the room", "")]
    // Reordered the heard words (20 Nov test, Parakeet dictation).
    [InlineData("that I have.", "I have that.")]
    [InlineData("Bector, back to the tool", "Back to the tool, Bector.")]
    public void AnswersAndRewrites_AreRejected(string phrase, string output) => Assert.Null(DictationCorrectionGuard.Accept(phrase, output));

    [Fact]
    public async Task NoReadyCorrector_KeepsThePhrase() =>
        Assert.Equal("as said", await DictationPolish.PolishAsync(null, "as said", TimeSpan.FromSeconds(1), CancellationToken.None));
}
