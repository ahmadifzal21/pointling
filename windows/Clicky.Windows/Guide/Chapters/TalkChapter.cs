using Clicky.Windows.Configuration;
using Clicky.Windows.Input;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 1, talk to Clicky: hold to talk, watch it point, hands-free, typing, then the voice. Each step is done by doing it.
/// The voice is picked once Pointling has spoken (Kokoro until then): Woof Juno's licence is accepted by picking it, as the
/// card says, and its setup's progress shows under the body; Kokoro needs nothing.
/// </summary>
internal static class TalkChapter
{
    /// <summary>Opens Settings at General, where the push-to-talk shortcut is.</summary>
    public const string ChangeShortcutActionId = "openShortcutSettings";

    public const string VoiceStepId = "1.5";
    public const string WoofChoice = "woof";
    public const string KokoroChoice = "kokoro";

    /// <summary>Opens Woof's licence (the pinned revision Pointling downloads) in the browser.</summary>
    public const string OpenWoofLicenseActionId = "openWoofLicense";
    public const string WoofLicenseUrl = "https://huggingface.co/LoyalAI/Underdog-Woof/blob/" + WoofSetup.WoofRevision + "/LICENSE";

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
                    GuideSignal.TurnFailed failed when IsSignInProblem(failed.Text) => GuideChapterId.SignIn,
                    GuideSignal.CliReportReady ready when !SignInChapter.IsReady(configuration.JobRouting.Answer, configuration, ready.Report) => GuideChapterId.SignIn,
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
            },
            VoiceStep()
        ];
    }

    private static GuideStep VoiceStep()
    {
        bool hasWoof = WoofSpeaker.IsAvailableInThisBuild;
        return new(VoiceStepId, "Pointling's voice", hasWoof
            ? "Pick how Pointling sounds. Woof sets up in the background, so press Next any time. Change it later in Settings, Voice."
            : "Pointling speaks with Kokoro. Change its voice later in Settings, Voice.")
        {
            Choices = hasWoof ? [new(WoofChoice, "Woof Juno"), new(KokoroChoice, "Kokoro")] : [new(KokoroChoice, "Kokoro")],
            ChoiceState = (choice, _) => new(choice == WoofChoice
                ? "The most natural voice; free for personal, non-commercial use only — by choosing it you accept Underdog's licence"
                : "A good voice for any use, including work"),
            Choose = ChooseVoice,
            Action = hasWoof ? new GuideAction("Read the licence", OpenWoofLicenseActionId) : null,
            // Woof stays on the card to show its setup (ending "Voice by Underdog Woof"); Next moves on while it carries on.
            IsDone = signal => signal is GuideSignal.ChoiceMade { StepId: VoiceStepId, ChoiceId: KokoroChoice },
            StuckHint = signal => signal is GuideSignal.VoiceStatus { Status: var status } && status.Contains("Woof") ? status : null
        };
    }

    /// <summary>Picking Woof here is accepting its licence (the choice says so), as the licence question from Settings is.</summary>
    internal static void ChooseVoice(string choice, ClickyConfiguration configuration)
    {
        bool isWoof = choice == WoofChoice;
        configuration.Voice.VoiceEngine = isWoof ? TextToSpeechEngineKind.WoofJuno : TextToSpeechEngineKind.Kokoro;
        if (isWoof) configuration.Voice.WoofLicenseAccepted = true;
    }

    /// <summary>The Claude Code and Codex backends' "was not found" and "is not logged in" errors.</summary>
    internal static bool IsSignInProblem(string failureText) =>
        failureText.Contains("was not found", StringComparison.OrdinalIgnoreCase)
        || failureText.Contains("not logged in", StringComparison.OrdinalIgnoreCase);
}
