using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>
/// Finding targets, and the presenter and app-level guide on a real STA dispatcher, with real cards and a recording overlay.
/// Every "monitor" here is far off any real desktop, so the cards are never seen.
/// </summary>
public sealed class GuidePresenterTests
{
    private static readonly GuideCardLook Animated = new(AreAnimationsOn: true, IsHighContrast: false, IsTransparencyOn: true);

    /// <summary>A 1920x1080 monitor with a 48-pixel taskbar on <paramref name="taskbarEdge"/> (none: auto-hide).</summary>
    private static DisplayMonitor OffScreenMonitor(string? taskbarEdge = "bottom", uint dpi = 96, bool isPrimary = true, int left = -30000)
    {
        PixelRect bounds = new(left, -30000, left + 1920, -28920);
        PixelRect workArea = taskbarEdge switch
        {
            "bottom" => bounds with { Bottom = bounds.Bottom - 48 },
            "top" => bounds with { Top = bounds.Top + 48 },
            "left" => bounds with { Left = bounds.Left + 48 },
            "right" => bounds with { Right = bounds.Right - 48 },
            _ => bounds
        };
        return new DisplayMonitor("GUIDETEST" + left, bounds, workArea, dpi, dpi, isPrimary);
    }

    private static Window ShowTestWindow(UIElement content, double left = -29000)
    {
        Window window = new()
        {
            Left = left, Top = -29500, Width = 300, Height = 200, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            Content = content
        };
        window.Show();
        return window;
    }

