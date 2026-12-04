using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Guide;

/// <summary>
/// The meeting chapter's hold on the meeting panel, from outside it: controls are found by their visible text (or the name they
/// already have) and given AutomationIds for the guide's targets (an id is never read aloud, so the panel sounds the same), and
/// the consent note's click is reported. GuideMeetingPanelTests pins every text and name against a real panel.
/// </summary>
internal static class GuideMeetingPanel
{
    public const string ConsentNoteText = "Copy consent note";
    public const string StopText = "Stop & save";
    public const string TranscriptText = "Transcript";
    public const string DevicesName = "Choose the meeting's microphone and output";
    public const string TranscriberName = "Switch what hears the meeting";

    public const string ConsentNoteId = "Guide.Meeting.ConsentNote";
    public const string StopId = "Guide.Meeting.Stop";
    public const string TranscriptId = "Guide.Meeting.Transcript";
    /// <summary>Where the call is heard, beside Devices; it has this id only while the call isn't known to be on headphones.</summary>
    public const string CallHeardOnId = "Guide.Meeting.CallHeardOn";

    private static readonly string HeadphonesLabel = MeetingPanelWindow.HeardOnLabel(new MeetingCallHeardOn(MeetingOutputKind.Headphones, "Headphones"));

    /// <summary>
    /// For <see cref="MeetingController.RunningChanged"/>: once the new meeting's panel is up (it is made after the event), the
    /// panel is watched and the guide hears that the meeting runs; and it hears when the notes are saved.
    /// </summary>
    public static Action<bool> Follow(Func<MeetingPanelWindow?> currentPanel, Action<GuideSignal> publish, Dispatcher dispatcher) =>
        isRunning => dispatcher.BeginInvoke(() =>
        {
            if (isRunning && currentPanel() is { } panel) Watch(panel, publish);
            publish(new GuideSignal.MeetingRunning(isRunning));
        });

    internal static void Watch(MeetingPanelWindow panel, Action<GuideSignal> publish)
    {
        foreach (FrameworkElement element in Elements(panel))
        {
            switch (element)
            {
                case Button { Content: ConsentNoteText } consentButton:
                    AutomationProperties.SetAutomationId(consentButton, ConsentNoteId);
                    consentButton.Click += (_, _) => publish(new GuideSignal.ButtonClicked(ConsentNoteText));
                    break;
                case Button { Content: StopText } stopButton:
                    AutomationProperties.SetAutomationId(stopButton, StopId);
                    break;
                case TextBlock { Text: TranscriptText } heading:
                    AutomationProperties.SetAutomationId(heading, TranscriptId);
                    break;
                case Button devicesButton when AutomationProperties.GetName(devicesButton) == DevicesName:
                    // The label after the Devices button says where the call is heard; the speakers step shows unless it's headphones.
                    TextBlock heardOn = ((Panel)devicesButton.Parent).Children.OfType<TextBlock>().Single();
                    void FollowHeardOn(object? sender, EventArgs eventArgs) =>
                        AutomationProperties.SetAutomationId(heardOn, heardOn.Text == HeadphonesLabel ? "" : CallHeardOnId);
                    FollowHeardOn(null, EventArgs.Empty);
                    DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(heardOn, FollowHeardOn);
                    break;
            }
        }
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
