using System.ComponentModel;
using System.Diagnostics;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

/// <summary>The CLI sign-in probe with a fake command runner; outputs are the real ones seen on claude 2.1.336 and codex-cli 0.163.0.</summary>
public sealed class CliSignInProbeTests
{
    private const string ClaudeSignedIn = "Login method: Claude Max account\nOrganization: someone's Organization\nEmail: someone@example.com\n" +
        "Anthropic base URL: https://api.anthropic.com\nSign-in ends: between 2026-12-15 and 2026-12-18 (2026-12-18T13:59:11.257Z)\n";
    private const string ClaudeSignedOut = "Anthropic base URL: https://api.anthropic.com\nNot logged in. Run claude auth login to authenticate.\n";
    private const string ClaudeWithApiKey = "API key: ANTHROPIC_API_KEY\nAnthropic base URL: https://api.anthropic.com\n";

    private sealed class FakeRunner
    {
        public Dictionary<string, Func<(string Output, int ExitCode)>> Replies { get; } = [];
        public List<(string ExecutablePath, string Command, TimeSpan Timeout)> Calls { get; } = [];

        public FakeRunner Reply(string command, string output, int exitCode = 0)
        {
            Replies[command] = () => (output, exitCode);
            return this;
        }

        public FakeRunner Throw(string command, Exception exception)
        {
            Replies[command] = () => throw exception;
            return this;
        }

        public Task<(string Output, int ExitCode)> RunAsync(string executablePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            string command = Path.GetFileNameWithoutExtension(executablePath) + " " + string.Join(' ', arguments);
            Calls.Add((executablePath, command, timeout));
            return Task.FromResult(Replies[command]());
        }
    }

    private static FakeRunner BothSignedIn() => new FakeRunner()
        .Reply("claude --version", "2.1.336 (Claude Code)\n")
        .Reply("claude auth status --text", ClaudeSignedIn)
        .Reply("codex --version", "codex-cli 0.163.0\n")
        .Reply("codex login status", "Logged in using ChatGPT\n");

    private static CliSignInProbe CreateProbe(FakeRunner runner, Dictionary<string, string>? environment = null, ClickyConfiguration? configuration = null) =>
        new(() => configuration ?? new ClickyConfiguration(), runner.RunAsync,
            (variableName, _) => environment is not null && environment.TryGetValue(variableName, out string? value) ? value : null);