    [Fact]
    public void ClickysOwnElements_AreFoundByAutomationIdOrName_WhenShown() => StaTestThread.Run(() =>
    {
        Button button = new() { Content = "Settings" };
        AutomationProperties.SetAutomationId(button, "Panel.Settings");
        TextBlock named = new() { Text = "Copy" };
        AutomationProperties.SetName(named, "Copy consent note");
        Button hidden = new() { Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(hidden, "Panel.Hidden");
        Window window = ShowTestWindow(new StackPanel { Children = { button, named, hidden } });
        Window hiddenWindow = new() { Content = new Button() };
        AutomationProperties.SetAutomationId((Button)hiddenWindow.Content, "Panel.Settings");
        DisplayMonitor everywhere = new("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 40000), 96, 96, true);
        List<DisplayMonitor> monitors = [everywhere];
        GuideTargetResolver resolver = new(() => [hiddenWindow, window], () => monitors);

        GuideTargetSpot spot = resolver.Resolve(GuideTarget.Element("Panel.Settings"))!;
        Point topLeft = button.PointToScreen(new Point(0, 0));
        Assert.Equal(((int)topLeft.X, (int)topLeft.Y), (spot.Bounds.Left, spot.Bounds.Top));
        Assert.Same(everywhere, spot.Monitor);
        Assert.Equal((spot.Bounds.Left + spot.Bounds.Right) / 2.0, spot.Center.X);
        Assert.NotNull(resolver.Resolve(GuideTarget.Named("Copy consent note")));
        Assert.Null(resolver.Resolve(GuideTarget.Element("Panel.Hidden")));
        Assert.Null(resolver.Resolve(GuideTarget.Named("Nothing like it")));
        Assert.Null(resolver.Resolve(GuideTarget.None));
        monitors.Clear();
        Assert.Null(resolver.Resolve(GuideTarget.Element("Panel.Settings"))); // On no monitor.
        window.Close();
    });

    [Theory]
    [InlineData("bottom", -30000 + 1920 - 96, -28920 - 24)]
    [InlineData("top", -30000 + 1920 - 96, -30000 + 24)]
    [InlineData("left", -30000 + 24, -28920 - 96)]
    [InlineData("right", -30000 + 1920 - 24, -28920 - 96)]
    [InlineData(null, -30000 + 1920 - 96, -28920 - 16)] // Auto-hidden: just inside the bottom edge.
    public void TheTrayIcon_IsAtTheTaskbarsNotificationEnd_UntilTheUserClicksIt(string? taskbarEdge, int expectedX, int expectedY)
    {
        DisplayMonitor monitor = OffScreenMonitor(taskbarEdge);
        GuideTargetResolver resolver = new(() => [], () => [monitor]);

        GuideTargetSpot spot = resolver.Resolve(GuideTarget.TrayIcon)!;
        Assert.Equal((expectedX, expectedY), ((int)spot.Center.X, (int)spot.Center.Y));
        Assert.Equal(32, spot.Bounds.Width);

        resolver.Observe(new GuideSignal.ReplyReady());
        resolver.Observe(new GuideSignal.TrayClicked(1, 1)); // On no monitor: still the corner.
        Assert.Equal(spot, resolver.Resolve(GuideTarget.TrayIcon));
        resolver.Observe(new GuideSignal.TrayClicked(-29040, -29460)); // In the hidden-icons flyout, which closes: still the corner.
        Assert.Equal(spot, resolver.Resolve(GuideTarget.TrayIcon));
    }

    [Theory]
    [InlineData("bottom", -29000, -28940)]
    [InlineData("top", -29000, -29980)]
    [InlineData("left", -29980, -29000)]
    [InlineData("right", -28100, -29000)]
    public void AClickOnTheTaskbarStrip_IsWhereTheTrayIconIs(string taskbarEdge, int x, int y)
    {
        GuideTargetResolver resolver = new(() => [], () => [OffScreenMonitor(taskbarEdge)]);
        resolver.Observe(new GuideSignal.TrayClicked(x, y));
        Assert.Equal(new PixelRect(x - 16, y - 16, x + 16, y + 16), resolver.Resolve(GuideTarget.TrayIcon)!.Bounds);
    }

    [Fact]
    public void WithoutAMainMonitor_TheFirstIsUsed_AndWithNoneThereIsNoTrayTarget()
    {
        DisplayMonitor second = OffScreenMonitor(isPrimary: false, dpi: 144);
        GuideTargetResolver resolver = new(() => [], () => [second]);
        Assert.Same(second, resolver.PrimaryMonitor);
        Assert.Equal(48, resolver.Resolve(GuideTarget.TrayIcon)!.Bounds.Width);
        Assert.Null(new GuideTargetResolver(() => [], () => []).Resolve(GuideTarget.TrayIcon));
    }

    private sealed class Rig
    {
        public readonly List<string> OverlayCalls = [];
        public readonly List<GuideCardWindow> Cards = [];
        public readonly Dictionary<GuideChapterId, IReadOnlyList<GuideStep>> Chapters = new()
        {
            [GuideChapterId.Welcome] = [new GuideStep("w1", "In your tray", "Click it.") { Target = GuideTarget.TrayIcon, Bubble = "Here", Keys = ["Ctrl", "Alt"] }],
            [GuideChapterId.Talk] =
            [
                new GuideStep("t1", "Hold to talk", "Hold the keys.")
                {
                    Keys = ["Ctrl", "Alt"],
                    IsDone = signal => signal is GuideSignal.ReplyReady,
                    StuckHint = signal => signal is GuideSignal.TurnFailed failed ? failed.Text : null
                },
                new GuideStep("t2", "Back to the tray", "Click it.") { Target = GuideTarget.TrayIcon }
            ]
        };
        public List<DisplayMonitor> Monitors = [OffScreenMonitor()];
        public readonly ClickyConfiguration Configuration = new();
        public bool AreAnimationsOn = true;
        public readonly GuideRunner Runner;
        public readonly GuideTargetResolver Resolver;
        public readonly GuidePresenter Presenter;

        public Rig()
        {
            Resolver = new GuideTargetResolver(() => [], () => Monitors);
            Runner = new GuideRunner(chapter => Chapters.TryGetValue(chapter, out IReadOnlyList<GuideStep>? steps) ? steps : [], _ => true,
                () => new GuideStep("done", "All set", "Bye."), () => DateTimeOffset.Now, () => new GuideContext(Configuration, null));
            GuideOverlay overlay = new(() => OverlayCalls.Add("show"), (x, y, bubble) => OverlayCalls.Add($"point {x},{y} {bubble}"),
                mark => OverlayCalls.Add($"draw {mark.Kind} {mark.Radius}"), kind => OverlayCalls.Add($"remove {kind}"),
                () => OverlayCalls.Add("clear"), () => OverlayCalls.Add("hide later"));
            Presenter = new GuidePresenter(Runner, Resolver, overlay, () =>
            {
                GuideCardWindow card = new(Animated);
                Cards.Add(card);
                return card;
            }, () => AreAnimationsOn, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        }

        public GuideCardWindow Card => Presenter.Card!;
    }

    [Fact]
    public void AStepWithATarget_FliesTheBuddyThere_RingsIt_AndLeavesTheCardInItsCorner() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Presenter.HandleSignal(new GuideSignal.ShortcutHeld(true)); // No card yet: nothing to light.
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);

        Assert.Equal(["remove TargetRing", "show", "point -28176,-28944 Here", "draw TargetRing 28", "hide later"], rig.OverlayCalls);
        Assert.True(rig.Presenter.IsRedrawing);
        Assert.Equal(("Welcome", "In your tray"), (rig.Card.ChapterText.Text, rig.Card.TitleText.Text));
        Assert.True(rig.Card.IsPlaced);
        (int left, int top) = rig.Card.ScreenPosition;
        Assert.Equal(-28080 - 12, left + 24 + (int)Math.Ceiling(rig.Card.CardSize.Width));
        Assert.Equal(-30000 + 1032 - 12, top + 24 + (int)Math.Ceiling(rig.Card.CardSize.Height));
        Assert.Equal(TimeSpan.FromSeconds(20), rig.Presenter.RedrawInterval);

        rig.Presenter.HandleSignal(new GuideSignal.ShortcutHeld(true));
        Assert.Same(rig.Card.FindResource("DS.Accent"), rig.Card.KeyCaps[0].Background);
        rig.Presenter.HandleSignal(new GuideSignal.ShortcutHeld(false));
        Assert.NotSame(rig.Card.FindResource("DS.Accent"), rig.Card.KeyCaps[0].Background);
        rig.Runner.Close();
    });

