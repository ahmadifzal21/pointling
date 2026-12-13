using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Clicky.Windows.Guide;
using System.Windows.Shapes;

namespace Clicky.Windows.Tests;

/// <summary>The guide card on a real STA dispatcher: its text, buttons, key caps, looks and motion. Shown far off any real screen.</summary>
public sealed class GuideCardWindowTests
{
    private static readonly GuideCardLook Animated = new(AreAnimationsOn: true, IsHighContrast: false, IsTransparencyOn: true);
    private static readonly GuideCardLook ReducedMotion = new(AreAnimationsOn: false, IsHighContrast: false, IsTransparencyOn: true);

    private static readonly GuideStep HoldStep = new("1.1", "Hold to talk", "Hold Ctrl + Alt, ask, then let go.") { Keys = ["Ctrl", "Alt"] };

    private static GuideCardContent Content(GuideStep step, int stepNumber = 2, int stepCount = 3, bool canGoBack = true, string? hint = null) =>
        new("Talk to Pointling", step, hint, stepNumber, stepCount, canGoBack);

    [Fact]
    public void AStep_FillsTheCard_AndNamesItsLiveRegion() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        card.ShowStep(Content(HoldStep, canGoBack: false), celebrate: false);

        Assert.Equal(("Talk to Pointling", "Hold to talk", "Hold Ctrl + Alt, ask, then let go."), (card.ChapterText.Text, card.TitleText.Text, card.BodyText.Text));
        Assert.Equal("Step 2 of 3", card.ProgressText.Text);
        Assert.Equal(3, card.ProgressDots.Children.Count);
        Assert.Equal(["Ctrl", "Alt"], card.KeyCaps.Select(keyCap => ((TextBlock)keyCap.Child).Text));
        Assert.Equal(Visibility.Visible, card.KeysPanel.Visibility);
        Assert.False(card.BackButton.IsEnabled);
        Assert.Equal(Visibility.Collapsed, card.BackButton.Visibility); // Only the very first card can't go back, so it shows no Back.
        Assert.Equal(Visibility.Visible, card.ProgressRow.Visibility);
        Assert.Equal(("Next", "Skip chapter", Visibility.Visible), (card.NextButton.Content, card.SkipButton.Content, card.SkipButton.Visibility));
        Assert.Equal(Visibility.Collapsed, card.HintText.Visibility);
        Assert.Equal("Step 2 of 3. Hold to talk. Hold Ctrl + Alt, ask, then let go.", AutomationProperties.GetName(card.StepTextRegion));
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(card.StepTextRegion));
        Assert.Equal("Guide.Next", AutomationProperties.GetAutomationId(card.NextButton));
        Assert.True(card.CardSize.Height > 100);
        Assert.Equal(new Thickness(24), card.ShadowMargin);

        card.ShowStep(Content(HoldStep, stepNumber: 1, stepCount: 1, canGoBack: true), celebrate: false);
        Assert.Equal(Visibility.Visible, card.BackButton.Visibility);
        Assert.Equal(Visibility.Collapsed, card.ProgressRow.Visibility); // "Step 1 of 1" says nothing.
        card.Close();
    });

    [Fact]
    public void ALongerStepAfterAShortOne_MeasuresItsOwnText_NotTheLastStepsText() => StaTestThread.Run(() =>
    {
        GuideStep longStep = new("1.4", "Prefer typing?", string.Join(" ", Enumerable.Repeat("Right-click the tray icon and pick Ask about my screen.", 6)));
        GuideCardWindow fresh = new(ReducedMotion);
        fresh.ShowStep(Content(longStep), celebrate: false);
        double expected = fresh.CardSize.Height;
        fresh.Close();

        GuideCardWindow card = new(ReducedMotion);
        card.ShowStep(Content(new GuideStep("1.3", "Short", "One line.")), celebrate: false);
        double shortHeight = card.CardSize.Height;
        card.ShowStep(Content(longStep), celebrate: false);

        Assert.True(card.CardSize.Height > shortHeight);
        Assert.Equal(expected, card.CardSize.Height, 1.0); // Was the short step's height, so the buttons hung below the card.
        Assert.Equal(expected, card.CardShell.Height, 1.0);
        card.Close();
    });

    [Fact]
    public void TheButtons_AskTheRunner_AndTheLaunchersLaterButtonCloses() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        List<string> requests = [];
        card.BackRequested += () => requests.Add("back");
        card.NextRequested += () => requests.Add("next");
        card.SkipRequested += () => requests.Add("skip");
        card.CloseRequested += () => requests.Add("close");
        card.ShowStep(Content(HoldStep), celebrate: false);
        foreach (Button button in new[] { card.BackButton, card.NextButton, card.SkipButton, card.CloseButton }) Click(button);

        card.ShowStep(Content(new GuideStep("0.1", "Pointling is in your tray", "Click it.") { NextLabel = "Show me around", CloseLabel = "Later" }, 1, 1), celebrate: false);
        Assert.Equal(("Show me around", "Later", Visibility.Visible), (card.NextButton.Content, card.SkipButton.Content, card.SkipButton.Visibility));
        Assert.Equal(Visibility.Collapsed, card.KeysPanel.Visibility);
        Click(card.SkipButton);
        Assert.Equal(["back", "next", "skip", "close", "close"], requests);

        card.ShowStep(Content(new GuideStep("x", "One step", "Only one."), 1, 1), celebrate: false);
        Assert.Equal(Visibility.Collapsed, card.SkipButton.Visibility); // Skipping a one-step chapter is just Next.
        card.Close();

        GuideCardWindow unwired = new(Animated);
        unwired.InitializeComponent(); // Runs once: a second call changes nothing.
        unwired.ShowStep(Content(HoldStep), celebrate: false);
        foreach (Button button in new[] { unwired.BackButton, unwired.NextButton, unwired.SkipButton, unwired.CloseButton }) Click(button);
        unwired.ShowStep(Content(HoldStep with { CloseLabel = "Later" }), celebrate: false);
        Click(unwired.SkipButton);
        unwired.Close();
    });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void AStepsAction_ShowsAboveTheButtons_FitsTheCard_AndAsksForItsId() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        List<string> actions = [];
        card.ActionRequested += actions.Add;
        card.ShowStep(Content(HoldStep), celebrate: false);
        Assert.Equal(Visibility.Collapsed, card.ActionButton.Visibility);
        Assert.Equal("Guide.Action", AutomationProperties.GetAutomationId(card.ActionButton));

        card.ShowStep(Content(HoldStep with { Action = new GuideAction("Open Notepad", GuideActionIds.OpenNotepad) }), celebrate: false);
        Assert.Equal((Visibility.Visible, "Open Notepad"), (card.ActionButton.Visibility, card.ActionButton.Content));
        card.MoveTo(-30000, -30000);
        card.UpdateLayout();
        // On its own line above Back, Skip chapter and Next, so none of them is squeezed.
        foreach (Button button in new[] { card.BackButton, card.SkipButton, card.ActionButton, card.NextButton })
            Assert.True(button.RenderSize.Width + button.Margin.Left + button.Margin.Right >= button.DesiredSize.Width - 0.5, $"{button.Content} is squeezed.");
        Assert.True(card.ActionButton.TranslatePoint(new Point(), card.NextButton).Y < 0, "The action sits above the buttons.");
        Click(card.ActionButton);
        Assert.Equal([GuideActionIds.OpenNotepad], actions);

        card.ShowStep(Content(HoldStep), celebrate: false);
        Assert.Equal(Visibility.Collapsed, card.ActionButton.Visibility);
        card.Close();

        GuideCardWindow unwired = new(Animated);
        unwired.ShowStep(Content(HoldStep with { Action = new GuideAction("Install", GuideActionIds.InstallClaude) }), celebrate: false);
        Click(unwired.ActionButton); // Nobody listening: nothing happens.
        unwired.Close();
    });

    [Fact]
    public void AStepsChoices_AreFullWidthRows_WithTheirStateAndAGreyedOne_AndFitBesideTheButtons() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        List<string> chosen = [];
        card.ChoiceRequested += chosen.Add;
        GuideStep pick = new("5.8", "Pick a backup (optional)", "If your main AI fails, Pointling asks this one instead.")
        {
            Choices = [new("claude", "Claude Code"), new("codex", "Codex"), new("api", "API key"), new("none", "No backup")],
            Action = new GuideAction("Open Settings", GuideActionIds.OpenApiSettings)
        };
        card.ShowStep(Content(pick, hint: "A hint.") with { ChoiceStates = [new("Main", IsEnabled: false), new("Not installed"), new()] }, celebrate: false);

        Assert.Equal(["Guide.Choice.claude", "Guide.Choice.codex", "Guide.Choice.api", "Guide.Choice.none"], card.ChoiceButtons.Select(AutomationProperties.GetAutomationId));
        Assert.Equal(["Claude Code, Main", "Codex, Not installed", "API key", "No backup"], card.ChoiceButtons.Select(AutomationProperties.GetName));
        Assert.Equal([false, true, true, true], card.ChoiceButtons.Select(button => button.IsEnabled)); // A missing state is a plain choice.
        Assert.Equal(Visibility.Visible, card.ChoicesPanel.Visibility);
        card.MoveTo(-30000, -30000);
        card.UpdateLayout();
        foreach (Button button in card.ChoiceButtons.Concat([card.BackButton, card.SkipButton, card.ActionButton, card.NextButton]))
            Assert.True(button.RenderSize.Width + button.Margin.Left + button.Margin.Right >= button.DesiredSize.Width - 0.5, $"{AutomationProperties.GetName(button)} is squeezed.");
        Assert.All(card.ChoiceButtons, button => Assert.True(button.ActualWidth >= 290, "A choice spans the card."));
        Assert.True(card.ChoiceButtons[^1].TranslatePoint(new Point(), card.NextButton).Y < 0, "The choices sit above the buttons.");

        card.ChoiceButtons[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(["codex"], chosen);
        card.SetChoiceStates([new("Main", IsEnabled: false), new("Ready"), new("Set up"), new()]);
        Assert.Equal("Codex, Ready", AutomationProperties.GetName(card.ChoiceButtons[1]));

        card.ShowStep(Content(HoldStep), celebrate: false);
        Assert.Equal(Visibility.Collapsed, card.ChoicesPanel.Visibility);
        Assert.Empty(card.ChoiceButtons);
        card.Close();

        GuideCardWindow unwired = new(Animated);
        unwired.ShowStep(Content(pick), celebrate: false);
        unwired.ChoiceButtons[0].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); // Nobody listening: nothing happens.
        unwired.Close();
    });

    [Fact]
    public void AHint_ShowsAndGoes_AndTheKeyCapsLightWhileTheShortcutIsHeld() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        card.ShowStep(Content(HoldStep, hint: "Keep holding while you talk."), celebrate: false);
        Assert.Equal((Visibility.Visible, "Keep holding while you talk."), (card.HintText.Visibility, card.HintText.Text));
        card.SetHint(null);
        Assert.Equal(Visibility.Collapsed, card.HintText.Visibility);
        card.SetHint("Didn't hear that.");
        Assert.Equal((Visibility.Visible, "Didn't hear that."), (card.HintText.Visibility, card.HintText.Text));

        Brush accent = (Brush)card.FindResource("DS.Accent");
        card.SetKeysLit(true);
        Assert.All(card.KeyCaps, keyCap => Assert.Same(accent, keyCap.Background));
        card.ShowStep(Content(HoldStep with { Id = "1.3" }), celebrate: false);
        Assert.All(card.KeyCaps, keyCap => Assert.Same(accent, keyCap.Background)); // Still held as the step changes.
        card.SetKeysLit(false);
        Assert.All(card.KeyCaps, keyCap => Assert.NotSame(accent, keyCap.Background));
        card.Close();
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStepDoneForReal_TicksAndPulses_OnlyFadingWithReducedMotion(bool areAnimationsOn) => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(areAnimationsOn ? Animated : ReducedMotion);
        card.ShowStep(Content(HoldStep), celebrate: false);
        Assert.False(card.SuccessTick.HasAnimatedProperties);
        card.ShowStep(Content(HoldStep with { Id = "1.2" }, stepNumber: 3), celebrate: true);
        Assert.True(card.SuccessTick.HasAnimatedProperties);
        Assert.Equal(areAnimationsOn, ((ScaleTransform)card.SuccessTick.RenderTransform).HasAnimatedProperties);
        Assert.Equal(areAnimationsOn, ((Shape)card.ProgressDots.Children[2]).RenderTransform.HasAnimatedProperties);
        Assert.True(card.CardContent.HasAnimatedProperties); // The text cross-fades either way.
        Assert.Equal(areAnimationsOn, card.CardShell.HasAnimatedProperties); // Its height eases only with animations on.
        card.Close();
    });

    [Fact]
    public void TheMaterial_FollowsHighContrastAndTransparencyEffects() => StaTestThread.Run(() =>
    {
        GuideCardWindow translucent = new(Animated);
        Assert.Equal(0xF0, ((SolidColorBrush)translucent.CardShell.Background).Color.A);
        Assert.NotNull(translucent.CardShell.Effect);

        GuideCardWindow solid = new(Animated with { IsTransparencyOn = false });
        Assert.Equal(0xFF, ((SolidColorBrush)solid.CardShell.Background).Color.A);

        GuideCardWindow highContrast = new(Animated with { IsHighContrast = true });
        Assert.Same(SystemColors.WindowBrush, highContrast.CardShell.Background);
        Assert.Same(SystemColors.WindowTextBrush, highContrast.TitleText.Foreground);
        Assert.Same(SystemColors.WindowTextBrush, highContrast.ModelStatusText.Foreground);
        Assert.Equal((SystemColors.WindowTextBrush, SystemColors.WindowBrush), (highContrast.ModelProgressBar.Foreground, highContrast.ModelProgressBar.Background));
        Assert.Null(highContrast.CardShell.Effect);
        Assert.Equal(Visibility.Collapsed, highContrast.TopHighlight.Visibility);
        foreach (Window card in new Window[] { translucent, solid, highContrast }) card.Close();
    });

    [Fact]
    public void TheCard_RisesIntoPlace_ThenGlidesFromWhereItIs_AndIsAnOrdinaryWindowAClickBringsForward() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        card.ShowStep(Content(HoldStep), celebrate: false);
        Assert.False(card.IsPlaced);

        card.MoveTo(-30000, -30000);
        Assert.True(card.IsPlaced && card.IsVisible);
        Assert.False(card.Topmost); // The tray flyout and menu open in front of it.
        Assert.Equal(0, GuideUiTestKit.GetWindowLong(new System.Windows.Interop.WindowInteropHelper(card).Handle, -20) & 0x08000000); // Clicking activates it.
        Assert.Equal((-30000, -30000), card.ScreenPosition);
        Assert.True(card.CardShell.HasAnimatedProperties);
        card.MoveTo(-29800, -29900);
        Assert.True(GuideUiTestKit.PumpUntil(() => card.ScreenPosition == (-29800, -29900)));
        card.Close();
    });

    [Fact]
    public void WithAnimationsOff_TheCardJumpsAndOnlyFades() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(ReducedMotion);
        card.ShowStep(Content(HoldStep), celebrate: false);
        card.MoveTo(-30000, -30000);
        Assert.False(card.ShellScale.HasAnimatedProperties);
        card.MoveTo(-29000, -29500);
        Assert.Equal((-29000, -29500), card.ScreenPosition);
        bool closed = false;
        card.Closed += (_, _) => closed = true;
        card.Dismiss();
        Assert.True(GuideUiTestKit.PumpUntil(() => closed));
    });

    [Fact]
    public void Dismiss_ReversesTheEntrance_ThenCloses_AndAnUnplacedCardClosesAtOnce() => StaTestThread.Run(() =>
    {
        GuideCardWindow card = new(Animated);
        card.ShowStep(Content(HoldStep), celebrate: false);
        card.MoveTo(-30000, -30000);
        bool closed = false;
        card.Closed += (_, _) => closed = true;
        card.Dismiss();
        Assert.False(closed);
        Assert.True(card.ShellScale.HasAnimatedProperties);
        Assert.True(GuideUiTestKit.PumpUntil(() => closed));

        GuideCardWindow neverPlaced = new(Animated);
        bool neverPlacedClosed = false;
        neverPlaced.Closed += (_, _) => neverPlacedClosed = true;
        neverPlaced.Dismiss();
        Assert.True(neverPlacedClosed);
    });
}

internal static class GuideUiTestKit
{
    /// <summary>Pumps the dispatcher (animations and timers run) until the condition holds; false after 5 s.</summary>
    public static bool PumpUntil(Func<bool> condition)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5)) return false;
            DispatcherFrame frame = new();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
        return true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] internal static extern int GetWindowLong(IntPtr handle, int index);
}
