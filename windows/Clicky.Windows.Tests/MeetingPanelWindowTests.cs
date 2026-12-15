using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Clicky.Windows.Guide;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingPanelWindowTests
{
    private sealed class Rig
    {
        public List<string> Calls { get; } = [];
        public List<string> Copied { get; } = [];
        public List<string> Opened { get; } = [];
        public bool CopySucceeds { get; set; } = true;
        public List<IntPtr> Registered { get; } = [];
        public List<IntPtr> Unregistered { get; } = [];
        public MeetingPanelWindow Panel { get; }

        public List<MeetingTranscriberChoice> Choices { get; } = [new("Local (Whisper base.en)", "local"), new("Deepgram", "deepgram", IsCurrent: true)];

        public Rig(bool hotkeyFree = true, bool micIsWired = true, bool pickIsWired = true, bool correctsSpeakers = false, bool folderIsWired = true,
            bool screenIsWired = true)
        {
            Panel = new MeetingPanelWindow(new MeetingPanelActions(
                AnswerNow: () => Calls.Add("answer"),
                SearchWeb: () => Calls.Add("search"),
                SetAutoAnswer: isOn => Calls.Add($"auto {isOn}"),
                Stop: () => Calls.Add("stop"),
                CopyText: text => { Copied.Add(text); return CopySucceeds; },
                OpenFile: path => Opened.Add(path),
                SetPeopleCount: count => Calls.Add($"people {count}"),
                SetMicTranscribed: micIsWired ? isOn => Calls.Add($"mic {isOn}") : null,
                TranscriberChoices: () => Choices,
                ChooseTranscriber: pickIsWired ? choice => Calls.Add($"transcriber {choice.Provider}") : null,
                CorrectSpeakers: correctsSpeakers ? new MeetingSpeakerCorrections(
                    OtherSpeakers: lineId => lineId == 5 ? [(2, "Priya"), (1, "Speaker 1")] : [],
                    SameSpeakerAs: (lineId, speaker) => Calls.Add($"same {lineId} {speaker}"),
                    SomeoneElse: lineId => Calls.Add($"else {lineId}")) : null,
                ChooseFolder: folderIsWired ? folder => Calls.Add($"folder {folder}") : null,
                SetScreenIncluded: screenIsWired ? isOn => Calls.Add($"screen {isOn}") : null),
                registerHotkey: handle => { Registered.Add(handle); return hotkeyFree; },
                unregisterHotkey: handle => Unregistered.Add(handle)) { Opacity = 0 };
            Panel.Show();
        }

        public Button SourceButton => Descendants<Button>(Panel).Single(button => AutomationProperties.GetName(button) == "Switch what hears the meeting");

        public Button Button(string startsWith) => Descendants<Button>(Panel).First(button => button.Content is string text && text.StartsWith(startsWith));

        public Button Named(string name) => Descendants<Button>(Panel).Single(button => AutomationProperties.GetName(button) == name);
    }

    /// <summary>Closes an opened list and lets its popup finish closing: the test thread's dispatcher shuts down right after.</summary>
    private static void CloseMenu(ContextMenu menu)
    {
        menu.IsOpen = false;
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.SystemIdle);
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static Color HoverForeground(Button button) => ((SolidColorBrush)button.Template.Triggers.OfType<Trigger>()
        .Single(trigger => trigger.Property == UIElement.IsMouseOverProperty).Setters.OfType<Setter>()
        .Single(setter => setter.Property == Control.ForegroundProperty).Value).Color;

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }

    private static MeetingLine Line(string speaker, string text) => new(TimeSpan.Zero, speaker, text);

    [Fact]
    public void TheButtons_AskAnswerSearchAndToggleAuto_AndTheHotkeyAsksToo() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            Click(rig.Button("Answer now"));
            Click(rig.Button("Search web"));
            ToggleButton auto = Descendants<ToggleButton>(rig.Panel).Single(toggle => ((string)toggle.Content).StartsWith("Auto"));
            auto.IsChecked = false;
            Assert.Equal("Auto answers: off", auto.Content);
            auto.IsChecked = true;
            Assert.Equal("Auto answers: on", auto.Content);

            bool handled = false;
            rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0312, new IntPtr(MeetingPanelWindow.HotkeyId), IntPtr.Zero, ref handled);
            Assert.True(handled);
            handled = false;
            rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0312, new IntPtr(7), IntPtr.Zero, ref handled); // Someone else's hotkey.
            rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0010, new IntPtr(MeetingPanelWindow.HotkeyId), IntPtr.Zero, ref handled);
            Assert.False(handled);

            Assert.Equal(["answer", "search", "auto False", "auto True", "answer"], rig.Calls);
            Assert.True(rig.Panel.IsHotkeyRegistered);
            Assert.Single(rig.Registered);
        }
        finally
        {
            rig.Panel.Close();
        }
        Assert.Equal(rig.Registered, rig.Unregistered); // The hotkey is given back when the panel closes.
    });

    [Fact]
    public void ATakenHotkey_SaysToUseTheButton_AndIsntReleasedOnClose() => StaTestThread.Run(() =>
    {
        Rig rig = new(hotkeyFree: false);
        Assert.False(rig.Panel.IsHotkeyRegistered);
        Assert.StartsWith("Ctrl+Shift+Space is taken", rig.Panel.Status);
        rig.Panel.Close();
        Assert.Empty(rig.Unregistered);
    });

    [Theory]
    [InlineData(true, "Consent note copied")]
    [InlineData(false, "Starting")]
    public void TheConsentNote_IsCopiedForTheMeetingChat(bool copySucceeds, string statusStart) => StaTestThread.Run(() =>
    {
        Rig rig = new() { CopySucceeds = copySucceeds };
        try
        {
            Click(rig.Button("Copy consent note"));
            Assert.Equal([MeetingPanelWindow.ConsentNoteFor(null, readsNames: true)], rig.Copied);
            Assert.StartsWith(statusStart, rig.Panel.Status);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void TheWordsBeingSaid_ShowInGrey_UntilTheFinishedLineReplacesThem() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            Assert.Equal("", rig.Panel.LiveText);
            rig.Panel.SetLiveText("so the plan for");
            Assert.Equal("so the plan for …", rig.Panel.LiveText);
            rig.Panel.AddLine(Line("Speaker 1", "So the plan for Friday is set."));
            Assert.Equal("", rig.Panel.LiveText);
            rig.Panel.SetLiveText("Me: one more");
            rig.Panel.SetLiveText(" ");
            Assert.Equal("", rig.Panel.LiveText);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void MyMic_CanBeSwitchedOff_AndShowsWhenTheCallHasItMuted() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            ToggleButton mic() => Descendants<ToggleButton>(rig.Panel).Single(toggle => ((string)toggle.Content).StartsWith("My mic"));
            Assert.Equal("My mic: on", mic().Content);
            rig.Panel.SetMicMutedInCall(true);
            Assert.Equal("My mic: muted in the call", mic().Content);
            mic().IsChecked = false;
            Assert.Equal("My mic: off", mic().Content);
            rig.Panel.SetMicMutedInCall(false);
            Assert.Equal("My mic: off", mic().Content); // Off on the panel stays off.
            mic().IsChecked = true;
            Assert.Equal("My mic: on", mic().Content);
            Assert.Equal(["mic False", "mic True"], rig.Calls);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void MyScreen_FollowsSharing_UntilTheUserFlipsIt_ThenTheirChoiceStays() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            ToggleButton screen() => Descendants<ToggleButton>(rig.Panel).Single(toggle => ((string)toggle.Content).StartsWith("My screen"));
            Assert.Equal("My screen: off", screen().Content);
            rig.Panel.SetSharing(true, includeScreen: false); // Screenshots not allowed: sharing leaves it off.
            Assert.Equal("My screen: off", screen().Content);
            rig.Panel.SetSharing(true, includeScreen: true);
            Assert.Equal("My screen: on (sharing)", screen().Content);
            rig.Panel.SetSharing(false, includeScreen: false);
            Assert.Equal("My screen: off", screen().Content);
            rig.Panel.SetSharing(true, includeScreen: true);
            screen().IsChecked = false; // Sharing a slide the answers needn't see.
            rig.Panel.SetSharing(false, includeScreen: false);
            rig.Panel.SetSharing(true, includeScreen: true); // A reading that came and went doesn't undo the user's off...
            Assert.Equal("My screen: off", screen().Content);
            screen().IsChecked = true;
            rig.Panel.SetSharing(false, includeScreen: false); // ...nor their on.
            Assert.Equal("My screen: on", screen().Content);
            Assert.Equal(["screen True", "screen False", "screen True", "screen False", "screen True"], rig.Calls);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void MyMic_WithNothingWiredToIt_StillShowsItsState() => StaTestThread.Run(() =>
    {
        Rig rig = new(micIsWired: false, screenIsWired: false);
        try
        {
            ToggleButton mic = Descendants<ToggleButton>(rig.Panel).Single(toggle => ((string)toggle.Content).StartsWith("My mic"));
            mic.IsChecked = false;
            Assert.Equal("My mic: off", mic.Content);
            mic.IsChecked = true;
            Assert.Equal("My mic: on", mic.Content);
            ToggleButton screen = Descendants<ToggleButton>(rig.Panel).Single(toggle => ((string)toggle.Content).StartsWith("My screen"));
            screen.IsChecked = true;
            screen.IsChecked = false;
            Assert.Equal("My screen: off", screen.Content);
            Assert.Empty(rig.Calls);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void PeopleOnTheCall_StartsAuto_PlusGoesTo2ThenUp_MinusBackToAuto_AndClickyCanSetIt() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            string Shown() => Descendants<TextBlock>(rig.Panel).First(text => text.Text.StartsWith("People:")).Text;
            Assert.Equal("People: Auto", Shown());
            Click(rig.Button("+"));
            Click(rig.Button("+"));
            Assert.Equal("People: 3", Shown());
            Click(rig.Button("−"));
            Click(rig.Button("−"));
            Assert.Equal("People: Auto", Shown());
            Click(rig.Button("−")); // Auto stays Auto.
            Assert.Equal(["people 2", "people 3", "people 2", "people 0", "people 0"], rig.Calls);

            rig.Panel.SetPeopleCount(7); // Worked out by Clicky: shown, not echoed back as the user's choice.
            Assert.Equal("People: 7", Shown());
            Assert.Equal(5, rig.Calls.Count);
            rig.Panel.SetPeopleCount(99);
            Click(rig.Button("+"));
            Assert.Equal(MeetingPanelWindow.MaximumPeopleCount, rig.Panel.PeopleCount);
            rig.Panel.SetPeopleCount(1); // Just you: not a number worth fixing.
            Assert.Equal("People: Auto", Shown());
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void WithACloudService_TheConsentNoteSaysWhereTheAudioGoes_AndTheHeaderShowsTheSource() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            rig.Panel.CloudServiceName = "Deepgram";
            rig.Panel.SetSource("Live: Deepgram");
            Click(rig.Button("Copy consent note"));

            Assert.Contains("The audio is sent to Deepgram to be transcribed and isn't recorded.", Assert.Single(rig.Copied));
            rig.Panel.ReadsNames = false;
            Click(rig.Button("Copy consent note"));
            Assert.DoesNotContain("names", rig.Copied[^1]);
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "Live: Deepgram");
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void TheSourceLine_ListsWhatCanHearTheMeeting_TheCurrentOneChecked_AndAPickIsPassedOn() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            rig.Panel.SetSource("Live: Deepgram");
            Assert.Contains(Descendants<TextBlock>(rig.SourceButton), text => text.Text == "Live: Deepgram");
            Click(rig.SourceButton);
            ContextMenu menu = Assert.IsType<ContextMenu>(rig.Panel.TranscriberMenu);
            Assert.True(menu.IsOpen);
            MenuItem[] items = [.. menu.Items.Cast<MenuItem>()];
            Assert.Equal(["Local (Whisper base.en)", "Deepgram"], items.Select(item => (string)item.Header));
            Assert.Equal([false, true], items.Select(item => item.IsChecked));
            Assert.Equal("Local (Whisper base.en)", AutomationProperties.GetName(items[0]));
            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(["transcriber local"], rig.Calls);
            CloseMenu(menu);

            rig.Choices.Clear();
            rig.Choices.Add(new("Add a service key…", null));
            Click(rig.SourceButton); // Asked again on each click: a key added mid-meeting shows up.
            MenuItem addKey = Assert.Single(rig.Panel.TranscriberMenu!.Items.Cast<MenuItem>());
            addKey.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(["transcriber local", "transcriber "], rig.Calls);
            CloseMenu(rig.Panel.TranscriberMenu);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void TheSourceLine_WithNothingWiredToIt_OpensNoList_AndAListWithNoPickDoesNothing() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, _ => true, _ => { }));
        Click(Descendants<Button>(panel).Single(button => AutomationProperties.GetName(button) == "Switch what hears the meeting"));
        Assert.Null(panel.TranscriberMenu);
        panel.Close();

        Rig rig = new(pickIsWired: false);
        try
        {
            Click(rig.SourceButton);
            rig.Panel.TranscriberMenu!.Items.Cast<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Empty(rig.Calls);
            CloseMenu(rig.Panel.TranscriberMenu);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void Suggestions_ShowNewestFirst_UpToThree_APassGoes_AndCardsCopyAndDismiss() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            MeetingSuggestion thinking = new(1, MeetingSuggestionKind.Automatic, Line("Speaker 1", "What's the budget?"));
            rig.Panel.ShowSuggestion(thinking);
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "Thinking…");
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "Suggested answer · Speaker 1: What's the budget?");

            thinking.Text = "About 40k.";
            thinking.State = MeetingSuggestionState.Done;
            rig.Panel.ShowSuggestion(thinking); // An update replaces its card rather than adding one.
            Assert.Single(rig.Panel.ShownSuggestions);
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "About 40k.");

            MeetingSuggestion web = new(2, MeetingSuggestionKind.Web, Line("Speaker 2", new string('x', 120))) { Text = "From the web.", State = MeetingSuggestionState.Done };
            MeetingSuggestion asked = new(3, MeetingSuggestionKind.Asked, Line("Me", "How do I say no?")) { Text = "Politely.", State = MeetingSuggestionState.Done };
            MeetingSuggestion fourth = new(4, MeetingSuggestionKind.Automatic, Line("Speaker 1", "And the date?")) { Text = "Friday.", State = MeetingSuggestionState.Done };
            rig.Panel.ShowSuggestion(web);
            rig.Panel.ShowSuggestion(asked);
            rig.Panel.ShowSuggestion(fourth);
            Assert.Equal([4, 3, 2], rig.Panel.ShownSuggestions.Select(suggestion => suggestion.Id));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text.StartsWith("Web answer · Speaker 2: xxx") && text.Text.EndsWith("…"));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "Answer · Me: How do I say no?");

            fourth.State = MeetingSuggestionState.Passed;
            rig.Panel.ShowSuggestion(fourth);
            Assert.Equal([3, 2], rig.Panel.ShownSuggestions.Select(suggestion => suggestion.Id));

            Click(Descendants<Button>(rig.Panel).First(button => button.Content as string == "Copy"));
            Assert.Equal(["Politely."], rig.Copied);
            Click(Descendants<Button>(rig.Panel).First(button => button.Content as string == "Dismiss"));
            Assert.Equal([2], rig.Panel.ShownSuggestions.Select(suggestion => suggestion.Id));
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void TheTranscript_ShowsTheLastSixLines_AndTheClockFormatsPastAnHour() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            for (int index = 1; index <= 8; index++) rig.Panel.AddLine(Line(index % 2 == 0 ? "Me" : "Speaker 1", $"line {index}"));
            Assert.Equal(Enumerable.Range(3, 6).Select(index => $"line {index}"), rig.Panel.ShownLines.Select(line => line.Text));
            Assert.Empty(Descendants<Hyperlink>(rig.Panel)); // No corrections offered: the labels are plain text.

            rig.Panel.SetElapsed(TimeSpan.FromSeconds(75));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "01:15");
            rig.Panel.SetElapsed(TimeSpan.FromMinutes(61));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "1:01:00");
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void ASpeakerLabel_OffersSamePersonOrSomeoneElse_AndACorrectionRelabelsTheShownLine() => StaTestThread.Run(() =>
    {
        Rig rig = new(correctsSpeakers: true);
        try
        {
            rig.Panel.AddLine(Line("Me", "Morning.") with { Id = 4 });
            rig.Panel.AddLine(Line("Omar", "Shall we start?") with { Id = 5 });
            rig.Panel.AddLine(Line("Speaker 3", "Yes.") with { Id = 6 });
            Hyperlink[] links = [.. Descendants<Hyperlink>(rig.Panel)];
            Assert.Equal(["Correct the speaker Omar", "Correct the speaker Speaker 3"], links.Select(link => AutomationProperties.GetName(link)));

            links[0].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            ContextMenu menu = rig.Panel.SpeakerMenu!;
            Assert.True(menu.IsOpen);
            MenuItem[] items = [.. menu.Items.Cast<MenuItem>()];
            Assert.Equal(["Same person as Priya", "Same person as Speaker 1", "Someone else"], items.Select(item => (string)item.Header));
            Assert.All(items, item => Assert.False(item.HasItems)); // A submenu's popup would show in a screen share.
            items[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            menu.IsOpen = false;

            links[1].RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent)); // Nobody else heard yet: nothing to be the same as.
            Assert.Equal(["Someone else"], rig.Panel.SpeakerMenu!.Items.Cast<MenuItem>().Select(item => (string)item.Header));
            rig.Panel.SpeakerMenu.IsOpen = false;
            Assert.Equal(["same 5 2", "else 5"], rig.Calls);

            rig.Panel.UpdateLines([Line("Priya", "Shall we start?") with { Id = 5 }, Line("Priya", "Scrolled away.") with { Id = 1 }]);
            Assert.Equal(["Me", "Priya", "Speaker 3"], rig.Panel.ShownLines.Select(line => line.Speaker));
            Assert.Contains(Descendants<Hyperlink>(rig.Panel), link => AutomationProperties.GetName(link) == "Correct the speaker Priya");
        }
        finally
        {
            // The menus finish closing on the dispatcher: without this pump the test thread never ends.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            rig.Panel.Close();
        }
    });

    [Fact]
    public void Stop_SavesOnce_ThenTheSameButtonOpensTheNotes_AndAFailedSaveCanBeRetried() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        Button stop = rig.Button("Stop & save");
        Click(stop);
        Assert.Equal(["stop"], rig.Calls);
        Assert.False(stop.IsEnabled);
        Assert.False(rig.Button("Answer now").IsEnabled);

        rig.Panel.ShowSaveFailed("disk full");
        Assert.True(stop.IsEnabled);
        Assert.Equal("Couldn't save the notes: disk full. Press Stop & save to try again.", rig.Panel.Status);
        Click(stop);
        Assert.Equal(["stop", "stop"], rig.Calls);

        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        Assert.Equal("Open notes", stop.Content);
        Click(stop);
        Assert.Equal([@"D:\meetings\notes.md"], rig.Opened);
        Assert.Equal(["stop", "stop"], rig.Calls); // Opening the notes doesn't stop anything again.
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void OpenNotes_WhileSharingTheScreen_OpensNothing_UntilSharingStops() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        Button stop = rig.Button("Stop & save");
        Click(stop);
        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        rig.Panel.SetSharing(true, includeScreen: false);

        Click(stop); // The editor would show in the share.
        Assert.Empty(rig.Opened);
        Assert.True(rig.Panel.IsVisible);
        Assert.Equal(@"Notes saved: D:\meetings\notes.md. Stop sharing your screen, then press Open notes.", rig.Panel.Status);

        rig.Panel.SetSharing(false, includeScreen: false);
        Click(stop);
        Assert.Equal([@"D:\meetings\notes.md"], rig.Opened);
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void AddAServiceKey_WhileSharingTheScreen_OpensNoSettings_ButASwitchStillWorks() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        try
        {
            rig.Choices.Add(new("Add a service key…", null));
            rig.Panel.SetSharing(true, includeScreen: false);
            MenuItem[] Items() => [.. rig.Panel.TranscriberMenu!.Items.Cast<MenuItem>()];

            Click(rig.SourceButton);
            Items()[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); // Settings would show in the share.
            Assert.Empty(rig.Calls);
            Assert.Equal("Settings would show in your screen share: stop sharing, then pick Add a service key… again.", rig.Panel.Status);
            Items()[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); // Another service shows nothing: it still switches.
            Assert.Equal(["transcriber local"], rig.Calls);
            CloseMenu(rig.Panel.TranscriberMenu);

            rig.Panel.SetSharing(false, includeScreen: false);
            Click(rig.SourceButton);
            Items()[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal(["transcriber local", "transcriber "], rig.Calls);
            CloseMenu(rig.Panel.TranscriberMenu);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void Hide_LeavesNoTaskbarButton_AndShowAgainBringsItBackWhereItWas_WithoutTakingFocus() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        IntPtr handle = new WindowInteropHelper(rig.Panel).Handle;
        Assert.False(rig.Panel.ShowInTaskbar);
        Assert.Equal("Pointling meeting notes", rig.Panel.Title);
        // NOACTIVATE+TOOLWINDOW, no APPWINDOW: no taskbar button or preview, no Alt+Tab entry, all of which show in a screen share.
        Assert.Equal(0x08000000 | 0x80, GetWindowLong(handle, -20) & (0x08000000 | 0x00040000 | 0x80));
        Button hide = rig.Named("Hide meeting notes");
        Assert.Equal("\uE921", hide.Content);
        Assert.Equal("Hide meeting notes: the tray's Show meeting notes or the meeting shortcut brings them back", hide.ToolTip);
        Assert.Equal(Color.FromRgb(0xEC, 0xEE, 0xED), HoverForeground(hide));
        (double left, double top) = (rig.Panel.Left, rig.Panel.Top);
        IntPtr activeBefore = GetActiveWindow();

        Click(hide);
        Assert.False(rig.Panel.IsVisible);
        rig.Panel.ShowSuggestion(new(1, MeetingSuggestionKind.Automatic, Line("Speaker 1", "What's the budget?")) { Text = "About 40k.", State = MeetingSuggestionState.Done });
        Assert.False(rig.Panel.IsVisible); // An answer waits in the window.
        Assert.Empty(rig.Calls); // The notes keep running.
        rig.Panel.ShowAgain();
        Assert.True(rig.Panel.IsVisible);
        Assert.Equal((left, top), (rig.Panel.Left, rig.Panel.Top));
        Assert.Equal(activeBefore, GetActiveWindow());
        Assert.NotEqual(handle, GetForegroundWindow());

        ShowWindow(handle, 7); // SW_SHOWMINNOACTIVE, as Win+D or Win+M: with no taskbar button, ShowAgain is the way back.
        Assert.True(IsIconic(handle));
        rig.Panel.ShowAgain();
        Assert.False(IsIconic(handle));
        Assert.Equal((left, top), (rig.Panel.Left, rig.Panel.Top));
        Assert.Equal(activeBefore, GetActiveWindow());
        Assert.NotEqual(handle, GetForegroundWindow());

        Click(hide);
        bool handled = false;
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0312, new IntPtr(MeetingPanelWindow.HotkeyId), IntPtr.Zero, ref handled); // Ctrl+Shift+Space.
        Assert.True(rig.Panel.IsVisible); // The answer it asks for shows where it's read.
        Assert.Equal(["answer"], rig.Calls);
        rig.Panel.Close();
    });

    [Fact]
    public void ASaveEnding_BringsBackAWindowMinimizedMeanwhile_AndAClosedOneStaysClosed() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        IntPtr handle = new WindowInteropHelper(rig.Panel).Handle;
        rig.Panel.ShowSaving();
        ShowWindow(handle, 7); // Win+D while the notes save: with no taskbar button, the window can't be found otherwise.
        rig.Panel.ShowSaveFailed("disk full");
        Assert.False(IsIconic(handle));

        ShowWindow(handle, 7);
        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        Assert.False(IsIconic(handle));
        Assert.NotEqual(handle, GetForegroundWindow());

        rig.Panel.Close(); // Closed from outside (an Alt+F4 or WM_CLOSE) before the save ended.
        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void Close_WhileRunning_AsksInARow_ItsStopAndSaveIsTodays_ThenClosesOnceSaved() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        GuideMeetingPanel.Watch(rig.Panel); // As at meeting start.
        Button close = rig.Named("Close meeting notes");
        Assert.Equal("\uE8BB", close.Content);
        Assert.Equal("Close meeting notes", close.ToolTip);
        Assert.Equal(Color.FromRgb(0xF2, 0x6D, 0x6D), HoverForeground(close)); // ✕ turns red.
        Click(close);
        Assert.Equal("Stop and save your notes?", rig.Panel.CloseQuestion);
        Assert.Single(Descendants<Button>(rig.Panel), button => AutomationProperties.GetAutomationId(button) == GuideMeetingPanel.StopId); // The tour's target stays the header's.
        Click(rig.Button("Keep running"));
        Assert.Null(rig.Panel.CloseQuestion);
        Assert.Empty(rig.Calls);
        Click(close);
        Click(Descendants<Button>(rig.Panel).Last(button => button.Content as string == "Stop & save"));
        Assert.Equal(["stop"], rig.Calls);
        Assert.Equal("Saving the transcript and writing the notes…", rig.Panel.Status);
        Assert.Null(rig.Panel.CloseQuestion);
        Assert.False(close.IsEnabled);
        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        Assert.True(rig.Panel.IsVisible); // Stays until ✕ or Open notes.
        Click(close);
        Assert.False(rig.Panel.IsVisible);
        Assert.Empty(rig.Opened);
    });

    [Fact]
    public void Close_IsOffWhileSaving_EvenStartedWhileHidden_AndAfterAFailedSaveAsksFirst() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        Button close = rig.Named("Close meeting notes");
        Click(rig.Named("Hide meeting notes"));
        rig.Panel.ShowSaving(); // Stopped while hidden (MeetingController.Toggle, as the test harnesses do): saving is never out of sight.
        Assert.True(rig.Panel.IsVisible);
        Assert.False(rig.Named("Hide meeting notes").IsEnabled);
        Assert.False(close.IsEnabled);
        Assert.False(rig.Button("Stop & save").IsEnabled);
        rig.Panel.ShowSaveFailed("disk full");
        Assert.True(close.IsEnabled);
        Click(close);
        Assert.Equal("Your notes aren't saved. Close anyway?", rig.Panel.CloseQuestion);
        Click(rig.Button("Keep open"));
        Assert.Null(rig.Panel.CloseQuestion);
        Click(close);
        Click(rig.Button("Close anyway"));
        Assert.False(rig.Panel.IsVisible);
        Assert.Empty(rig.Calls);
    });

    [Fact] public void TheTaskbarsCloseWindow_DoesWhatCloseDoes() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        bool handled = false;
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled); // WM_SYSCOMMAND, SC_CLOSE
        Assert.True(handled);
        Assert.Equal("Stop and save your notes?", rig.Panel.CloseQuestion);
        rig.Panel.WindowState = WindowState.Minimized; // Alt+F4 while minimized (Win+D) shows the question.
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled);
        Assert.Equal(WindowState.Normal, rig.Panel.WindowState);
        Assert.Equal("Stop and save your notes?", rig.Panel.CloseQuestion);
        handled = false;
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF020), IntPtr.Zero, ref handled); // SC_MINIMIZE stays Windows'.
        Assert.False(handled);
        rig.Panel.ShowSaving();
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled);
        Assert.True(handled);
        Assert.Null(rig.Panel.CloseQuestion); // Off while saving, like ✕.
        rig.Panel.ShowSaved(@"D:\meetings\notes.md");
        rig.Panel.OnWindowMessage(IntPtr.Zero, 0x0112, new IntPtr(0xF060), IntPtr.Zero, ref handled);
        Assert.False(rig.Panel.IsVisible);
    });

    [Fact]
    public void TheHeader_KeepsStopAndSaveAndItsButtonsWhole_WithTheLongestSourceAndElapsedTime() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Panel.SetSource("OpenAI-compatible, piece by piece"); // The widest line MeetingTranscriberChoices.SourceLabel makes.
        rig.Panel.SetElapsed(TimeSpan.FromSeconds(5025)); // 1:23:45
        Button stop = rig.Button("Stop & save");
        Button hide = rig.Named("Hide meeting notes");
        Button close = rig.Named("Close meeting notes");
        void AssertWhole(Button button)
        {
            rig.Panel.UpdateLayout();
            // The room the header gives it, not ActualWidth: a squeezed fixed-width button keeps its width and is clipped instead.
            double room = LayoutInformation.GetLayoutSlot(button).Width;
            button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); // What it needs with nothing beside it.
            Assert.Equal(button.DesiredSize.Width, room, 0.5);
        }
        AssertWhole(stop);
        AssertWhole(hide);
        AssertWhole(close);
        rig.Panel.ShowSaved(@"D:\meetings\notes.md"); // Open notes takes Stop & save's place.
        AssertWhole(stop);
        AssertWhole(hide);
        AssertWhole(close);
        rig.Panel.Close();
    });

    [Fact]
    public void TheConsentNote_SaysWhatIsReadAndWhereTheAudioGoes()
    {
        Assert.Equal("Heads-up: I'm using an AI note-taker on my computer to transcribe this call for my notes, and it reads the names shown " +
            "in the meeting. No audio is recorded. Tell me if you'd rather I turn it off.", MeetingPanelWindow.ConsentNoteFor(null, readsNames: true));
        Assert.Equal("Heads-up: I'm using an AI note-taker on my computer to transcribe this call for my notes. The audio is sent to " +
            "Deepgram to be transcribed and isn't recorded. Tell me if you'd rather I turn it off.", MeetingPanelWindow.ConsentNoteFor("Deepgram", readsNames: false));
    }

    [Fact]
    public void TheAppsPanel_ClaimsNoHotkeyUntilItIsShown() => StaTestThread.Run(() =>
    {
        MeetingPanelWindow panel = new(new MeetingPanelActions(() => { }, () => { }, _ => { }, () => { }, _ => true, _ => { }));
        Assert.False(panel.IsHotkeyRegistered);
        Click(Descendants<Button>(panel).First(button => button.Content as string == "+")); // No one listening for the count: still shown.
        Assert.Equal(2, panel.PeopleCount);
        panel.Close();
    });

    /// <summary>Clicks, then waits for the folder list the click asked for (it is read off the UI thread).</summary>
    private static void ClickAndList(MeetingPanelWindow panel, ButtonBase button)
    {
        Click(button);
        StaTestThread.WaitFor(panel.FolderListing);
    }

    [Fact]
    public void Folder_ListsSubfoldersInThePanel_UpReachesTheDrives_AndUseThisFolderPicksIt() => StaTestThread.Run(() =>
    {
        string root = System.IO.Directory.CreateTempSubdirectory("clicky-meeting-folder-").FullName;
        Rig rig = new();
        try
        {
            string client = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "acme_co")).FullName;
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "Beta"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "hidden")).Attributes |= System.IO.FileAttributes.Hidden;
            System.IO.File.WriteAllText(System.IO.Path.Combine(client, "brief.md"), "text");
            Button folderButton = rig.Named("Choose this meeting's documents folder");
            Assert.Equal("Folder", folderButton.Content);
            rig.Panel.BrowseStartFolder = root;

            Click(folderButton);
            Assert.True(rig.Panel.IsFolderBrowserOpen);
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "Reading…"); // Shown while the disk is read.
            Assert.False(rig.Button("Use this folder").IsEnabled);
            StaTestThread.WaitFor(rig.Panel.FolderListing);
            Assert.Equal(root, rig.Panel.BrowsedFolder);
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == $"{root} · 0 document(s) a meeting can read");
            Assert.Throws<InvalidOperationException>(() => rig.Named("Open the folder hidden"));
            ClickAndList(rig.Panel, rig.Named("Open the folder Beta"));
            ClickAndList(rig.Panel, rig.Named("Up one folder"));
            ClickAndList(rig.Panel, rig.Named("Open the folder acme_co"));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == $"{client} · 1 document(s) a meeting can read");

            Click(rig.Button("Use this folder"));
            Assert.False(rig.Panel.IsFolderBrowserOpen);
            Assert.Equal("Folder: acme__co", folderButton.Content);
            Assert.DoesNotContain(root, (string)folderButton.ToolTip); // A tooltip shows in screen shares where Windows can't hide it.
            Assert.Equal([$"folder {client}"], rig.Calls);

            ClickAndList(rig.Panel, folderButton); // Opens where it was told to, the picked folder or not.
            for (int level = 0; level < 40 && rig.Panel.BrowsedFolder is not null; level++) ClickAndList(rig.Panel, rig.Named("Up one folder"));
            Assert.Null(rig.Panel.BrowsedFolder); // Above the drive: the drives and the usual folders.
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "This PC");
            Assert.False(rig.Button("Use this folder").IsEnabled);
            Click(rig.Button("Use this folder")); // Nothing to pick up here.
            Assert.True(rig.Panel.IsFolderBrowserOpen);
            ClickAndList(rig.Panel, rig.Named($"Open the folder {System.IO.Path.GetPathRoot(root)}"));
            Assert.Equal(System.IO.Path.GetPathRoot(root), rig.Panel.BrowsedFolder);
            Click(rig.Button("Cancel"));
            Assert.False(rig.Panel.IsFolderBrowserOpen);
            Assert.Single(rig.Calls);

            Click(folderButton);
            Click(folderButton); // The button closes the list too.
            Assert.False(rig.Panel.IsFolderBrowserOpen);
            StaTestThread.WaitFor(rig.Panel.FolderListing);
            ClickAndList(rig.Panel, folderButton);
            rig.Panel.ShowSaving(); // The notes are being written: no more picking.
            Assert.False(rig.Panel.IsFolderBrowserOpen);
            Assert.False(folderButton.IsEnabled);
        }
        finally
        {
            rig.Panel.Close();
            System.IO.Directory.Delete(root, recursive: true);
        }
    });

    [Fact]
    public void Folder_OnlyTheLatestClicksListIsShown_ABigFolderSaysWhatIsLeftOut_AndADoubleClicksSecondPressIsIgnored() => StaTestThread.Run(() =>
    {
        string root = System.IO.Directory.CreateTempSubdirectory("clicky-meeting-folder-").FullName;
        Rig rig = new();
        try
        {
            string big = System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "big")).FullName;
            for (int index = 0; index <= MeetingPanelWindow.MaximumFolderRows + 1; index++)
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(big, $"sub {index:000}"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "small"));
            rig.Panel.BrowseStartFolder = root;
            ClickAndList(rig.Panel, rig.Named("Choose this meeting's documents folder"));

            Button openBig = rig.Named("Open the folder big");
            Click(rig.Named("Open the folder small"));
            Task smallListing = rig.Panel.FolderListing;
            Click(openBig); // Clicked before the first list came back: only this one is shown.
            StaTestThread.WaitFor(smallListing);
            StaTestThread.WaitFor(rig.Panel.FolderListing);
            Assert.Equal(big, rig.Panel.BrowsedFolder);
            Assert.Equal(MeetingPanelWindow.MaximumFolderRows + 1, Descendants<Button>(rig.Panel).Count(button => AutomationProperties.GetName(button).StartsWith("Open the folder sub") || AutomationProperties.GetName(button) == "Up one folder"));
            Assert.Contains(Descendants<TextBlock>(rig.Panel), text => text.Text == "… and 2 more");

            Button up = rig.Named("Up one folder");
            MouseButtonEventArgs press = new(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
            up.RaiseEvent(press);
            Assert.False(press.Handled); // A single press goes through; ClickCount 2 is the one that is stopped.
        }
        finally
        {
            rig.Panel.Close();
            System.IO.Directory.Delete(root, recursive: true);
        }
    });

    [Fact]
    public void Folder_WithNoStartFolder_OpensDocuments_AndAPickWithNothingWiredOnlyShowsOnTheButton() => StaTestThread.Run(() =>
    {
        Rig rig = new(folderIsWired: false);
        try
        {
            rig.Panel.BrowseStartFolder = @"C:\clicky-no-such-folder";
            ClickAndList(rig.Panel, rig.Named("Choose this meeting's documents folder"));
            Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), rig.Panel.BrowsedFolder);

            Click(rig.Button("Use this folder"));
            Assert.StartsWith("Folder: ", (string)rig.Named("Choose this meeting's documents folder").Content);
            Assert.Empty(rig.Calls);

            rig.Panel.SetFolder(@"C:\"); // A drive has no name of its own: its path is shown.
            Assert.Equal(@"Folder: C:\", rig.Named("Choose this meeting's documents folder").Content);
        }
        finally
        {
            rig.Panel.Close();
        }
    });

    [Fact]
    public void FolderChoices_AreEmptyForAFolderThatIsGone_AndTheTopListsTheUsualFoldersThenTheDrives()
    {
        Assert.Empty(MeetingPanelWindow.FolderChoices(@"C:\clicky-no-such-folder"));

        IReadOnlyList<(string Label, string Path)> top = MeetingPanelWindow.FolderChoices(null);
        Assert.Contains(top, choice => choice.Path == Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Assert.Contains(top, choice => choice.Label == System.IO.Path.GetPathRoot(Environment.SystemDirectory));
    }

    [Theory]
    [InlineData("short", 10, "short")]
    [InlineData("exactly ten", 11, "exactly ten")]
    [InlineData("a longer line of text", 10, "a longer…")]
    public void Shorten_CutsLongQuestionsWithAnEllipsis(string text, int maxLength, string expected) =>
        Assert.Equal(expected, MeetingPanelWindow.Shorten(text, maxLength));

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetActiveWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr windowHandle, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr windowHandle, int showCommand);
}
