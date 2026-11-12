namespace Clicky.Windows.Companion;

/// <summary>
/// A short spoken "let me look" for when a voice answer is slow, so the wait isn't silent (user's choices, 12 Nov: only when
/// nothing has been said <see cref="Delay"/> after the key release, every voice question, short and casual). Kokoro renders
/// the phrases once after loading, so one plays at once; they rotate so the same one doesn't repeat.
/// </summary>
internal static class SpokenFillers
{
    public static readonly IReadOnlyList<string> Phrases = ["mm, let me look.", "okay, one sec.", "sure, let's see.", "hmm, let me check."];

    /// <summary>Silence after the key release before a filler is said, if the answer hasn't started speaking (user's pick).</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);

    private static int lastPhraseIndex = -1;

    public static string Next() => Phrases[(int)((uint)Interlocked.Increment(ref lastPhraseIndex) % Phrases.Count)];
}
