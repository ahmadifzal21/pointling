using Clicky.Windows.Companion;

namespace Clicky.Windows.Updates;

/// <summary>What the updater needs from Velopack (<see cref="VelopackUpdateChannel"/>), so its decisions are tested without an install.</summary>
internal interface IUpdateChannel
{
    /// <summary>True only for a copy installed by Clicky's Setup; Debug, publish-folder and verify runs are not.</summary>
    bool IsInstalled { get; }

    /// <summary>The installed version, or null when not installed.</summary>
    string? CurrentVersion { get; }

    /// <summary>Checks the releases repo and quietly downloads a newer version; the version that is ready to apply, or null.</summary>
    Task<string?> DownloadNewerVersionAsync(CancellationToken cancellationToken);

    /// <summary>Starts Velopack's updater, which waits for Clicky to exit, applies the downloaded version and starts Clicky again.</summary>
    void ApplyAfterExit();
}

/// <summary>
/// Automatic updates: a quiet check and download a minute after start and every 4 hours, never an error shown to the user.
/// A downloaded version installs at the next start (VelopackApp's auto-apply in <see cref="App.Main"/>), or at once when
/// the user presses Restart; Restart waits while Clicky is busy (a turn, listening, speaking, dictation, meeting notes, a
/// background job), so an update never cuts one off.
/// </summary>
internal sealed class ClickyUpdater(IUpdateChannel channel, Func<string?> describeBusy, Action quit)
{
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);
    public static readonly TimeSpan BusyRecheckInterval = TimeSpan.FromSeconds(2);

    private bool isRestartWaiting;

    /// <summary>Waits between checks; tests replace it so hours pass at once.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>The downloaded version waiting to be installed, or null.</summary>
    public string? ReadyVersion { get; private set; }

    /// <summary>Raised once per downloaded version, on the thread that ran <see cref="RunAsync"/>.</summary>
    public event Action<string>? UpdateReady;

    /// <summary>Raised when Restart has to wait, with why (<see cref="DescribeBusy"/>).</summary>
    public event Action<string>? RestartWaiting;

    /// <summary>The tray icon's tooltip: the installed version, or just the name for a dev run (the verify skill finds the icon by it).</summary>
    public static string DescribeTrayToolTip(string? currentVersion) => currentVersion is null ? "Pointling" : $"Pointling {currentVersion}";

    public static string DescribeReady(string version) => $"Pointling {version} is ready. Restart now?";

    public static string DescribeWaiting(string busyReason) => $"Pointling restarts to update once it's free ({busyReason}).";

    public static string DescribeTrayMenuItem(string version) => $"Restart to update to {version}";

    public static (string Title, string Text) DescribeNotification(string version) =>
        ($"Pointling {version} is ready", "It installs the next time Pointling starts. To update now, press Restart in Pointling's panel or tray menu.");

    /// <summary>Why a restart must wait, or null when Clicky is idle. A meeting first: it runs longest and loses the most.</summary>
    public static string? DescribeBusy(CompanionVoiceState voiceState, bool isSpeaking, bool isDictating, bool isMeetingRunning, bool hasWorkingJobs) =>
        isMeetingRunning ? "meeting notes are running"
        : isDictating ? "dictating"
        : voiceState == CompanionVoiceState.Listening ? "listening"
        : voiceState != CompanionVoiceState.Idle || isSpeaking ? "answering"
        : hasWorkingJobs ? "a background job is running"
        : null;

    /// <summary>Does nothing (one log line) unless installed; else checks after a minute, then every 4 hours, until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!channel.IsInstalled)
        {
            Console.WriteLine("Updates: off (this copy wasn't installed by Pointling's Setup).");
            return;
        }

        Console.WriteLine($"Updates: on, Pointling {channel.CurrentVersion}; checking in {FirstCheckDelay.TotalMinutes:F0} min, then every {CheckInterval.TotalHours:F0} h.");
        try
        {
            await Delay(FirstCheckDelay, cancellationToken);
            while (true)
            {
                await CheckOnceAsync(cancellationToken);
                await Delay(CheckInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One check and download. A failure is logged and the next check tries again.</summary>
    internal async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            string? downloadedVersion = await channel.DownloadNewerVersionAsync(cancellationToken);
            if (downloadedVersion is null)
            {
                Console.WriteLine("Updates: Pointling is up to date.");
                return;
            }
            if (downloadedVersion == ReadyVersion) return; // Already announced.
            ReadyVersion = downloadedVersion;
            Console.WriteLine($"Updates: Pointling {downloadedVersion} downloaded; it installs at the next start, or now with Restart.");
            UpdateReady?.Invoke(downloadedVersion);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine($"Updates: the check failed; trying again in {CheckInterval.TotalHours:F0} h. {exception.GetType().Name}: {exception.Message}");
        }
    }

    /// <summary>
    /// Restart: waits until Clicky is idle, then hands over to Velopack's updater and quits; it installs the update and starts
    /// Clicky again. The idle check and the quit run in one step on the caller's (UI) thread, so nothing can start in between.
    /// Quitting while it waits leaves the update for the next start.
    /// </summary>
    public async Task RestartWhenIdleAsync(CancellationToken cancellationToken)
    {
        if (ReadyVersion is null || isRestartWaiting) return;
        isRestartWaiting = true;
        try
        {
            bool isWaitAnnounced = false;
            while (describeBusy() is { } busyReason)
            {
                if (!isWaitAnnounced)
                {
                    Console.WriteLine($"Updates: Restart waits until Pointling is free ({busyReason}).");
                    RestartWaiting?.Invoke(busyReason);
                    isWaitAnnounced = true;
                }
                await Delay(BusyRecheckInterval, cancellationToken);
            }

            Console.WriteLine($"Updates: restarting to install Pointling {ReadyVersion}.");
            channel.ApplyAfterExit();
            quit();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Updates: couldn't start the updater; Pointling {ReadyVersion} installs at the next start. {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            isRestartWaiting = false;
        }
    }
}