    [Fact]
    public async Task BothInstalledAndSignedIn_ReportsVersionsAndSignedIn_UsingEachCliStatusCommandWithTheTimeout()
    {
        FakeRunner runner = BothSignedIn();
        CliSignInReport report = await CreateProbe(runner).ProbeAllAsync();

        Assert.Equal(new CliStatus(CliTool.ClaudeCode, true, "2.1.336", CliSignIn.SignedIn), report.ClaudeCode);
        Assert.Equal(new CliStatus(CliTool.Codex, true, "0.163.0", CliSignIn.SignedIn), report.Codex);
        Assert.False(report.AnthropicApiKeySet);
        Assert.False(report.OpenAiApiKeySet);
        Assert.Equal(["claude --version", "claude auth status --text", "codex --version", "codex login status"],
            runner.Calls.Select(call => call.Command).Order());
        Assert.All(runner.Calls, call => Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout));
    }

    [Fact]
    public async Task SignedOut_IsReportedWhenTheOutputSaysSo()
    {
        FakeRunner runner = BothSignedIn()
            .Reply("claude auth status --text", ClaudeSignedOut, exitCode: 1)
            .Reply("codex login status", "WARNING: proceeding, even though we could not create PATH aliases\nNot logged in\n", exitCode: 1);
        CliSignInReport report = await CreateProbe(runner).ProbeAllAsync();

        Assert.Equal(CliSignIn.SignedOut, report.ClaudeCode.SignIn);
        Assert.Equal(CliSignIn.SignedOut, report.Codex.SignIn);
        Assert.True(report.ClaudeCode.IsInstalled);
    }

    [Fact]
    public async Task AnApiKeyInTheEnvironment_CountsAsSignedInForClaude()
    {
        CliStatus status = await CreateProbe(BothSignedIn().Reply("claude auth status --text", ClaudeWithApiKey)).ProbeAsync(CliTool.ClaudeCode);
        Assert.Equal(CliSignIn.SignedIn, status.SignIn);
    }

    [Fact]
    public async Task NotFound_IsNotInstalled_AndTheStatusCommandIsNotRun()
    {
        FakeRunner runner = new FakeRunner().Throw("codex --version", new Win32Exception(2, "The system cannot find the file specified."));
        CliStatus status = await CreateProbe(runner).ProbeAsync(CliTool.Codex);

        Assert.Equal(new CliStatus(CliTool.Codex, false, null, CliSignIn.Unknown), status);
        Assert.Single(runner.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ABlankConfiguredPath_IsNotInstalled(string executablePath)
    {
        ClickyConfiguration configuration = new() { ClaudeCodeCli = { ExecutablePath = executablePath } };
        FakeRunner runner = new();
        CliStatus status = await CreateProbe(runner, configuration: configuration).ProbeAsync(CliTool.ClaudeCode);

        Assert.False(status.IsInstalled);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task TheConfiguredExecutablePathsAreRun()
    {
        ClickyConfiguration configuration = new() { ClaudeCodeCli = { ExecutablePath = @"C:\tools\claude.exe" }, CodexCli = { ExecutablePath = @"C:\tools\codex.cmd" } };
        FakeRunner runner = BothSignedIn();
        await CreateProbe(runner, configuration: configuration).ProbeAllAsync();

        Assert.Equal([@"C:\tools\claude.exe", @"C:\tools\codex.cmd"], runner.Calls.Select(call => call.ExecutablePath).Distinct().Order());
    }

    [Fact]
    public async Task ATimeout_LeavesItInstalledWithTheUnansweredPartUnknown()
    {
        FakeRunner runner = BothSignedIn()
            .Throw("claude --version", new TimeoutException())
            .Throw("codex login status", new TimeoutException());
        CliSignInReport report = await CreateProbe(runner).ProbeAllAsync();

        Assert.Equal(new CliStatus(CliTool.ClaudeCode, true, null, CliSignIn.SignedIn), report.ClaudeCode);
        Assert.Equal(new CliStatus(CliTool.Codex, true, "0.163.0", CliSignIn.Unknown), report.Codex);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("something went wrong", 0)]
    [InlineData("something went wrong", 1)]
    [InlineData("Login method: Claude Max account", 1)] // Says signed in but failed: not trusted.
    public void UnrecognisedStatusOutput_IsUnknown(string output, int exitCode)
    {
        Assert.Equal(CliSignIn.Unknown, CliSignInProbe.ParseSignIn(CliTool.ClaudeCode, output, exitCode));
        Assert.Equal(CliSignIn.Unknown, CliSignInProbe.ParseSignIn(CliTool.Codex, output.Replace("Login method", "Logged in"), exitCode));
    }

    [Fact]
    public void EachCliOnlyTrustsItsOwnSignedInWording()
    {
        Assert.Equal(CliSignIn.Unknown, CliSignInProbe.ParseSignIn(CliTool.ClaudeCode, "Logged in using ChatGPT", 0));
        Assert.Equal(CliSignIn.Unknown, CliSignInProbe.ParseSignIn(CliTool.Codex, ClaudeSignedIn, 0));
    }

    [Theory]
    [InlineData("2.1.336 (Claude Code)", 0, "2.1.336")]
    [InlineData("codex-cli 0.163", 0, "0.163")]
    [InlineData("no version here", 0, null)]
    [InlineData("", 0, null)]
    [InlineData("2.1.336", 1, null)]
    public void TheVersionIsTheFirstVersionNumberOfASuccessfulRun(string output, int exitCode, string? expectedVersion) =>
        Assert.Equal(expectedVersion, CliSignInProbe.ParseVersion(output, exitCode));

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData("sk-ant-test", null, true, false)]
    [InlineData(null, "sk-test", false, true)]
    [InlineData("sk-ant-test", "sk-test", true, true)]
    [InlineData(" ", "", false, false)]
    public async Task ApiKeysInTheEnvironment_AreReportedAsSetOnly(string? anthropicKey, string? openAiKey, bool anthropicSet, bool openAiSet)
    {
        Dictionary<string, string> environment = [];
        if (anthropicKey is not null) environment["ANTHROPIC_API_KEY"] = anthropicKey;
        if (openAiKey is not null) environment["OPENAI_API_KEY"] = openAiKey;
        CliSignInReport report = await CreateProbe(BothSignedIn(), environment).ProbeAllAsync();

        Assert.Equal(anthropicSet, report.AnthropicApiKeySet);
        Assert.Equal(openAiSet, report.OpenAiApiKeySet);
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private static (CliSignInProbe Probe, ManualClock Clock, List<TimeSpan> Delays) CreatePollingProbe(FakeRunner runner)
    {
        ManualClock clock = new();
        List<TimeSpan> delays = [];
        CliSignInProbe probe = new(() => new ClickyConfiguration(), runner.RunAsync, (_, _) => null)
        {
            TimeProvider = clock,
            Delay = (delay, _) =>
            {
                delays.Add(delay);
                clock.Ticks += delay.Ticks;
                return Task.CompletedTask;
            },
        };
        return (probe, clock, delays);
    }

    [Fact]
    public async Task Polling_ProbesEveryFiveSeconds_UntilSignedIn()
    {
        int statusRuns = 0;
        FakeRunner runner = BothSignedIn();
        runner.Replies["claude auth status --text"] = () => ++statusRuns < 3 ? (ClaudeSignedOut, 1) : (ClaudeSignedIn, 0);
        (CliSignInProbe probe, _, List<TimeSpan> delays) = CreatePollingProbe(runner);

        CliStatus status = await probe.WaitForAsync(CliTool.ClaudeCode, current => current.SignIn == CliSignIn.SignedIn);

        Assert.Equal(CliSignIn.SignedIn, status.SignIn);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)], delays);
    }

    [Fact]
    public async Task Polling_StopsAfterFifteenMinutes_WithTheLastStatus()
    {
        FakeRunner runner = BothSignedIn().Reply("codex login status", "Not logged in", exitCode: 1);
        (CliSignInProbe probe, ManualClock clock, List<TimeSpan> delays) = CreatePollingProbe(runner);

        CliStatus status = await probe.WaitForAsync(CliTool.Codex, current => current.SignIn == CliSignIn.SignedIn);

        Assert.Equal(CliSignIn.SignedOut, status.SignIn);
        Assert.Equal(180, delays.Count);
        Assert.Equal(TimeSpan.FromMinutes(15).Ticks, clock.Ticks);
    }

    [Fact]
    public async Task Polling_StopsWhenCancelled()
    {
        FakeRunner runner = BothSignedIn().Reply("codex login status", "Not logged in", exitCode: 1);
        using CancellationTokenSource cancellation = new();
        CliSignInProbe probe = new(() => new ClickyConfiguration(), runner.RunAsync, (_, _) => null)
        {
            Delay = (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(cancellation.Token);
            },
        };

        await Assert.ThrowsAsync<TaskCanceledException>(() => probe.WaitForAsync(CliTool.Codex, _ => false, cancellation.Token));
    }

    [Fact]
    public void SignIn_RunsEachCliOwnLoginInAVisibleWindow()
    {
        CliSignInProbe probe = new(() => new ClickyConfiguration { CodexCli = { ExecutablePath = "C:\\Program Files\\it's $here\u2019\\codex.cmd" } },
            getEnvironmentVariable: (_, _) => "", getSystemDirectory: () => @"C:\Windows\System32");

        // PowerShell with -NoExit keeps the window open after the login ends, so a failed login's error stays readable.
        var claudeStartInfo = probe.BuildSignInStartInfo(CliTool.ClaudeCode);
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", claudeStartInfo.FileName);
        // Not on the (empty) PATH: left as the bare name, for PowerShell to find.
        Assert.Equal(["-NoExit", "-NoLogo", "-Command", "& 'claude' auth login"], claudeStartInfo.ArgumentList);
        Assert.False(claudeStartInfo.CreateNoWindow);
        Assert.False(claudeStartInfo.UseShellExecute);

        // A path with spaces, quotes (PowerShell also ends a string at a curly one) and a $ stays one literal path: each quote doubled.
        var codexStartInfo = probe.BuildSignInStartInfo(CliTool.Codex);
        Assert.Equal(["-NoExit", "-NoLogo", "-Command", "& 'C:\\Program Files\\it''s $here\u2019\u2019\\codex.cmd' login"], codexStartInfo.ArgumentList);

        // Claude Code's native installer puts claude.exe in the profile's .local\bin, which an older PATH doesn't list.
        string profile = Directory.CreateTempSubdirectory("clicky-profile-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(profile, ".local", "bin"));
            File.WriteAllText(Path.Combine(profile, ".local", "bin", "claude.exe"), "");
            CliSignInProbe installedProbe = new(() => new ClickyConfiguration(),
                getEnvironmentVariable: (name, _) => name == "USERPROFILE" ? profile : "", getSystemDirectory: () => @"C:\Windows\System32");
            Assert.Equal(["-NoExit", "-NoLogo", "-Command", $"& '{Path.Combine(profile, ".local", "bin", "claude.exe")}' auth login"],
                installedProbe.BuildSignInStartInfo(CliTool.ClaudeCode).ArgumentList);
        }
        finally
        {
            Directory.Delete(profile, recursive: true);
        }
    }

    [Fact]
    public void Install_RunsTheVendorsCommandInAVisibleWindow_CodexWithItsPolicyBypass()
    {
        CliSignInProbe probe = new(() => new ClickyConfiguration(), getSystemDirectory: () => @"C:\Windows\System32");
        ProcessStartInfo claude = probe.BuildInstallStartInfo(CliTool.ClaudeCode);
        Assert.Equal(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", claude.FileName);
        Assert.Equal(["-NoExit", "-NoLogo", "-Command", "irm https://claude.ai/install.ps1 | iex"], claude.ArgumentList);
        Assert.Equal((false, false), (claude.UseShellExecute, claude.CreateNoWindow));
        Assert.Equal(["-NoExit", "-NoLogo", "-ExecutionPolicy", "Bypass", "-Command", "irm https://chatgpt.com/codex/install.ps1 | iex"],
            probe.BuildInstallStartInfo(CliTool.Codex).ArgumentList);
    }

    [Fact]
    public void TheDefaultsReadTheRealEnvironment()
    {
        CliSignInProbe probe = new(() => new ClickyConfiguration());
        Assert.StartsWith(Environment.SystemDirectory, probe.BuildSignInStartInfo(CliTool.ClaudeCode).FileName);
    }
}
