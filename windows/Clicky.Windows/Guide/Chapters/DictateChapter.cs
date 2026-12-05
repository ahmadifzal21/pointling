using Clicky.Windows.Configuration;
using Clicky.Windows.Input;
using Clicky.Windows.Tray;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 2, dictate anywhere: pick a text box in another app, speak into the notepad, and the words land there. The chapter
/// is done only when text lands in another app. With the dictation shortcut off (empty or invalid) there is nothing to teach.
/// </summary>
internal static class DictateChapter
{
    /// <summary>The notepad's model picker, by its accessible name.</summary>
    public const string ModelPickerName = "Dictation model";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        if (DictationKeys(configuration) is not { } dictationKeys) return [];
        return
        [
            new("2.1", "Pick a text box", "Click into any text box: an email, a chat, or Notepad.")
            {
                Action = new GuideAction("Open Notepad", GuideActionIds.OpenNotepad),
                IsDone = signal => signal is GuideSignal.OtherAppFocused
            },
            new("2.2", "Speak, Pointling types", $"Press {string.Join(" + ", dictationKeys)}, talk, press it again. Your words land where you were.")
            {
                Keys = dictationKeys,
                IsDone = signal => signal is GuideSignal.DictationFinished { Result: TextInsertionResult.Inserted },
                // Every failure leaves the note on the clipboard; the step stays, so the user can try again.
                StuckHint = signal => signal is GuideSignal.DictationFinished finished ? TryAgainHint(finished.Result) : null
            },
            new("2.3", "Choose who listens", "Nemotron writes as you talk, on this PC. Have an API key? Dictation can use your API's transcription instead (Settings → Dictation).")
            {
                Target = GuideTarget.Named(ModelPickerName),
                RequiresTarget = true, // Only while the notepad is open.
                Bubble = "Who listens",
                IsDone = signal => signal is GuideSignal.ConfigChanged { Path: "dictation.speechModel" }
            }
        ];
    }

    /// <summary>The dictation shortcut's key caps, or null when it is off (empty, or no key besides the modifiers), as the app reads it.</summary>
    internal static IReadOnlyList<string>? DictationKeys(ClickyConfiguration configuration) =>
        PushToTalkShortcut.TryParse(configuration.Dictation.Shortcut, out PushToTalkShortcut shortcut) && shortcut.TriggerVirtualKeyCode is not null
            ? CompanionPanelText.FormatShortcutForDisplay(configuration.Dictation.Shortcut).Split(" + ")
            : null;

    /// <summary>The notepad's own words for what went wrong, and that the step waits for another go.</summary>
    internal static string TryAgainHint(TextInsertionResult result)
    {
        string failure = DictationNotepadSession.FailureText(result);
        return failure.Contains("try again", StringComparison.OrdinalIgnoreCase) ? failure : failure + " Then try again.";
    }
}
