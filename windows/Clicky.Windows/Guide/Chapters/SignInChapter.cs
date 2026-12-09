using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// The Set up chapter's AI steps: Pick your AI (Claude Code, Codex or an API key), then set up only what it is missing. Picking
/// is the consent: it writes jobRouting.answer (and keeps .fallback and .complex in step); a backup is picked in Settings or the
/// tray, not here. Next and Skip chapter change nothing. Setup steps show by <see cref="GuideStep.ShowWhen"/>, against the live
/// configuration and the CLI report <see cref="GuideStepWatcher"/> gets on 5.1, so a choice re-plans what follows.
/// </summary>
internal static class SignInChapter
{
    public const string MainStepId = "5.1";

    public const string ClaudeChoice = "claude";
    public const string CodexChoice = "codex";
    public const string ApiChoice = "api";

    /// <summary>The API presets: format and base URL only (model names go stale). Custom changes nothing.</summary>
    public static readonly IReadOnlyList<(string Id, string Label, string? Format, string? BaseUrl)> ApiPresets =
    [
        ("openai", "OpenAI", ApiEndpointSettings.OpenAiFormat, "https://api.openai.com/v1"),
        ("anthropic", "Anthropic", ApiEndpointSettings.AnthropicFormat, "https://api.anthropic.com/v1"),
        ("openrouter", "OpenRouter", ApiEndpointSettings.OpenAiFormat, "https://openrouter.ai/api/v1"),
        ("local", "Local", ApiEndpointSettings.OpenAiFormat, "http://127.0.0.1:8080/v1"),
        ("custom", "Custom", null, null)
    ];

    /// <summary>The CLI each install / sign-in step waits for (the watcher polls it): installed, or signed in.</summary>
    public static readonly IReadOnlyDictionary<string, (CliTool Tool, bool SignedIn)> CliWaits = new Dictionary<string, (CliTool Tool, bool SignedIn)>
    {
        ["5.2"] = (CliTool.ClaudeCode, false), ["5.3"] = (CliTool.Codex, false),
        ["5.4"] = (CliTool.ClaudeCode, true), ["5.5"] = (CliTool.Codex, true)
    };

    private const string BlockedInstallHint = "Still not installed? A company PC may block installs; press Back and choose API key, which needs nothing installed.";

