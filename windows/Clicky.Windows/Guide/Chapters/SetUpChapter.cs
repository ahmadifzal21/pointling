using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// The Set up chapter: Pick your AI and only the setup it still needs (<see cref="SignInChapter"/>), then Pointling's voice. Woof
/// Juno's licence is accepted by picking it, as the card says, and its setup's progress shows under the body; Kokoro needs
/// nothing. A divert reruns the chapter, and then a card already chosen in this tour is skipped.
/// </summary>
internal static class SetUpChapter
{
    public const string VoiceStepId = "1.5";
    public const string WoofChoice = "woof";
    public const string KokoroChoice = "kokoro";

    /// <summary>Opens Woof's licence (the pinned revision Pointling downloads) in the browser.</summary>
    public const string OpenWoofLicenseActionId = "openWoofLicense";
    public const string WoofLicenseUrl = "https://huggingface.co/LoyalAI/Underdog-Woof/blob/" + WoofSetup.WoofRevision + "/LICENSE";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) => [.. SignInChapter.Steps(configuration), VoiceStep()];

    internal static GuideStep VoiceStep()
    {
        bool hasWoof = WoofSpeaker.IsAvailableInThisBuild;
        return new(VoiceStepId, "Pointling's voice", hasWoof
            ? "Pick how Pointling sounds. Woof sets up in the background, adding Python if this PC has none. Change it later in Settings, Voice."
            : "Pointling speaks with Kokoro. Change its voice later in Settings, Voice.")
        {
            Choices = hasWoof ? [new(WoofChoice, "Woof Juno"), new(KokoroChoice, "Kokoro")] : [new(KokoroChoice, "Kokoro")],
            ChoiceState = (choice, _) => new(choice == WoofChoice
                ? "The most natural voice; free for personal, non-commercial use only — by choosing it you accept Underdog's licence"
                : "A good voice for any use, including work"),
            Choose = ChooseVoice,
            Action = hasWoof ? new GuideAction("Read the licence", OpenWoofLicenseActionId) : null,
            ShowWhen = UnlessChosenBeforeADivert(VoiceStepId),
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

    /// <summary>
    /// Skips a card chosen in this tour only while a divert reruns the chapter: on a live first pass, hiding by choice would hide
    /// the card on screen.
    /// </summary>
    private static Func<GuideContext, bool> UnlessChosenBeforeADivert(string stepId) => context => !context.IsDiverted || !context.Choices.ContainsKey(stepId);
}
