using Clicky.Windows.Configuration;

namespace Clicky.Windows.Guide.Chapters;

/// <summary>Chapter 0, the first-run launcher: one card at the tray, and the calm card at the very end of the guide.</summary>
internal static class WelcomeChapter
{
    public static IReadOnlyList<GuideStep> Steps(ClickyConfiguration configuration) =>
    [
        new("0.1", "Pointling is in your tray",
            "Click the blue arrow to start. Hidden under ^? Drag it onto the taskbar. Windows may briefly show the mic icon while Pointling warms up.")
        {
            Target = GuideTarget.TrayIcon,
            Bubble = "Here I am",
            IsDone = signal => signal is GuideSignal.TrayClicked,
            NextLabel = "Show me around",
            CloseLabel = "Later"
        }
    ];

    /// <summary>Shown once the last chapter is done.</summary>
    public static GuideStep AllSet(ClickyConfiguration configuration)
    {
        IReadOnlyList<string> talkKeys = GuideChapters.TalkKeys(configuration);
        return new("0.done", "You're all set",
            $"Hold {string.Join(" + ", talkKeys)} any time. Right-click Pointling to type, start meeting notes or see the tour again. Pointling now stays hidden in screen shares.")
        {
            Keys = talkKeys,
            NextLabel = "Done"
        };
    }
}
