using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// The Set up chapter: Pick your AI and only the setup it still needs (<see cref="SignInChapter"/>), then Pointling's voice, then
/// meeting transcripts. Woof Juno's licence is accepted by picking it, as the card says, and its setup's progress shows under the
/// body; Kokoro needs nothing. A divert reruns the chapter, and then a card already chosen in this tour is skipped.
/// </summary>
internal static class SetUpChapter
{
    public const string VoiceStepId = "1.5";
    public const string WoofChoice = "woof";
    public const string KokoroChoice = "kokoro";

    /// <summary>Opens Woof's licence (the pinned revision Pointling downloads) in the browser.</summary>
    public const string OpenWoofLicenseActionId = "openWoofLicense";
    public const string WoofLicenseUrl = "https://huggingface.co/LoyalAI/Underdog-Woof/blob/" + WoofSetup.WoofRevision + "/LICENSE";

    public const string MeetingTranscriptsStepId = "4.1";

    /// <summary>The <see cref="GuideSignal.ButtonClicked"/> name published when a meeting service's key box closes with no key saved.</summary>
    public const string KeyNotSavedName = "Meeting key not saved";

    private static readonly string[] MeetingProviders =
    [
        MeetingTranscriptionSettings.LocalProvider, MeetingTranscriptionSettings.ElevenLabsProvider,
        MeetingTranscriptionSettings.AssemblyAiProvider, MeetingTranscriptionSettings.DeepgramProvider
    ];

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) =>
        [.. SignInChapter.Steps(configuration), VoiceStep(), MeetingTranscriptsStep(configuration)];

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
    /// The tray's Meeting transcription pick: This PC, or a service with a saved key, switches meetings to it. A keyless service
    /// changes nothing here; <see cref="GuideSetupActions.FollowMeetingServiceChoices"/> opens its key box, which switches once a
    /// key works.
    /// </summary>
    private static GuideStep MeetingTranscriptsStep(ClickyConfiguration configuration) => new(MeetingTranscriptsStepId, "Meeting transcripts",
        "Who writes down what people say in your meetings? This PC is free and private. A service needs your own key.")
    {
        Choices = [.. MeetingProviders.Select(provider => new GuideChoice(provider, MeetingProviderLabel(provider)))],
        ChoiceState = (choice, context) => new(MeetingProviderDetail(choice, context.Configuration.Meeting.Transcription)),
        Choose = (choice, chosen) =>
        {
            if (chosen.Meeting.Transcription.GetService(choice) is not { HasKey: false }) chosen.Meeting.Transcription.Provider = choice;
        },
        ShowWhen = UnlessChosenBeforeADivert(MeetingTranscriptsStepId),
        // shortcut: reads the configuration the chapter was built from; a hand edit of the file replaces it. Rebuilt each time the chapter starts.
        // Picking the provider meetings already use saves no change, so no ConfigChanged comes for it.
        IsDone = signal => signal is GuideSignal.ConfigChanged { Path: "meeting.transcription.provider" }
            || signal is GuideSignal.ChoiceMade { StepId: MeetingTranscriptsStepId, ChoiceId: var choice } && choice == configuration.Meeting.Transcription.GetProvider()
                && configuration.Meeting.Transcription.GetService(choice) is not { HasKey: false },
        StuckHint = signal => signal is GuideSignal.ButtonClicked { Name: KeyNotSavedName }
            ? $"No key was saved, so meetings stay on {MeetingProviderLabel(configuration.Meeting.Transcription.GetProvider())}. Pick again or press Next."
            : null
    };

    private static string MeetingProviderLabel(string provider) =>
        provider == MeetingTranscriptionSettings.LocalProvider ? "This PC" : MeetingTranscriptionSettings.DisplayName(provider);

    private static string MeetingProviderDetail(string provider, MeetingTranscriptionSettings transcription)
    {
        bool hasKey = transcription.GetService(provider) is { HasKey: true };
        string detail = provider switch
        {
            MeetingTranscriptionSettings.LocalProvider => "Free, and nothing leaves your PC",
            MeetingTranscriptionSettings.ElevenLabsProvider => "Best when people talk over each other · " + (hasKey ? "Key saved" : "your key"),
            _ => hasKey ? "Key saved" : "Your key"
        };
        return provider == transcription.GetProvider() ? detail + " · Current" : detail;
    }

    /// <summary>
    /// Skips a card chosen in this tour only while a divert reruns the chapter: on a live first pass, hiding by choice would hide
    /// the card on screen.
    /// </summary>
    private static Func<GuideContext, bool> UnlessChosenBeforeADivert(string stepId) => context => !context.IsDiverted || !context.Choices.ContainsKey(stepId);
}
