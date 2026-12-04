using System.Diagnostics.CodeAnalysis;
using Clicky.Windows.Configuration;
using Velopack;
using Velopack.Sources;

namespace Clicky.Windows.Updates;

/// <summary>
/// The real <see cref="IUpdateChannel"/>: Velopack's UpdateManager on the public releases repo (the code repo is private), and
/// the start-up call every Velopack app makes first. Only calls into Velopack live here; the decisions are in <see cref="ClickyUpdater"/>.
/// </summary>
internal sealed class VelopackUpdateChannel : IUpdateChannel
{
    /// <summary>Where `vpk upload github` publishes releases (release.yml) and Setup is downloaded from.</summary>
    internal const string ReleasesRepositoryUrl = "https://github.com/ahmadifzal21/clicky-windows-releases";

    private readonly UpdateManager updateManager;

    [ExcludeFromCodeCoverage(Justification = "Builds Velopack's UpdateManager, which reads the real install folder.")]
    private VelopackUpdateChannel() =>
        updateManager = new UpdateManager(new GithubSource(ReleasesRepositoryUrl, accessToken: null, prerelease: false));

    [ExcludeFromCodeCoverage(Justification = "Builds Velopack's UpdateManager, which reads the real install folder.")]
    public static IUpdateChannel Create() => new VelopackUpdateChannel();

    public bool IsInstalled
    {
        [ExcludeFromCodeCoverage(Justification = "Asks Velopack about the real install folder.")]
        get => updateManager.IsInstalled;
    }

    public string? CurrentVersion
    {
        [ExcludeFromCodeCoverage(Justification = "Asks Velopack about the real install folder.")]
        get => updateManager.CurrentVersion?.ToString();
    }

    [ExcludeFromCodeCoverage(Justification = "Calls GitHub and downloads into the real install's packages folder.")]
    public Task<string?> DownloadNewerVersionAsync(CancellationToken cancellationToken) =>
        // Off the UI thread: building a delta update unzips and hashes files.
        Task.Run([ExcludeFromCodeCoverage] async () =>
        {
            UpdateInfo? updateInfo = await updateManager.CheckForUpdatesAsync();
            if (updateInfo is null) return null;
            // DownloadUpdatesAsync tries deltas from the installed version first, then the full package.
            await updateManager.DownloadUpdatesAsync(updateInfo, progress: null, cancelToken: cancellationToken);
            return updateInfo.TargetFullRelease.Version.ToString();
        }, cancellationToken);

    [ExcludeFromCodeCoverage(Justification = "Starts Velopack's real Update.exe.")]
    public void ApplyAfterExit()
    {
        VelopackAsset downloadedRelease = updateManager.UpdatePendingRestart
            ?? throw new InvalidOperationException("No downloaded update to apply.");
        // Not ApplyUpdatesAndRestart, which ends the process at once: Clicky quits normally (tray icon removed, models
        // released), and the updater waits for that, applies the update and starts Clicky again.
        updateManager.WaitExitThenApplyUpdates(downloadedRelease, silent: false, restart: true);
    }

    /// <summary>
    /// Velopack's start-up, the first thing <see cref="App.Main"/> does. Setup, updates and uninstall run Clicky.exe with
    /// --veloapp-* and Run handles them and exits; uninstall first removes the Start with Windows value. A downloaded update
    /// is applied here (Clicky restarts into it) unless another Clicky is running: Velopack's updater stops every process in
    /// the install folder, which could cut off that copy's meeting or dictation.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Runs Velopack's real start-up hooks, which may apply an update and end the process.")]
    public static void RunAtStartup(bool isAnotherClickyRunning) =>
        VelopackApp.Build()
            .SetAutoApplyOnStartup(!isAnotherClickyRunning)
            .OnBeforeUninstallFastCallback([ExcludeFromCodeCoverage] (_) => WindowsStartupRegistration.RemoveForUninstall())
            .Run();
}
