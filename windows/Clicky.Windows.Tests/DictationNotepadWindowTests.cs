using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
