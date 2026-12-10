using Clicky.Windows.Configuration;
using Clicky.Windows.Input;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// The "Try it: talk" chapter: hold to talk (done when Pointling answers or points), hands-free, then typing. Each step is
/// done by doing it.
/// </summary>
internal static class TalkChapter
{
    public const string HoldToTalkStepId = "1.1";

    /// <summary>Opens Settings at General, where the push-to-talk shortcut is.</summary>
    public const string ChangeShortcutActionId = "openShortcutSettings";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        IReadOnlyList<string> talkKeys = GuideChapters.TalkKeys(configuration);
        string talkShortcut = string.Join(" + ", talkKeys);
        return
        [
            new(HoldToTalkStepId, "Hold to talk", $"Hold {talkShortcut}, ask \"What's on my screen?\", then let go. Pointling answers out loud and points at what it means.")
            {
                Keys = talkKeys,
                Action = new GuideAction("Change shortcut", ChangeShortcutActionId),
                IsDone = signal => signal is GuideSignal.PointerLanded or GuideSignal.TurnEnded { Answered: true },
                // A main AI that can't answer (a missing or signed-out CLI, an API without an address or model): choose and set
                // it up first, then come back and ask again. The pre-flight probe finds that out before the question fails.
                DivertTo = signal => signal switch
                {
                    GuideSignal.TurnFailed failed when IsSignInProblem(failed.Text) => GuideChapterId.SetUp,
                    GuideSignal.CliReportReady ready when !SignInChapter.IsReady(configuration.JobRouting.Answer, configuration, ready.Report) => GuideChapterId.SetUp,
                    _ => null
                },
                StuckHint = signal => signal switch
                {
                    GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndDiscard } => "Keep holding while you talk.",
                    GuideSignal.TurnFailed failed => failed.Text,
                    GuideSignal.NoTalkKeyYet => "Keys not working? Press Change shortcut to pick others.",
                    GuideSignal.ModelProgress progress => progress.Status,
                    _ => null
                }
            },
            new("1.3", "Talk hands-free", $"Tap {talkShortcut} twice, talk, then tap once to send. Press it while Pointling speaks to stop it.")
            {
                Keys = talkKeys,
                IsDone = signal => signal is GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true }
            },
            new("1.4", "Prefer typing?", "Right-click Pointling in the tray, choose Ask about my screen and type. Enter makes a new line; Shift+Enter sends.")
            {
                Target = GuideTarget.MenuItem(Tray.TrayContextMenu.AskAboutScreenText),
                Bubble = "Click here",
                Action = new GuideAction("Show me", GuideActionIds.ShowTrayMenu),
                IsDone = signal => signal is GuideSignal.TypedTurnStarted
            }
        ];
    }

    /// <summary>The Claude Code and Codex backends' "was not found" and "is not logged in" errors.</summary>
    internal static bool IsSignInProblem(string failureText) =>
        failureText.Contains("was not found", StringComparison.OrdinalIgnoreCase)
        || failureText.Contains("not logged in", StringComparison.OrdinalIgnoreCase);
}
