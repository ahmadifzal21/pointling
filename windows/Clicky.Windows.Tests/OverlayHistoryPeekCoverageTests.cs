using System.IO;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>
/// The history peek's "is the pointer busy?" rules with the system reads swapped for fakes: which mouse buttons count, which
/// notification states mean a fullscreen app, and that a held button decides before any fullscreen check. No real input, and
/// the peek is never shown.
/// </summary>
public sealed class OverlayHistoryPeekCoverageTests
{
    [Fact]
    public void EitherMouseButton_CountsAsHeld_AndTheRightIsOnlyReadWhenTheLeftIsUp()
    {
        List<int> keysRead = [];
        Func<int, short> KeyStates(params int[] heldKeys) => virtualKey =>
        {
            keysRead.Add(virtualKey);
            return heldKeys.Contains(virtualKey) ? unchecked((short)0x8000) : (short)0;
        };

        Assert.True(HistoryPeekWindow.AreMouseButtonsDown(KeyStates(0x01)));
        Assert.Equal([0x01], keysRead);

        keysRead.Clear();
        Assert.True(HistoryPeekWindow.AreMouseButtonsDown(KeyStates(0x02)));
        Assert.False(HistoryPeekWindow.AreMouseButtonsDown(KeyStates()));
        Assert.False(HistoryPeekWindow.AreMouseButtonsDown(_ => 0x0001)); // "Pressed since the last call" alone is not held.
        Assert.Equal([0x01, 0x02, 0x01, 0x02], keysRead);
    }

    [Theory]
    [InlineData(0, 3, true, false)] // Direct3D fullscreen: decided without looking at the front window.
    [InlineData(0, 4, true, false)] // Presentation mode.
    [InlineData(0, 2, false, true)] // Busy (a maximized editor reports it too): the front window decides.
    [InlineData(1, 3, false, true)] // The query failed: its state means nothing.
    public void TheNotificationState_SaysFullscreenOnlyForGamesAndPresentations(int queryResult, int notificationState, bool expected, bool readsFrontWindow) =>
        WithPeek(window =>
        {
            bool frontWindowRead = false;
            Assert.Equal(expected, window.IsFullscreenAppInFront(queryResult, notificationState, () => { frontWindowRead = true; return IntPtr.Zero; }));
            Assert.Equal(readsFrontWindow, frontWindowRead);
        });

    [Fact]
    public void AHeldButton_BlocksThePointer_OtherwiseAFullscreenAppDecides() => WithPeek(window =>
    {
        Assert.Equal(nameof(HistoryPeekWindow.IsMouseButtonDown), window.IsMouseButtonPressed.Method.Name); // The real check by default.
        window.IsMouseButtonPressed = () => true;
        Assert.True(window.IsPointerBlocked());

        window.IsMouseButtonPressed = () => false;
        Assert.Equal(window.IsFullscreenAppInFront(), window.IsPointerBlocked());
    });

    [Fact]
    public void ThePeek_LoadsItsXamlOnce() => WithPeek(window =>
    {
        object firstContent = window.Content;

        window.InitializeComponent();

        Assert.Same(firstContent, window.Content);
    });

    private static void WithPeek(Action<HistoryPeekWindow> test) => StaTestThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "OverlayHistoryPeekCoverageTests-" + Guid.NewGuid().ToString("N"));
        using DisplayMonitorCatalog monitors = new();
        HistoryPeekWindow window = new(monitors, new ConversationLog(folder), () => "ctrl+alt");
        try
        {
            test(window);
        }
        finally
        {
            window.Close();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    });
}
