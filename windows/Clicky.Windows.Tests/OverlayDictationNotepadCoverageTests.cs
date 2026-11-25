using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Clicky.Windows.Configuration;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>
/// The dictation notepad's corrections, its taller/shorter button, its Esc hotkey message, where it sits, and the model
/// picker's message going back to the session's status. Shown notepads are fully transparent, and Esc is "pressed" by sending
/// the hotkey message to the notepad itself, so no keystroke reaches another app.
/// </summary>
public sealed class OverlayDictationNotepadCoverageTests : IDisposable
{
    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "OverlayDictationNotepadCoverageTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    [Fact]
    public void AWordTheModelRewrote_FlashesGreen_AndNewOrUnchangedWordsDoNot() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = new(IntPtr.Zero);
        notepad.ShowText("send the report", "");

        notepad.ShowText("send the reports", "by friday");

        Dictionary<string, Brush?> backgrounds = Words(notepad).ToDictionary(run => run.Text, run => run.Background);
        Assert.Equal(["send", "the", "reports", "by", "friday"], backgrounds.Keys);
        Assert.Equal(Color.FromRgb(0xB9, 0xDF, 0xC4), Assert.IsType<SolidColorBrush>(backgrounds["reports"]).Color);
        Assert.All(new[] { "send", "the", "by", "friday" }, word => Assert.Null(backgrounds[word]));

