namespace Clicky.Windows.Meeting;

/// <summary>
/// Cheap gate in front of the automatic live answer: does a finished utterance (Parakeet punctuates, so "?" is usually there)
/// look like a question worth a suggested reply? It only has to keep obvious non-questions away from the LLM; the answer
/// prompt can still reply PASS for anything that slips through.
/// </summary>
public static class QuestionDetector
{
    // Filler a speaker opens with before the real sentence ("So, um, what's the plan?").
    private static readonly HashSet<string> LeadingFiller =
    [
        "so", "um", "uh", "uhm", "erm", "er", "hmm", "mm", "okay", "ok", "well", "and", "but", "oh", "yeah", "yes", "right",
        "alright", "hey", "like", "anyway", "also", "actually", "basically",
    ];

    private static readonly HashSet<string> QuestionWords =
        ["what", "why", "how", "when", "where", "who", "whom", "whose", "which"];

    // "what's the plan" already has its verb, so these skip the "what I mean is" check below.
    private static readonly HashSet<string> QuestionWordContractions =
        ["what's", "why's", "how's", "when's", "where's", "who's"];

    private static readonly HashSet<string> Auxiliaries =
    [
        "can", "could", "would", "will", "should", "shall", "may", "might", "do", "does", "did", "is", "are", "was", "were",
        "have", "has", "can't", "couldn't", "wouldn't", "won't", "shouldn't", "don't", "doesn't", "didn't", "isn't", "aren't",
        "wasn't", "weren't", "haven't", "hasn't",
    ];

    // An auxiliary opens a question only when a subject follows it ("do you", "is the"); "will do" and "have a good one" don't.
    private static readonly HashSet<string> Subjects =
    [
        "i", "you", "we", "they", "he", "she", "it", "that", "this", "these", "those", "there", "the", "your", "our", "their",
        "my", "his", "her", "its", "any", "anyone", "anybody", "everyone", "everybody", "someone", "somebody", "y'all",
    ];

    // A question word followed by a pronoun is a statement ("what I mean is", "how we did it was").
    private static readonly HashSet<string> Pronouns = ["i", "we", "you", "they", "he", "she", "it"];

    private static readonly string[] RequestOpeners =
    [
        "tell me", "tell us", "walk me through", "walk us through", "explain", "any thoughts", "thoughts on", "any idea",
        "any ideas", "help me understand", "help us understand", "i'd love to hear", "i'm curious", "i was wondering",
        "i wonder",
    ];

    // Check-ins and small talk: questions in form, but nothing a suggested answer helps with.
    private static readonly HashSet<string> NotWorthAnswering =
    [
        "you know what i mean", "know what i mean", "see what i mean", "you see what i mean", "does that make sense",
        "does this make sense", "can you hear me", "can everyone hear me", "can you all hear me", "can you see my screen",
        "can everyone see my screen", "can you all see my screen", "is my screen visible", "are you still there",
        "is everyone here", "how are you", "how are you doing", "how's it going", "how is everyone", "how's everyone doing",
        "how is everyone doing",
    ];

    public static bool IsQuestion(string text)
    {
        List<string> words = Words(text);
        int fillerCount = 0;
        while (fillerCount < words.Count && LeadingFiller.Contains(words[fillerCount])) fillerCount++;
        words.RemoveRange(0, fillerCount);

        // "Right?", "Okay?", "Really?" and other short fragments are reactions, not questions to answer.
        if (words.Count < 3) return false;
        string sentence = string.Join(' ', words);
        if (NotWorthAnswering.Contains(sentence)) return false;
        if (text.TrimEnd().EndsWith('?')) return true;

        string first = words[0];
        string second = words[1];
        return RequestOpeners.Any(opener => (sentence + " ").StartsWith(opener + " ", StringComparison.Ordinal))
            || QuestionWordContractions.Contains(first)
            || (QuestionWords.Contains(first) && !Pronouns.Contains(second) && second is not ("a" or "an"))
            || (Auxiliaries.Contains(first) && Subjects.Contains(second));
    }

    /// <summary>Lower-case words with punctuation trimmed off their ends; curly apostrophes become straight ones.</summary>
    private static List<string> Words(string text) =>
        text.Replace('’', '\'').ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.Trim(TrimmedPunctuation))
            .Where(word => word.Length > 0)
            .ToList();

    private static readonly char[] TrimmedPunctuation = ['.', ',', '?', '!', ';', ':', '"', '\'', '(', ')', '-', '…'];
}
