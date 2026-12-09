using System.Windows;
using System.Windows.Forms;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;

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
        Assert.Equal(icon, resolver.Resolve(meeting)); // Closed: the tray icon.

        resolver.BringIntoView(meeting);
        Assert.True(menu.Visible);
        System.Drawing.Rectangle row = menu.RectangleToScreen(menu.Items[1].Bounds);
        Assert.Equal(new PixelRect(row.Left, row.Top, row.Left + row.Height, row.Bottom), resolver.Resolve(meeting)!.Bounds);
        monitors.Clear();
        Assert.Null(resolver.Resolve(meeting)); // On no monitor, and no tray icon either.
        monitors.Add(Everywhere);

        resolver.CloseTrayMenu();
        Assert.False(menu.Visible);
        Assert.Equal(icon, resolver.Resolve(meeting));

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
    public void AMenuItemStep_OpensTheMenu_PutsTheCardBesideIt_AndTheNextStepOrClosingShutsIt() => StaTestThread.Run(() =>
    {
        using ContextMenuStrip menu = Menu();
        Dictionary<GuideChapterId, IReadOnlyList<GuideStep>> chapters = new()
        {
            [GuideChapterId.Meetings] =
            [
                new GuideStep("m1", "Try meeting notes", "Choose it.") { Target = GuideTarget.MenuItem("Start meeting notes"), Action = new GuideAction("Show me", GuideActionIds.ShowTrayMenu) },
                new GuideStep("m2", "Then stop", "Press Stop.")
            ]
        };
        GuideTargetResolver resolver = new(() => [], () => [Everywhere], new GuideTrayMenu(() => menu));
        GuideRunner runner = new(chapter => chapters.TryGetValue(chapter, out IReadOnlyList<GuideStep>? steps) ? steps : [], _ => true,
            () => new GuideStep("done", "All set", "Bye."), () => DateTimeOffset.Now, () => new GuideContext(new ClickyConfiguration(), null));
        GuideOverlay overlay = new(() => { }, (_, _, _) => { }, _ => { }, _ => { }, () => { }, () => { });
        GuidePresenter presenter = new(runner, resolver, overlay, () => new GuideCardWindow(new GuideCardLook(false, false, true)), () => false,
            System.Windows.Threading.Dispatcher.CurrentDispatcher);

        runner.Start(GuideChapterId.Meetings, GuideTrigger.Tray);
        Assert.True(menu.Visible);
        System.Drawing.Rectangle row = menu.RectangleToScreen(menu.Items[1].Bounds);
        (int left, _) = presenter.Card!.ScreenPosition;
        Assert.True(left + 24 + presenter.Card.CardSize.Width <= row.Left, "The card sits left of the menu, not over it.");

        menu.Close(); // The user clicked away; "Show me" opens it again.
        presenter.MarkTargetAgain();
        Assert.True(menu.Visible);

        runner.Next();
        Assert.False(menu.Visible);
        runner.Back();
        Assert.True(menu.Visible);
        runner.Close();
        Assert.False(menu.Visible);
    });
}
