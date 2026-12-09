using System.Windows;
using System.Windows.Forms;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>The guide opening the tray menu, finding an item on it and ringing it, with a real (briefly shown) menu.</summary>
public sealed class GuideTrayMenuTests
{
    private static readonly DisplayMonitor Everywhere = new("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 39952), 96, 96, true);

    private static ContextMenuStrip Menu()
    {
        ContextMenuStrip menu = new();
        menu.Items.Add("Ask about my screen…");
        menu.Items.Add("Start meeting notes");
        menu.Items.Add(new ToolStripMenuItem("Hidden") { Available = false });
        return menu;
    }

    [Fact]
    public void WithNoMenu_NothingOpens_AndNoItemIsFound()
    {
        GuideTrayMenu trayMenu = new(() => null);
        trayMenu.Open(new System.Drawing.Point(10, 10));
        Assert.Null(trayMenu.ItemBounds("Start meeting notes"));
        trayMenu.Close();
    }

    [Fact]
    [Trait("Category", "RealDesktop")] // Shows a real menu on the screen for a moment.
    public void AnOpenMenu_GivesItsShownItemsBounds_AndClosesOnlyWhenTheGuideOpenedIt() => StaTestThread.Run(() =>
    {
        using ContextMenuStrip menu = Menu();
        GuideTrayMenu trayMenu = new(() => menu);
        Assert.Null(trayMenu.ItemBounds("Start meeting notes")); // Closed.
        trayMenu.Close(); // Not opened by the guide: nothing to close.

        trayMenu.Open(new System.Drawing.Point(400, 400));
        Assert.True(menu.Visible);
        PixelRect row = trayMenu.ItemBounds("Start meeting notes")!.Value;
        System.Drawing.Rectangle expected = menu.RectangleToScreen(menu.Items[1].Bounds);
        Assert.Equal(new PixelRect(expected.Left, expected.Top, expected.Right, expected.Bottom), row);
        Assert.Null(trayMenu.ItemBounds("Hidden"));
        Assert.Null(trayMenu.ItemBounds("No such item"));

        trayMenu.Close();
        Assert.False(menu.Visible);
    });

    [Fact]
    [Trait("Category", "RealDesktop")] // Shows a real menu on the screen for a moment.
    public void AMenuItemTarget_IsAnItemSizedSquare_WhileTheMenuIsOpen_ElseTheTrayIcon() => StaTestThread.Run(() =>
    {
        using ContextMenuStrip menu = Menu();
        List<DisplayMonitor> monitors = [Everywhere];
        GuideTargetResolver resolver = new(() => [], () => monitors, new GuideTrayMenu(() => menu));
        GuideTarget meeting = GuideTarget.MenuItem("Start meeting notes");
        GuideTargetSpot icon = resolver.Resolve(GuideTarget.TrayIcon)!;
        Assert.Equal(icon with { Bubble = "Right-click me" }, resolver.Resolve(meeting)); // Closed: right-click the tray icon.

        resolver.BringIntoView(meeting);
        Assert.True(menu.Visible);
        System.Drawing.Rectangle row = menu.RectangleToScreen(menu.Items[1].Bounds);
        Assert.Equal(new PixelRect(row.Left, row.Top, row.Left + row.Height, row.Bottom), resolver.Resolve(meeting)!.Bounds);
        monitors.Clear();
        Assert.Null(resolver.Resolve(meeting)); // On no monitor, and no tray icon either.
        monitors.Add(Everywhere);

        resolver.CloseTrayMenu();
        Assert.False(menu.Visible);
        Assert.Equal(icon with { Bubble = "Right-click me" }, resolver.Resolve(meeting));

        monitors.Clear();
        resolver.BringIntoView(meeting); // No tray icon to open it at.
        Assert.False(menu.Visible);
        resolver.BringIntoView(GuideTarget.TrayIcon);
        Assert.False(menu.Visible);
        Assert.Null(new GuideTargetResolver(() => [], () => []).Resolve(meeting)); // No menu, no monitor.
        new GuideTargetResolver(() => [], () => []).CloseTrayMenu();
    });

    [Fact]
    [Trait("Category", "RealDesktop")] // Shows a real menu on the screen for a moment.
    public void AMenuItemStep_FollowsTheUser_FromTheChevronToTheIconToTheMenu_AndShowMeOpensIt() => StaTestThread.Run(() =>
    {
        using ContextMenuStrip menu = Menu();
        Dictionary<GuideChapterId, IReadOnlyList<GuideStep>> chapters = new()
        {
            [GuideChapterId.Meetings] =
            [
                new GuideStep("m1", "Try meeting notes", "Right-click it.") { Target = GuideTarget.MenuItem("Start meeting notes"), Bubble = "Click here",
                    Action = new GuideAction("Show me", GuideActionIds.ShowTrayMenu) },
                new GuideStep("m2", "Then stop", "Press Stop.")
            ]
        };
        TrayIconLocation where = new(null, new PixelRect(100, 39960, 132, 39992)); // The icon hides behind the ^.
        Tray.TrayIconLocator locator = new(() => where, TimeSpan.FromMilliseconds(10));
        GuideTargetResolver resolver = new(() => [], () => [Everywhere], new GuideTrayMenu(() => menu), locator);
        GuideRunner runner = new(chapter => chapters.TryGetValue(chapter, out IReadOnlyList<GuideStep>? steps) ? steps : [], _ => true,
            () => new GuideStep("done", "All set", "Bye."), () => DateTimeOffset.Now, () => new GuideContext(new ClickyConfiguration(), null));
        List<string> points = [];
        GuideOverlay overlay = new(() => { }, (x, y, bubble) => points.Add($"{x},{y} {bubble}"), _ => { }, _ => { }, () => { }, () => { });
        GuidePresenter presenter = new(runner, resolver, overlay, () => new GuideCardWindow(new GuideCardLook(false, false, true)), () => true,
            System.Windows.Threading.Dispatcher.CurrentDispatcher) { FollowInterval = TimeSpan.FromMilliseconds(20) };
        Assert.Equal(TimeSpan.FromMilliseconds(20), presenter.FollowInterval);

        runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        Assert.False(menu.Visible); // The user opens it: the guide shows the way.
        Assert.True(presenter.IsFollowingTray);
        Assert.Equal(["116,39976 Click here"], points); // The ^ first.

        where = new TrayIconLocation(new PixelRect(200, 39000, 232, 39032), null); // The user opened the flyout.
        PumpUntil(() => points.Count == 2);
        Assert.Equal("216,39016 Right-click me", points[1]);

        presenter.MarkTargetAgain(); // "Show me" opens the menu for the user.
        Assert.True(menu.Visible);
        PumpUntil(() => points.Count == 3);
        Assert.EndsWith(" Click here", points[2]);
        System.Drawing.Rectangle row = menu.RectangleToScreen(menu.Items[1].Bounds);
        (int left, _) = presenter.Card!.ScreenPosition;
        Assert.True(left + 24 + presenter.Card.CardSize.Width <= row.Left, "The card sits left of the menu, not over it.");

        runner.Next();
        Assert.False(menu.Visible);
        Assert.False(presenter.IsFollowingTray);
        Assert.Null(locator.Latest);
        runner.Back();
        Assert.False(menu.Visible); // Coming back doesn't open it again.
        Assert.True(presenter.IsFollowingTray);
        runner.Close();
        Assert.False(presenter.IsFollowingTray);
    });

    /// <summary>Pumps the dispatcher until the condition holds (timers and async continuations run meanwhile), failing after 5 s.</summary>
    private static void PumpUntil(Func<bool> condition)
    {
        System.Windows.Threading.DispatcherFrame frame = new();
        System.Windows.Threading.DispatcherTimer poll = new(TimeSpan.FromMilliseconds(5), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => { if (condition()) frame.Continue = false; }, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        System.Windows.Threading.DispatcherTimer giveUp = new(TimeSpan.FromSeconds(5), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => frame.Continue = false, System.Windows.Threading.Dispatcher.CurrentDispatcher);
        if (!condition()) System.Windows.Threading.Dispatcher.PushFrame(frame);
        poll.Stop();
        giveUp.Stop();
        Assert.True(condition());
    }
}
