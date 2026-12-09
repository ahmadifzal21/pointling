using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Guide;

/// <summary>Windows settings the card follows: animations (reduced motion), high contrast, and transparency effects.</summary>
internal sealed record GuideCardLook(bool AreAnimationsOn, bool IsHighContrast, bool IsTransparencyOn)
{
    [ExcludeFromCodeCoverage(Justification = "Reads Windows' own settings and the registry; tests build each look directly.")]
    public static GuideCardLook FromSystem() => new(SystemParameters.ClientAreaAnimation, SystemParameters.HighContrast,
        Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) is not 0);
}

/// <summary>What the card shows for one step.</summary>
internal sealed record GuideCardContent(string ChapterName, GuideStep Step, string? Hint, int StepNumber, int StepCount, bool CanGoBack)
{
    public string ProgressLabel => $"Step {StepNumber} of {StepCount}";

    /// <summary>Each of the step's choices' state, in order (a missing one is a plain, enabled choice).</summary>
    public IReadOnlyList<GuideChoiceState> ChoiceStates { get; init; } = [];

    /// <summary>The speech model's download line, or null for none.</summary>
    public string? ModelStatus { get; init; }
}

/// <summary>
/// The guide's card. Like <see cref="ResultCardWindow"/> it takes clicks but never focus and stays out of screenshots. It
/// materializes from its target's side, glides from where it is to each new place, cross-fades its text and eases its height,
/// all on one critically damped spring and all interruptible (no animation starts from a fixed value, so fast Next/Back
/// clicks stay continuous). With Windows animations off it only cross-fades.
/// </summary>
internal sealed partial class GuideCardWindow : Window
{
    private const double EnterOffsetDips = 10;
    private const double EnterScale = 0.96;
    private static readonly Duration ReducedMotionFade = new(TimeSpan.FromMilliseconds(120));
    private static readonly Duration ContentFade = new(TimeSpan.FromMilliseconds(150));

    /// <summary>0 to 1 between where the card was and where it is going; animated, and applied to the window in physical pixels.</summary>
    private static readonly DependencyProperty GlideProgressProperty = DependencyProperty.Register("GlideProgress", typeof(double),
        typeof(GuideCardWindow), new PropertyMetadata(1.0, (card, _) => ((GuideCardWindow)card).ApplyGlide()));

    private readonly GuideCardLook look;
    private readonly List<Border> keyCaps = [];
    private readonly List<(Button Button, TextBlock Detail, GuideChoice Choice)> choiceRows = [];
    private Ellipse? currentDot;
    private bool areKeysLit;
    private string? closeLabel;
    private string? actionId;
    private GuideCardSide? side;
    private (int Left, int Top) glideFrom;
    private (int Left, int Top) glideTo;

    public GuideCardWindow(GuideCardLook look)
    {
        InitializeComponent();
        this.look = look;
        ApplyLook();
        BackButton.Click += (_, _) => BackRequested?.Invoke();
        NextButton.Click += (_, _) => NextRequested?.Invoke();
        SkipButton.Click += (_, _) => (closeLabel is null ? SkipRequested : CloseRequested)?.Invoke();
        CloseButton.Click += (_, _) => CloseRequested?.Invoke();
        ActionButton.Click += (_, _) => ActionRequested?.Invoke(actionId!); // Shown only for a step with an action.
    }

    public event Action? BackRequested;
    public event Action? NextRequested;
    public event Action? SkipRequested;
    public event Action? CloseRequested;

    /// <summary>The step's action button was clicked, with its <see cref="GuideAction.Id"/>.</summary>
    public event Action<string>? ActionRequested;

    /// <summary>One of the step's choice buttons was clicked, with its <see cref="GuideChoice.Id"/>.</summary>
    public event Action<string>? ChoiceRequested;

    /// <summary>Has been placed on screen (and shown) at least once.</summary>
    public bool IsPlaced { get; private set; }

    /// <summary>Where the window is on screen now, in physical pixels (mid-glide, the glide's current point).</summary>
    public (int Left, int Top) ScreenPosition { get; private set; }

    internal IReadOnlyList<Border> KeyCaps => keyCaps;

    internal IReadOnlyList<Button> ChoiceButtons => [.. choiceRows.Select(row => row.Button)];

    /// <summary>The visible card's size once its height has eased to the current content, in DIPs: what placement must leave room for.</summary>
    public Size CardSize => new(CardShell.Width, MeasureShellHeight());

    /// <summary>The transparent room around the card for its shadow, in DIPs: the window's top-left is this far up and left of the card's.</summary>
    public Thickness ShadowMargin => CardShell.Margin;

