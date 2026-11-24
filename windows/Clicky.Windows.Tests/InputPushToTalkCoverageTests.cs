using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>The push-to-talk shortcut's Windows-key parsing and matching, and the gesture recognizer's ignored events and Cancel.</summary>
public sealed class InputPushToTalkCoverageTests
{
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(100);

    [Theory]
    [InlineData("windows+alt")]
    [InlineData("win+alt")]
    public void TheWindowsKey_ParsesByEitherName(string shortcutText)
    {
        Assert.True(PushToTalkShortcut.TryParse(shortcutText, out PushToTalkShortcut shortcut));
        Assert.Equal(new PushToTalkShortcut(PushToTalkModifierKeys.Windows | PushToTalkModifierKeys.Alt, null), shortcut);
    }

    [Theory]
    [InlineData(0x5Bu)] // VK_LWIN
    [InlineData(0x5Cu)] // VK_RWIN
    public void EitherWindowsKey_HoldsTheWindowsModifier(uint windowsVirtualKey)
    {
        PushToTalkShortcutStateMachine stateMachine = new(new PushToTalkShortcut(PushToTalkModifierKeys.Windows | PushToTalkModifierKeys.Alt, null));

        Assert.Equal(PushToTalkShortcutTransition.None, stateMachine.HandleKeyboardEvent(new LowLevelKeyboardEvent(windowsVirtualKey, true)));
        Assert.Equal(PushToTalkShortcutTransition.Pressed, stateMachine.HandleKeyboardEvent(new LowLevelKeyboardEvent(0xA5, true))); // VK_RMENU
        Assert.Equal(PushToTalkShortcutTransition.Released, stateMachine.HandleKeyboardEvent(new LowLevelKeyboardEvent(windowsVirtualKey, false)));
    }

    [Fact]
    public void EventsThatDoNotFitTheGesture_AreIgnored()
    {
        PushToTalkGestureRecognizer recognizer = new();

        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Released, Start)); // A release with no press.
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.None, Start));
        Assert.Equal(PushToTalkGestureAction.StartListening, recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start));
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + Quick)); // Pressed while already held.
        Assert.Equal(PushToTalkGestureAction.StopAndDiscard, recognizer.Handle(PushToTalkShortcutTransition.Released, Start + Quick));

        // Double tap into hands-free, where a stray release changes nothing.
        Assert.Equal(PushToTalkGestureAction.StartListening, recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 2 * Quick));
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 3 * Quick));
        Assert.True(recognizer.IsHandsFree);
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 4 * Quick));
        Assert.Null(recognizer.HandleTimeElapsed(Start + 5 * Quick)); // Before the cap.

        Assert.Equal(PushToTalkGestureAction.StopAndAnswer, recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 6 * Quick));
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 7 * Quick)); // Waiting for the release.
        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 8 * Quick));
        Assert.False(recognizer.IsHandsFree);
        Assert.Null(recognizer.HandleTimeElapsed(Start + TimeSpan.FromHours(1))); // Not hands-free: nothing to stop.
    }

    [Fact]
    public void Cancel_ForgetsThePressInProgress_SoItsReleaseIsNotATap()
    {
        PushToTalkGestureRecognizer recognizer = new();
        recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start);
        recognizer.Handle(PushToTalkShortcutTransition.Released, Start + Quick); // First quick tap.
        recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 2 * Quick);

        recognizer.Cancel();

        Assert.Null(recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 3 * Quick));
        Assert.Equal(PushToTalkGestureAction.StartListening, recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 4 * Quick));
        Assert.Equal(PushToTalkGestureAction.StopAndDiscard, recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 5 * Quick));
        Assert.False(recognizer.IsHandsFree); // Not a double tap: the tap before Cancel was forgotten.
    }

    [Fact]
    public void Cancel_EndsHandsFreeListening_AndItsDeadline()
    {
        PushToTalkGestureRecognizer recognizer = new();
        recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start);
        recognizer.Handle(PushToTalkShortcutTransition.Released, Start + Quick);
        recognizer.Handle(PushToTalkShortcutTransition.Pressed, Start + 2 * Quick);
        recognizer.Handle(PushToTalkShortcutTransition.Released, Start + 3 * Quick);
        Assert.NotNull(recognizer.HandsFreeDeadline);

        recognizer.Cancel();

        Assert.False(recognizer.IsHandsFree);
        Assert.Null(recognizer.HandsFreeDeadline);
        Assert.Null(recognizer.HandleTimeElapsed(Start + TimeSpan.FromHours(1)));
    }
}
