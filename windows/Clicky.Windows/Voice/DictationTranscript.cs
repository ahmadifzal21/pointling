using System.Text.RegularExpressions;

namespace Clicky.Windows.Voice;

/// <summary>
/// The text of one dictation, split into a settled part (phrases the polish model has corrected, or rule-cleaned when there is
/// no model) and a pending part (words heard since). The speech model only ever appends words (probe, 13 Nov 2026), so phrases
/// are cut from the raw words by count. One phrase is with the model at a time. Not thread-safe: the UI thread owns it.
/// </summary>
internal sealed partial class DictationTranscript
{
    /// <summary>A phrase goes to the model at this many words even without a pause, so a long run-on doesn't wait.</summary>
    public const int MaxPhraseWords = 28;

    private readonly List<(string Text, int RawEnd)> settledPhrases = []; // RawEnd: the raw word count up to its end
    private string[] rawWords = [];
    private int settledRawWordCount;
    private int stableRawWordCount;
    private int phraseInFlightEnd = -1;
    private bool isPhraseInFlightMidSentence;

    public bool IsPhraseInFlight => phraseInFlightEnd >= 0;
    public bool HasPendingWords => rawWords.Length > Math.Max(settledRawWordCount, phraseInFlightEnd);

    // Spaces trimmed at the end but not a line break: a "new line" spoken last stays, for the words that follow.
    public string SettledText => string.Join(" ", settledPhrases.Select(phrase => phrase.Text)).Replace(" \n", "\n").TrimStart().TrimEnd(' ');

    /// <summary>The words after the settled ones (including any phrase still with the model), rule-cleaned for display.</summary>
    public string PendingText
    {
        get
        {
            return ContinuingCase(DictationRuleCleanup.Clean(string.Join(" ", rawWords.Skip(settledRawWordCount))));
        }
    }

    public string Text => SettledText.EndsWith('\n') ? (SettledText + PendingText).TrimEnd(' ') : (SettledText + " " + PendingText).Trim();

    /// <summary>Everything heard so far, as the speech model has it now.</summary>
    /// <param name="stableWordCount">
    /// How many of the words the speech model won't revise (ElevenLabs rewrites the line being said); null: all of them.
    /// Phrases are cut by word count, so the words after these only go to the model at a pause, when they have stopped changing.
    /// </param>
    public void SetHeardText(string heardText, int? stableWordCount = null)
    {
        string[] words = heardText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // A shorter text would cut settled phrases: keep what we have (the stream only grows; the closing transcript may re-split).
        // An empty one is a closing transcript that failed: it never wipes words heard live.
        if (words.Length == 0 || words.Length < Math.Max(settledRawWordCount, phraseInFlightEnd)) return;
        rawWords = words;
        stableRawWordCount = Math.Min(stableWordCount ?? words.Length, words.Length);
    }

    /// <summary>
    /// The next phrase for the model, rule-cleaned, or null when one is already out or nothing is ready. Without
    /// <paramref name="atPause"/> a phrase is only ready at a sentence end or at <see cref="MaxPhraseWords"/> words. A phrase
    /// is never longer than that (a backlog, from while the model was loading, goes in pieces), and it ends at a sentence end
    /// when one falls inside it.
    /// </summary>
    public string? TakePhraseToPolish(bool atPause)
    {
        if (IsPhraseInFlight || !HasPendingWords) return null;
        if (settledPhrases.Count > 0 && DictationRuleCleanup.LeadingSpokenMark(rawWords[settledRawWordCount..], out int markWords) is { } mark)
        {
            // "…what is happening" | pause | "period comma works…": the mark ends the phrase before.
            settledRawWordCount += markWords;
            settledPhrases[^1] = (settledPhrases[^1].Text.TrimEnd(' ', '.', ',', '?', '!') + mark, settledRawWordCount);
            if (!HasPendingWords) return null;
        }
        int readyWords = atPause ? rawWords.Length : stableRawWordCount;
        if (readyWords <= settledRawWordCount) return null;
        int windowEnd = Math.Min(readyWords, settledRawWordCount + MaxPhraseWords);
        int sentenceEnd = Array.FindLastIndex(rawWords, windowEnd - 1, windowEnd - settledRawWordCount, word => SentenceEndRegex().IsMatch(word));
        int end;
        if (atPause && windowEnd == rawWords.Length) end = rawWords.Length;
        else if (sentenceEnd >= 0) end = sentenceEnd + 1;
        else if (windowEnd - settledRawWordCount == MaxPhraseWords) end = windowEnd;
        else return null;
        isPhraseInFlightMidSentence = ContinuesASentence();
        string phrase = ContinuingCase(DictationRuleCleanup.Clean(string.Join(" ", rawWords[settledRawWordCount..end])));
        if (phrase.Length == 0)
        {
            settledRawWordCount = end; // Only fillers: nothing to settle.
            return TakePhraseToPolish(atPause);
        }
        phraseInFlightEnd = end;
        return phrase;
    }

