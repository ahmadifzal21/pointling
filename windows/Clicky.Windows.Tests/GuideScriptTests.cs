using Clicky.Windows.Configuration;
using Clicky.Windows.Guide;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Input;

namespace Clicky.Windows.Tests;

/// <summary>The guide's words and what finishes each written step. The copy budget follows TeachingTip and Chameleon's data.</summary>
public sealed class GuideScriptTests
{
    private static readonly ClickyConfiguration DefaultConfiguration = new();

    [Fact]
    public void EveryStep_HasAShortTitleAndBody_AndEveryChapterAName()
    {
        foreach (GuideChapterId chapter in GuideChapters.Order)
        {
            IReadOnlyList<GuideStep> steps = GuideChapters.Steps(chapter, DefaultConfiguration);
            foreach (GuideStep step in steps.Append(WelcomeChapter.AllSet(DefaultConfiguration)))
            {
                Assert.True(WordCount(step.Title) <= 5, $"{step.Id}'s title has more than 5 words: {step.Title}");
                Assert.True(WordCount(step.Body) <= 26, $"{step.Id}'s body has more than 26 words: {step.Body}");
            }
            Assert.Equal(steps.Count, steps.Select(step => step.Id).Distinct().Count());
            // Nothing probed yet: Pick your AI is followed by both its install and sign-in steps, the most that show.
            GuideContext worstCase = new(DefaultConfiguration, null);
            Assert.True(steps.Count(step => step.ShowWhen(worstCase)) <= 7, $"{chapter} shows more than seven steps.");
            Assert.NotEmpty(GuideChapters.Name(chapter));
        }
    }

