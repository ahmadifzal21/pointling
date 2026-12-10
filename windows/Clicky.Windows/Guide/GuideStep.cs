using System.Text.Json.Serialization;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide;

/// <summary>The guide's chapters, saved by name in guide.json; <see cref="GuideChapters.Order"/> is the order the tour walks them.</summary>
internal enum GuideChapterId
{
    Welcome,
    Talk,
    Dictate,
    Meetings,
    // Never walked; kept so an older guide.json loads.
    Keys,
    // Saved under its old name, so older and newer builds read each other's guide.json.
    [JsonStringEnumMemberName("signIn")]
    SetUp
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
    OwnElement,
    TrayMenuItem
}

/// <summary>
/// What a step points at: nothing (the card stands alone), Clicky's tray icon, an element in one of Clicky's own windows,
/// found by its AutomationId (Settings rows are <c>Setting.&lt;json path&gt;</c>) or its accessible Name, or an item of the
/// tray menu by its text (the guide opens the menu; while it is closed the tray icon is the target).
/// </summary>
internal sealed record GuideTarget(GuideTargetKind Kind, string? AutomationId = null, string? Name = null)
{
    public static readonly GuideTarget None = new(GuideTargetKind.None);
    public static readonly GuideTarget TrayIcon = new(GuideTargetKind.TrayIcon);

    public static GuideTarget Element(string automationId) => new(GuideTargetKind.OwnElement, AutomationId: automationId);

    public static GuideTarget Named(string name) => new(GuideTargetKind.OwnElement, Name: name);

    public static GuideTarget MenuItem(string text) => new(GuideTargetKind.TrayMenuItem, Name: text);
}

/// <summary>A button on the card beside Next that runs something in the app (open Notepad, open Settings); the app registers what each id does.</summary>
internal sealed record GuideAction(string Label, string Id);

/// <summary>One of a step's choices: a full-width button on the card (AutomationId <c>Guide.Choice.&lt;Id&gt;</c>).</summary>
internal sealed record GuideChoice(string Id, string Label);

/// <summary>What a choice shows right now: a second line under its label (null: none) and whether it can be picked.</summary>
internal sealed record GuideChoiceState(string? Detail = null, bool IsEnabled = true);

/// <summary>
/// What the guide knows right now, for steps that show (or label their choices) by it: the live configuration, the latest CLI
/// report (null until probed), the choices clicked since the guide started (step id to choice id), and whether a divert is
/// running (<see cref="GuideRunner.IsDiverted"/>).
/// </summary>
internal sealed record GuideContext(ClickyConfiguration Configuration, CliSignInReport? Cli)
{
    public IReadOnlyDictionary<string, string> Choices { get; init; } = new Dictionary<string, string>();
    public bool IsDiverted { get; init; }
}

/// <summary>The card actions' ids; <see cref="ClickyGuide.RegisterAction"/> gives each one its handler.</summary>
internal static class GuideActionIds
{
    public const string OpenNotepad = "openNotepad";
    public const string InstallClaude = "installClaude";
    public const string InstallCodex = "installCodex";
    public const string SignInClaude = "signInClaude";
    public const string SignInCodex = "signInCodex";
    public const string OpenApiSettings = "openApiSettings";
    public const string ShowTrayMenu = "showTrayMenu";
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

    /// <summary>
    /// Buttons stacked under the body. A click saves <see cref="Choose"/>'s change to the configuration, then publishes
    /// <see cref="GuideSignal.ChoiceMade"/> (which <see cref="IsDone"/> may wait for).
    /// </summary>
    public IReadOnlyList<GuideChoice> Choices { get; init; } = [];

    /// <summary>Each choice's second line and whether it can be picked, read again whenever a signal arrives.</summary>
    public Func<string, GuideContext, GuideChoiceState> ChoiceState { get; init; } = (_, _) => new GuideChoiceState();

    /// <summary>What picking a choice (by id) writes to the configuration; the app saves it through the store.</summary>
    public Action<string, ClickyConfiguration> Choose { get; init; } = (_, _) => { };

    /// <summary>Skip the step unless this holds; read each time the runner looks, so an earlier choice re-plans the steps after it.</summary>
    public Func<GuideContext, bool> ShowWhen { get; init; } = _ => true;

    public string NextLabel { get; init; } = "Next";

    /// <summary>A labelled close button in place of "Skip chapter" (the launcher's "Later"); null shows only the ×.</summary>
    public string? CloseLabel { get; init; }
}
