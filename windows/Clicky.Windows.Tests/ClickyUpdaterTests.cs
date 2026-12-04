using Clicky.Windows.Companion;
using Clicky.Windows.Updates;

namespace Clicky.Windows.Tests;

/// <summary>
/// The update decisions with a fake Velopack: not installed does nothing, checks after a minute and every 4 hours, a download
/// is announced once, failures wait for the next check, and Restart waits until Clicky is free.
/// </summary>
public sealed class ClickyUpdaterTests
{
    private sealed class FakeChannel : IUpdateChannel
    {
        public bool IsInstalled { get; init; } = true;
        public string? CurrentVersion { get; init; } = "1.0.0";
        public Queue<Func<CancellationToken, string?>> Downloads { get; } = new();
        public int DownloadCount;
        public int ApplyCount;
        public Exception? ApplyFailure;

        public Task<string?> DownloadNewerVersionAsync(CancellationToken cancellationToken)
        {
            DownloadCount++;
            return Task.FromResult(Downloads.Dequeue()(cancellationToken));
        }

        public void ApplyAfterExit()
        {
            if (ApplyFailure is { } applyFailure) throw applyFailure;
            ApplyCount++;
        }
    }

    private sealed class Rig
    {
        public readonly FakeChannel Channel;
        public readonly ClickyUpdater Updater;
        public readonly List<TimeSpan> Delays = [];
        public readonly List<string> ReadyVersions = [];
        public readonly List<string> WaitReasons = [];
        public readonly CancellationTokenSource Cancellation = new();
        public string? BusyReason;
        public int QuitCount;
        /// <summary>Runs at each delay, before it returns (moves the test along: Clicky goes idle, the app quits).</summary>
        public Action<int> OnDelay = _ => { };

        public Rig(FakeChannel? channel = null)
        {
            Channel = channel ?? new FakeChannel();
            Updater = new ClickyUpdater(Channel, () => BusyReason, () => QuitCount++)
            {
                Delay = (delay, cancellationToken) =>
                {
                    Delays.Add(delay);
                    OnDelay(Delays.Count);
                    cancellationToken.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }
            };
            Updater.UpdateReady += ReadyVersions.Add;
            Updater.RestartWaiting += WaitReasons.Add;
        }
    }

    [Fact]
    public async Task NotInstalled_DoesNothing_ButSaysSoOnce()
    {
        Rig rig = new(new FakeChannel { IsInstalled = false, CurrentVersion = null });
        using ConsoleCapture console = new();

        await rig.Updater.RunAsync(CancellationToken.None);

        Assert.Equal((0, 0), (rig.Channel.DownloadCount, rig.Delays.Count));
        Assert.Contains("Updates: off (this copy wasn't installed by Pointling's Setup).", console.Text);
    }

    [Fact]
    public async Task Installed_ChecksAfterAMinute_ThenEveryFourHours_AnnouncingEachNewVersionOnce_UntilQuit()
    {
        Rig rig = new();
        rig.Channel.Downloads.Enqueue(_ => null);
        rig.Channel.Downloads.Enqueue(_ => "1.1.0");
        rig.Channel.Downloads.Enqueue(_ => "1.1.0"); // Still the newest: already announced.
        rig.Channel.Downloads.Enqueue(_ => throw new HttpRequestException("GitHub is down"));
        rig.Channel.Downloads.Enqueue(_ => "1.2.0");
        rig.OnDelay = delayCount => { if (delayCount == 6) rig.Cancellation.Cancel(); }; // Quit during the sixth wait.
        using ConsoleCapture console = new();

        await rig.Updater.RunAsync(rig.Cancellation.Token);

        Assert.Equal([ClickyUpdater.FirstCheckDelay, .. Enumerable.Repeat(ClickyUpdater.CheckInterval, 5)], rig.Delays);
        Assert.Equal(TimeSpan.FromMinutes(1), ClickyUpdater.FirstCheckDelay);
        Assert.Equal(TimeSpan.FromHours(4), ClickyUpdater.CheckInterval);
        Assert.Equal(5, rig.Channel.DownloadCount);
        Assert.Equal(["1.1.0", "1.2.0"], rig.ReadyVersions);
        Assert.Equal("1.2.0", rig.Updater.ReadyVersion);
        Assert.Contains("Updates: on, Pointling 1.0.0; checking in 1 min, then every 4 h.", console.Text);
        Assert.Contains("Updates: Pointling is up to date.", console.Text);
        Assert.Contains("Updates: Pointling 1.1.0 downloaded; it installs at the next start, or now with Restart.", console.Text);
        Assert.Contains("Updates: the check failed; trying again in 4 h. HttpRequestException: GitHub is down", console.Text);
    }