    [Fact]
    public void TheCardsActionButton_IsPassedOnByItsId() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Welcome] = [new GuideStep("w1", "Pick a box", "Click one.") { Action = new GuideAction("Open Notepad", GuideActionIds.OpenNotepad) }];
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        rig.Card.ActionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); // Nobody listening yet.
        List<string> requested = [];
        rig.Presenter.ActionRequested += requested.Add;
        rig.Card.ActionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal([GuideActionIds.OpenNotepad], requested);
        rig.Runner.Close();
    });

    [Fact]
    public void TheNextStep_ReusesTheCard_ShowsHints_AndCelebratesOnlyARealAction() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        GuideCardWindow card = rig.Card;
        rig.OverlayCalls.Clear();

        rig.Card.NextButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(["remove TargetRing"], rig.OverlayCalls); // t1 has no target.
        Assert.Same(card, rig.Card);
        Assert.False(card.SuccessTick.HasAnimatedProperties);
        Assert.Equal(("Try it: talk", "Hold to talk"), (card.ChapterText.Text, card.TitleText.Text));

        rig.Presenter.HandleSignal(new GuideSignal.TurnFailed("Didn't hear that."));
        Assert.Equal("Didn't hear that.", card.HintText.Text);
        rig.Presenter.HandleSignal(new GuideSignal.TurnFailed("Didn't hear that."));
        rig.Presenter.HandleSignal(new GuideSignal.ReplyReady());
        Assert.True(card.SuccessTick.HasAnimatedProperties);
        Assert.Equal(Visibility.Collapsed, card.HintText.Visibility);

        rig.Runner.Next();
        Assert.Equal("Done", card.ChapterText.Text);
        rig.Runner.Close();
    });

    [Fact]
    public void TheSetUpCards_ShowTheSpeechModelsDownload_UntilItIsReady() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.SetUp] = [new GuideStep("s1", "Pick your AI", "Which one answers?")];
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        Assert.Equal(Visibility.Collapsed, rig.Card.ModelStatusPanel.Visibility); // Nothing reported yet.

        rig.Presenter.HandleSignal(new GuideSignal.ModelProgress("Downloading live speech model: 42%"));
        Assert.Equal((Visibility.Visible, "Downloading live speech model: 42%", 42.0),
            (rig.Card.ModelStatusPanel.Visibility, rig.Card.ModelStatusText.Text, rig.Card.ModelProgressBar.Value));
        rig.Presenter.HandleSignal(new GuideSignal.ModelProgress("Live speech model ready."));
        Assert.Equal(Visibility.Collapsed, rig.Card.ModelStatusPanel.Visibility);

        rig.Presenter.HandleSignal(new GuideSignal.ModelProgress("Downloading live speech model: 43%"));
        rig.Runner.Next(); // Set up's last card: on to Try it: talk.
        Assert.Equal(GuideChapterId.Talk, rig.Runner.CurrentChapter);
        Assert.Equal(Visibility.Collapsed, rig.Card.ModelStatusPanel.Visibility);

        rig.Runner.Close();
        rig.Presenter.HandleSignal(new GuideSignal.ModelProgress("Loading live speech model...")); // Kept while the guide is closed.
        rig.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);
        Assert.Equal((Visibility.Visible, "Loading live speech model...", Visibility.Collapsed),
            (rig.Card.ModelStatusPanel.Visibility, rig.Card.ModelStatusText.Text, rig.Card.ModelProgressBar.Visibility)); // No percentage: no bar.
        rig.Runner.Close();
    });

    [Fact]
    public void TheRingIsDrawnAgainWhileTheStepWaits_AndClosingClearsEverything() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Presenter.RedrawInterval = TimeSpan.FromMilliseconds(30);
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        rig.OverlayCalls.Clear();
        Assert.True(GuideUiTestKit.PumpUntil(() => rig.OverlayCalls.Contains("draw TargetRing 28")));
        Assert.DoesNotContain(rig.OverlayCalls, call => call.StartsWith("point")); // Redrawing doesn't fly the buddy again.

        rig.Monitors = []; // The target can't be found any more: only the old ring goes.
        rig.OverlayCalls.Clear();
        Assert.True(GuideUiTestKit.PumpUntil(() => rig.OverlayCalls.Count > 0));
        Assert.Equal("remove TargetRing", rig.OverlayCalls[0]);
        Assert.DoesNotContain("show", rig.OverlayCalls);

        GuideCardWindow card = rig.Card;
        bool closed = false;
        card.Closed += (_, _) => closed = true;
        rig.Card.CloseButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Contains("clear", rig.OverlayCalls);
        Assert.Null(rig.Presenter.Card);
        Assert.False(rig.Presenter.IsRedrawing);
        Assert.True(GuideUiTestKit.PumpUntil(() => closed));
    });

    [Fact]
    public void WithAnimationsOff_TheBuddyDoesNotFly_AndWithNoMonitorTheCardWaits() => StaTestThread.Run(() =>
    {
        Rig rig = new() { AreAnimationsOn = false };
        rig.Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
        Assert.DoesNotContain(rig.OverlayCalls, call => call.StartsWith("point"));
        Assert.Contains("draw TargetRing 28", rig.OverlayCalls);
        rig.Runner.Close();

        Rig noScreens = new() { Monitors = [] };
        noScreens.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Assert.False(noScreens.Card.IsPlaced);
        noScreens.Runner.Close();
    });

    [Fact]
    public void ACardWithNoTarget_SitsInTheCornerOfTheMainMonitor_ScaledForItsDpi() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Monitors = [OffScreenMonitor(dpi: 144)];
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        (int left, int top) = rig.Card.ScreenPosition;
        int cardRight = left + (int)Math.Round(24 * 1.5) + (int)Math.Ceiling(rig.Card.CardSize.Width * 1.5);
        Assert.Equal(-28080 - 18, cardRight);
        Assert.Equal(-30000 + 1032 - 18, top + 36 + (int)Math.Ceiling(rig.Card.CardSize.Height * 1.5));
        rig.Runner.Close();
    });

    [Fact]
    public void AStepsChoices_ShowTheirStateFromTheContext_FollowItsChanges_AndAskForTheClickedOne() => StaTestThread.Run(() =>
    {
        Rig rig = new();
        rig.Chapters[GuideChapterId.Talk] =
        [
            new GuideStep("c1", "Pick one", "Which?")
            {
                Choices = [new GuideChoice("a", "A"), new GuideChoice("b", "B")],
                ChoiceState = (choice, context) => new GuideChoiceState(choice == "a" ? context.Configuration.ModelsFolder : null, IsEnabled: choice == "a")
            }
        ];
        rig.Runner.Start(GuideChapterId.Talk, GuideTrigger.Tray);
        Assert.Equal(["A", "B"], rig.Card.ChoiceButtons.Select(AutomationProperties.GetName));
        Assert.Equal([true, false], rig.Card.ChoiceButtons.Select(button => button.IsEnabled));
        ClickButton(rig.Card.ChoiceButtons[0]); // Nobody listening yet: nothing happens.

        rig.Configuration.ModelsFolder = "Ready";
        rig.Presenter.HandleSignal(new GuideSignal.ReplyReady());
        Assert.Equal("A, Ready", AutomationProperties.GetName(rig.Card.ChoiceButtons[0]));
        rig.Presenter.HandleSignal(new GuideSignal.ReplyReady()); // Nothing changed: the buttons stay as they are.

        List<string> asked = [];
        rig.Presenter.ChoiceRequested += asked.Add;
        ClickButton(rig.Card.ChoiceButtons[0]);
        Assert.Equal(["a"], asked);
        rig.Runner.Close();
        rig.Presenter.HandleSignal(new GuideSignal.ReplyReady()); // Closed: no card to update.
    });

    private static void ClickButton(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void BringIntoView_ScrollsAnOwnRowIntoView_AndIgnoresOtherTargets() => StaTestThread.Run(() =>
    {
        StackPanel rows = new();
        for (int index = 0; index < 20; index++) rows.Children.Add(new Border { Height = 50 });
        Button row = new() { Content = "Row", Height = 30 };
        AutomationProperties.SetAutomationId(row, "Guide.Test.Far");
        rows.Children.Add(row);
        ScrollViewer scroller = new() { Content = rows };
        Window hidden = new() { Content = new Button() };
        Window window = ShowTestWindow(scroller);
        try
        {
            GuideTargetResolver resolver = new(() => [hidden, window], () => [OffScreenMonitor()]);
            resolver.BringIntoView(GuideTarget.TrayIcon); // Not an element: nothing to scroll.
            resolver.BringIntoView(GuideTarget.Element("Guide.Test.Missing"));
            Assert.Equal(0, scroller.VerticalOffset);
            resolver.BringIntoView(GuideTarget.Element("Guide.Test.Far"));
            Assert.True(scroller.VerticalOffset > 0);
        }
        finally
        {
            window.Close();
            hidden.Close();
        }
    });

    [Fact]
    public void TheFirstTour_ShowsPointlingInScreenShares_UntilItEnds_AndATrayTourNever() => StaTestThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "first"));
        Directory.CreateDirectory(Path.Combine(folder, "second"));
        List<uint> testWindowAffinities = [];
        Window recorder = OverlayCaptureExclusionTests.OffScreenWindow();
        try
        {
            CaptureExclusion.Register(recorder, "recorder", (_, affinity) => { testWindowAffinities.Add(affinity); return true; });
            using ClickyConfigurationStore firstStore = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, "first", ClickyConfigurationStore.ConfigurationFileName));
            using ClickyConfigurationStore secondStore = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, "second", ClickyConfigurationStore.ConfigurationFileName));
            ClickyGuide NewGuide(ClickyConfigurationStore store) => new(store, new GuideTargetResolver(() => [], () => [OffScreenMonitor()]),
                new GuideOverlay(() => { }, (_, _, _) => { }, _ => { }, _ => { }, () => { }, () => { }), () => new GuideCardWindow(Animated),
                () => true, System.Windows.Threading.Dispatcher.CurrentDispatcher, () => DateTimeOffset.Now, eventLog: null);
            ClickyGuide first = NewGuide(firstStore), second = NewGuide(secondStore);
            ConversationLog history = new(Path.Combine(folder, "history"));

            first.OfferFirstRun(history);
            first.Runner.Close();          // "Later" on the very first card
            first.ShowMeAround();
            first.Runner.Close();          // reopened from the tray: stays hidden
            second.OfferFirstRun(history);
            second.ShowMeAround();         // a tray restart ends it
            Assert.True(second.Runner.IsOpen);
            second.Runner.Close();

            Assert.Equal([0x11u, 0u, 0x11u, 0u, 0x11u], testWindowAffinities);
        }
        finally
        {
            CaptureExclusion.SetFirstTourShowing(false);
            recorder.Close();
            Directory.Delete(folder, recursive: true);
        }
    });

    [Fact]
    public void TheAppsGuide_SavesAChoiceThroughTheStore_ThenTellsTheStep() => StaTestThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-choice-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
            GuideOverlay overlay = new(() => { }, (_, _, _) => { }, _ => { }, _ => { }, () => { }, () => { });
            ClickyGuide guide = new(store, new GuideTargetResolver(() => [], () => [OffScreenMonitor()]), overlay, () => new GuideCardWindow(Animated),
                () => true, System.Windows.Threading.Dispatcher.CurrentDispatcher, () => DateTimeOffset.Now, eventLog: null);
            List<GuideSignal> signals = [];
            guide.Signals.Published += signals.Add;
            guide.Runner.Start(GuideChapterId.SetUp, GuideTrigger.Tray);

            ClickButton(guide.Presenter.Card!.ChoiceButtons.Single(button => AutomationProperties.GetAutomationId(button) == "Guide.Choice.codex"));
            Assert.Equal(ChatBackendKind.CodexCli, store.CurrentConfiguration.JobRouting.Answer);
            Assert.Equal([new GuideSignal.ConfigChanged("jobRouting.answer"), new GuideSignal.ChoiceMade("5.1", "codex")], signals);
            Assert.Equal("5.3", guide.Runner.CurrentStep!.Id); // Install Codex: nothing has been probed here.
            guide.Runner.SkipChapter(); // Set up comes before Try it: talk.
            Assert.Equal(GuideChapterId.Talk, guide.Runner.CurrentChapter);
            guide.Runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray); // Its steps that need a target ask the resolver.
            Assert.True(guide.Runner.IsOpen);

            guide.Runner.Close();
            guide.MakeChoice("claude"); // A click as the card fades out: nothing.
            Assert.Equal(ChatBackendKind.CodexCli, store.CurrentConfiguration.JobRouting.Answer);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    });

    [Fact]
    public void TheAppsGuide_OffersTheLauncherOnFirstLaunchOnly_AndPublishesTrayAndMeetingSignals() => StaTestThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-app-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
            List<string> overlayCalls = [];
            GuideOverlay overlay = new(() => { }, (_, _, _) => { }, _ => { }, _ => { }, () => overlayCalls.Add("clear"), () => { });
            ClickyGuide guide = new(store, new GuideTargetResolver(() => [], () => [OffScreenMonitor()]), overlay, () => new GuideCardWindow(Animated),
                () => true, System.Windows.Threading.Dispatcher.CurrentDispatcher, () => DateTimeOffset.Now,
                GuideEventLog.CreateIfEnabled("1", Path.Combine(folder, "events.jsonl"), () => DateTimeOffset.Now));
            List<GuideSignal> signals = [];
            guide.Signals.Published += signals.Add;
            ConversationLog history = new(Path.Combine(folder, "history"));

            guide.OfferFirstRun(history);
            Assert.Equal(GuideChapterId.Welcome, guide.Runner.CurrentChapter);
            Assert.True(guide.Runner.IsOpen);
            guide.PublishTrayClick(new System.Drawing.Point(-29000, -28940)); // Done by clicking the tray icon.
            Assert.Equal("5.1", guide.Runner.CurrentStep!.Id);
            Assert.True(guide.Progress.FirstRunOffered);
            Assert.True(File.Exists(Path.Combine(folder, "events.jsonl")));
            guide.PublishDictationFinished(Clicky.Windows.Input.TextInsertionResult.FocusMoved);
            Assert.Equal([new GuideSignal.TrayClicked(-29000, -28940), new GuideSignal.DictationFinished(Clicky.Windows.Input.TextInsertionResult.FocusMoved)], signals);
            store.UpdateAndSave(configuration => configuration.PushToTalkShortcut = "ctrl+shift");
            Assert.Equal(new GuideSignal.ConfigChanged("pushToTalkShortcut"), signals[^1]);
            guide.Runner.Close();

            List<string> ran = [];
            guide.RegisterAction(GuideActionIds.OpenNotepad, () => ran.Add("notepad"));
            guide.RunAction(GuideActionIds.OpenNotepad);
            guide.RunAction(GuideActionIds.SignInCodex); // Nothing registered: nothing happens.
            Assert.Equal(["notepad"], ran);

            guide.OfferFirstRun(history);
            Assert.False(guide.Runner.IsOpen); // Offered already.
            guide.ShowMeAround();
            Assert.Equal(GuideChapterId.SetUp, guide.Runner.CurrentChapter);
            guide.Runner.Close();

            Directory.CreateDirectory(Path.Combine(folder, "other"));
            using ClickyConfigurationStore otherStore = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, "other", ClickyConfigurationStore.ConfigurationFileName));
            ClickyGuide upgraded = new(otherStore,
                new GuideTargetResolver(() => [], () => [OffScreenMonitor()]), overlay, () => new GuideCardWindow(Animated), () => true,
                System.Windows.Threading.Dispatcher.CurrentDispatcher, () => DateTimeOffset.Now, eventLog: null);
            history.Append("What's this?", "A button.", isVoice: true, "ClaudeCodeCli");
            upgraded.OfferFirstRun(history);
            Assert.False(upgraded.Runner.IsOpen); // Someone with history already is never shown the launcher.
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    });
}
