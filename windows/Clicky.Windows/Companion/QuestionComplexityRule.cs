using System.Text.RegularExpressions;

namespace Clicky.Windows.Companion;

/// <summary>
/// E12 T12.5: a keyword rule for sending complex questions to a different backend. On 10 Nov it sorted the 24 test
/// questions right (an upper bound: the rule and the questions were written together); a 1.7B local model got 18/24 at 0.77 s
/// and RouteLLM's pretrained router 12/24 (chance). Every decision is logged, so the rule can be tuned from real use.
/// </summary>
internal static partial class QuestionComplexityRule
{
    /// <summary>More words than this is a complex question even without a keyword.</summary>
    public const int LongQuestionWordCount = 12;

    [GeneratedRegex(@"\b(why|explain|write|fix|debug|walk me through|summari[sz]e|compare|plan|draft|refactor|formula|set up|error|redesign|migrate)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComplexWords();

    /// <returns>Whether the question is complex, and why (the keyword, or the word count) for the log line.</returns>
    public static (bool IsComplex, string Reason) Classify(string question)
    {
        Match keyword = ComplexWords().Match(question);
        if (keyword.Success) return (true, $"\"{keyword.Value.ToLowerInvariant()}\"");
        int wordCount = question.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return wordCount > LongQuestionWordCount ? (true, $"{wordCount} words") : (false, $"{wordCount} words, no keyword");
    }
}