    [Fact]
    public async Task QuittingDuringADownload_EndsTheChecks_WithoutCallingItAFailure()
    {
        Rig rig = new();
        rig.Channel.Downloads.Enqueue(cancellationToken =>
        {
            rig.Cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return "never";
        });
        using ConsoleCapture console = new();

        await rig.Updater.RunAsync(rig.Cancellation.Token);

        Assert.Equal([ClickyUpdater.FirstCheckDelay], rig.Delays);
        Assert.Null(rig.Updater.ReadyVersion);
        Assert.DoesNotContain("the check failed", console.Text);
    }

    private static async Task<Rig> RigWithDownloadedUpdate()
    {
        Rig rig = new();
        rig.Channel.Downloads.Enqueue(_ => "1.1.0");
        await rig.Updater.CheckOnceAsync(CancellationToken.None);
        return rig;
    }

    [Fact]
    public async Task Restart_WithNothingDownloaded_DoesNothing()
    {
        Rig rig = new();

        await rig.Updater.RestartWhenIdleAsync(CancellationToken.None);

        Assert.Equal((0, 0), (rig.Channel.ApplyCount, rig.QuitCount));
    }

    [Fact]
    public async Task Restart_WhenIdle_HandsOverToTheUpdaterAndQuits()
    {
        Rig rig = await RigWithDownloadedUpdate();
        using ConsoleCapture console = new();

        await rig.Updater.RestartWhenIdleAsync(CancellationToken.None);

        Assert.Equal((1, 1), (rig.Channel.ApplyCount, rig.QuitCount));
        Assert.Empty(rig.WaitReasons);
        Assert.Contains("Updates: restarting to install Pointling 1.1.0.", console.Text);
    }

    [Fact]
    public async Task Restart_WhileBusy_SaysWhyOnce_AndRestartsWhenFree_IgnoringASecondPress()
    {
        Rig rig = await RigWithDownloadedUpdate();
        rig.BusyReason = "meeting notes are running";
        Task? secondPress = null;
        rig.OnDelay = delayCount =>
        {
            secondPress ??= rig.Updater.RestartWhenIdleAsync(CancellationToken.None);
            if (delayCount == 3) rig.BusyReason = null; // The meeting ended.
        };

        await rig.Updater.RestartWhenIdleAsync(CancellationToken.None);

        Assert.True(secondPress!.IsCompletedSuccessfully);
        Assert.Equal(["meeting notes are running"], rig.WaitReasons);
        Assert.Equal([.. Enumerable.Repeat(ClickyUpdater.BusyRecheckInterval, 3)], rig.Delays);
        Assert.Equal(TimeSpan.FromSeconds(2), ClickyUpdater.BusyRecheckInterval);
        Assert.Equal((1, 1), (rig.Channel.ApplyCount, rig.QuitCount));
    }

    [Fact]
    public async Task QuittingWhileRestartWaits_LeavesTheUpdateForTheNextStart()
    {
        Rig rig = await RigWithDownloadedUpdate();
        rig.BusyReason = "dictating";
        rig.OnDelay = _ => rig.Cancellation.Cancel();

        await rig.Updater.RestartWhenIdleAsync(rig.Cancellation.Token);

        Assert.Equal((0, 0), (rig.Channel.ApplyCount, rig.QuitCount));
        Assert.Equal("1.1.0", rig.Updater.ReadyVersion);
    }

