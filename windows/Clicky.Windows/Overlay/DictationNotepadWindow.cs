using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Overlay;

/// <summary>
/// The dictation notepad (E12): a graph-paper card that shows dictation as it is spoken. Words the local model has corrected
/// are dark ink; words still waiting for it are a softer ink; new words fade in and corrected words flash a soft green. Like
/// Clicky's other cards it never takes focus from the app being dictated into, and stays out of screenshots.
/// </summary>
internal sealed class DictationNotepadWindow : Window, Clicky.Windows.Voice.IDictationNotepadView
{
    private static readonly Color PaperColor = Color.FromRgb(0xEC, 0xF1, 0xE8);
    private static readonly Color GridLineColor = Color.FromRgb(0xDC, 0xE5, 0xD9);
    private static readonly Color SettledInkColor = Color.FromRgb(0x2B, 0x2E, 0x2C);
    private static readonly Color PendingInkColor = Color.FromRgb(0x7A, 0x86, 0x7E);
    private static readonly Color CorrectionFlashColor = Color.FromRgb(0xB9, 0xDF, 0xC4);
    private static readonly Color ChromeTextColor = Color.FromRgb(0x84, 0x91, 0x8A);
    private static readonly FontFamily HandwritingFont = new("Segoe Print, Ink Free, Comic Sans MS");
    public const string NoteTextAutomationId = "DictationNoteText";
    private const double CompactHeight = 300;
    private const double ExpandedHeight = 520;

