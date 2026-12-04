using Clicky.Windows.Configuration;
using Clicky.Windows.Input;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>Chapter 1, talk to Clicky: hold to talk, watch it point, then hands-free. Each step is done by doing it.</summary>
internal static class TalkChapter
{
    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        IReadOnlyList<string> talkKeys = GuideChapters.TalkKeys(configuration);
        string talkShortcut = string.Join(" + ", talkKeys);
        return
        [
            new("1.1", "Hold to talk", $"Hold {talkShortcut}, ask \"What's on my screen?\", then let go.")
            {
                Keys = talkKeys,
                IsDone = signal => signal is GuideSignal.TranscriptReady { Transcript.Length: > 0 },
                StuckHint = signal => signal switch
                {
                    GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndDiscard } => "Keep holding while you talk.",
                    GuideSignal.TurnFailed failed => failed.Text,
                    _ => null
                }
            },
            new("1.2", "Watch it point", "Clicky answers out loud and flies to what it means.")
            {
                IsDone = signal => signal is GuideSignal.PointerLanded or GuideSignal.TurnEnded { Answered: true },
                // A missing or signed-out CLI can't answer: sign in first, then come back and ask again.
                DivertTo = signal => signal is GuideSignal.TurnFailed failed && IsSignInProblem(failed.Text) ? GuideChapterId.SignIn : null,
                StuckHint = signal => (signal as GuideSignal.TurnFailed)?.Text
            },
            new("1.3", "Talk hands-free", $"Tap {talkShortcut} twice, talk, then tap once to send. Press it while Clicky speaks to stop it.")
            {
                Keys = talkKeys,
                IsDone = signal => signal is GuideSignal.GestureAction { Action: PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true }
            }
        ];
    }

    /// <summary>The Claude Code and Codex backends' "was not found" and "is not logged in" errors.</summary>
    internal static bool IsSignInProblem(string failureText) =>
        failureText.Contains("was not found", StringComparison.OrdinalIgnoreCase)
        || failureText.Contains("not logged in", StringComparison.OrdinalIgnoreCase);
}