    [Fact]
    public async Task AnUpdaterThatWontStart_IsLogged_ClickyKeepsRunning_AndRestartCanBePressedAgain()
    {
        Rig rig = await RigWithDownloadedUpdate();
        rig.Channel.ApplyFailure = new InvalidOperationException("No downloaded update to apply.");
        using ConsoleCapture console = new();

        await rig.Updater.RestartWhenIdleAsync(CancellationToken.None);
        Assert.Equal(0, rig.QuitCount);
        Assert.Contains("Updates: couldn't start the updater; Pointling 1.1.0 installs at the next start. InvalidOperationException: No downloaded update to apply.", console.Text);

        rig.Channel.ApplyFailure = null;
        await rig.Updater.RestartWhenIdleAsync(CancellationToken.None);
        Assert.Equal((1, 1), (rig.Channel.ApplyCount, rig.QuitCount));
    }

    [Fact]
    public async Task NobodyListening_ADownloadAndAWaitingRestartStillWork()
    {
        FakeChannel channel = new();
        channel.Downloads.Enqueue(_ => "1.1.0");
        string? busyReason = "listening";
        int quitCount = 0;
        ClickyUpdater updater = new(channel, () => busyReason, () => quitCount++)
        {
            Delay = (_, _) => { busyReason = null; return Task.CompletedTask; }
        };

        await updater.CheckOnceAsync(CancellationToken.None);
        await updater.RestartWhenIdleAsync(CancellationToken.None);

        Assert.Equal(("1.1.0", 1, 1), (updater.ReadyVersion, channel.ApplyCount, quitCount));
    }

    [Theory]
    [InlineData(CompanionVoiceState.Idle, false, false, false, false, null)]
    [InlineData(CompanionVoiceState.Responding, true, true, true, true, "meeting notes are running")]
    [InlineData(CompanionVoiceState.Listening, true, true, false, true, "dictating")]
    [InlineData(CompanionVoiceState.Listening, true, false, false, true, "listening")]
    [InlineData(CompanionVoiceState.Processing, false, false, false, false, "answering")]
    [InlineData(CompanionVoiceState.Idle, true, false, false, false, "answering")]
    [InlineData(CompanionVoiceState.Idle, false, false, false, true, "a background job is running")]
    public void Busy_IsAnyTurn_Speech_Dictation_Meeting_OrBackgroundJob(CompanionVoiceState voiceState, bool isSpeaking, bool isDictating,
        bool isMeetingRunning, bool hasWorkingJobs, string? expectedReason) =>
        Assert.Equal(expectedReason, ClickyUpdater.DescribeBusy(voiceState, isSpeaking, isDictating, isMeetingRunning, hasWorkingJobs));

    [Fact]
    public void TheWords_ForTheTooltipPanelMenuAndNotification()
    {
        Assert.Equal("Pointling", ClickyUpdater.DescribeTrayToolTip(null));
        Assert.Equal("Pointling 1.2.3", ClickyUpdater.DescribeTrayToolTip("1.2.3"));
        Assert.Equal("Pointling 1.2.3 is ready. Restart now?", ClickyUpdater.DescribeReady("1.2.3"));
        Assert.Equal("Pointling restarts to update once it's free (dictating).", ClickyUpdater.DescribeWaiting("dictating"));
        Assert.Equal("Restart to update to 1.2.3", ClickyUpdater.DescribeTrayMenuItem("1.2.3"));
        Assert.Equal(("Pointling 1.2.3 is ready", "It installs the next time Pointling starts. To update now, press Restart in Pointling's panel or tray menu."),
            ClickyUpdater.DescribeNotification("1.2.3"));
    }
}
