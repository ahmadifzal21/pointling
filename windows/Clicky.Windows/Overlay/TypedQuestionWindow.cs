using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Clicky.Windows.Overlay;

/// <summary>
/// The tray's "Ask about my screen…" box: a floating card with a multi-line question, sent with Shift+Enter or Send (Enter
/// starts a new line, the owner's choice). Esc or Cancel asks nothing. Opens focused, centred on the monitor with the mouse.
/// </summary>
internal sealed class TypedQuestionWindow : Window
{
    internal const string Hint = "Shift + Enter to send · Enter for a new line";
    internal const string Placeholder = "Ask about anything on your screen…";
    private const double BoxLineHeight = 20; // 14 px text at about 1.45x.
    private static readonly Duration MotionDuration = Guide.CriticalSpringEase.Duration;
    private static readonly Duration FadeOnlyDuration = TimeSpan.FromMilliseconds(150);
    private static IEasingFunction SettleEase => new Guide.CriticalSpringEase(); // The guide card's spring: no overshoot.

    internal readonly TextBox QuestionBox;
    internal readonly TextBlock PlaceholderText;
    internal readonly Button SendButton;
    internal readonly Button CancelButton;
    internal readonly Border Card;
    private readonly ScaleTransform cardScale = new(0.97, 0.97);
    private readonly bool animatesMotion;
    private bool isDismissing;

    /// <summary>The sent question, trimmed; empty when the box was cancelled or closed.</summary>
    public string Question { get; private set; } = "";

