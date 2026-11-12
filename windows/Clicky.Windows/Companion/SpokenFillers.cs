using System.Text.RegularExpressions;

namespace Clicky.Windows.Companion;

/// <summary>
/// Short waiting phrases for a voice answer that is genuinely slow, so the wait isn't silent: said only when no answer text has
/// arrived by the configured delay (voice.waitingPhraseDelaySeconds), and queued ahead of the answer so they never overlap it.
/// Plain words only: hums and "um"s ("mm", "hmm") sounded clipped and robotic in Kokoro (12 Nov listening test), so none are
/// used. Kokoro renders the phrases once after loading, at the answer's rate, so one plays at once in the same voice; they
/// rotate, so the same one never plays twice in a row.
/// </summary>
internal static partial class SpokenFillers
{
    public static readonly IReadOnlyList<string> Phrases = ["One moment.", "Let me check.", "Just a moment.", "Let me see."];

    private static int lastPhraseIndex = -1;

    public static string Next() => Phrases[(int)((uint)Interlocked.Increment(ref lastPhraseIndex) % Phrases.Count)];

    /// <summary>A hum or filled pause ("mm", "hmm", "um", "uh", "er"): never a waiting phrase.</summary>
    [GeneratedRegex(@"\b(h*m{2,}|h+m+|u+h+|u+m+|e+r+m*)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex HumOrFilledPause();
}
