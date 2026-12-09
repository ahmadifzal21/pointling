using Clicky.Windows.Input;

namespace Clicky.Windows.Guide;

/// <summary>The dictation chapter's signals.</summary>
internal abstract partial record GuideSignal
{
    /// <summary>The notepad handed its note to the window in front, with how that went.</summary>
    public sealed record DictationFinished(TextInsertionResult Result) : GuideSignal;
}
