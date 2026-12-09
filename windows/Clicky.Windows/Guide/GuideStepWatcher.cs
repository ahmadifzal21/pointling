using Clicky.Windows.AI;
using Clicky.Windows.Guide.Chapters;

namespace Clicky.Windows.Guide;

/// <summary>
/// The waiting a step needs, run only while that step shows and cancelled when it changes or the guide closes (the runner has
/// no timers): hold to talk (1.1) hints after 20 s without the talk shortcut, and the first time it shows after a start, a
/// silent CLI probe lets it divert to "Pick your AI" when the main AI can't answer; 5.1 reports both CLIs (for its choices
/// and the setup steps' <see cref="GuideStep.ShowWhen"/>); each install / sign-in step polls its own CLI every 5 s until it is
/// installed or signed in (<see cref="SignInChapter.CliWaits"/>). Results go through the signal hub, on the thread that showed
/// the step (the UI thread in the app).
/// </summary>
internal sealed class GuideStepWatcher
{
    public static readonly TimeSpan NoTalkKeyDelay = TimeSpan.FromSeconds(20);

    private readonly GuideSignalHub signals;
    private readonly CliSignInProbe probe;
    private CancellationTokenSource stepCancellation = new();
    private CancellationTokenSource talkKeyHintCancellation = new();
    private bool hasPreflighted;
    private bool isGoingBack;

    public GuideStepWatcher(GuideRunner runner, GuideSignalHub signals, CliSignInProbe probe)
    {
        this.signals = signals;
        this.probe = probe;
        runner.Shown += (_, trigger) => hasPreflighted &= trigger == GuideTrigger.Divert; // A fresh start checks again.
        runner.StepCompleted += (_, method) => isGoingBack = method == GuideCompletionMethod.Back;
        // A step reached with Back is only shown: probing it would finish it again at once, and Back would go nowhere.
        runner.StepViewed += (_, step) => Watch(isGoingBack ? null : step.Id);
        runner.Closed += (_, _) => Watch(null);
        signals.Published += signal =>
        {
            if (signal is GuideSignal.ShortcutHeld { IsHeld: true }) talkKeyHintCancellation.Cancel(); // The keys work; the pre-flight carries on.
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
        talkKeyHintCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Watching = stepId switch
        {
            TalkChapter.HoldToTalkStepId => Task.WhenAll(HintWithoutTalkKeyAsync(talkKeyHintCancellation.Token),
                hasPreflighted ? Task.CompletedTask : PreflightAsync(cancellationToken)),
            SignInChapter.MainStepId => ReportAsync(cancellationToken),
            { } id when SignInChapter.CliWaits.TryGetValue(id, out (CliTool Tool, bool SignedIn) wait) => WaitForAsync(wait.Tool,
                wait.SignedIn ? status => status.SignIn == CliSignIn.SignedIn : status => status.IsInstalled, cancellationToken),
            _ => Task.CompletedTask
        };
    }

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

    /// <summary>Once per guide start: coming back to Hold to talk from the Set up detour doesn't send the user there again.</summary>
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
            Publish(new GuideSignal.CliReportReady(await probe.ProbeAllAsync(cancellationToken)), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Polls one CLI until it passes <paramref name="isDone"/> (the step is then done) or gives up after 15 min (the step's hint).</summary>
    private async Task WaitForAsync(CliTool tool, Func<CliStatus, bool> isDone, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield(); // Never inside the runner's step change: a CLI that is already there finishes the step right after it shows.
            Publish(new GuideSignal.CliStatusChanged(await probe.WaitForAsync(tool, isDone, cancellationToken)), cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>A result that comes back after its step has gone is dropped.</summary>
    private void Publish(GuideSignal signal, CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested) signals.Publish(signal);
    }
}
