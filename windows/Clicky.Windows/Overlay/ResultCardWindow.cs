using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Clicky.Windows.Companion;

namespace Clicky.Windows.Overlay;

/// <summary>
/// A card the user can keep (E11 T11.10/T11.25): a reply's <c>result("title", "body")</c> — a command, a draft, a summary.
/// Unlike the overlay's cards it takes clicks (Copy, Close), so it is its own small topmost window. It never takes focus from
/// the app the user is in, and it is left out of screenshots like the rest of Clicky. A new result replaces the old one.
/// </summary>
internal sealed class ResultCardWindow : Window
{
    private static ResultCardWindow? shownCard;

    private ResultCardWindow(string title, string body, Func<ResultCardWindow, IEnumerable<Button>> createButtons)
    {
        Title = "Pointling result";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;

        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        foreach (Button button in createButtons(this)) buttons.Children.Add(button);

        StackPanel content = new();
        if (title.Length > 0)
            content.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(0xEC, 0xEE, 0xED)), Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        TextBlock bodyText = ScreenDrawingLayer.RichText(body, 13);
        content.Children.Add(new ScrollViewer { Content = bodyText, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        content.Children.Add(buttons);

        Content = new Border
        {
            Margin = new Thickness(16), // Room for the shadow.
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x17, 0x19, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, ScreenDrawingLayer.InkColor.R, ScreenDrawingLayer.InkColor.G, ScreenDrawingLayer.InkColor.B)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 12, 16, 12),
            Width = 380,
            Child = content,
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.4, BlurRadius = 24, ShadowDepth = 6, Direction = 270 }
        };
    }

    /// <summary>The result's buttons: its action (which closes the card), Copy, Close.</summary>
    private static IEnumerable<Button> ResultButtons(ResultCardWindow card, string body, string? actionLabel, Action? action, Func<string, bool> copyText)
    {
        if (actionLabel is not null && action is not null) yield return ClosingButton(card, actionLabel, action);
        Button copyButton = CardButton("Copy");
        copyButton.Click += (_, _) => { if (copyText(body)) copyButton.Content = "Copied"; };
        yield return copyButton;
        yield return ClosingButton(card, "Close", () => { });
    }

    private static Button ClosingButton(ResultCardWindow card, string label, Action run)
    {
        Button button = CardButton(label);
        button.Click += (_, _) => { run(); card.Close(); };
        return button;
    }

    private static Button CardButton(string text) => new()
    {
        Content = text,
        Margin = new Thickness(8, 0, 0, 0),
        Padding = new Thickness(12, 4, 12, 4),
        Foreground = Brushes.White,
        Background = new SolidColorBrush(ScreenDrawingLayer.InkColor),
        BorderThickness = new Thickness(0),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    /// <summary>Shows the card in the bottom-right corner of the primary work area, replacing any card already shown.</summary>
    public static ResultCardWindow Show(string title, string body, string? actionLabel = null, Action? action = null) =>
        Show(title, body, actionLabel, action, CompanionActions.Copy);

    /// <param name="copyText">What Copy does; tests pass a fake so the user's clipboard is left alone.</param>
    internal static ResultCardWindow Show(string title, string body, string? actionLabel, Action? action, Func<string, bool> copyText) =>
        ShowCard(new ResultCardWindow(title, body, card => ResultButtons(card, body, actionLabel, action, copyText)));

    /// <summary>A question with a button per answer, each closing the card (the meeting offer); shown like a result.</summary>
    public static ResultCardWindow ShowQuestion(string title, string body, IEnumerable<(string Label, Action Run)> choices) =>
        ShowCard(new ResultCardWindow(title, body, card => [.. choices.Select(choice => ClosingButton(card, choice.Label, choice.Run))]));

    private static ResultCardWindow ShowCard(ResultCardWindow card)
    {
        shownCard?.Close();
        card.Loaded += (_, _) =>
        {
            Rect workArea = SystemParameters.WorkArea;
            card.Left = workArea.Right - card.ActualWidth - 8;
            card.Top = workArea.Bottom - card.ActualHeight - 8;
        };
        card.Closed += (_, _) => { if (shownCard == card) shownCard = null; };
        shownCard = card;
        card.Show();
        return card;
    }

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GWL_EXSTYLE, GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        CaptureExclusion.Register(this, "result card");
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr handle, int index, int newLong);
}
