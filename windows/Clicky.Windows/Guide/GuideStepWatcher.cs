using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;

namespace Clicky.Windows.Guide;

/// <summary>
/// The waiting a step needs, run only while that step shows and cancelled when it changes or the guide closes (the runner has
/// no timers): hold to talk (1.1) hints after 20 s without the talk shortcut; the first time Talk 1.2 shows after a start, a
/// silent CLI probe diverts to sign-in when neither CLI can answer; sign-in 5.1 reports both CLIs; 5.2 and 5.3 poll every
/// 5 s until a CLI is installed or signed in. A CLI already known to be installed or signed in finishes 5.2 or 5.3 at once.
/// Results go through the signal hub, on the thread that showed the step (the UI thread in the app).
/// </summary>
internal sealed class GuideStepWatcher
{
    public static readonly TimeSpan NoTalkKeyDelay = TimeSpan.FromSeconds(20);

    private readonly GuideSignalHub signals;
    private readonly CliSignInProbe probe;
    private readonly Func<ClickyConfiguration> getConfiguration;
    private readonly Dictionary<CliTool, CliStatus> knownStatus = [];
    private CancellationTokenSource stepCancellation = new();
    private string? watchedStepId;
    private bool hasPreflighted;
    private bool isGoingBack;

    public GuideStepWatcher(GuideRunner runner, GuideSignalHub signals, CliSignInProbe probe, Func<ClickyConfiguration> getConfiguration)
    {
        this.signals = signals;
        this.probe = probe;
        this.getConfiguration = getConfiguration;
        runner.Shown += (_, trigger) => hasPreflighted &= trigger == GuideTrigger.Divert; // A fresh start checks again.
        runner.StepCompleted += (_, method) => isGoingBack = method == GuideCompletionMethod.Back;
        // A step reached with Back is only shown: probing it would finish it again at once, and Back would go nowhere.
        runner.StepViewed += (_, step) => Watch(isGoingBack ? null : step.Id);
        runner.Closed += (_, _) => Watch(null);
        signals.Published += signal =>
        {
            if (signal is GuideSignal.ShortcutHeld { IsHeld: true } && watchedStepId == "1.1") Watch(null); // The keys work.
        };
    }

    /// <summary>Waits between checks; tests replace it so 20 s pass at once.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The current step's waiting (completed when there is none), for tests to await.</summary>
    internal Task Watching { get; private set; } = Task.CompletedTask;

    private void Watch(string? stepId)
    {
        isGoingBack = false; // Skip chapter and diverts move on without a StepCompleted.
        stepCancellation.Cancel();
        stepCancellation = new CancellationTokenSource();
        CancellationToken cancellationToken = stepCancellation.Token;
        watchedStepId = stepId;
        Watching = stepId switch
        {
            "1.1" => HintWithoutTalkKeyAsync(cancellationToken),
            "1.2" when !hasPreflighted && IsAnsweredByACli() => PreflightAsync(cancellationToken),
            "5.1" => ReportAsync(cancellationToken),
            "5.2" => WaitForAnyAsync(status => status.IsInstalled, cancellationToken),
            "5.3" => WaitForAnyAsync(status => status.SignIn == CliSignIn.SignedIn, cancellationToken),
            _ => Task.CompletedTask
        };
    }

    private bool IsAnsweredByACli() => getConfiguration().JobRouting.Answer is ChatBackendKind.ClaudeCodeCli or ChatBackendKind.CodexCli;

    private async Task HintWithoutTalkKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Delay(NoTalkKeyDelay, cancellationToken);
            Publish(new GuideSignal.NoTalkKeyYet(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Once per guide start: coming back to 1.2 from the sign-in detour doesn't send the user there again.</summary>
    private Task PreflightAsync(CancellationToken cancellationToken)
    {
        hasPreflighted = true;
        return ReportAsync(cancellationToken);
    }

    private async Task ReportAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // Never inside the runner's step change, even when the probe answers at once.
            CliSignInReport report = await probe.ProbeAllAsync(cancellationToken);
            Remember(report.ClaudeCode);
            Remember(report.Codex);
            Publish(new GuideSignal.CliReportReady(report), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Polls both CLIs until one passes <paramref name="isDone"/>; a CLI that stops (15 min) is published too, for the hint.</summary>
    private async Task WaitForAnyAsync(Func<CliStatus, bool> isDone, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // Never inside the runner's step change: a known CLI finishes the step right after it shows.
            if (knownStatus.Values.FirstOrDefault(isDone) is { } known)
            {
                Publish(new GuideSignal.CliStatusChanged(known), cancellationToken);
                return;
            }
            List<Task<CliStatus>> waits = [probe.WaitForAsync(CliTool.ClaudeCode, isDone, cancellationToken), probe.WaitForAsync(CliTool.Codex, isDone, cancellationToken)];
            while (waits.Count > 0)
            {
                Task<CliStatus> finished = await Task.WhenAny(waits);
                waits.Remove(finished);
                CliStatus status = await finished;
                Remember(status);
                Publish(new GuideSignal.CliStatusChanged(status), cancellationToken);
                if (isDone(status)) return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Remember(CliStatus status) => knownStatus[status.Tool] = status;

    /// <summary>A result that comes back after its step has gone is dropped.</summary>
    private void Publish(GuideSignal signal, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested) signals.Publish(signal);
    }
}
