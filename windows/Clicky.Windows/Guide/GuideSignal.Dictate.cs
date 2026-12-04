using Clicky.Windows.Input;

namespace Clicky.Windows.Guide;

/// <summary>The dictation chapter's signals.</summary>
internal abstract partial record GuideSignal
{
    /// <summary>Another app's window came to the front: the user picked somewhere to dictate into.</summary>
    public sealed record OtherAppFocused : GuideSignal;

    /// <summary>The notepad handed its note to the window in front, with how that went.</summary>
    public sealed record DictationFinished(TextInsertionResult Result) : GuideSignal;
}
