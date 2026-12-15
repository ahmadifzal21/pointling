using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Clicky.Windows.Overlay;
using Xunit;

namespace Clicky.Windows.Tests;

public sealed class TypedQuestionWindowTests
{
    private static void WithWindow(Action<TypedQuestionWindow> test, bool animatesMotion = true, bool transparencyEffectsOn = true,
        bool highContrast = false) => StaTestThread.Run(() =>
    {
        TrayCompanionPanelWindowCoverageTests.DesignSystemApplication.EnsureStarted();
        TypedQuestionWindow window = new(animatesMotion, transparencyEffectsOn, highContrast);
        window.Show();
        StaTestThread.DrainDispatcher();
        try { test(window); }
        finally { if (window.IsVisible) window.Close(); }
    });

    private static void PumpUntil(Func<bool> condition)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && stopwatch.Elapsed < TimeSpan.FromSeconds(3))
        {
            DispatcherFrame frame = new();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static double CardScale(TypedQuestionWindow window) => ((ScaleTransform)window.Card.RenderTransform).ScaleX;

    private static void AssertClosesWith(TypedQuestionWindow window, string question)
    {
        Assert.Equal(question, window.Question);
        PumpUntil(() => !window.IsVisible);
        Assert.False(window.IsVisible);
    }

    [Fact]
    public void Opens_FocusedOnANamedEmptyBox_WithThePlaceholderAndHint_AndMaterializes() => WithWindow(window =>
    {
        Assert.Same(window.QuestionBox, FocusManager.GetFocusedElement(window));
        Assert.Equal(0x11u, OverlayCaptureExclusionTests.ReadAffinity(window)); // A question typed during a call stays out of the share.
        Assert.True(window.QuestionBox.AcceptsReturn);
        Assert.Equal("Your question", AutomationProperties.GetName(window.QuestionBox));
        Assert.Equal("Shift + Enter to send · Enter for a new line", AutomationProperties.GetHelpText(window.QuestionBox));
        Assert.Equal(Visibility.Visible, window.PlaceholderText.Visibility);
        Assert.False(window.SendButton.IsEnabled);
        Assert.Equal(WindowStartupLocation.CenterScreen, window.WindowStartupLocation);
        Assert.Equal(0xF0, ((SolidColorBrush)window.Card.Background).Color.A); // Translucent with transparency effects on.
        Assert.IsType<DropShadowEffect>(window.Card.Effect);

        PumpUntil(() => window.Card.Opacity == 1 && CardScale(window) == 1);
        Assert.Equal(1, window.Card.Opacity);
        Assert.Equal(1, CardScale(window));
    });

    [Fact]
    public void Typing_HidesThePlaceholder_AndOnlyRealTextEnablesSend() => WithWindow(window =>
    {
        window.QuestionBox.Text = "  ";
        Assert.Equal(Visibility.Collapsed, window.PlaceholderText.Visibility);
        Assert.False(window.SendButton.IsEnabled);

        window.QuestionBox.Text = "where";
        Assert.True(window.SendButton.IsEnabled);
    });

    [Fact]
    public void PlainEnter_IsLeftToTheBox_ForANewLine() => WithWindow(window =>
    {
        window.QuestionBox.Text = "where is";
        Assert.False(window.HandleKey(Key.Enter, ModifierKeys.None));
        Assert.False(window.HandleKey(Key.Enter, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(window.HandleKey(Key.A, ModifierKeys.Shift));
        Assert.True(window.IsVisible);
        Assert.Equal("", window.Question);
    });

    [Fact]
    public void ShiftEnter_SendsTheTrimmedQuestion_WithAnAccentPulse_ButNotABlankOne() => WithWindow(window =>
    {
        window.QuestionBox.Text = "  \n ";
        Assert.True(window.HandleKey(Key.Enter, ModifierKeys.Shift)); // Handled: no new line either.
        Assert.True(window.IsVisible);
        Assert.Equal("", window.Question);

        window.QuestionBox.Text = "  where is\nthe save button  ";
        Assert.True(window.HandleKey(Key.Enter, ModifierKeys.Shift));
        Assert.IsType<DropShadowEffect>(window.SendButton.Effect);
        AssertClosesWith(window, "where is\nthe save button");
    });

    [Fact]
    public void SendButton_Sends_ButNotABlankQuestion() => WithWindow(window =>
    {
        Click(window.SendButton);
        StaTestThread.DrainDispatcher();
        Assert.True(window.IsVisible);

        window.QuestionBox.Text = "what's this";
        Click(window.SendButton);
        AssertClosesWith(window, "what's this");
    });

    [Fact]
    public void Escape_Cancels_AndTheFirstDismissalWins() => WithWindow(window =>
    {
        window.QuestionBox.Text = "half a question";
        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });
        Assert.True(window.HandleKey(Key.Enter, ModifierKeys.Shift)); // Too late: it is already leaving.
        AssertClosesWith(window, "");
    });

    [Fact]
    public void CancelButton_CancelsWithNoQuestion() => WithWindow(window =>
    {
        window.QuestionBox.Text = "half a question";
        Click(window.CancelButton);
        AssertClosesWith(window, "");
    });

    [Fact]
    public void WithoutAnimationOrTransparencyEffects_ItOnlyFades_OnASolidCard() => WithWindow(window =>
    {
        Assert.Equal(1, CardScale(window)); // No scale, from the first frame.
        Assert.Equal(0xFF, ((SolidColorBrush)window.Card.Background).Color.A);

        window.QuestionBox.Text = "where";
        Click(window.SendButton);
        Assert.Null(window.SendButton.Effect); // No pulse either.
        Assert.Equal(1, CardScale(window));
        AssertClosesWith(window, "where");
    }, animatesMotion: false, transparencyEffectsOn: false);

    [Fact]
    public void HighContrast_UsesSystemColoursAndADefinedBorder() => WithWindow(window =>
    {
        Assert.Same(SystemColors.WindowBrush, window.Card.Background);
        Assert.Same(SystemColors.WindowTextBrush, window.Card.BorderBrush);
        Assert.Equal(new Thickness(1), window.Card.BorderThickness);
        Assert.Null(window.Card.Effect);
        Assert.Same(SystemColors.HighlightBrush, window.SendButton.Background);
        Assert.Same(SystemColors.HighlightTextBrush, window.SendButton.Foreground);
    }, highContrast: true);
}
