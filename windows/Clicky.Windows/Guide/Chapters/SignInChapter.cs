using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 5, sign in: getting Claude Code or Codex installed and signed in, so Clicky can answer. The app's
/// <see cref="GuideStepWatcher"/> probes the CLIs while 5.1-5.3 show; a CLI already installed or signed in finishes 5.2 or 5.3
/// at once. The install and sign-in steps follow the CLI that answers (Codex when jobRouting.answer is Codex, else Claude Code).
/// </summary>
internal static class SignInChapter
{
    public const string InstallCommand = "irm https://claude.ai/install.ps1 | iex";
    public const string CodexDocsUrl = "https://developers.openai.com/codex/cli";

    /// <summary>What the Copy action publishes (as <see cref="GuideSignal.ButtonClicked"/>) when it worked or didn't.</summary>
    public const string CopiedButtonName = "Install command copied";
    public const string CopyFailedButtonName = "Install command not copied";

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration)
    {
        bool isCodex = configuration.JobRouting.Answer == ChatBackendKind.CodexCli;
        return
        [
            new("5.1", "Who answers you", "Clicky answers with Claude Code or Codex. You need one signed in.")
            {
                // Signed in with no API key in the environment: nothing to fix here (5.2 and 5.3 then finish at once).
                IsDone = signal => signal is GuideSignal.CliReportReady { Report: var report }
                    && (report.ClaudeCode.SignIn == CliSignIn.SignedIn || report.Codex.SignIn == CliSignIn.SignedIn)
                    && !report.AnthropicApiKeySet && !report.OpenAiApiKeySet,
                StuckHint = signal => signal is GuideSignal.CliReportReady ready ? DescribeReport(ready.Report) : null
            },
            isCodex
                ? new("5.2", "Install Codex", "Follow Codex's install guide, then come back. Clicky notices once it's installed.")
                {
                    Action = new GuideAction("Open Codex docs", GuideActionIds.OpenCodexDocs),
                    IsDone = IsInstalled
                }
                : new("5.2", "Install Claude Code", $"Press Copy and paste into PowerShell. It shows no progress for a minute. Needs a paid Claude plan. The command: {InstallCommand}")
                {
                    Action = new GuideAction("Copy", GuideActionIds.CopyInstallCommand),
                    IsDone = IsInstalled,
                    StuckHint = signal => signal switch
                    {
                        GuideSignal.ButtonClicked { Name: CopiedButtonName } => "Copied. Paste it into PowerShell and press Enter.",
                        GuideSignal.ButtonClicked { Name: CopyFailedButtonName } => "Couldn't copy. Try again in a moment.",
                        _ => null
                    }
                },
            new("5.3", isCodex ? "Sign in to Codex" : "Sign in to Claude Code", isCodex
                ? "Press Sign in. A browser opens to sign in with ChatGPT; finish there, then come back."
                : "Press Sign in. A browser opens. If it doesn't, press c in the terminal to copy the link.")
            {
                Action = new GuideAction("Sign in", isCodex ? GuideActionIds.SignInCodex : GuideActionIds.SignInClaude),
                IsDone = signal => signal is GuideSignal.CliStatusChanged changed && changed.Status.SignIn == CliSignIn.SignedIn,
                // Polling gave up (15 min) without a sign-in.
                StuckHint = signal => signal is GuideSignal.CliStatusChanged ? "Still waiting? Close the terminal and press Sign in again." : null
            },
            new("5.4", "Choose who answers",
                "Click Clicky in the tray. Answer with picks who replies: by default Claude, with Codex for harder why-and-how questions.")
            {
                Target = GuideTarget.Element(AnswerPickerAutomationId),
                IsDone = signal => signal is GuideSignal.ConfigChanged { Path: "jobRouting.answer" }
            }
        ];
    }

    /// <summary>The panel's "Answer" segments.</summary>
    public const string AnswerPickerAutomationId = "Panel.Picker.Answer";

    private static bool IsInstalled(GuideSignal signal) => signal is GuideSignal.CliStatusChanged { Status.IsInstalled: true };

    /// <summary>A CLI that is installed and not known to be signed out (an older CLI's status reads Unknown) may answer.</summary>
    public static bool CanAnswer(CliStatus status) => status.IsInstalled && status.SignIn != CliSignIn.SignedOut;

    public static bool CanAnyAnswer(CliSignInReport report) => CanAnswer(report.ClaudeCode) || CanAnswer(report.Codex);

    /// <summary>Both CLIs' status, one line each, and the billing warning when an API key is set in the environment (never its value).</summary>
    internal static string DescribeReport(CliSignInReport report)
    {
        string text = $"Claude Code: {Describe(report.ClaudeCode)}\nCodex: {Describe(report.Codex)}";
        List<string> setKeys = [];
        if (report.AnthropicApiKeySet) setKeys.Add("ANTHROPIC_API_KEY");
        if (report.OpenAiApiKeySet) setKeys.Add("OPENAI_API_KEY");
        return setKeys.Count == 0 ? text
            : $"{text}\n{string.Join(" and ", setKeys)} in your environment will be billed instead of your plan.";
    }

    private static string Describe(CliStatus status) => status switch
    {
        { IsInstalled: false } => "not installed",
        { SignIn: CliSignIn.SignedIn } => "signed in",
        { SignIn: CliSignIn.SignedOut } => "not signed in",
        _ => "installed"
    };
}