    public void ShowStep(GuideCardContent content, bool celebrate)
    {
        bool isFirstStep = TitleText.Text.Length == 0;
        ChapterText.Text = content.ChapterName;
        TitleText.Text = content.Step.Title;
        BodyText.Text = content.Step.Body;
        HintText.Text = content.Hint ?? "";
        HintText.Visibility = content.Hint is null ? Visibility.Collapsed : Visibility.Visible;
        ShowModelStatus(content.ModelStatus);
        ShowKeys(content.Step.Keys);
        ShowChoices(content.Step.Choices, content.ChoiceStates);
        ShowProgress(content);
        BackButton.IsEnabled = content.CanGoBack;
        BackButton.Visibility = content.CanGoBack ? Visibility.Visible : Visibility.Collapsed; // Only the very first card can't go back.
        NextButton.Content = content.Step.NextLabel;
        actionId = content.Step.Action?.Id;
        ActionButton.Content = content.Step.Action?.Label;
        ActionButton.Visibility = actionId is null ? Visibility.Collapsed : Visibility.Visible;
        closeLabel = content.Step.CloseLabel;
        SkipButton.Content = closeLabel ?? "Skip chapter";
        SkipButton.Visibility = closeLabel is not null || content.StepCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(StepTextRegion, $"{content.ProgressLabel}. {content.Step.Title}. {content.Step.Body}");
        Announce(StepTextRegion);
        if (!isFirstStep) CardContent.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, look.AreAnimationsOn ? ContentFade : ReducedMotionFade));
        EaseHeight();
        if (celebrate) Celebrate();
    }

    /// <summary>A hint appeared, changed or went away; the step stays.</summary>
    public void SetHint(string? hint)
    {
        HintText.Text = hint ?? "";
        HintText.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
        if (hint is not null) Announce(HintText);
        EaseHeight();
    }

    /// <summary>The speech model's status changed, or the line goes (null); the step stays.</summary>
    public void SetModelStatus(string? status)
    {
        ShowModelStatus(status);
        EaseHeight();
    }

    /// <summary>The status line, with a thin bar under it while the status carries a percentage.</summary>
    private void ShowModelStatus(string? status)
    {
        ModelStatusPanel.Visibility = status is null ? Visibility.Collapsed : Visibility.Visible;
        if (status is null) return;
        ModelStatusText.Text = status;
        Match percent = Regex.Match(status, @"(\d+)%");
        ModelProgressBar.Visibility = percent.Success ? Visibility.Visible : Visibility.Collapsed;
        if (percent.Success) ModelProgressBar.Value = double.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>The choices' second lines and enabled states changed (a CLI report came in, a setting was saved); the step stays.</summary>
    public void SetChoiceStates(IReadOnlyList<GuideChoiceState> states)
    {
        ApplyChoiceStates(states);
        EaseHeight();
    }

    /// <summary>The key caps light up while the talk shortcut is held: continuous feedback that the keys are being heard.</summary>
    public void SetKeysLit(bool isLit)
    {
        areKeysLit = isLit;
        foreach (Border keyCap in keyCaps) KeyCapVisual.SetLit(keyCap, isLit, this);
    }

    /// <summary>
    /// Puts the card at a physical-pixel top-left. The first time it materializes there from <paramref name="targetSide"/>
    /// (the side of the target it sits on); after that it glides from where it is now.
    /// </summary>
    public void MoveTo(int left, int top, GuideCardSide? targetSide)
    {
        side = targetSide;
        if (!IsPlaced)
        {
            IsPlaced = true;
            SetScreenPosition(left, top);
            Show();
            AnimateShell(isEntering: true, whenDone: null);
            return;
        }
        glideFrom = ScreenPosition;
        glideTo = (left, top);
        if (look.AreAnimationsOn)
            BeginAnimation(GlideProgressProperty, new DoubleAnimation(0, 1, CriticalSpringEase.Duration) { EasingFunction = new CriticalSpringEase() },
                HandoffBehavior.SnapshotAndReplace);
        else SetScreenPosition(left, top);
    }

    /// <summary>The same path as the entrance, reversed, then the window closes.</summary>
    public void Dismiss()
    {
        if (IsPlaced) AnimateShell(isEntering: false, whenDone: Close);
        else Close();
    }

    private void ApplyLook()
    {
        if (look.IsHighContrast)
        {
            CardShell.Background = SystemColors.WindowBrush;
            CardShell.BorderBrush = SystemColors.WindowTextBrush;
            CardShell.BorderThickness = new Thickness(2);
            CardShell.Effect = null;
            TopHighlight.Visibility = Visibility.Collapsed;
            foreach (TextBlock text in new[] { ChapterText, TitleText, BodyText, HintText, ProgressText, ModelStatusText }) text.Foreground = SystemColors.WindowTextBrush;
            (ModelProgressBar.Foreground, ModelProgressBar.Background) = (SystemColors.WindowTextBrush, SystemColors.WindowBrush);
            return;
        }
        // About 94 % opaque, so a hint of what's behind shows through; solid when Windows' transparency effects are off.
        Color surface = ((SolidColorBrush)FindResource("DS.Surface2")).Color;
        CardShell.Background = new SolidColorBrush(look.IsTransparencyOn ? Color.FromArgb(0xF0, surface.R, surface.G, surface.B) : surface);
    }

    private void ShowKeys(IReadOnlyList<string> keys)
    {
        KeysPanel.Children.Clear();
        keyCaps.Clear();
        foreach (string key in keys)
        {
            Border keyCap = KeyCapVisual.Create(key, this, fontSize: 13);
            keyCap.Margin = new Thickness(0, 0, 6, 0);
            KeyCapVisual.SetLit(keyCap, areKeysLit, this);
            keyCaps.Add(keyCap);
            KeysPanel.Children.Add(keyCap);
        }
        KeysPanel.Visibility = keys.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>One full-width button per choice: its label, and its state on a quieter second line.</summary>
    private void ShowChoices(IReadOnlyList<GuideChoice> choices, IReadOnlyList<GuideChoiceState> states)
    {
        ChoicesPanel.Children.Clear();
        choiceRows.Clear();
        foreach (GuideChoice choice in choices)
        {
            TextBlock detail = new() { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("DS.TextSecondary") };
            Button button = new()
            {
                Style = (Style)FindResource("Guide.ChoiceButton"),
                Content = new StackPanel { Children = { new TextBlock { Text = choice.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }, detail } }
            };
            AutomationProperties.SetAutomationId(button, "Guide.Choice." + choice.Id);
            button.Click += (_, _) => ChoiceRequested?.Invoke(choice.Id);
            choiceRows.Add((button, detail, choice));
            ChoicesPanel.Children.Add(button);
        }
        ApplyChoiceStates(states);
        ChoicesPanel.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Narrator reads the state with the label ("Codex, Not installed"); a greyed choice is disabled.</summary>
    private void ApplyChoiceStates(IReadOnlyList<GuideChoiceState> states)
    {
        for (int index = 0; index < choiceRows.Count; index++)
        {
            (Button button, TextBlock detail, GuideChoice choice) = choiceRows[index];
            GuideChoiceState state = index < states.Count ? states[index] : new GuideChoiceState();
            detail.Text = state.Detail ?? "";
            detail.Visibility = state.Detail is null ? Visibility.Collapsed : Visibility.Visible;
            button.IsEnabled = state.IsEnabled;
            AutomationProperties.SetName(button, state.Detail is null ? choice.Label : $"{choice.Label}, {state.Detail}");
        }
    }

    private void ShowProgress(GuideCardContent content)
    {
        ProgressDots.Children.Clear();
        for (int dotNumber = 1; dotNumber <= content.StepCount; dotNumber++)
        {
            Ellipse dot = new()
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 5, 0),
                Fill = (Brush)FindResource(dotNumber == content.StepNumber ? "DS.Accent" : dotNumber < content.StepNumber ? "DS.TextTertiary" : "DS.Surface4"),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform()
            };
            if (dotNumber == content.StepNumber) currentDot = dot;
            ProgressDots.Children.Add(dot);
        }
        ProgressText.Text = content.ProgressLabel;
        ProgressRow.Visibility = content.StepCount > 1 ? Visibility.Visible : Visibility.Collapsed; // "Step 1 of 1" says nothing.
    }

    /// <summary>A step done for real: a check mark ticks in beside the progress and the new step's dot pulses, then both settle.</summary>
    private void Celebrate()
    {
        DoubleAnimationUsingKeyFrames tick = new() { Duration = TimeSpan.FromSeconds(1.3) };
        tick.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.12))));
        tick.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.9))));
        tick.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.3))));
        SuccessTick.BeginAnimation(OpacityProperty, tick);
        if (!look.AreAnimationsOn) return;
        Pulse((ScaleTransform)SuccessTick.RenderTransform, fromScale: 0.6);
        Pulse((ScaleTransform)currentDot!.RenderTransform, fromScale: 1.8);
    }

    private static void Pulse(ScaleTransform pulse, double fromScale)
    {
        DoubleAnimation settle = new(fromScale, 1, CriticalSpringEase.Duration) { EasingFunction = new CriticalSpringEase() };
        pulse.BeginAnimation(ScaleTransform.ScaleXProperty, settle);
        pulse.BeginAnimation(ScaleTransform.ScaleYProperty, settle);
    }

    private double MeasureShellHeight()
    {
        // New text only dirties its TextBlock; without a layout pass the panels above it return the last step's cached size.
        UpdateLayout();
        CardContent.Measure(new Size(CardShell.Width - CardShell.BorderThickness.Left - CardShell.BorderThickness.Right, double.PositiveInfinity));
        return CardContent.DesiredSize.Height + CardShell.BorderThickness.Top + CardShell.BorderThickness.Bottom;
    }

    /// <summary>The material grows or shrinks to the new content instead of jumping.</summary>
    private void EaseHeight()
    {
        double height = MeasureShellHeight();
        if (look.AreAnimationsOn && !double.IsNaN(CardShell.Height))
            CardShell.BeginAnimation(HeightProperty, new DoubleAnimation(height, CriticalSpringEase.Duration) { EasingFunction = new CriticalSpringEase() },
                HandoffBehavior.SnapshotAndReplace);
        else CardShell.BeginAnimation(HeightProperty, null);
        CardShell.Height = height;
    }

    /// <summary>
    /// Entrance: fades in while scaling up from 96 % around the edge that faces the target and moving in from it. Exit: the same
    /// path back. Reduced motion: the fade alone. No animation sets a start value, so an exit can interrupt an entrance.
    /// </summary>
    private void AnimateShell(bool isEntering, Action? whenDone)
    {
        (double offsetX, double offsetY, Point origin) = side switch
        {
            GuideCardSide.Below => (0.0, -EnterOffsetDips, new Point(0.5, 0)),
            GuideCardSide.Left => (EnterOffsetDips, 0.0, new Point(1, 0.5)),
            GuideCardSide.Right => (-EnterOffsetDips, 0.0, new Point(0, 0.5)),
            _ => (0.0, EnterOffsetDips, new Point(0.5, 1)) // Above a target, or a card with no target: it rises into place.
        };
        CardShell.RenderTransformOrigin = origin;
        if (isEntering)
        {
            CardShell.Opacity = 0;
            if (look.AreAnimationsOn) (ShellScale.ScaleX, ShellScale.ScaleY, ShellOffset.X, ShellOffset.Y) = (EnterScale, EnterScale, offsetX, offsetY);
        }
        DoubleAnimation fade = new(isEntering ? 1 : 0, look.AreAnimationsOn ? CriticalSpringEase.Duration : ReducedMotionFade)
        {
            EasingFunction = look.AreAnimationsOn ? new CriticalSpringEase() : null
        };
        if (whenDone is not null) fade.Completed += (_, _) => whenDone();
        CardShell.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        if (!look.AreAnimationsOn) return;
        double scale = isEntering ? 1 : EnterScale;
        ShellScale.BeginAnimation(ScaleTransform.ScaleXProperty, Spring(scale), HandoffBehavior.SnapshotAndReplace);
        ShellScale.BeginAnimation(ScaleTransform.ScaleYProperty, Spring(scale), HandoffBehavior.SnapshotAndReplace);
        ShellOffset.BeginAnimation(TranslateTransform.XProperty, Spring(isEntering ? 0 : offsetX), HandoffBehavior.SnapshotAndReplace);
        ShellOffset.BeginAnimation(TranslateTransform.YProperty, Spring(isEntering ? 0 : offsetY), HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimation Spring(double to) => new(to, CriticalSpringEase.Duration) { EasingFunction = new CriticalSpringEase() };

    private void ApplyGlide()
    {
        double progress = (double)GetValue(GlideProgressProperty);
        SetScreenPosition((int)Math.Round(glideFrom.Left + (glideTo.Left - glideFrom.Left) * progress),
            (int)Math.Round(glideFrom.Top + (glideTo.Top - glideFrom.Top) * progress));
    }

    /// <summary>Physical pixels, like the companion panel: WPF's Left/Top are DIPs of whichever monitor the window is on.</summary>
    private void SetScreenPosition(int left, int top)
    {
        SetWindowPos(new WindowInteropHelper(this).EnsureHandle(), HwndTopmost, left, top, 0, 0, SwpNoSize | SwpNoActivate);
        ScreenPosition = (left, top);
    }

    /// <summary>Tells Narrator the region changed. A panel has no automation peer of its own, so it gets a plain one.</summary>
    private static void Announce(FrameworkElement liveRegion) =>
        (UIElementAutomationPeer.CreatePeerForElement(liveRegion) ?? new FrameworkElementAutomationPeer(liveRegion)).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GwlExStyle, GetWindowLong(handle, GwlExStyle) | WsExNoActivate | WsExToolWindow);
        Overlay.CaptureExclusion.Register(this, "guide card");
    }

    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr handle, int index, int newLong);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
