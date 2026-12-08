using System.Diagnostics;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Settings;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>
/// What the Talk and Pick your AI chapters' card buttons do: open Settings at a page (then, once it is laid out, scroll to and ring
/// the step's row), start a CLI's installer or its sign-in console.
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
}
