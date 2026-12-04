namespace Clicky.Windows.Guide;

/// <summary>The guide's chapters, in the order "Show me around" walks them.</summary>
internal enum GuideChapterId
{
    Welcome,
    Talk,
    Dictate,
    Meetings,
    Keys,
    SignIn
}

/// <summary>What opened the guide (or a chapter, for a divert); logged with guide_shown.</summary>
internal enum GuideTrigger
{
    FirstRun,
    Tray,
    Divert
}

/// <summary>How the user left a step: by doing the real thing, or with the card's Next or Back.</summary>
internal enum GuideCompletionMethod
{
    Action,
    Next,
    Back
}

internal enum GuideTargetKind
{
    None,
    TrayIcon,
    OwnElement
}

/// <summary>
/// What a step points at: nothing (the card stands alone), Clicky's tray icon, or an element in one of Clicky's own windows,
/// found by its AutomationId (Settings rows are <c>Setting.&lt;json path&gt;</c>) or its accessible Name.
/// </summary>
internal sealed record GuideTarget(GuideTargetKind Kind, string? AutomationId = null, string? Name = null)
{
    public static readonly GuideTarget None = new(GuideTargetKind.None);
    public static readonly GuideTarget TrayIcon = new(GuideTargetKind.TrayIcon);

    public static GuideTarget Element(string automationId) => new(GuideTargetKind.OwnElement, AutomationId: automationId);

    public static GuideTarget Named(string name) => new(GuideTargetKind.OwnElement, Name: name);
}

/// <summary>A button on the card beside Next that runs something in the app (open Notepad, open Settings); the app registers what each id does.</summary>
internal sealed record GuideAction(string Label, string Id);

/// <summary>The card actions' ids; <see cref="ClickyGuide.RegisterAction"/> gives each one its handler.</summary>
internal static class GuideActionIds
{
    public const string OpenNotepad = "openNotepad";
    public const string OpenKeySettings = "openKeySettings";
    public const string CopyInstallCommand = "copyInstallCommand";
    public const string SignInClaude = "signInClaude";
    public const string SignInCodex = "signInCodex";
    public const string OpenCodexDocs = "openCodexDocs";
}

/// <summary>
/// One step of a chapter. Title at most 5 words, body at most 26 (GuideScriptTests checks every chapter). The step is done
/// when <see cref="IsDone"/> accepts a signal; Next is always there too. Every signal that doesn't finish the step may divert
/// to another chapter (which comes back here when it ends) or show a hint under the body.
/// </summary>
internal sealed record GuideStep(string Id, string Title, string Body)
{
    /// <summary>Key caps under the body, as shown (e.g. "Ctrl", "Alt"); they light up while the talk shortcut is held.</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];

    public GuideTarget Target { get; init; } = GuideTarget.None;

    /// <summary>Skip the step while its target can't be found (a control that only exists on some branches or in some states).</summary>
    public bool RequiresTarget { get; init; }

    /// <summary>The buddy's short bubble at the target; the title when null.</summary>
    public string? Bubble { get; init; }

    public Func<GuideSignal, bool> IsDone { get; init; } = _ => false;

    /// <summary>A line shown under the body when this signal means the user is stuck (null: nothing to say).</summary>
    public Func<GuideSignal, string?> StuckHint { get; init; } = _ => null;

    /// <summary>A chapter to take a detour through when this signal arrives (null: stay); an empty chapter is never diverted to.</summary>
    public Func<GuideSignal, GuideChapterId?> DivertTo { get; init; } = _ => null;

    /// <summary>A button beside Next that runs an app action (it doesn't finish the step); null shows none.</summary>
    public GuideAction? Action { get; init; }

    public string NextLabel { get; init; } = "Next";

    /// <summary>A labelled close button in place of "Skip chapter" (the launcher's "Later"); null shows only the ×.</summary>
    public string? CloseLabel { get; init; }
}
