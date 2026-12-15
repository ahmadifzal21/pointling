using System.Diagnostics.CodeAnalysis;
using System.IO;
using Clicky.Windows.Configuration;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Notices a call starting so Pointling can offer to take notes. Windows records which apps have the microphone open now (the
/// privacy "recently used" list); a call app among them (Teams, Zoom, Slack, Discord, Webex, WhatsApp), or a browser showing a
/// Meet, Teams, Zoom or Webex call window, is a call. Polled every few seconds: it must be seen twice in a row, is offered once
/// per call, and never while a meeting runs or the tour is open. Nothing is recorded until the user presses Start notes.
/// </summary>
internal sealed class MeetingDetector(Func<IReadOnlyList<string>> microphoneUsers, Func<IEnumerable<TopLevelWindow>> windows,
    Func<MeetingSettings> settings, Func<bool> isBusy)
{
    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase) { "chrome", "msedge", "firefox", "brave", "opera", "arc" };
    private string? seenOnce;
    private string? offered;

    /// <summary>A call was noticed, with the app's name ("Zoom", "Google Meet"); the app asks whether to take notes.</summary>
    public event Action<string>? MeetingNoticed;

    public void Poll()
    {
        string? app = settings().AutoDetect ? CallApp(microphoneUsers(), windows) : null;
        if (app is null)
        {
            seenOnce = offered = null; // The call ended: the next one is offered again.
            return;
        }
        if (app == offered) return;
        // A call that starts while notes already run, or during the tour, counts as offered: stopping the notes doesn't then ask.
        if (isBusy() || settings().IgnoredApps.Contains(app, StringComparer.OrdinalIgnoreCase))
        {
            offered = app;
            return;
        }
        if (seenOnce != app)
        {
            seenOnce = app;
            return;
        }
        offered = app;
        MeetingNoticed?.Invoke(app);
    }

    /// <summary>
    /// The call app among the microphone's users, or null. Each user is a privacy-store key: a package family name
    /// ("MSTeams_8wekyb3d8bbwe") or an exe path with # for \ ("C:#Program Files#Zoom#bin#Zoom.exe"). A browser counts only
    /// with a call window open, named by that window's platform.
    /// </summary>
    internal static string? CallApp(IEnumerable<string> microphoneUsers, Func<IEnumerable<TopLevelWindow>> windows)
    {
        foreach (string user in microphoneUsers)
        {
            string name = user.Contains('#') ? Path.GetFileNameWithoutExtension(user.Replace('#', '\\')) : user.Split('_')[0];
            if (AppName(name) is { } app) return app;
            if (BrowserNames.Contains(name) && MeetingWindowFinder.PickMeetingWindow(windows()) is { } window) return window.Platform;
        }
        return null;
    }

    private static string? AppName(string name) => name.ToLowerInvariant() switch
    {
        "msteams" or "ms-teams" or "teams" => "Microsoft Teams",
        var packaged when packaged.StartsWith("microsoft.teams.", StringComparison.Ordinal) => "Microsoft Teams",
        "zoom" or "cpthost" => "Zoom",
        "slack" => "Slack",
        "discord" => "Discord",
        "webex" or "ciscocollabhost" or "atmgr" => "Webex",
        "whatsapp" => "WhatsApp",
        var packaged when packaged.EndsWith(".whatsappdesktop", StringComparison.Ordinal) => "WhatsApp",
        _ => null
    };

    /// <summary>The question card's words and buttons for a noticed call.</summary>
    internal static (string Title, string Body, (string Label, Action Run)[] Choices) Offer(string app, Action start, Action never) =>
        ($"Take notes for this {app} call?",
         "Pointling writes a transcript and notes on this PC. Nothing is recorded until you press Start notes.",
         [("Start notes", start), ("Not now", () => { }), ($"Never for {app}", never)]);

    /// <summary>Whether a privacy-store entry has the microphone open now: started and not yet stopped.</summary>
    internal static bool IsInUse(object? lastUsedStart, object? lastUsedStop) => lastUsedStart is long start && start > 0 && lastUsedStop is long and 0;

    /// <summary>
    /// The apps with the microphone open now: the privacy store's entries, then the process of every live capture stream. On
    /// 15 Dec 2026 this PC's store had listed nothing since 29 Sep while Teams held a live stream in a call, so the streams are
    /// what notice a call where Windows no longer keeps the store.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the real registry and audio sessions; the decision is IsInUse and CallApp, tested with fixed values.")]
    public static IReadOnlyList<string> ReadMicrophoneUsers() => [.. ReadPrivacyStore(), .. ReadCaptureStreams()];

    /// <summary>The privacy store's entries that have the microphone open now (packaged apps, then desktop apps by path).</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the real registry.")]
    private static List<string> ReadPrivacyStore()
    {
        const string Store = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        List<string> users = [];
        try
        {
            using RegistryKey? store = Registry.CurrentUser.OpenSubKey(Store);
            if (store is null) return users;
            [ExcludeFromCodeCoverage] void AddInUse(RegistryKey parent)
            {
                foreach (string name in parent.GetSubKeyNames())
                {
                    using RegistryKey? entry = parent.OpenSubKey(name);
                    if (entry is not null && IsInUse(entry.GetValue("LastUsedTimeStart"), entry.GetValue("LastUsedTimeStop"))) users.Add(name);
                }
            }
            AddInUse(store);
            using RegistryKey? desktopApps = store.OpenSubKey("NonPackaged");
            if (desktopApps is not null) AddInUse(desktopApps);
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // An unreadable store means no call is noticed, never a crash.
        }
        return users;
    }

    /// <summary>The process names of the microphone streams running now, on every active capture device.</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the real Windows audio sessions.")]
    private static List<string> ReadCaptureStreams()
    {
        List<string> users = [];
        try
        {
            using MMDeviceEnumerator enumerator = new();
            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    SessionCollection sessions = device.AudioSessionManager.Sessions;
                    for (int index = 0; index < sessions.Count; index++)
                    {
                        using AudioSessionControl session = sessions[index];
                        if (session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive)
                            users.Add(MeetingCallDevice.ProcessName(session.GetProcessID));
                    }
                }
            }
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // No audio service, or a device that went away meanwhile: no call is noticed, never a crash.
        }
        return users;
    }
}
