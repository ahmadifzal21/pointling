using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

internal enum CliTool { ClaudeCode, Codex }

internal enum CliSignIn { Unknown, SignedIn, SignedOut }

/// <summary>One CLI's state. <see cref="Version"/> is null when it isn't installed or its version couldn't be read.</summary>
internal sealed record CliStatus(CliTool Tool, bool IsInstalled, string? Version, CliSignIn SignIn);

/// <summary>
/// Both CLIs, and whether an API key is set in Clicky's environment (the CLIs inherit it, and a key there is billed instead of
/// the user's plan). Only whether each key is set, never its value.
/// </summary>
internal sealed record CliSignInReport(CliStatus ClaudeCode, CliStatus Codex, bool AnthropicApiKeySet, bool OpenAiApiKeySet);

/// <summary>
/// Runs one CLI command and returns its stdout and stderr together with the exit code. Throws <see cref="Win32Exception"/>
/// when the executable can't be found and <see cref="TimeoutException"/> when it runs past the timeout.
/// </summary>
internal delegate Task<(string Output, int ExitCode)> CliCommandRunner(
    string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

/// <summary>
/// Tells whether Claude Code and Codex are installed and signed in, so the onboarding guide can check before the first question
/// (a missing or signed-out CLI otherwise first shows up as "Clicky couldn't answer"). Runs <c>--version</c> and the CLI's own
/// status command (<c>claude auth status --text</c>, <c>codex login status</c>) with the configured executable path, found on
/// PATH the way the chat backends find it. Output it doesn't recognise is <see cref="CliSignIn.Unknown"/>, never a guess.
/// </summary>
internal sealed class CliSignInProbe(Func<ClickyConfiguration> getConfiguration, CliCommandRunner? runCommand = null,
    Func<string, EnvironmentVariableTarget, string?>? getEnvironmentVariable = null, Func<string>? getSystemDirectory = null)
{
    public const string ClaudeCodeInstallCommand = "irm https://claude.ai/install.ps1 | iex";
    public const string CodexInstallCommand = "irm https://chatgpt.com/codex/install.ps1 | iex";

    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PollLimit = TimeSpan.FromMinutes(15);

    private static readonly Regex VersionNumber = new(@"\d+\.\d+(\.\d+)?", RegexOptions.CultureInvariant);
    /// <summary>PowerShell ends a single-quoted string at any of these (curly quotes too); doubling one keeps it literal.</summary>
    private static readonly Regex SingleQuoteMarks = new("['‘’‚‛]", RegexOptions.CultureInvariant);
    private readonly CliCommandRunner runCommand = runCommand ?? RunProcessAsync;
    private readonly Func<string, EnvironmentVariableTarget, string?> getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    private readonly Func<string> getSystemDirectory = getSystemDirectory ?? (() => Environment.SystemDirectory);

    /// <summary>Waits between polls; tests replace it (with <see cref="TimeProvider"/>) so 15 minutes pass at once.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public async Task<CliSignInReport> ProbeAllAsync(CancellationToken cancellationToken = default)
    {
        Task<CliStatus> claudeCode = ProbeAsync(CliTool.ClaudeCode, cancellationToken);
        Task<CliStatus> codex = ProbeAsync(CliTool.Codex, cancellationToken);
        return new CliSignInReport(await claudeCode, await codex,
            IsSet("ANTHROPIC_API_KEY"), IsSet("OPENAI_API_KEY"));
    }

    public async Task<CliStatus> ProbeAsync(CliTool tool, CancellationToken cancellationToken = default)
    {
        string executablePath = GetExecutablePath(tool);
        if (string.IsNullOrWhiteSpace(executablePath)) return new CliStatus(tool, false, null, CliSignIn.Unknown);
        try
        {
            (string Output, int ExitCode)? version = await RunOrNullOnTimeoutAsync(executablePath, ["--version"], cancellationToken);
            (string Output, int ExitCode)? status = await RunOrNullOnTimeoutAsync(executablePath,
                tool == CliTool.ClaudeCode ? ["auth", "status", "--text"] : ["login", "status"], cancellationToken);
            return new CliStatus(tool, true, version is { } versionRun ? ParseVersion(versionRun.Output, versionRun.ExitCode) : null,
                status is { } statusRun ? ParseSignIn(tool, statusRun.Output, statusRun.ExitCode) : CliSignIn.Unknown);
        }
        catch (Win32Exception)
        {
            return new CliStatus(tool, false, null, CliSignIn.Unknown);
        }
    }

    /// <summary>
    /// Probes <paramref name="tool"/> every <see cref="PollInterval"/> until <paramref name="isDone"/> (installed, for the install
    /// step; signed in, for the sign-in step) or <see cref="PollLimit"/> has passed, and returns the last status. Cancel when the
    /// guide step closes.
    /// </summary>
    public async Task<CliStatus> WaitForAsync(CliTool tool, Func<CliStatus, bool> isDone, CancellationToken cancellationToken = default)
    {
        long startTimestamp = TimeProvider.GetTimestamp();
        while (true)
        {
            CliStatus status = await ProbeAsync(tool, cancellationToken);
            if (isDone(status) || TimeProvider.GetElapsedTime(startTimestamp) >= PollLimit) return status;
            await Delay(PollInterval, cancellationToken);
        }
    }

    /// <summary>
    /// The CLI's own sign-in in a console window of its own (a GUI app's console child gets a new one): <c>claude auth login</c>
    /// or <c>codex login</c>, run by PowerShell with <c>-NoExit</c> so the window stays open and a failed login's error can be
    /// read. The CLI path goes in a single-quoted PowerShell string (quotes doubled), so spaces and <c>$</c> are taken literally.
    /// </summary>
    internal ProcessStartInfo BuildSignInStartInfo(CliTool tool)
    {
        string cliPath = CliChatProcess.ResolveExecutablePath(GetExecutablePath(tool), CliChatProcess.ProgramSearchPath(getEnvironmentVariable));
        string loginCommand = tool == CliTool.ClaudeCode ? "auth login" : "login";
        return PowerShellWindow("-NoExit", "-NoLogo", "-Command", $"& '{SingleQuoteMarks.Replace(cliPath, "$0$0")}' {loginCommand}");
    }

    /// <summary>
    /// The vendor's own installer in a PowerShell window the user can watch. The commands are the fixed constants above, never built
    /// from input; Codex's runs with the execution policy bypassed for that one window only, as OpenAI's README gives it.
    /// </summary>
    internal ProcessStartInfo BuildInstallStartInfo(CliTool tool) => tool == CliTool.ClaudeCode
        ? PowerShellWindow("-NoExit", "-NoLogo", "-Command", ClaudeCodeInstallCommand)
        : PowerShellWindow("-NoExit", "-NoLogo", "-ExecutionPolicy", "Bypass", "-Command", CodexInstallCommand);

    private ProcessStartInfo PowerShellWindow(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(getSystemDirectory(), "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>Opens the sign-in terminal; false when PowerShell couldn't be started. A missing CLI shows its error in the window.</summary>
    [ExcludeFromCodeCoverage(Justification = "Opens a real console window; its start info is built and tested in BuildSignInStartInfo.")]
    public bool LaunchSignIn(CliTool tool) => Launch(BuildSignInStartInfo(tool));

    /// <summary>Opens the installer window; false when PowerShell couldn't be started.</summary>
    [ExcludeFromCodeCoverage(Justification = "Opens a real console window that downloads and runs an installer; its start info is built and tested in BuildInstallStartInfo.")]
    public bool LaunchInstall(CliTool tool) => Launch(BuildInstallStartInfo(tool));

    [ExcludeFromCodeCoverage(Justification = "Starts a real process.")]
    private static bool Launch(ProcessStartInfo startInfo)
    {
        try
        {
            Process.Start(startInfo)?.Dispose();
            return true;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    internal static string? ParseVersion(string output, int exitCode) =>
        exitCode == 0 && VersionNumber.Match(output) is { Success: true } match ? match.Value : null;

    internal static CliSignIn ParseSignIn(CliTool tool, string output, int exitCode)
    {
        if (output.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)) return CliSignIn.SignedOut;
        // Seen on 2.1.336 / codex-cli 0.163.0: "Login method: Claude Max account" (or "API key: ANTHROPIC_API_KEY"), and
        // "Logged in using ChatGPT".
        string[] signedInLineStarts = tool == CliTool.ClaudeCode ? ["Login method:", "API key:"] : ["Logged in"];
        bool saysSignedIn = output.Split('\n').Any(line => signedInLineStarts.Any(
            lineStart => line.TrimStart().StartsWith(lineStart, StringComparison.OrdinalIgnoreCase)));
        return exitCode == 0 && saysSignedIn ? CliSignIn.SignedIn : CliSignIn.Unknown;
    }

    private string GetExecutablePath(CliTool tool) => tool == CliTool.ClaudeCode
        ? getConfiguration().ClaudeCodeCli.ExecutablePath
        : getConfiguration().CodexCli.ExecutablePath;

    private bool IsSet(string variableName) => !string.IsNullOrWhiteSpace(getEnvironmentVariable(variableName, EnvironmentVariableTarget.Process));

    private async Task<(string Output, int ExitCode)?> RunOrNullOnTimeoutAsync(
        string executablePath, string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await runCommand(executablePath, arguments, CommandTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Runs the real CLI; everything around it is tested with a fake CliCommandRunner.")]
    private static async Task<(string Output, int ExitCode)> RunProcessAsync(
        string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        // CliChatProcess resolves a bare name on PATH (.exe, .cmd, .bat) and kills the whole tree on timeout.
        (string output, string error, int exitCode) = await CliChatProcess.RunAsync(startInfo, "", timeout, cancellationToken).ConfigureAwait(false);
        return (output + "\n" + error, exitCode);
    }
}