        notepad.ShowText("send", ""); // Shorter: nothing left to flash.
        Assert.Null(Assert.Single(Words(notepad)).Background);
        notepad.Close();
    });

    [Fact]
    public void TheTallerShorterButton_GrowsTheCard_ThenShrinksItBack() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = ShowOffScreen(new DictationNotepadWindow(IntPtr.Zero));
        try
        {
            Border card = (Border)notepad.Content;
            Button tallerOrShorter = Descendants<Button>(notepad).Single(button => AutomationProperties.GetName(button) == "Taller or shorter");

            Click(tallerOrShorter);
            Assert.True(NotepadPump.Until(() => Math.Abs(card.Height - 520) < 0.5, TimeSpan.FromSeconds(10)));
            Click(tallerOrShorter);
            Assert.True(NotepadPump.Until(() => Math.Abs(card.Height - 300) < 0.5, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            notepad.Close();
        }
    });

    [Fact]
    public void OnlyItsOwnEscHotkey_Cancels() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = ShowOffScreen(new DictationNotepadWindow(IntPtr.Zero));
        int cancelCount = 0;
        try
        {
            IntPtr windowHandle = new WindowInteropHelper(notepad).Handle;
            SendMessage(windowHandle, WM_HOTKEY, new IntPtr(0xD1C7), IntPtr.Zero); // Nobody listening yet: nothing happens.
            notepad.CancelRequested += () => cancelCount++;
            SendMessage(windowHandle, WM_HOTKEY, new IntPtr(0x1234), IntPtr.Zero); // Some other hotkey.
            Assert.Equal(0, cancelCount);

            SendMessage(windowHandle, WM_HOTKEY, new IntPtr(0xD1C7), IntPtr.Zero);
            Assert.Equal(1, cancelCount);
        }
        finally
        {
            notepad.Close();
        }
    });

    [Fact]
    public void TheCloseButton_AsksToStopWithoutTyping() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = ShowOffScreen(new DictationNotepadWindow(IntPtr.Zero));
        int cancelCount = 0;
        try
        {
            Button close = Descendants<Button>(notepad).Single(button => AutomationProperties.GetName(button) == "Stop without typing");
            Click(close); // Nobody listening yet: nothing happens.
            notepad.CancelRequested += () => cancelCount++;
            Click(close);

            Assert.Equal(1, cancelCount);
        }
        finally
        {
            notepad.Close();
        }
    });

    [Fact]
    public void TheNotepad_SitsAtTheBottomCentreOfTheTargetWindowsMonitor() => StaTestThread.Run(() =>
    {
        IntPtr previousDpiContext = SetThreadDpiAwarenessContext(new IntPtr(-4)); // Physical pixels, as the app sees them.
        Window target = new() { Left = 100, Top = 100, Width = 100, Height = 100 };
        IntPtr targetHandle = new WindowInteropHelper(target).EnsureHandle(); // A window handle, never shown.
        DictationNotepadWindow notepad = new(targetHandle) { Opacity = 0 };
        try
        {
            notepad.Open();
            StaTestThread.DrainDispatcher();

            IntPtr monitor = MonitorFromWindow(targetHandle, 2);
            MonitorInfo monitorInfo = new() { Size = Marshal.SizeOf<MonitorInfo>() };
            Assert.True(GetMonitorInfo(monitor, ref monitorInfo));
            Assert.Equal(0, GetDpiForMonitor(monitor, 0, out uint dpiX, out _));
            double scale = dpiX / 96.0;
            IntPtr windowHandle = new WindowInteropHelper(notepad).Handle;
            Assert.True(GetWindowRect(windowHandle, out NativeRect placed));
            int width = (int)Math.Ceiling(notepad.ActualWidth * scale), height = (int)Math.Ceiling(notepad.ActualHeight * scale);
            Assert.InRange(placed.Left, monitorInfo.Work.Left + (monitorInfo.Work.Right - monitorInfo.Work.Left - width) / 2 - 1,
                monitorInfo.Work.Left + (monitorInfo.Work.Right - monitorInfo.Work.Left - width) / 2 + 1);
            Assert.InRange(placed.Top, monitorInfo.Work.Bottom - height - (int)(24 * scale) - 1, monitorInfo.Work.Bottom - height - (int)(24 * scale) + 1);

            notepad.PlaceOnMonitor(IntPtr.Zero); // Not a monitor: Windows can't describe it, so the notepad stays put.
            Assert.True(GetWindowRect(windowHandle, out NativeRect afterwards));
            Assert.Equal((placed.Left, placed.Top), (afterwards.Left, afterwards.Top));
        }
        finally
        {
            notepad.Close();
            target.Close();
            SetThreadDpiAwarenessContext(previousDpiContext);
        }
    });

    [Fact]
    public void AMonitorWithoutADpi_IsTreatedAsUnscaled()
    {
        Assert.Equal(1.5, DictationNotepadWindow.MonitorScale(0, 144));
        Assert.Equal(1.0, DictationNotepadWindow.MonitorScale(unchecked((int)0x80070057), 0)); // E_INVALIDARG.
    }

    [Fact]
    public void APickerMessage_GivesWayToTheSessionStatus() => StaTestThread.Run(() =>
    {
        Directory.CreateDirectory(temporaryFolder);
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(temporaryFolder, ClickyConfigurationStore.ConfigurationFileName));
        DictationNotepadWindow notepad = new(IntPtr.Zero, store);
        notepad.SetStatus("Listening…");
        RadioButton parakeet = Descendants<RadioButton>(notepad).Single(segment => (string)segment.Content == "Parakeet");

        ((System.Windows.Automation.Provider.ISelectionItemProvider)new System.Windows.Automation.Peers.RadioButtonAutomationPeer(parakeet)).Select();
        Assert.Contains(Descendants<TextBlock>(notepad), text => text.Text == "Parakeet hears your next note.");
        Assert.True(notepad.StatusRestoreTimer.IsEnabled);

        notepad.StatusRestoreTimer.Interval = TimeSpan.FromMilliseconds(1); // Instead of waiting the real 2.5 s.
        Assert.True(NotepadPump.Until(() => Descendants<TextBlock>(notepad).Any(text => text.Text == "Listening…"), TimeSpan.FromSeconds(10)));
        Assert.False(notepad.StatusRestoreTimer.IsEnabled);
        notepad.Close();
    });

    /// <summary>Shown fully transparent and far off every screen.</summary>
    private static DictationNotepadWindow ShowOffScreen(DictationNotepadWindow notepad)
    {
        notepad.Opacity = 0;
        notepad.Left = -20000;
        notepad.Top = -20000;
        notepad.Show();
        return notepad;
    }

    private static IEnumerable<Run> Words(DictationNotepadWindow notepad)
    {
        notepad.Measure(new Size(700, 600));
        TextBlock note = Descendants<TextBlock>(notepad).Single(textBlock => AutomationProperties.GetAutomationId(textBlock) == DictationNotepadWindow.NoteTextAutomationId);
        return note.Inlines.OfType<Run>().Where(run => run.Text != " ");
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject element) continue;
            if (element is T match) yield return match;
            foreach (T descendant in Descendants<T>(element)) yield return descendant;
        }
    }

    private const int WM_HOTKEY = 0x0312;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect windowRect);
}

file static class NotepadPump
{
    /// <summary>Pumps the dispatcher (timers and animations run on real time) until the condition holds or the timeout passes.</summary>
    public static bool Until(Func<bool> condition, TimeSpan timeout)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) return false;
            DispatcherFrame frame = new();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        return true;
    }
}