    private static int WordCount(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    [Fact]
    public void KeyNames_FollowTheConfiguredTalkShortcut_AndABadOneFallsBackToCtrlAlt()
    {
        Assert.Equal(["Ctrl", "Alt"], GuideChapters.TalkKeys(DefaultConfiguration));
        ClickyConfiguration custom = new() { PushToTalkShortcut = "ctrl+shift+space" };
        GuideStep hold = TalkChapter.Steps(custom)[0];
        Assert.Equal(["Ctrl", "Shift", "Space"], hold.Keys);
        Assert.Contains("Hold Ctrl + Shift + Space,", hold.Body);
        Assert.Equal(["Ctrl", "Alt"], GuideChapters.TalkKeys(new ClickyConfiguration { PushToTalkShortcut = "nonsense" }));
    }

    [Fact]
    public void TheLauncher_PointsAtTheTray_AndIsDoneWhenTheTrayIconIsClicked()
    {
        GuideStep launcher = Assert.Single(WelcomeChapter.Steps(DefaultConfiguration));
        Assert.Equal(GuideTarget.TrayIcon, launcher.Target);
        Assert.Equal(("Show me around", "Later"), (launcher.NextLabel, launcher.CloseLabel));
        Assert.True(launcher.IsDone(new GuideSignal.TrayClicked(10, 10)));
        Assert.False(launcher.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("Done", WelcomeChapter.AllSet(DefaultConfiguration).NextLabel);
    }

    [Fact]
    public void HoldToTalk_IsDoneWhenPointlingAnswersOrPoints_AndASignInProblemDivertsToSetUp()
    {
        GuideStep hold = TalkChapter.Steps(DefaultConfiguration)[0];
        Assert.Equal([TalkChapter.HoldToTalkStepId, "1.3", "1.4"], TalkChapter.Steps(DefaultConfiguration).Select(step => step.Id));
        Assert.Equal((TalkChapter.HoldToTalkStepId, "Hold to talk"), (hold.Id, hold.Title));
        Assert.Equal("Hold Ctrl + Alt, ask \"What's on my screen?\", then let go. Pointling answers out loud and points at what it means.", hold.Body);
        Assert.True(hold.IsDone(new GuideSignal.PointerLanded()));
        Assert.True(hold.IsDone(new GuideSignal.TurnEnded(Answered: true)));
        Assert.False(hold.IsDone(new GuideSignal.TurnEnded(Answered: false)));
        Assert.False(hold.IsDone(new GuideSignal.TranscriptReady("What's on my screen?")));
        Assert.False(hold.IsDone(new GuideSignal.ReplyReady()));

        const string notLoggedIn = "Pointling couldn't answer: Codex is not logged in or its login has expired.";
        const string notFound = "Pointling couldn't answer: Claude Code was not found at 'claude'.";
        Assert.Equal(GuideChapterId.SetUp, hold.DivertTo(new GuideSignal.TurnFailed(notLoggedIn)));
        Assert.Equal(GuideChapterId.SetUp, hold.DivertTo(new GuideSignal.TurnFailed(notFound)));
        Assert.Null(hold.DivertTo(new GuideSignal.TurnFailed("Pointling couldn't answer: timed out")));
        Assert.Null(hold.DivertTo(new GuideSignal.ReplyReady()));

        GuideSignal.GestureAction stopAndDiscard = new(PushToTalkGestureAction.StopAndDiscard, EndsHandsFree: false);
        Assert.Equal("Keep holding while you talk.", hold.StuckHint(stopAndDiscard));
        Assert.Null(hold.StuckHint(new GuideSignal.GestureAction(PushToTalkGestureAction.StartListening, EndsHandsFree: false)));
        Assert.Equal("Pointling couldn't answer: boom", hold.StuckHint(new GuideSignal.TurnFailed("Pointling couldn't answer: boom")));
        Assert.Equal("Keys not working? Press Change shortcut to pick others.", hold.StuckHint(new GuideSignal.NoTalkKeyYet()));
        Assert.Equal("Downloading live speech model: 42%", hold.StuckHint(new GuideSignal.ModelProgress("Downloading live speech model: 42%")));
        Assert.Null(hold.StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void HandsFree_IsDoneWhenTheTapThatEndsHandsFreeListeningSendsTheTurn()
    {
        GuideStep handsFree = TalkChapter.Steps(DefaultConfiguration)[1];
        Assert.True(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true)));
        Assert.False(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: false)));
        Assert.False(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndDiscard, EndsHandsFree: true)));
        Assert.False(handsFree.IsDone(new GuideSignal.HandsFreeStarted()));
    }

    [Fact]
    public void TheVoiceStep_OffersWoofWithItsLicenceAndKokoro_PickingWoofAcceptsTheLicence_ShowsWoofsSetup_AndADivertSkipsItOnceChosen()
    {
        GuideStep voice = SetUpChapter.Steps(DefaultConfiguration).Single(step => step.Id == SetUpChapter.VoiceStepId);
        Assert.Equal((SetUpChapter.VoiceStepId, "Pointling's voice"), (voice.Id, voice.Title));
        Assert.Equal("Pick how Pointling sounds. Woof sets up in the background, adding Python if this PC has none. Change it later in Settings, Voice.", voice.Body);
        Assert.Equal(["Woof Juno", "Kokoro"], voice.Choices.Select(choice => choice.Label));
        GuideContext context = new(DefaultConfiguration, null);
        Assert.Equal("The most natural voice; free for personal, non-commercial use only — by choosing it you accept Underdog's licence",
            voice.ChoiceState(SetUpChapter.WoofChoice, context).Detail);
        Assert.Equal("A good voice for any use, including work", voice.ChoiceState(SetUpChapter.KokoroChoice, context).Detail);
        Assert.Equal(new GuideAction("Read the licence", SetUpChapter.OpenWoofLicenseActionId), voice.Action);
        Assert.Equal("https://huggingface.co/LoyalAI/Underdog-Woof/blob/be702960539777fc3f698e54335276a8391b00f9/LICENSE", SetUpChapter.WoofLicenseUrl);

        ClickyConfiguration configuration = new();
        voice.Choose(SetUpChapter.WoofChoice, configuration);
        Assert.Equal((TextToSpeechEngineKind.WoofJuno, true), (configuration.Voice.VoiceEngine, configuration.Voice.WoofLicenseAccepted));
        voice.Choose(SetUpChapter.KokoroChoice, configuration);
        Assert.Equal((TextToSpeechEngineKind.Kokoro, true), (configuration.Voice.VoiceEngine, configuration.Voice.WoofLicenseAccepted));

        Assert.True(voice.IsDone(new GuideSignal.ChoiceMade(SetUpChapter.VoiceStepId, SetUpChapter.KokoroChoice)));
        Assert.False(voice.IsDone(new GuideSignal.ChoiceMade(SetUpChapter.VoiceStepId, SetUpChapter.WoofChoice))); // Stays to show the setup.
        Assert.False(voice.IsDone(new GuideSignal.ChoiceMade(SignInChapter.MainStepId, SetUpChapter.KokoroChoice)));
        Assert.Equal("Woof Juno is ready. Voice by Underdog Woof.", voice.StuckHint(new GuideSignal.VoiceStatus("Woof Juno is ready. Voice by Underdog Woof.")));
        Assert.Null(voice.StuckHint(new GuideSignal.VoiceStatus("Downloading voice model: 42%"))); // Kokoro's own progress isn't this step's.
        Assert.Null(voice.StuckHint(new GuideSignal.ReplyReady()));

        GuideContext chosen = new(DefaultConfiguration, null) { Choices = new Dictionary<string, string> { [SetUpChapter.VoiceStepId] = SetUpChapter.KokoroChoice } };
        Assert.True(voice.ShowWhen(chosen));                                 // first pass: Back still reaches it
        Assert.False(voice.ShowWhen(chosen with { IsDiverted = true }));      // a divert's rerun skips it
        Assert.True(voice.ShowWhen(new GuideContext(DefaultConfiguration, null) { IsDiverted = true }));
    }

    [Fact]
    public void EverySignal_CarriesItsValues()
    {
        Assert.Equal((3, 4), (new GuideSignal.TrayClicked(3, 4).X, new GuideSignal.TrayClicked(3, 4).Y));
        Assert.True(new GuideSignal.ShortcutHeld(true).IsHeld);
        Assert.Equal("voice.kokoroVoice", new GuideSignal.ConfigChanged("voice.kokoroVoice").Path);
        Assert.True(new GuideSignal.MeetingRunning(true).IsRunning);
        Assert.Equal("Copy consent note", new GuideSignal.ButtonClicked("Copy consent note").Name);
        Assert.Equal(new GuideSignal.TurnEnded(true), new GuideSignal.TurnEnded(true));
    }
}
