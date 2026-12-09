using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

/// <summary>The meeting panel's Devices menu and where-the-call-is-heard line.</summary>
public sealed class MeetingPanelDevicesTests
{
    private static MeetingPanelWindow ShowPanel(Func<IReadOnlyList<MeetingDeviceOption>>? listDevices, Action<MeetingDeviceOption>? chooseDevice)
    {
        MeetingPanelWindow panel = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, _ => true, _ => { },
            ListDevices: listDevices, ChooseDevice: chooseDevice), _ => true, _ => { }, (_, _) => { }) { Opacity = 0 };
        panel.Show();
        return panel;
    }

    private static Button DevicesButton(MeetingPanelWindow panel) => Descendants<Button>(panel).Single(button => button.Content as string == "Devices");

    private static void Click(UIElement element) => element.RaiseEvent(new RoutedEventArgs(element is MenuItem ? MenuItem.ClickEvent : ButtonBase.ClickEvent));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }

    [Fact]
    public void Devices_ListsEachChannelUnderAHeading_ChosenOnesChecked_AndAPickGoesToTheController() => StaTestThread.Run(() =>
    {
        MeetingDeviceOption usbMic = new(MeetingChannel.Me, "usb", "USB_mic", false);
        MeetingDeviceOption[] options =
        [
            new(MeetingChannel.Me, null, MeetingAudioDevices.DefaultLabel, true), usbMic,
            new(MeetingChannel.Them, null, MeetingAudioDevices.DefaultLabel, false), new(MeetingChannel.Them, "buds", "Headphones (Buds Pro)", true)
        ];
        List<MeetingDeviceOption> picked = [];
        MeetingPanelWindow panel = ShowPanel(() => options, picked.Add);
        try
        {
            Button devices = DevicesButton(panel);
            Assert.Equal("Choose the meeting's microphone and output", AutomationProperties.GetName(devices));
            Click(devices);

            ContextMenu menu = panel.DeviceMenu!;
            Assert.True(menu.IsOpen);
            Assert.Equal(["Microphone", MeetingAudioDevices.DefaultLabel, "USB__mic", "-", "Call plays on", MeetingAudioDevices.DefaultLabel, "Headphones (Buds Pro)"],
                menu.Items.Cast<Control>().Select(item => item is MenuItem menuItem ? (string)menuItem.Header : "-"));
            MenuItem[] items = [.. menu.Items.OfType<MenuItem>()];
            Assert.Equal([false, true, true, false, true, true], items.Select(item => item.IsEnabled));
            Assert.Equal([false, true, false, false, false, true], items.Select(item => item.IsChecked));

            Click(items[2]);
            Assert.Equal([usbMic], picked);
            menu.IsOpen = false;
        }
        finally
        {
            panel.Close();
            StaTestThread.DrainDispatcher(); // A closed menu's popup must go before the dispatcher shuts down, or the test hangs.
        }
    });

    [Fact]
    public void Devices_WithNothingWired_OpensAnEmptyMenu_AndAPickGoesNowhere() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow unwired = ShowPanel(null, null);
        MeetingPanelWindow listOnly = ShowPanel(() => [new(MeetingChannel.Me, null, MeetingAudioDevices.DefaultLabel, true)], null);
        try
        {
            Click(DevicesButton(unwired));
            Assert.Empty(unwired.DeviceMenu!.Items);
            unwired.DeviceMenu.IsOpen = false;

            Click(DevicesButton(listOnly));
            Click(listOnly.DeviceMenu!.Items.OfType<MenuItem>().Last());
            listOnly.DeviceMenu.IsOpen = false;
        }
        finally
        {
            unwired.Close();
            listOnly.Close();
            StaTestThread.DrainDispatcher(); // A closed menu's popup must go before the dispatcher shuts down, or the test hangs.
        }
    });

    [Fact]
    public void WhereTheCallIsHeard_ShowsBesideDevices_WithATipUnlessItIsHeadphones() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = ShowPanel(null, null);
        try
        {
            TextBlock heardOn = Descendants<TextBlock>((DependencyObject)DevicesButton(panel).Parent).Single();
            Assert.Equal("", panel.HeardOnText);

            panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Headphones, "Headphones (Buds Pro)"));
            Assert.Equal("Headphones", panel.HeardOnText);
            Assert.Equal("The call plays on \"Headphones (Buds Pro)\".", heardOn.ToolTip);

            panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Speakers, "Speakers (Realtek(R) Audio)"));
            Assert.Equal("Speakers: echo canceller on", panel.HeardOnText);
            Assert.StartsWith("The call plays on \"Speakers (Realtek(R) Audio)\". Your microphone may hear it there: Pointling takes the call's sound out", (string)heardOn.ToolTip);

            panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Unknown, "Speakers (JBL Flip 5)"));
            Assert.Equal("Headphones or speakers? Echo canceller on", panel.HeardOnText);

            panel.SetCallHeardOn(new MeetingCallHeardOn(MeetingOutputKind.Unknown, null)); // No output open.
            Assert.Equal("", panel.HeardOnText);
            Assert.Null(heardOn.ToolTip);
        }
        finally
        {
            panel.Close();
        }
    });
}
