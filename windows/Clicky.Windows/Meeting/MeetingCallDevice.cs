using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using NAudio.CoreAudioApi;

namespace Clicky.Windows.Meeting;

/// <summary>One app's sound on one playback device, as Windows' audio sessions list it.</summary>
internal sealed record PlaybackSession(string DeviceId, string ProcessName, bool IsActive);

/// <summary>
/// Which playback device carries the call. Meeting apps can play calls on their own speaker setting, not Windows' defaults:
/// on 2 Dec 2026 Teams played a live call on the laptop's speakers while both Windows defaults were a tablet, so the default
/// loopback heard nothing. The device where a meeting app has sound (playing now, else open) is looped back as
/// <see cref="MeetingAudioSource.CallOutput"/>; without one, the default communications device as before.
/// </summary>
internal static class MeetingCallDevice
{
    /// <summary>Desktop meeting apps' processes. Browsers aren't here: their sound is any tab's, and calls in them use the default.</summary>
    private static readonly HashSet<string> MeetingAppProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ms-teams", "Teams", "Zoom", "CptHost", "webex", "CiscoCollabHost", "atmgr", "slack",
    };

    /// <summary>
    /// The device to loop back for the call, or null when the default output already carries it (or nothing points elsewhere).
    /// </summary>
    public static string? Choose(IEnumerable<PlaybackSession> sessions, string defaultOutputId, string? communicationsOutputId)
    {
        PlaybackSession? meetingApp = sessions
            .Where(session => MeetingAppProcessNames.Contains(session.ProcessName))
            .OrderByDescending(session => session.IsActive)
            .FirstOrDefault();
        string? callDeviceId = meetingApp?.DeviceId ?? communicationsOutputId;
        return callDeviceId is null || callDeviceId == defaultOutputId ? null : callDeviceId;
    }

    /// <summary>The device id <see cref="Choose"/> picks on this PC now.</summary>
    /// <param name="outputInUse">The output already heard when the user chose one; null for the default output.</param>
    [ExcludeFromCodeCoverage(Justification = "Reads the real Windows audio endpoints and sessions; the choice is Choose, tested with fixed lists.")]
    public static string? FindOnThisPc(string? outputInUse)
    {
        using MMDeviceEnumerator enumerator = new();
        using MMDevice output = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using MMDevice? communications = enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Communications)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications) : null;
        List<PlaybackSession> sessions = [];
        foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                SessionCollection deviceSessions = device.AudioSessionManager.Sessions;
                for (int index = 0; index < deviceSessions.Count; index++)
                {
                    using AudioSessionControl session = deviceSessions[index];
                    sessions.Add(new PlaybackSession(device.ID, ProcessName(session.GetProcessID),
                        session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive));
                }
            }
        }
        return Choose(sessions, outputInUse ?? output.ID, communications?.ID);
    }

    [ExcludeFromCodeCoverage(Justification = "Looks up a real process by id.")]
    internal static string ProcessName(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return ""; // System sounds (id 0), or a process that just exited.
        }
    }
}
