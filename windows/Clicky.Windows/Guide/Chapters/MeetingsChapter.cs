using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>
/// Chapter 3, meeting notes: a practice run with no call. Start from the tray, see your own words, the consent note, the
/// devices, speakers and transcriber, then stop and save. The panel's steps hide while no meeting panel is open.
/// </summary>
internal static class MeetingsChapter
{
    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) =>
    [
        new("3.1", "Try meeting notes", "Right-click Pointling and choose Start meeting notes. No call needed: this is a practice run.")
        {
            Target = GuideTarget.TrayIcon,
            Bubble = "Right-click me",
            IsDone = signal => signal is GuideSignal.MeetingRunning { IsRunning: true }
        },
        new("3.2", "See yourself heard", "Say a sentence. It appears as Me in a few seconds. Wrong speaker on a line? Click its name to fix it.")
        {
            Target = GuideTarget.Element(GuideMeetingPanel.TranscriptId),
            RequiresTarget = true,
            Bubble = "Your words",
            NextLabel = "I see my words"
        },
        new("3.3", "Tell people first", "Pointling joins no call. Paste this note in the meeting chat so everyone knows.")
        {
            Target = GuideTarget.Element(GuideMeetingPanel.ConsentNoteId),
            RequiresTarget = true,
            IsDone = signal => signal is GuideSignal.ButtonClicked { Name: GuideMeetingPanel.ConsentNoteText }
        },
        new("3.4", "Pick your devices", "Choose the microphone you talk into and where the call plays.")
        {
            Target = GuideTarget.Named(GuideMeetingPanel.DevicesName),
            RequiresTarget = true,
            Bubble = "Devices",
            IsDone = signal => signal is GuideSignal.ConfigChanged { Path: "meeting.microphoneDevice" or "meeting.outputDevice" }
        },
        new("3.5", "Using speakers?", "Without headphones your mic hears the call too, so it can be written twice. The echo canceller takes most out; headphones are cleanest.")
        {
            Target = GuideTarget.Element(GuideMeetingPanel.CallHeardOnId),
            RequiresTarget = true // Hidden once the call is known to play on headphones.
        },
        new("3.6", "Switch who transcribes", "This line says what hears the meeting. Click it to switch between this PC and a service.")
        {
            Target = GuideTarget.Named(GuideMeetingPanel.TranscriberName),
            RequiresTarget = true,
            IsDone = signal => signal is GuideSignal.ConfigChanged { Path: "meeting.transcription.provider" }
        },
        new("3.7", "Stop and save", "Press Stop & save. Your notes go to a file and no audio is kept. Then Open notes shows them.")
        {
            Target = GuideTarget.Element(GuideMeetingPanel.StopId),
            RequiresTarget = true,
            IsDone = signal => signal is GuideSignal.MeetingRunning { IsRunning: false }
        }
    ];
}
