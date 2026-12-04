using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Guide;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

public sealed class DictationNotepadWindowTests
{
    [Fact]
    public void ShowText_PutsSettledAndPendingWordsInOrder_WithLineBreaks() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = new(IntPtr.Zero);
        notepad.ShowText("Hi Sarah,\nThe budget looks good.", "can you send me");

        TextBlock note = FindNoteText(notepad);
        Assert.Equal("Hi Sarah,\nThe budget looks good. can you send me", NoteString(note));
        notepad.Close();
    });

    [Fact]
    /// <summary>The guide's step 2.3 finds the model picker by its name; here, beside the Esc test, so two notepads never hold Esc at once.</summary>
    public void TheGuide_FindsTheModelPickerByItsName() => StaTestThread.Run(() =>
    {
        string folder = Path.Combine(Path.GetTempPath(), "clicky-guide-notepad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(Path.Combine(folder, ClickyConfigurationStore.ConfigurationFileName));
            DictationNotepadWindow notepad = new(IntPtr.Zero, store) { Opacity = 0, Left = -20000, Top = -20000 };
            notepad.Show();
            GuideTargetResolver resolver = new(() => [notepad], () => [new DisplayMonitor("ALL", new PixelRect(-40000, -40000, 40000, 40000), new PixelRect(-40000, -40000, 40000, 40000), 96, 96, true)]);
            Assert.NotNull(resolver.Resolve(DictateChapter.Steps(new ClickyConfiguration())[2].Target));
            notepad.FadeOutAndClose();
            Assert.Null(resolver.Resolve(DictateChapter.Steps(new ClickyConfiguration())[2].Target)); // Fading out: the step hides at once.
            notepad.Close();
            Assert.Null(resolver.Resolve(DictateChapter.Steps(new ClickyConfiguration())[2].Target)); // Closed: the step hides.
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    });

    [Fact]
    public void Esc_CancelsWhileTheNotepadIsOpen_AndIsReleasedWhenItCloses() => StaTestThread.Run(() =>
    {
        DictationNotepadWindow notepad = new(IntPtr.Zero);
        int cancelCount = 0;
        notepad.CancelRequested += () => cancelCount++;
        notepad.Open();
        Assert.True(notepad.IsEscapeRegistered, "Esc is held elsewhere (is a Pointling panel open?)");

        SendEscape();
        PumpUntil(() => cancelCount > 0, TimeSpan.FromSeconds(3));
        Assert.Equal(1, cancelCount);

        notepad.FadeOutAndClose();
        Assert.False(notepad.IsEscapeRegistered); // Other apps get Esc back at once, not after the fade.
    });

    private static void SendEscape()
    {
        EscapeInput[] inputs = [new() { Type = 1, VirtualKey = 0x1B }, new() { Type = 1, VirtualKey = 0x1B, Flags = 2 }];
        Assert.Equal(2u, SendInput(2, inputs, System.Runtime.InteropServices.Marshal.SizeOf<EscapeInput>()));
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && stopwatch.Elapsed < timeout)
        {
            System.Windows.Threading.DispatcherFrame frame = new();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => frame.Continue = false);
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 40)]
    private struct EscapeInput
    {
        [System.Runtime.InteropServices.FieldOffset(0)] public uint Type;
        [System.Runtime.InteropServices.FieldOffset(8)] public ushort VirtualKey;
        [System.Runtime.InteropServices.FieldOffset(12)] public uint Flags;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint SendInput(uint count, EscapeInput[] inputs, int size);

    /// <summary>
    /// Opt-in: renders the notepad with sample text to a PNG so its look can be checked by eye. Run with
    /// <c>$env:CLICKY_NOTEPAD_SNAPSHOT="out.png"; dotnet test --filter DictationNotepadWindowTests</c>.
    /// </summary>
    [Fact]
    public void Snapshot_RendersToPng() => StaTestThread.Run(() =>
    {
        string? snapshotPath = Environment.GetEnvironmentVariable("CLICKY_NOTEPAD_SNAPSHOT");
        if (snapshotPath is null) return;
        DictationNotepadWindow notepad = new(IntPtr.Zero);
        notepad.ShowText("Hi Sarah, I wanted to follow up on the meeting we had on Wednesday. The budget looks good overall.", "can you send me the final numbers by");
        notepad.SetStatus("Listening…  ctrl+alt+space to type it in · Esc to cancel");
        FrameworkElement content = (FrameworkElement)notepad.Content;
        notepad.Content = null;
        content.Opacity = 1;
        content.RenderTransform = Transform.Identity;
        content.Measure(new Size(notepad.Width, double.PositiveInfinity));
        content.Arrange(new Rect(content.DesiredSize));
        content.UpdateLayout();
        RenderTargetBitmap bitmap = new((int)content.ActualWidth + 32, (int)content.ActualHeight + 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream file = File.Create(snapshotPath);
        encoder.Save(file);
    });

    private static TextBlock FindNoteText(DictationNotepadWindow notepad)
    {
        notepad.Measure(new Size(700, 600));
        return FindAll<TextBlock>((DependencyObject)notepad.Content)
            .Single(textBlock => System.Windows.Automation.AutomationProperties.GetAutomationId(textBlock) == DictationNotepadWindow.NoteTextAutomationId);
    }

    private static string NoteString(TextBlock note) =>
        string.Concat(note.Inlines.Select(inline => inline switch { Run run => run.Text, LineBreak => "\n", _ => "" }));

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject childObject)
                foreach (T found in FindAll<T>(childObject)) yield return found;
    }
}
