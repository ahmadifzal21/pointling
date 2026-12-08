using Clicky.Windows.Configuration;
using Clicky.Windows.Input;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 1, talk to Clicky: hold to talk, watch it point, hands-free, then typing. Each step is done by doing it.
/// </summary>
internal static class TalkChapter
{
    /// <summary>Opens Settings at General, where the push-to-talk shortcut is.</summary>
    public const string ChangeShortcutActionId = "openShortcutSettings";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        IReadOnlyList<string> talkKeys = GuideChapters.TalkKeys(configuration);
        string talkShortcut = string.Join(" + ", talkKeys);
        return
        [
            new("1.1", "Hold to talk", $"Hold {talkShortcut}, ask \"What's on my screen?\", then let go.")
            {
                Keys = talkKeys,
                Action = new GuideAction("Change shortcut", ChangeShortcutActionId),
                IsDone = signal => signal is GuideSignal.TranscriptReady { Transcript.Length: > 0 },
                StuckHint = signal => signal switch
                {
                    GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndDiscard } => "Keep holding while you talk.",
                    GuideSignal.TurnFailed failed => failed.Text,
                    GuideSignal.NoTalkKeyYet => "Keys not working? Press Change shortcut to pick others.",
                    GuideSignal.ModelProgress progress => progress.Status,
                    _ => null
                }
            },
            new("1.2", "Watch it point", "Pointling answers out loud and flies to what it means.")
            {
                IsDone = signal => signal is GuideSignal.PointerLanded or GuideSignal.TurnEnded { Answered: true },
                // A main AI that can't answer (a missing or signed-out CLI, an API without an address or model): choose and set
                // it up first, then come back and ask again. The pre-flight probe finds that out before the question fails.
                DivertTo = signal => signal switch
                {
                    GuideSignal.TurnFailed failed when IsSignInProblem(failed.Text) => GuideChapterId.SetUp,
                    GuideSignal.CliReportReady ready when !SignInChapter.IsReady(configuration.JobRouting.Answer, configuration, ready.Report) => GuideChapterId.SetUp,
                    _ => null
                },
                StuckHint = signal => (signal as GuideSignal.TurnFailed)?.Text
            },
            new("1.3", "Talk hands-free", $"Tap {talkShortcut} twice, talk, then tap once to send. Press it while Pointling speaks to stop it.")
            {
                Keys = talkKeys,
                IsDone = signal => signal is GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true }
            },
            new("1.4", "Prefer typing?", "Right-click Pointling, choose Ask about my screen, and type. Enter makes a new line; Shift+Enter sends.")
            {
                Target = GuideTarget.TrayIcon,
                Bubble = "Right-click me",
                IsDone = signal => signal is GuideSignal.TypedTurnStarted
            }
        ];
    }

    /// <summary>The Claude Code and Codex backends' "was not found" and "is not logged in" errors.</summary>
    internal static bool IsSignInProblem(string failureText) =>
        failureText.Contains("was not found", StringComparison.OrdinalIgnoreCase)
        || failureText.Contains("not logged in", StringComparison.OrdinalIgnoreCase);
}
