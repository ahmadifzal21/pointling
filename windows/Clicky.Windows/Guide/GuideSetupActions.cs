using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Settings;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>
/// What the Talk and Pick your AI chapters' card buttons do: open Settings at a page (then, once it is laid out, scroll to and ring
/// the step's row), start a CLI's installer or its sign-in console. Also opens the key box for a keyless meeting service picked on
/// the Meeting transcripts card.
/// </summary>
internal static class GuideSetupActions
{
    /// <param name="register"><see cref="ClickyGuide.RegisterAction"/>.</param>
    /// <param name="markTargetAgain"><see cref="GuidePresenter.MarkTargetAgain"/>.</param>
    public static void Register(Action<string, Action> register, Dispatcher dispatcher, Action<string> openSettingsPage,
        Action markTargetAgain, Func<CliTool, bool> launchInstall, Func<CliTool, bool> launchSignIn)
    {
        register(TalkChapter.ChangeShortcutActionId, () => OpenSettings(SettingsCatalog.GeneralPage));
        register(GuideActionIds.OpenApiSettings, () => OpenSettings(SettingsCatalog.AnsweringPage));
        register(GuideActionIds.InstallClaude, () => launchInstall(CliTool.ClaudeCode));
        register(GuideActionIds.InstallCodex, () => launchInstall(CliTool.Codex));
        register(GuideActionIds.SignInClaude, () => launchSignIn(CliTool.ClaudeCode));
        register(GuideActionIds.SignInCodex, () => launchSignIn(CliTool.Codex));
        register(SetUpChapter.OpenWoofLicenseActionId, () =>
            BackendRoutingPickerRows.StartProcess(new ProcessStartInfo(SetUpChapter.WoofLicenseUrl) { UseShellExecute = true })?.Dispose());

        void OpenSettings(string page)
        {
            openSettingsPage(page);
            // Loaded runs after the layout pass, so the page's rows have their places on screen.
            dispatcher.BeginInvoke(markTargetAgain, DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// A keyless service picked on the Meeting transcripts card opens the tray's key box, which switches meetings to it once a key
    /// works. The box closing with meetings still on the same provider (Cancel, its ✕ or Esc) tells the card no key was saved.
    /// </summary>
    /// <param name="openKeyDialog">The tray's handler for a keyless meeting service: opens its key box and returns it.</param>
    public static void FollowMeetingServiceChoices(GuideSignalHub signals, Func<string, Window> openKeyDialog, Func<ClickyConfiguration> currentConfiguration)
    {
        // Opened at once: ClickyGuide.MakeChoice publishes the choice after its config update returns, so the box never opens inside it.
        signals.Published += signal =>
        {
            if (signal is not GuideSignal.ChoiceMade { StepId: SetUpChapter.MeetingTranscriptsStepId, ChoiceId: var provider }
                || currentConfiguration().Meeting.Transcription.GetService(provider) is not { HasKey: false }) return;
            string providerBefore = currentConfiguration().Meeting.Transcription.GetProvider();
            Window keyBox = openKeyDialog(provider);
            // Queued: Quit closes every window, the guide card first, before OnExit, and a call queued then never runs.
            keyBox.Closed += (_, _) => keyBox.Dispatcher.BeginInvoke(() =>
            {
                if (currentConfiguration().Meeting.Transcription.GetProvider() == providerBefore) signals.Publish(new GuideSignal.ButtonClicked(SetUpChapter.KeyNotSavedName));
            });
        };
    }
}
