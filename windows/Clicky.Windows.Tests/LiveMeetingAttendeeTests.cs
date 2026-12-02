using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// The attendee reader against the real Claude Code CLI (the user's login, model sonnet) with a fake gallery drawn by WPF.
/// Off by default (real CLI, quota); run with
/// <c>$env:CLICKY_LIVE_ATTENDEES=1; dotnet test --filter Category=LiveAttendees --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Category", "LiveAttendees")]
public sealed class LiveMeetingAttendeeTests(ITestOutputHelper output)
{
    // shortcut: xunit 2.5 has no runtime skip, so with the variable unset this passes without doing anything.
    private static bool IsEnabled => Environment.GetEnvironmentVariable("CLICKY_LIVE_ATTENDEES") == "1";

    [Fact]
    public async Task Claude_ReadsTheNamesTheParticipantsCountAndTheHighlightedSpeaker()
    {
        if (!IsEnabled) return;
        string[] tileNames = ["Priya Raman", "Marcus Webb", "Sofia Alvarez", "Ahmad (You)"];
        byte[] galleryJpeg = FakeMeetingGallery.RenderJpeg(tileNames, highlightedName: "Marcus Webb", participantsCount: 5);
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "clicky-fake-meeting-gallery.jpg"), galleryJpeg); // to look at by eye
        ClaudeCodeCliChatBackend backend = new(() => new ClaudeCodeCliBackendSettings { Model = "sonnet", KeepSessionAlive = false, WebTools = false });
        MeetingAttendeeReader reader = new(backend, logText: true);

        Stopwatch readStopwatch = Stopwatch.StartNew();
        MeetingAttendeeSnapshot? snapshot = await reader.ReadAsync(
            new LabeledScreenshotImage(galleryJpeg, "meeting window (image dimensions: 1280x720 pixels)"), TimeSpan.FromMinutes(5), CancellationToken.None);
        output.WriteLine($"Read in {readStopwatch.ElapsedMilliseconds} ms: {snapshot}");
        output.WriteLine($"names: {string.Join(" | ", snapshot?.Names ?? [])}; speaking: {string.Join(" | ", snapshot?.Speaking ?? [])}; self: {snapshot?.SelfName}");

        Assert.NotNull(snapshot);
        foreach (string name in new[] { "Priya Raman", "Marcus Webb", "Sofia Alvarez" }) Assert.Contains(name, snapshot.Names);
        Assert.Equal(5, snapshot.AttendeeCount);
        Assert.Equal("participants-list", snapshot.CountSource);
        Assert.Equal(["Marcus Webb"], snapshot.Speaking);
        Assert.Equal("Ahmad", snapshot.SelfName);
    }
}

/// <summary>Draws a fake video-call gallery with WPF: name tiles, one ringed as the active speaker, and a "Participants (N)" header.</summary>
internal static class FakeMeetingGallery
{
    private const int ImageWidth = 1280;
    private const int ImageHeight = 720;

    public static byte[] RenderJpeg(IReadOnlyList<string> tileNames, string highlightedName, int participantsCount)
    {
        byte[] jpegImageBytes = [];
        Thread renderThread = new(() => jpegImageBytes = RenderOnStaThread(tileNames, highlightedName, participantsCount));
        renderThread.SetApartmentState(ApartmentState.STA);
        renderThread.Start();
        renderThread.Join();
        return jpegImageBytes;
    }

    private static byte[] RenderOnStaThread(IReadOnlyList<string> tileNames, string highlightedName, int participantsCount)
    {
        UniformGrid tileGrid = new() { Columns = 2, Margin = new Thickness(16) };
        foreach (string tileName in tileNames)
        {
            bool isHighlighted = tileName == highlightedName;
            tileGrid.Children.Add(new Border
            {
                Margin = new Thickness(8),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x45)),
                BorderBrush = isHighlighted ? new SolidColorBrush(Color.FromRgb(0x6C, 0x8C, 0xFF)) : Brushes.Transparent,
                BorderThickness = new Thickness(isHighlighted ? 5 : 0),
                Child = new Grid
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = string.Concat(tileName.Split(' ').Where(word => char.IsLetter(word[0])).Select(word => word[0])),
                            FontSize = 64, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = tileName, FontSize = 18, Foreground = Brushes.White, Margin = new Thickness(12),
                            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
                        },
                    },
                },
            });
        }

        DockPanel participantsPanel = new() { Width = 300, Background = new SolidColorBrush(Color.FromRgb(0x29, 0x2B, 0x30)) };
        TextBlock participantsHeader = new()
        {
            Text = $"Participants ({participantsCount})", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
            Margin = new Thickness(16),
        };
        DockPanel.SetDock(participantsHeader, Dock.Top);
        participantsPanel.Children.Add(participantsHeader);
        participantsPanel.Children.Add(new Border());

        DockPanel window = new() { Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x23)) };
        DockPanel.SetDock(participantsPanel, Dock.Right);
        window.Children.Add(participantsPanel);
        window.Children.Add(tileGrid);
        window.Measure(new Size(ImageWidth, ImageHeight));
        window.Arrange(new Rect(0, 0, ImageWidth, ImageHeight));
        window.UpdateLayout();

        RenderTargetBitmap bitmap = new(ImageWidth, ImageHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        JpegBitmapEncoder encoder = new() { QualityLevel = 80 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using MemoryStream jpegStream = new();
        encoder.Save(jpegStream);
        return jpegStream.ToArray();
    }
}