    /// <summary>The model's version of the phrase from <see cref="TakePhraseToPolish"/> (or the phrase itself when it failed).</summary>
    public void CompletePhrase(string correctedPhrase)
    {
        if (!IsPhraseInFlight) return;
        // Models capitalise every phrase they get; one that carries on the sentence before it keeps its small letter.
        if (isPhraseInFlightMidSentence) correctedPhrase = ContinuingCase(correctedPhrase);
        if (correctedPhrase.Length > 0) settledPhrases.Add((correctedPhrase, phraseInFlightEnd));
        settledRawWordCount = phraseInFlightEnd;
        phraseInFlightEnd = -1;
    }

    /// <summary>
    /// Puts sentence ends where the speech model's closing transcript has them. Phrases are cut at pauses, and a model that
    /// sees half a sentence ends it ("Do you understand?" | "The intent"); the closing transcript, which Nemotron punctuates
    /// well (13 Nov test), says "Do you understand the intent". So a phrase that ends where the transcript has no sentence end
    /// loses its added "." / "?" / "!", and the next phrase starts with the letter case the transcript gives that word, so
    /// "the" goes lower case while "Sarah" keeps its capital. Call it once the closing transcript is in and the phrases have settled.
    /// </summary>
    public void AlignSentenceEndsWithHeardText()
    {
        // When the user speaks the punctuation, Nemotron adds none of its own (13 Nov test): then a missing mark in the
        // transcript says nothing, and only the marks it does have are used.
        bool isTranscriptPunctuated = HeardSentenceMarkCount() >= Math.Max(1, rawWords.Length / 25);
        for (int index = 0; index < settledPhrases.Count; index++)
        {
            (string text, int rawEnd) = settledPhrases[index];
            if (rawEnd > rawWords.Length) continue; // rawEnd is at least 1: a settled phrase holds at least one word
            bool isFollowed = index < settledPhrases.Count - 1 || rawWords.Length > rawEnd;
            // Rule-cleaned, so a spoken "exclamation mark" counts as the "!" it became.
            char? heardMark = EndMark(DictationRuleCleanup.Clean(string.Join(" ", rawWords[Math.Max(0, rawEnd - 3)..rawEnd])));
            char? phraseMark = EndMark(text);
            // A comma counts too: "economy, is this" must not end up "economy is this" (13 Nov test). The phrase's own last
            // mark, a ".", "?" or "!" it may have added, goes when the transcript has none there.
            if (heardMark is { } mark && phraseMark != mark) text = text.TrimEnd('.', '?', '!', ',', ' ') + mark;
            else if (heardMark is null && phraseMark is '.' or '?' or '!' && isFollowed && isTranscriptPunctuated) text = text.TrimEnd('.', '?', '!');
            settledPhrases[index] = (text, rawEnd);
            if (index < settledPhrases.Count - 1 && FirstSpokenWord(rawEnd) is { } nextWord)
            {
                (string nextText, int nextEnd) = settledPhrases[index + 1];
                settledPhrases[index + 1] = (NextPhraseCase(EndMark(text) is '.' or '?' or '!', nextWord, nextText), nextEnd);
            }
        }
    }

    /// <summary>Sentence marks the speech model wrote itself (not ones the user said, like "question mark").</summary>
    private int HeardSentenceMarkCount() =>
        rawWords.Count(word => word.Length > 1 && word[^1] is '.' or '?' or '!' && word.Trim('.', '?', '!', ',').ToLowerInvariant() is not ("mark" or "point" or "stop" or "period"));

    private static char? EndMark(string text)
    {
        char lastCharacter = text.TrimEnd('"', ' ', ')').LastOrDefault();
        return lastCharacter is '.' or '?' or '!' or ',' ? lastCharacter : null;
    }

    /// <summary>The first heard word from <paramref name="start"/> that isn't a filler (its case decides the phrase's capital).</summary>
    private string? FirstSpokenWord(int start) =>
        rawWords.Skip(start).FirstOrDefault(word => DictationRuleCleanup.Clean(word).Length > 0);

    /// <summary>
    /// The next phrase's first letter: a capital after a sentence end; otherwise small, unless the transcript capitalised that
    /// word mid-sentence (a name like "Sarah") or it is "I".
    /// </summary>
    private static string NextPhraseCase(bool followsSentenceEnd, string heardWord, string text)
    {
        if (!char.IsLetter(text.FirstOrDefault())) return text; // an empty text has '\0' first, not a letter
        bool keepsCapital = followsSentenceEnd || heardWord.FirstOrDefault(char.IsLetter) is var first && char.IsUpper(first) || IsWordI(text);
        return (keepsCapital ? char.ToUpperInvariant(text[0]) : char.ToLowerInvariant(text[0])) + text[1..];
    }

    /// <summary>Text that follows the settled text mid-sentence starts with a small letter (except "I" and "I'm").</summary>
    private string ContinuingCase(string text) =>
        ContinuesASentence() && text.Length > 0 && char.IsUpper(text[0]) && !IsWordI(text)
            ? char.ToLowerInvariant(text[0]) + text[1..]
            : text;

    private static bool IsWordI(string text) => text == "I" || text.StartsWith("I ") || text.StartsWith("I'") || text.StartsWith("I’");

    private bool ContinuesASentence() => SettledText.Length > 0 && !SettledSentenceEndRegex().IsMatch(SettledText);

    [GeneratedRegex(@"[.?!]$")]
    private static partial Regex SentenceEndRegex();

    [GeneratedRegex(@"[.?!\n]$")]
    private static partial Regex SettledSentenceEndRegex();
}