    /// <summary>Asks and waits for the user; the question, or "" when they cancelled.</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads the real Windows settings, opens a real modal window and waits for the user; the window itself is tested.")]
    public static string Ask()
    {
        bool transparencyEffectsOn = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) is not 0;
        TypedQuestionWindow window = new(SystemParameters.ClientAreaAnimation, transparencyEffectsOn, SystemParameters.HighContrast);
        window.ShowDialog();
        return window.Question;
    }

    /// <param name="animatesMotion">Windows' "Animation effects": off leaves only opacity fades.</param>
    /// <param name="transparencyEffectsOn">Windows' "Transparency effects": off makes the card solid.</param>
    /// <param name="highContrast">A high-contrast theme: system colours and a defined border instead of Clicky's palette.</param>
    internal TypedQuestionWindow(bool animatesMotion, bool transparencyEffectsOn, bool highContrast)
    {
        this.animatesMotion = animatesMotion;
        Brush Pick(string designKey, Brush systemBrush) => highContrast ? systemBrush : Brush(designKey);
        Brush focusRing = Pick("DS.AccentText", SystemColors.HighlightBrush);

        Title = "Ask Pointling about your screen";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true; // Opened from the tray: it must not land behind the app the question is about.
        Width = 460 + 2 * 24;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; // WPF centres on the monitor with the mouse.
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Brush text = Pick("DS.TextPrimary", SystemColors.WindowTextBrush);
        Foreground = text;
        AutomationProperties.SetAutomationId(this, "TypedQuestionWindow");

        StackPanel body = new() { Margin = new Thickness(20) };
        body.Children.Add(new TextBlock
        {
            Text = "Ask Pointling", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8),
            Foreground = Pick("DS.TextSecondary", SystemColors.WindowTextBrush)
        });

        QuestionBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Padding = new Thickness(8),
            MinHeight = 3 * BoxLineHeight + 16,
            MaxHeight = 6 * BoxLineHeight + 16, // Grows to six lines, then scrolls.
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = text,
            CaretBrush = text,
            FocusVisualStyle = null
        };
        TextBlock.SetLineHeight(QuestionBox, BoxLineHeight);
        AutomationProperties.SetAutomationId(QuestionBox, "TypedQuestion.Question");
        AutomationProperties.SetName(QuestionBox, "Your question");
        AutomationProperties.SetHelpText(QuestionBox, Hint);
        PlaceholderText = new TextBlock
        {
            Text = Placeholder, FontSize = 14, Margin = new Thickness(10, 8, 10, 8), IsHitTestVisible = false,
            Foreground = Pick("DS.TextTertiary", SystemColors.GrayTextBrush)
        };
        Grid boxLayers = new();
        boxLayers.Children.Add(QuestionBox);
        boxLayers.Children.Add(PlaceholderText);
        // No resting border on Clicky's palette (a defined one in high contrast); the accent ring shows where the keyboard is.
        Style boxFrameStyle = new(typeof(Border));
        boxFrameStyle.Setters.Add(new Setter(Border.BorderBrushProperty, highContrast ? SystemColors.WindowTextBrush : Brushes.Transparent));
        Trigger focusedTrigger = new() { Property = IsKeyboardFocusWithinProperty, Value = true };
        focusedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, focusRing));
        boxFrameStyle.Triggers.Add(focusedTrigger);
        body.Children.Add(new Border
        {
            Style = boxFrameStyle, Background = Pick("DS.Surface3", SystemColors.WindowBrush), BorderThickness = new Thickness(1.5),
            CornerRadius = (CornerRadius)Application.Current.FindResource("DS.CornerRadius.Medium"), Child = boxLayers
        });

        // [Shift] + [Enter] to send · [Enter] for a new line, as key caps; read out as the plain sentence.
        Brush hintText = Pick("DS.TextSecondary", SystemColors.WindowTextBrush);
        WrapPanel hintRow = new() { Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(hintRow, Hint);
        foreach (string part in new[] { "[Shift]", " + ", "[Enter]", " to send · ", "[Enter]", " for a new line" })
        {
            hintRow.Children.Add(part.StartsWith('[')
                ? new Border
                {
                    Background = Pick("DS.Surface3", SystemColors.WindowBrush), BorderBrush = Pick("DS.BorderSubtle", SystemColors.WindowTextBrush),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 0, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = part[1..^1], FontSize = 11, Foreground = Pick("DS.TextSecondary", SystemColors.WindowTextBrush) }
                }
                : new TextBlock { Text = part, FontSize = 12, Foreground = hintText, VerticalAlignment = VerticalAlignment.Center });
        }
        body.Children.Add(hintRow);

        CancelButton = CardButton("Cancel", "TypedQuestion.Cancel", Brushes.Transparent, Pick("DS.TextSecondary", SystemColors.WindowTextBrush), focusRing);
        CancelButton.Click += (_, _) => Dismiss("");
        SendButton = CardButton("Send", "TypedQuestion.Send", Pick("DS.Accent", SystemColors.HighlightBrush),
            highContrast ? SystemColors.HighlightTextBrush : Brushes.White, focusRing);
        SendButton.FontWeight = FontWeights.SemiBold;
        SendButton.Click += (_, _) => Send();
        DockPanel buttonRow = new() { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
        DockPanel.SetDock(CancelButton, Dock.Left);
        DockPanel.SetDock(SendButton, Dock.Right);
        buttonRow.Children.Add(CancelButton);
        buttonRow.Children.Add(SendButton);
        body.Children.Add(buttonRow);

        // A floating surface: about 94% opaque (solid without transparency effects), light catching its top edge, a deep shadow.
        Color surface = ((SolidColorBrush)Brush("DS.Surface2")).Color;
        Card = new Border
        {
            Margin = new Thickness(24), // Room for the shadow.
            Child = body,
            CornerRadius = (CornerRadius)Application.Current.FindResource("DS.CornerRadius.Panel"),
            Background = highContrast ? SystemColors.WindowBrush
                : new SolidColorBrush(transparencyEffectsOn ? Color.FromArgb(0xF0, surface.R, surface.G, surface.B) : surface),
            BorderBrush = highContrast ? SystemColors.WindowTextBrush : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderThickness = highContrast ? new Thickness(1) : new Thickness(0, 1, 0, 0),
            Effect = highContrast ? null : new DropShadowEffect { Color = Colors.Black, Opacity = 0.45, BlurRadius = 28, ShadowDepth = 8, Direction = 270 },
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = cardScale,
            Opacity = 0
        };
        Content = Card;

        QuestionBox.TextChanged += (_, _) => ShowTextState();
        ShowTextState();
        PreviewKeyDown += (_, keyEvent) => keyEvent.Handled = HandleKey(keyEvent.Key, Keyboard.Modifiers);
        Loaded += (_, _) =>
        {
            QuestionBox.Focus();
            Animate(1, 1, (_, _) => { }); // Nothing follows the entrance.
        };
    }

    // Out of screen shares like Pointling's other windows: a question typed during a call stays the user's.
    protected override void OnSourceInitialized(EventArgs eventArgs)
    {
        base.OnSourceInitialized(eventArgs);
        CaptureExclusion.Register(this, "question box");
    }

    /// <summary>Shift+Enter sends and Esc cancels; anything else (plain Enter too) is left to the focused control.</summary>
    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        if (key == Key.Escape) Dismiss("");
        else if (key == Key.Enter && modifiers == ModifierKeys.Shift) Send();
        else return false;
        return true;
    }

    private void ShowTextState()
    {
        PlaceholderText.Visibility = QuestionBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = !string.IsNullOrWhiteSpace(QuestionBox.Text);
    }

    /// <summary>Closes with the trimmed question; a blank one does nothing.</summary>
    private void Send()
    {
        string question = QuestionBox.Text.Trim();
        if (question.Length > 0) Dismiss(question);
    }

    /// <summary>Leaves the way it came (the first of Send, Cancel or Esc wins), then closes.</summary>
    private void Dismiss(string question)
    {
        if (isDismissing) return;
        isDismissing = true;
        Question = question;
        if (question.Length > 0 && animatesMotion)
        {
            DropShadowEffect pulse = new() { Color = ((SolidColorBrush)SendButton.Background).Color, ShadowDepth = 0, BlurRadius = 0, Opacity = 0.9 };
            SendButton.Effect = pulse;
            pulse.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(18, TimeSpan.FromMilliseconds(110)) { AutoReverse = true });
        }
        Animate(0, 0.97, (_, _) => Close());
    }

    /// <summary>Materializes (opacity and scale together) from wherever the card is now; opacity only without animation effects.</summary>
    private void Animate(double opacity, double scale, EventHandler completed)
    {
        DoubleAnimation fade = new(opacity, animatesMotion ? MotionDuration : FadeOnlyDuration) { EasingFunction = SettleEase };
        fade.Completed += completed; // Before it starts: the running clock copies the handlers.
        if (animatesMotion)
        {
            cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, MotionDuration) { EasingFunction = SettleEase });
            cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale, MotionDuration) { EasingFunction = SettleEase });
        }
        else cardScale.ScaleX = cardScale.ScaleY = 1;
        Card.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>A rounded card button: scales to 0.97 on press (not release), dims when disabled, and rings when keyboard-focused.</summary>
    private static Button CardButton(string text, string automationId, Brush background, Brush foreground, Brush focusRing)
    {
        Button button = new()
        {
            Content = text, Template = CardButtonTemplate(), Background = background, Foreground = foreground, BorderBrush = focusRing,
            FontSize = 13, Padding = new Thickness(16, 7, 16, 7), Cursor = Cursors.Hand, FocusVisualStyle = null
        };
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, text);
        return button;
    }

    /// <summary>Parsed per button: a template belongs to the UI thread that first uses it, and tests open windows on several.</summary>
    private static ControlTemplate CardButtonTemplate() => (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="Chrome" Background="{TemplateBinding Background}" BorderBrush="Transparent" BorderThickness="1.5"
                  CornerRadius="8" Padding="{TemplateBinding Padding}" RenderTransformOrigin="0.5,0.5">
            <Border.RenderTransform><ScaleTransform x:Name="PressScale" /></Border.RenderTransform>
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Chrome" Property="Opacity" Value="0.88" /></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="Chrome" Property="BorderBrush" Value="{Binding BorderBrush, RelativeSource={RelativeSource TemplatedParent}}" />
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Trigger.EnterActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="PressScale" Storyboard.TargetProperty="ScaleX" To="0.97" Duration="0:0:0.1" />
                <DoubleAnimation Storyboard.TargetName="PressScale" Storyboard.TargetProperty="ScaleY" To="0.97" Duration="0:0:0.1" />
              </Storyboard></BeginStoryboard></Trigger.EnterActions>
              <Trigger.ExitActions><BeginStoryboard><Storyboard>
                <DoubleAnimation Storyboard.TargetName="PressScale" Storyboard.TargetProperty="ScaleX" To="1" Duration="0:0:0.1" />
                <DoubleAnimation Storyboard.TargetName="PressScale" Storyboard.TargetProperty="ScaleY" To="1" Duration="0:0:0.1" />
              </Storyboard></BeginStoryboard></Trigger.ExitActions>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False"><Setter TargetName="Chrome" Property="Opacity" Value="0.4" /></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """);

    private static Brush Brush(string resourceKey) => (Brush)Application.Current.FindResource(resourceKey);
}