    private readonly TextBlock noteText = new()
    {
        FontFamily = HandwritingFont,
        FontSize = 17,
        LineHeight = 30,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 6, 0, 0),
    };
    private readonly TextBlock statusText = new() { FontFamily = new FontFamily("Segoe UI"), FontSize = 12, Foreground = new SolidColorBrush(ChromeTextColor), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<(BackendPickerOption Option, RadioButton Segment)> modelSegments = [];
    private readonly DispatcherTimer statusRestoreTimer;
    private string sessionStatus = "";
    private readonly ScrollViewer noteScroller;
    private readonly Border card;
    private bool isExpanded;
    private readonly IntPtr targetWindowHandle;
    private List<string> shownWords = [];

    /// <summary>The user clicked the close button: stop without inserting.</summary>
    public event Action? CancelRequested;

    /// <param name="configurationStore">For the dictation model picker; null leaves it out.</param>
    public DictationNotepadWindow(IntPtr targetWindowHandle, ClickyConfigurationStore? configurationStore = null)
    {
        this.targetWindowHandle = targetWindowHandle;
        statusRestoreTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        statusRestoreTimer.Tick += (_, _) =>
        {
            statusRestoreTimer.Stop();
            statusText.Text = sessionStatus;
        };
        Title = "Pointling dictation notepad";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Width = 620 + 32;
        SizeToContent = SizeToContent.Height;

        AutomationProperties.SetAutomationId(noteText, NoteTextAutomationId);
        noteScroller = new ScrollViewer { Content = noteText, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden };
        Grid body = new() { Margin = new Thickness(44, 26, 36, 14) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        TextBlock heading = new() { Text = "Your Notes", FontFamily = HandwritingFont, FontSize = 28, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(SettledInkColor) };
        DockPanel statusRow = new();
        if (configurationStore is not null)
        {
            StackPanel modelPicker = ModelPicker(configurationStore);
            DockPanel.SetDock(modelPicker, Dock.Right);
            statusRow.Children.Add(modelPicker);
        }
        statusRow.Children.Add(statusText);
        Grid.SetRow(noteScroller, 1);
        Grid.SetRow(statusRow, 2);
        body.Children.Add(heading);
        body.Children.Add(noteScroller);
        body.Children.Add(statusRow);

        DockPanel layout = new() { LastChildFill = true };
        Border titleBar = TitleBar();
        DockPanel.SetDock(titleBar, Dock.Top);
        layout.Children.Add(titleBar);
        layout.Children.Add(new Border { Background = GraphPaper(), Child = body, CornerRadius = new CornerRadius(0, 0, 13, 13) });

        card = new Border
        {
            Margin = new Thickness(16), // Room for the shadow.
            Height = CompactHeight,
            Background = new SolidColorBrush(PaperColor),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x33, 0x30)),
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(14),
            Child = layout,
            Effect = new DropShadowEffect { Color = Colors.Black, Opacity = 0.35, BlurRadius = 26, ShadowDepth = 6, Direction = 270 },
            RenderTransformOrigin = new Point(0.5, 1),
            RenderTransform = new ScaleTransform(0.96, 0.96),
            Opacity = 0,
        };
        // The paper's square corners would poke out of the rounded border.
        card.Loaded += (_, _) => layout.Clip = new RectangleGeometry(new Rect(0, 0, layout.ActualWidth, layout.ActualHeight), 13, 13);
        card.SizeChanged += (_, _) => layout.Clip = new RectangleGeometry(new Rect(0, 0, layout.ActualWidth, layout.ActualHeight), 13, 13);
        Content = card;
        ShowText("", "");
    }

    /// <summary>Shows the card on the monitor of the window being dictated into, with a short grow-and-fade.</summary>
    public void Open()
    {
        Loaded += (_, _) => PlaceOnTargetMonitor();
        Show();
        Duration openDuration = TimeSpan.FromMilliseconds(180);
        IEasingFunction easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, openDuration) { EasingFunction = easing });
        card.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, openDuration) { EasingFunction = easing });
        card.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, openDuration) { EasingFunction = easing });
    }

    private bool isClosing;

    /// <summary>Fades out, then closes. Safe to call more than once.</summary>
    public void FadeOutAndClose()
    {
        if (isClosing) return;
        isClosing = true;
        IsHitTestVisible = false; // A fading notepad takes no clicks, and the guide stops pointing into it.
        ReleaseEscape();
        DoubleAnimation fade = new(card.Opacity, 0, TimeSpan.FromMilliseconds(220));
        fade.Completed += (_, _) => Close();
        card.BeginAnimation(OpacityProperty, fade);
    }

    public void SetStatus(string status)
    {
        sessionStatus = status;
        statusRestoreTimer.Stop();
        statusText.Text = status;
    }

    /// <summary>
    /// "Nemotron · Parakeet · API": the same choice as the tray's Dictation model. Radio buttons that never take focus, so a click
    /// doesn't pull focus from the app being dictated into; the note being heard keeps its model, the next note gets the new one.
    /// </summary>
    private StackPanel ModelPicker(ClickyConfigurationStore configurationStore)
    {
        BackendRoutingPickerRow row = BackendRoutingPickerRows.DictationModel;
        StackPanel segments = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        AutomationProperties.SetName(segments, "Dictation model");
        bool isRefreshing = false;
        foreach (BackendPickerOption option in row.Options)
        {
            RadioButton segment = new()
            {
                Content = option.Label,
                GroupName = "DictationModel" + GetHashCode(),
                Template = SegmentTemplate,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12,
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(2, 0, 0, 0),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0xD3, 0xCB)),
                Cursor = Cursors.Hand,
                Focusable = false,
                ToolTip = $"{option.Label} hears your next note",
            };
            AutomationProperties.SetName(segment, $"Dictation model: {option.Label}");
            // Checked, not Click: Narrator and other UI Automation clients select a radio button without clicking it.
            segment.Checked += (_, _) =>
            {
                if (isRefreshing) return;
                configurationStore.UpdateAndSave(configuration => row.SetSelectedValue(configuration, option.Value));
                statusText.Text = $"{option.Label} hears your next note.";
                statusRestoreTimer.Stop();
                statusRestoreTimer.Start();
            };
            modelSegments.Add((option, segment));
            segments.Children.Add(segment);
        }
        void Refresh(ClickyConfiguration configuration)
        {
            isRefreshing = true;
            foreach ((BackendPickerOption option, RadioButton segment) in modelSegments)
            {
                bool isSelected = row.IsSelected(configuration, option);
                segment.IsChecked = isSelected;
                segment.Background = isSelected ? new SolidColorBrush(Color.FromRgb(0x3A, 0x40, 0x3C)) : Brushes.Transparent;
                segment.Foreground = isSelected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x5E, 0x6A, 0x63));
            }
            isRefreshing = false;
        }
        Refresh(configurationStore.CurrentConfiguration);
        configurationStore.ConfigurationChanged += Refresh; // A tray or panel change shows here at once.
        Closed += (_, _) =>
        {
            configurationStore.ConfigurationChanged -= Refresh;
            statusRestoreTimer.Stop();
        };
        return segments;
    }

    /// <summary>A rounded pill: the radio circle would look out of place on the notepad.</summary>
    private static readonly ControlTemplate SegmentTemplate = CreateSegmentTemplate();

    private static ControlTemplate CreateSegmentTemplate()
    {
        FrameworkElementFactory content = new(typeof(ContentPresenter));
        content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        FrameworkElementFactory border = new(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        border.AppendChild(content);
        ControlTemplate template = new(typeof(RadioButton)) { VisualTree = border };
        template.Seal();
        return template;
    }

    /// <summary>
    /// Shows the note: <paramref name="settledText"/> has been corrected by the model, <paramref name="pendingText"/> follows it and
    /// is still waiting. Words appended since the last call fade in; settled words that changed flash once.
    /// </summary>
    public void ShowText(string settledText, string pendingText)
    {
        List<string> settledWords = Words(settledText);
        List<string> words = [.. settledWords, .. Words(pendingText)];
        int unchangedCount = 0;
        while (unchangedCount < words.Count && unchangedCount < shownWords.Count && words[unchangedCount] == shownWords[unchangedCount]) unchangedCount++;

        noteText.Inlines.Clear();
        for (int index = 0; index < words.Count; index++)
        {
            if (words[index] == "\n")
            {
                noteText.Inlines.Add(new LineBreak());
                continue;
            }
            SolidColorBrush ink = new(index < settledWords.Count ? SettledInkColor : PendingInkColor);
            Run word = new(words[index]) { Foreground = ink };
            if (index >= unchangedCount)
            {
                if (index < shownWords.Count)
                {
                    // A correction: this spot already held a different word, so the model rewrote it.
                    SolidColorBrush flash = new(CorrectionFlashColor);
                    word.Background = flash;
                    flash.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0.9, 0, TimeSpan.FromMilliseconds(1100)) { BeginTime = TimeSpan.FromMilliseconds(120) });
                }
                ink.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)));
            }
            noteText.Inlines.Add(word);
            if (index < words.Count - 1 && words[index + 1] != "\n") noteText.Inlines.Add(new Run(" "));
        }
        noteText.Inlines.Add(new InlineUIContainer(Caret()) { BaselineAlignment = BaselineAlignment.Center });
        shownWords = words;
        noteScroller.ScrollToEnd();
    }

    /// <summary>Text split into words, with each line break as its own "\n" word so it survives the rebuild.</summary>
    private static List<string> Words(string text) =>
        [.. text.Replace("\r", "").Split('\n').SelectMany((line, lineIndex) =>
            (lineIndex == 0 ? [] : new[] { "\n" }).Concat(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)))];

    private static FrameworkElement Caret()
    {
        Rectangle caret = new() { Width = 2, Height = 20, Fill = new SolidColorBrush(SettledInkColor), Margin = new Thickness(3, 0, 0, 0) };
        caret.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            RepeatBehavior = RepeatBehavior.Forever,
            KeyFrames = { new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)), new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(530))), new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1060))) },
        });
        return caret;
    }

    private Border TitleBar()
    {
        Grid bar = new() { Height = 40 };
        bar.Children.Add(new TextBlock
        {
            Text = "dictation notepad",
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 17,
            Foreground = new SolidColorBrush(ChromeTextColor),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button expandButton = ChromeButton("", "Taller or shorter"); // Segoe MDL2 "Maximize".
        // Toggles what was asked, not the height now: mid-animation the card is still short of where it's going.
        expandButton.Click += (_, _) => AnimateHeight((isExpanded = !isExpanded) ? ExpandedHeight : CompactHeight);
        Button closeButton = ChromeButton("", "Stop without typing"); // Segoe MDL2 "ChromeClose".
        closeButton.Click += (_, _) => CancelRequested?.Invoke();
        buttons.Children.Add(expandButton);
        buttons.Children.Add(closeButton);
        bar.Children.Add(buttons);
        return new Border
        {
            Child = bar,
            CornerRadius = new CornerRadius(13, 13, 0, 0),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC4, 0xD3, 0xCB)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = new LinearGradientBrush(
                [new GradientStop(Color.FromRgb(0xC8, 0xDA, 0xD2), 0), new GradientStop(Color.FromRgb(0xDE, 0xEB, 0xE4), 0.55), new GradientStop(Color.FromRgb(0xC9, 0xD9, 0xD1), 1)],
                new Point(0, 0), new Point(1, 0)),
        };
    }

    private void AnimateHeight(double height) =>
        card.BeginAnimation(HeightProperty, new DoubleAnimation(card.ActualHeight, height, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private static Button ChromeButton(string glyph, string toolTip)
    {
        Button button = new()
        {
            Content = glyph,
            ToolTip = toolTip,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 14,
            Width = 46,
            Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x40, 0x3C)),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
        };
        AutomationProperties.SetName(button, toolTip);
        return button;
    }

    private static DrawingBrush GraphPaper()
    {
        Pen gridPen = new(new SolidColorBrush(GridLineColor), 1);
        DrawingGroup tile = new();
        tile.Children.Add(new GeometryDrawing(new SolidColorBrush(PaperColor), null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
        tile.Children.Add(new GeometryDrawing(null, gridPen, new LineGeometry(new Point(0, 0.5), new Point(20, 0.5))));
        tile.Children.Add(new GeometryDrawing(null, gridPen, new LineGeometry(new Point(0.5, 0), new Point(0.5, 20))));
        return new DrawingBrush(tile) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 20, 20), ViewportUnits = BrushMappingMode.Absolute, Stretch = Stretch.None };
    }

    /// <summary>Bottom centre of the work area of the monitor that holds the window being dictated into (physical pixels).</summary>
    private void PlaceOnTargetMonitor() =>
        PlaceOnMonitor(MonitorFromWindow(targetWindowHandle != IntPtr.Zero ? targetWindowHandle : new WindowInteropHelper(this).Handle, MONITOR_DEFAULTTONEAREST));

    /// <summary>Bottom centre of <paramref name="monitor"/>'s work area; a monitor Windows can't describe leaves the notepad where it is.</summary>
    internal void PlaceOnMonitor(IntPtr monitor)
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        MonitorInfo monitorInfo = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;
        double scale = MonitorScale(GetDpiForMonitor(monitor, 0, out uint dpiX, out _), dpiX);
        int width = (int)Math.Ceiling(ActualWidth * scale);
        int height = (int)Math.Ceiling(ActualHeight * scale);
        int left = monitorInfo.Work.Left + (monitorInfo.Work.Right - monitorInfo.Work.Left - width) / 2;
        int top = monitorInfo.Work.Bottom - height - (int)(24 * scale);
        SetWindowPos(handle, HWND_TOPMOST, left, top, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>The monitor's scale from GetDpiForMonitor's result and DPI; 1 when Windows couldn't say.</summary>
    internal static double MonitorScale(int dpiResult, uint dpiX) => dpiResult == 0 ? dpiX / 96.0 : 1.0;

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GWL_EXSTYLE, GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE);
        // Esc cancels while the notepad is open, like the companion panel. A hotkey because the notepad never has focus; it
        // also keeps that Esc from reaching the app being dictated into. It fails if the panel holds Esc: the X still works.
        HwndSource.FromHwnd(handle).AddHook(HandleWindowMessage);
        isEscapeRegistered = RegisterHotKey(handle, EscapeHotKeyId, MOD_NOREPEAT, VK_ESCAPE);
    }

    private bool isEscapeRegistered;

    /// <summary>Puts the session's status back after a model-picker message; tests shorten its interval.</summary>
    internal DispatcherTimer StatusRestoreTimer => statusRestoreTimer;

    /// <summary>Whether Esc is this notepad's now (tests send it only then, so no other app gets the keypress).</summary>
    internal bool IsEscapeRegistered => isEscapeRegistered;

    private IntPtr HandleWindowMessage(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WM_HOTKEY && wParam.ToInt32() == EscapeHotKeyId)
        {
            CancelRequested?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Gives Esc back to other apps (when the notepad starts to close, not after the fade).</summary>
    private void ReleaseEscape()
    {
        if (!isEscapeRegistered) return;
        isEscapeRegistered = false;
        UnregisterHotKey(new WindowInteropHelper(this).Handle, EscapeHotKeyId);
    }

    protected override void OnClosed(EventArgs eventArgs)
    {
        ReleaseEscape();
        base.OnClosed(eventArgs);
    }

    private const int EscapeHotKeyId = 0xD1C7;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_ESCAPE = 0x1B;
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr windowHandle, int hotKeyId, uint modifiers, uint virtualKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr windowHandle, int hotKeyId);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr handle, int index, int newLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(IntPtr handle, uint affinity);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
