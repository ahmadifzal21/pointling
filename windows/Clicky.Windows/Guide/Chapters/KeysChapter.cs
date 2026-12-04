using Clicky.Windows.Configuration;
using Clicky.Windows.Settings;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 4, service keys: open Settings at API keys, add and test a key, then pick the service for meetings. The ringed row is
/// the meeting service's key when a paid service is picked, else ElevenLabs's (best for talk-over); a key saved or tested on any
/// row finishes the step. Key values are never read here: only whether a slot holds one.
/// </summary>
internal static class KeysChapter
{
    /// <summary>Opens Settings at Meetings, where the transcription service is picked.</summary>
    public const string OpenMeetingSettingsActionId = "openMeetingSettings";

    public const string ProviderPath = "meeting.transcription.provider";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        string provider = ChosenProvider(configuration);
        string serviceName = MeetingTranscriptionSettings.DisplayName(provider);
        IReadOnlyList<ApiKeySlot> slots = configuration.ApiKeySlots();
        GuideAction openKeySettings = new("Open Settings", GuideActionIds.OpenKeySettings);
        return
        [
            new("4.1", "Add a service key",
                "Each service needs its own key. ElevenLabs is best for talk-over. Pointling saves keys encrypted for your Windows account and never shows them.")
            {
                Target = GuideTarget.Element("Settings.Page." + SettingsCatalog.ApiKeysPage),
                Action = openKeySettings,
                IsDone = signal => signal is GuideSignal.SettingsOpened { Page: SettingsCatalog.ApiKeysPage }
            },
            new("4.2", "Get, paste, test", provider == MeetingTranscriptionSettings.DeepgramProvider
                ? "Get your Deepgram key, paste it here, then press Save or Test. Copy it now: Deepgram shows it once."
                : $"Get your {serviceName} key, paste it here, then press Save or Test. Tip: give the key a credit limit.")
            {
                Target = GuideTarget.Element("Setting." + KeyPath(provider)),
                Action = openKeySettings,
                // shortcut: the slots read the configuration the chapter was built from; a hand edit of the file replaces it, so a
                // Remove after one would count. Rebuilt each time the chapter starts.
                IsDone = signal => signal switch
                {
                    GuideSignal.KeyChecked { Works: true } => true,
                    GuideSignal.ConfigChanged changed => slots.Any(slot => slot.SettingName == changed.Path && !string.IsNullOrWhiteSpace(slot.Get())),
                    _ => false
                },
                StuckHint = signal => signal is GuideSignal.KeyChecked { Works: false } failed ? failed.Message : null
            },
            new("4.3", "Use it for meetings", "Pick it under Transcription service. Your mic and the call go to it while notes run.")
            {
                Target = GuideTarget.Element("Setting." + ProviderPath),
                Action = new GuideAction("Open Settings", OpenMeetingSettingsActionId),
                IsDone = signal => signal is GuideSignal.ConfigChanged { Path: ProviderPath }
            }
        ];
    }

    /// <summary>The paid meeting service picked in the config, else ElevenLabs.</summary>
    internal static string ChosenProvider(ClickyConfiguration configuration) =>
        configuration.Meeting.Transcription.GetProvider() is var provider && provider != MeetingTranscriptionSettings.LocalProvider
            ? provider : MeetingTranscriptionSettings.ElevenLabsProvider;

    internal static string KeyPath(string provider) => $"meeting.transcription.{ClickyConfiguration.ServicePropertyName(provider)}.apiKey";
}