    private static readonly GuideChoice[] BackendChoices = [new(ClaudeChoice, "Claude Code"), new(CodexChoice, "Codex"), new(ApiChoice, "API key")];

    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) =>
    [
        new(MainStepId, "Pick your AI", "Pointling answers with an AI you already pay for. Pick one, and Pointling sets up whatever it still needs.")
        {
            Choices = BackendChoices,
            ChoiceState = (choice, context) => choice switch
            {
                ClaudeChoice => new("Claude plan · " + DescribeCli(context.Cli?.ClaudeCode)),
                CodexChoice => new("ChatGPT plan · " + DescribeCli(context.Cli?.Codex)),
                _ => new("OpenAI, Anthropic, OpenRouter or a model on this PC" + (IsApiSetUp(context.Configuration.ApiEndpoint) ? " · Set up" : ""))
            },
            Choose = (choice, chosen) => SetMain(chosen.JobRouting, Backend(choice)),
            IsDone = signal => signal is GuideSignal.ChoiceMade { StepId: MainStepId },
            // shortcut: reads the configuration the chapter was built from; a hand edit of the file replaces it. Rebuilt each time the chapter starts.
            StuckHint = signal => signal is GuideSignal.CliReportReady ready ? EnvironmentKeyWarning(ready.Report, configuration.JobRouting.Answer) : null
        },
        .. SetupSteps()
    ];

    /// <summary>Install, sign in (Claude Code, then Codex), API preset and API key, each shown only when the picked AI needs it.</summary>
    private static IEnumerable<GuideStep> SetupSteps()
    {
        bool NeedsInstall(GuideContext context, ChatBackendKind backend) =>
            context.Configuration.JobRouting.Answer == backend && CliStatusOf(context.Cli, backend) is not { IsInstalled: true };
        bool NeedsSignIn(GuideContext context, ChatBackendKind backend) =>
            context.Configuration.JobRouting.Answer == backend && !(CliStatusOf(context.Cli, backend) is { } status && CanAnswer(status));
        bool NeedsApi(GuideContext context) =>
            context.Configuration.JobRouting.Answer == ChatBackendKind.ApiEndpoint && !IsApiSetUp(context.Configuration.ApiEndpoint);
        return
        [
            new("5.2", "Install Claude Code", "Press Install. PowerShell opens and installs it; it can sit quiet for a minute. No WSL, Git or admin rights needed.")
            {
                Action = new GuideAction("Install", GuideActionIds.InstallClaude),
                ShowWhen = context => NeedsInstall(context, ChatBackendKind.ClaudeCodeCli),
                IsDone = signal => signal is GuideSignal.CliStatusChanged { Status: { Tool: CliTool.ClaudeCode, IsInstalled: true } },
                // An installed CLI finishes the step first, so only the poll's give-up (15 min) gets here.
                StuckHint = signal => signal is GuideSignal.CliStatusChanged { Status.Tool: CliTool.ClaudeCode } ? BlockedInstallHint : null
            },
            new("5.3", "Install Codex", "Press Install. PowerShell opens and installs Codex; no WSL needed. When it asks to start Codex, press Enter. Pointling notices when it's done.")
            {
                Action = new GuideAction("Install", GuideActionIds.InstallCodex),
                ShowWhen = context => NeedsInstall(context, ChatBackendKind.CodexCli),
                IsDone = signal => signal is GuideSignal.CliStatusChanged { Status: { Tool: CliTool.Codex, IsInstalled: true } },
                StuckHint = signal => signal is GuideSignal.CliStatusChanged { Status.Tool: CliTool.Codex } ? BlockedInstallHint : null
            },
            SignInStep("5.4", CliTool.ClaudeCode, "Sign in to Claude Code",
                "Press Sign in. A browser opens. If it doesn't, press c in the terminal to copy the link.", GuideActionIds.SignInClaude,
                context => NeedsSignIn(context, ChatBackendKind.ClaudeCodeCli)),
            SignInStep("5.5", CliTool.Codex, "Sign in to Codex",
                "Press Sign in. A browser opens to sign in with ChatGPT; finish there, then come back.", GuideActionIds.SignInCodex,
                context => NeedsSignIn(context, ChatBackendKind.CodexCli)),
            new("5.6", "Where is your API?",
                "Pointling fills in the address. Local is llama-server on port 8080; for LM Studio (1234) or Ollama (11434), change the port next.")
            {
                Choices = [.. ApiPresets.Select(preset => new GuideChoice(preset.Id, preset.Label))],
                ChoiceState = (choice, _) => new(choice switch
                {
                    "local" => "LM Studio, llama-server or Ollama",
                    "custom" => "Type the address in Settings",
                    _ => null
                }),
                Choose = ApplyPreset,
                ShowWhen = NeedsApi,
                IsDone = signal => signal is GuideSignal.ChoiceMade { StepId: "5.6" }
            },
            new("5.7", "Add your key and model",
                "Press Open Settings, paste your key and the model, then press Test. A local server needs no key.")
            {
                Target = GuideTarget.Element("Setting." + ApiKeyCheck.ModelCheckedSettingName),
                Action = new GuideAction("Open Settings", GuideActionIds.OpenApiSettings),
                ShowWhen = NeedsApi,
                // Test asks the model too, so a passing Test means the API really answers.
                IsDone = signal => signal is GuideSignal.KeyChecked { SettingName: ApiKeyCheck.ModelCheckedSettingName, Works: true },
                StuckHint = signal => signal is GuideSignal.KeyChecked { SettingName: ApiKeyCheck.ModelCheckedSettingName, Works: false } failed ? failed.Message : null
            }
        ];
    }

    private static GuideStep SignInStep(string id, CliTool tool, string title, string body, string actionId, Func<GuideContext, bool> showWhen) => new(id, title, body)
    {
        Action = new GuideAction("Sign in", actionId),
        ShowWhen = showWhen,
        IsDone = signal => signal is GuideSignal.CliStatusChanged { Status: var status } && status.Tool == tool && status.SignIn == CliSignIn.SignedIn,
        // Polling gave up (15 min) without a sign-in.
        StuckHint = signal => signal is GuideSignal.CliStatusChanged { Status.Tool: var polled } && polled == tool
            ? "Still waiting? Close the terminal and press Sign in again." : null
    };

    private static ChatBackendKind Backend(string choice) => choice switch
    {
        ClaudeChoice => ChatBackendKind.ClaudeCodeCli,
        CodexChoice => ChatBackendKind.CodexCli,
        _ => ChatBackendKind.ApiEndpoint
    };

    private static void ApplyPreset(string choice, ClickyConfiguration configuration)
    {
        (string _, string _, string? format, string? baseUrl) = ApiPresets.Single(preset => preset.Id == choice);
        if (format is null) return; // Custom: the user types the address in Settings.
        configuration.ApiEndpoint.ApiFormat = format;
        configuration.ApiEndpoint.BaseUrl = baseUrl!;
    }

    /// <summary>The user picked their main AI here.</summary>
    internal static void SetMain(JobBackendRouting routing, ChatBackendKind main)
    {
        routing.Answer = main;
        if (routing.Fallback == main) routing.Fallback = null; // A backup that is the main is no backup.
        KeepComplexInStep(routing);
    }

    /// <summary>Long questions go only to the main or the backup (picked in Settings or the tray): a Claude-only user's never try Codex first.</summary>
    private static void KeepComplexInStep(JobBackendRouting routing)
    {
        if (routing.Complex is { } complex && complex != routing.Answer && complex != routing.Fallback) routing.Complex = null;
    }

    /// <summary>The API has an address and a model (the owner's definition of "set up").</summary>
    public static bool IsApiSetUp(ApiEndpointSettings endpoint) => !string.IsNullOrWhiteSpace(endpoint.BaseUrl) && !string.IsNullOrWhiteSpace(endpoint.Model);

    /// <summary>A CLI that is installed and not known to be signed out (an older CLI's status reads Unknown) may answer.</summary>
    public static bool CanAnswer(CliStatus status) => status.IsInstalled && status.SignIn != CliSignIn.SignedOut;

    /// <summary>Whether a backend can answer now: a CLI by the report (not known yet: no), the API when it is set up.</summary>
    public static bool IsReady(ChatBackendKind backend, ClickyConfiguration configuration, CliSignInReport? report) =>
        backend == ChatBackendKind.ApiEndpoint ? IsApiSetUp(configuration.ApiEndpoint) : CliStatusOf(report, backend) is { } status && CanAnswer(status);

    private static CliStatus? CliStatusOf(CliSignInReport? report, ChatBackendKind backend) =>
        backend == ChatBackendKind.ClaudeCodeCli ? report?.ClaudeCode : report?.Codex;

    private static string DescribeCli(CliStatus? status) => status switch
    {
        null => "Checking…",
        { IsInstalled: false } => "Not installed",
        { SignIn: CliSignIn.SignedIn } => "Signed in",
        { SignIn: CliSignIn.SignedOut } => "Not signed in",
        _ => "Installed"
    };

    /// <summary>An API key in the environment that the main CLI would be billed to instead of the plan (never its value).</summary>
    internal static string? EnvironmentKeyWarning(CliSignInReport report, ChatBackendKind main) => main switch
    {
        ChatBackendKind.ClaudeCodeCli when report.AnthropicApiKeySet => "ANTHROPIC_API_KEY in your environment will be billed instead of your Claude plan.",
        ChatBackendKind.CodexCli when report.OpenAiApiKeySet => "OPENAI_API_KEY in your environment will be billed instead of your ChatGPT plan.",
        _ => null
    };
}
