using Clicky.Windows.Input;

namespace Clicky.Windows.Guide;

/// <summary>
/// Something the user or Clicky did that a guide step may be waiting for. Partial so a later feature adds its own signal in
/// its own file (<c>partial record GuideSignal { public sealed record X(...) : GuideSignal; }</c>). Signals stay in memory:
/// the event log never writes their text.
/// </summary>
internal abstract partial record GuideSignal
{
    /// <summary>The tray icon was left-clicked at this physical pixel.</summary>
    public sealed record TrayClicked(int X, int Y) : GuideSignal;

    /// <summary>The talk shortcut went down (true) or up (false); the card's key caps follow it.</summary>
    public sealed record ShortcutHeld(bool IsHeld) : GuideSignal;

    /// <summary>The push-to-talk gesture did something; <paramref name="EndsHandsFree"/> when it ended hands-free listening.</summary>
    public sealed record GestureAction(PushToTalkGestureAction Action, bool EndsHandsFree) : GuideSignal;

    /// <summary>A double tap started hands-free listening.</summary>
    public sealed record HandsFreeStarted : GuideSignal;

    public sealed record TranscriptReady(string Transcript) : GuideSignal;

    public sealed record PointerLanded : GuideSignal;

    public sealed record ReplyReady : GuideSignal;

    /// <summary>The turn failed with this bubble text (e.g. "Clicky couldn't answer: Codex is not logged in…").</summary>
    public sealed record TurnFailed(string Text) : GuideSignal;

    /// <summary>A turn ended; <paramref name="Answered"/> when it got a reply.</summary>
    public sealed record TurnEnded(bool Answered) : GuideSignal;

    /// <summary>A setting changed, by its clicky.config.json path (e.g. "meeting.transcription.provider").</summary>
    public sealed record ConfigChanged(string Path) : GuideSignal;

    public sealed record MeetingRunning(bool IsRunning) : GuideSignal;

    /// <summary>A button the guide watches was clicked, by its accessible name.</summary>
    public sealed record ButtonClicked(string Name) : GuideSignal;

    /// <summary>A step's choice button was clicked (its change already saved).</summary>
    public sealed record ChoiceMade(string StepId, string ChoiceId) : GuideSignal;
}
