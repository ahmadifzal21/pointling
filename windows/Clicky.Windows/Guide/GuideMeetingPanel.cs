using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Guide;

/// <summary>
/// The meeting chapter's hold on the meeting panel, from outside it: the button reading <see cref="StopText"/> is found by that
/// text and given an AutomationId for the guide's target (an id is never read aloud, so the panel sounds the same).
/// </summary>
internal static class GuideMeetingPanel
{
    public const string StopText = "Stop & save";
    public const string StopId = "Guide.Meeting.Stop";

    /// <summary>
    /// For <see cref="MeetingController.RunningChanged"/>: once the new meeting's panel is up (it is made after the event), the
    /// panel is watched and the guide hears that the meeting runs; and it hears when the notes are saved.
    /// </summary>
    public static Action<bool> Follow(Func<MeetingPanelWindow?> currentPanel, Action<GuideSignal> publish, Dispatcher dispatcher) =>
        isRunning => dispatcher.BeginInvoke(() =>
        {
            if (isRunning && currentPanel() is { } panel) Watch(panel);
            publish(new GuideSignal.MeetingRunning(isRunning));
        });

    /// <summary>At meeting start only the header's button reads <see cref="StopText"/>: the close row's answers get words only when ✕ asks.</summary>
    internal static void Watch(MeetingPanelWindow panel)
    {
        foreach (Button stop in Elements(panel).OfType<Button>().Where(button => button.Content is StopText))
            AutomationProperties.SetAutomationId(stop, StopId);
    }

    private static IEnumerable<FrameworkElement> Elements(DependencyObject parent)
    {
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is FrameworkElement element) yield return element;
            foreach (FrameworkElement descendant in Elements(child)) yield return descendant;
        }
    }
}
