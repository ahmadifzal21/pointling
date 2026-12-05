using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Settings;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>
/// What the Talk, Keys and Choose your AI chapters' card buttons do: open Settings at a page (then, once it is laid out, publish
/// <see cref="GuideSignal.SettingsOpened"/> and scroll to and ring the step's row), copy the Claude Code install command, start a CLI's
/// sign-in console, open the Codex docs.
/// </summary>
internal static class GuideSetupActions
{
    /// <param name="register"><see cref="ClickyGuide.RegisterAction"/>.</param>
    /// <param name="markTargetAgain"><see cref="GuidePresenter.MarkTargetAgain"/>.</param>
    public static void Register(Action<string, Action> register, GuideSignalHub signals, Dispatcher dispatcher, Action<string> openSettingsPage,
        Action markTargetAgain, Action<string> copyText, Func<CliTool, bool> launchSignIn)
    {
        register(TalkChapter.ChangeShortcutActionId, () => OpenSettings(SettingsCatalog.GeneralPage));
        register(GuideActionIds.OpenKeySettings, () => OpenSettings(SettingsCatalog.ApiKeysPage));
        register(KeysChapter.OpenMeetingSettingsActionId, () => OpenSettings(SettingsCatalog.MeetingsPage));
        register(GuideActionIds.OpenApiSettings, () => OpenSettings(SettingsCatalog.AnsweringPage));
        register(GuideActionIds.CopyInstallCommand, () =>
            signals.Publish(new GuideSignal.ButtonClicked(TryCopy(copyText) ? SignInChapter.CopiedButtonName : SignInChapter.CopyFailedButtonName)));
        register(GuideActionIds.SignInClaude, () => launchSignIn(CliTool.ClaudeCode));
        register(GuideActionIds.SignInCodex, () => launchSignIn(CliTool.Codex));
        register(GuideActionIds.OpenCodexDocs, () =>
            BackendRoutingPickerRows.StartProcess(new ProcessStartInfo(SignInChapter.CodexDocsUrl) { UseShellExecute = true })?.Dispose());
        register(TalkChapter.OpenWoofLicenseActionId, () =>
            BackendRoutingPickerRows.StartProcess(new ProcessStartInfo(TalkChapter.WoofLicenseUrl) { UseShellExecute = true })?.Dispose());

        void OpenSettings(string page)
        {
            openSettingsPage(page);
            // Loaded runs after the layout pass, so the page's rows have their places on screen.
            dispatcher.BeginInvoke(() =>
            {
                signals.Publish(new GuideSignal.SettingsOpened(page));
                markTargetAgain();
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>Another app holding the clipboard makes setting it fail now and then.</summary>
    private static bool TryCopy(Action<string> copyText)
    {
        try
        {
            copyText(SignInChapter.InstallCommand);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
