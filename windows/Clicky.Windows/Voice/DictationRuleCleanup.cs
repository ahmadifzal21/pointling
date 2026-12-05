using System.Text;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Voice;

/// <summary>
/// The free, instant first pass over dictated text (no model): drops "um"/"uh", collapses stutters of short words ("the the"),
/// turns "new line"/"new paragraph" into line breaks and "exclamation mark", "question mark", "full stop", "comma" into marks,
/// makes "scratch that" delete the sentence before it, and tidies spacing and capitals. Self-corrections ("Tuesday, no, Wednesday") are left to the polish model: a rule can't tell them from real text.
/// Runs on the whole text each time it grows, so it must stay deterministic and cheap.
/// </summary>
internal static partial class DictationRuleCleanup
{
    public static string Clean(string dictatedText)
    {
        string text = FillerRegex().Replace(" " + dictatedText + " ", " ");
        text = StutterRegex().Replace(text, "$1");
        text = NewParagraphRegex().Replace(text, "\n\n");
        text = NewLineRegex().Replace(text, "\n");
        text = ApplyScratchThat(text);
        text = ExclamationMarkRegex().Replace(text, "!");
        text = QuestionMarkRegex().Replace(text, "?");
        text = FullStopRegex().Replace(text, ".");
        text = PeriodRegex().Replace(text, ".");
        text = CommaRegex().Replace(text, ",");
        text = SpaceBeforePunctuationRegex().Replace(text, "$1");
        text = RepeatedCommaRegex().Replace(text, ",");
        text = SpacesRegex().Replace(text, " ");
        text = SpaceAroundLineBreakRegex().Replace(text, "\n");
        text = LeadingPunctuationRegex().Replace(text, "");
        text = LoneLowercaseIRegex().Replace(text, "I");
        // A comma at the end stays: a spoken "comma" before a pause belongs to this phrase (13 Nov test).
        return Capitalize(text.TrimStart(' ', ',').TrimEnd(' '));
    }

    /// <summary>"scratch that" removes itself and the text since the last sentence end or line break.</summary>
    private static string ApplyScratchThat(string text)
    {
        Match match;
        while ((match = ScratchThatRegex().Match(text)).Success)
        {
            string before = text[..match.Index].TrimEnd(' ', ',');
            int sentenceStart = before.Length == 0 ? 0 : before[..^1].LastIndexOfAny(['.', '?', '!', '\n']) + 1;
            text = before[..sentenceStart] + " " + text[(match.Index + match.Length)..];
        }
        return text;
    }

    private static string Capitalize(string text)
    {
        StringBuilder builder = new(text);
        bool startsSentence = true;
        for (int index = 0; index < builder.Length; index++)
        {
            char character = builder[index];
            if (startsSentence && char.IsLetter(character))
            {
                builder[index] = char.ToUpperInvariant(character);
                startsSentence = false;
            }
            else if (character is '.' or '?' or '!' or '\n') startsSentence = true;
            else if (!char.IsWhiteSpace(character)) startsSentence = false;
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"[\s,]+(?:um+|uh+|erm+|er|hmm+|mm+)(?=[\s,.?!])", RegexOptions.IgnoreCase)]
    private static partial Regex FillerRegex();

    // Only short function words: "had had" and "that that" can be real English.
    [GeneratedRegex(@"\b(the|a|an|i|to|and|of|in|on|it|is|we|you|my|for)(?:[\s,]+\1\b)+", RegexOptions.IgnoreCase)]
    private static partial Regex StutterRegex();

    [GeneratedRegex(@"[\s,.]*\bnew paragraph\b[\s,.]*", RegexOptions.IgnoreCase)]
    private static partial Regex NewParagraphRegex();

    [GeneratedRegex(@"[\s,.]*\bnew line\b[\s,.]*", RegexOptions.IgnoreCase)]
    private static partial Regex NewLineRegex();

    [GeneratedRegex(@"[\s,]*\bscratch that\b[\s,.]*", RegexOptions.IgnoreCase)]
    private static partial Regex ScratchThatRegex();

    // Spoken punctuation. Each also swallows a mark the speech model put right after it ("emotions question mark?").
    // Not "dot" or "colon": too often ordinary words.
    [GeneratedRegex(@"[ ,]*\bexclamation (?:mark|point)\b[.?!,]?", RegexOptions.IgnoreCase)]
    private static partial Regex ExclamationMarkRegex();

    [GeneratedRegex(@"[ ,]*\bquestion mark\b[.?!,]?", RegexOptions.IgnoreCase)]
    private static partial Regex QuestionMarkRegex();

    [GeneratedRegex(@"[ ,]*\bfull stop\b[.?!,]?", RegexOptions.IgnoreCase)]
    private static partial Regex FullStopRegex();

    /// <summary>"period" as a command, not the noun: not after "a", "the", "trial"… and not before "of" ("a period of time").</summary>
    [GeneratedRegex(@"[ ,]*(?<!\b(?:a|an|the|this|that|each|every|any|one|grace|trial|time|waiting|cooling|same|notice|billing|holding)\s*)\bperiod\b(?!\s+of\b)[.?!,]?", RegexOptions.IgnoreCase)]
    private static partial Regex PeriodRegex();

    [GeneratedRegex(@"[ ,]*\bcomma\b[.?!,]?", RegexOptions.IgnoreCase)]
    private static partial Regex CommaRegex();

    /// <summary>
    /// The spoken punctuation at the start of <paramref name="words"/> ("comma comma works…" after a pause): the mark it
    /// makes (the last one when several) and how many words it took, or null. That mark belongs to the phrase before.
    /// </summary>
    public static char? LeadingSpokenMark(IReadOnlyList<string> words, out int wordCount)
    {
        char? mark = null;
        wordCount = 0;
        while (true)
        {
            string first = Bare(words, wordCount), second = Bare(words, wordCount + 1);
            (char? next, int length) = (first, second) switch
            {
                ("comma", _) => (',', 1),
                ("period", not "of") => ('.', 1),
                ("full", "stop") => ('.', 2),
                ("question", "mark") => ('?', 2),
                ("exclamation", "mark" or "point") => ('!', 2),
                _ => ((char?)null, 0),
            };
            if (next is null) return mark;
            mark = next;
            wordCount += length;
        }
    }

    private static string Bare(IReadOnlyList<string> words, int index) =>
        index < words.Count ? words[index].Trim('.', ',', '?', '!', ' ').ToLowerInvariant() : "";

    [GeneratedRegex(@" +([,.?!])")]
    private static partial Regex SpaceBeforePunctuationRegex();

    [GeneratedRegex(@",(?:\s*,)+")]
    private static partial Regex RepeatedCommaRegex();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex SpacesRegex();

    [GeneratedRegex(@" *\n *")]
    private static partial Regex SpaceAroundLineBreakRegex();

    // A full stop too: "Um. Hello" loses the filler, and the stop it ended with mustn't open the line.
    [GeneratedRegex(@"(?<=^|\n)[ ,.]+")]
    private static partial Regex LeadingPunctuationRegex();

    [GeneratedRegex(@"\bi\b(?=['\s,.?!]|$)")]
    private static partial Regex LoneLowercaseIRegex();
}
