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
        foreach (GuideChapterId chapter in Enum.GetValues<GuideChapterId>())
        {
            IReadOnlyList<GuideStep> steps = GuideChapters.Steps(chapter, DefaultConfiguration);
            foreach (GuideStep step in steps.Append(WelcomeChapter.AllSet(DefaultConfiguration)))
            {
                Assert.True(WordCount(step.Title) <= 5, $"{step.Id}'s title has more than 5 words: {step.Title}");
                Assert.True(WordCount(step.Body) <= 26, $"{step.Id}'s body has more than 26 words: {step.Body}");
            }
            Assert.Equal(steps.Count, steps.Select(step => step.Id).Distinct().Count());
            // Choose your AI lists the setup steps for both the main AI and the backup; at most six of them show at once.
            GuideContext worstCase = new(DefaultConfiguration, null) { Choices = new Dictionary<string, string> { [SignInChapter.BackupStepId] = SignInChapter.CodexChoice } };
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
    public void HoldToTalk_IsDoneByAHeardQuestion_AndAQuickTapOrAFailureSaysWhy()
    {
        GuideStep hold = TalkChapter.Steps(DefaultConfiguration)[0];
        Assert.True(hold.IsDone(new GuideSignal.TranscriptReady("What's on my screen?")));
        Assert.False(hold.IsDone(new GuideSignal.TranscriptReady("")));
        Assert.False(hold.IsDone(new GuideSignal.ReplyReady()));
        Assert.Equal("Keep holding while you talk.", hold.StuckHint(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndDiscard, EndsHandsFree: false)));
        Assert.Null(hold.StuckHint(new GuideSignal.GestureAction(PushToTalkGestureAction.StartListening, EndsHandsFree: false)));
        Assert.Equal("Pointling couldn't answer: boom", hold.StuckHint(new GuideSignal.TurnFailed("Pointling couldn't answer: boom")));
        Assert.Null(hold.StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void WatchItPoint_IsDoneByALandingOrAnAnsweredTurn_AndASignInProblemDivertsToSignIn()
    {
        GuideStep watch = TalkChapter.Steps(DefaultConfiguration)[1];
        Assert.True(watch.IsDone(new GuideSignal.PointerLanded()));
        Assert.True(watch.IsDone(new GuideSignal.TurnEnded(Answered: true)));
        Assert.False(watch.IsDone(new GuideSignal.TurnEnded(Answered: false)));
        Assert.False(watch.IsDone(new GuideSignal.ReplyReady()));

        const string notLoggedIn = "Pointling couldn't answer: Codex is not logged in or its login has expired.";
        const string notFound = "Pointling couldn't answer: Claude Code was not found at 'claude'.";
        Assert.Equal(GuideChapterId.SignIn, watch.DivertTo(new GuideSignal.TurnFailed(notLoggedIn)));
        Assert.Equal(GuideChapterId.SignIn, watch.DivertTo(new GuideSignal.TurnFailed(notFound)));
        Assert.Null(watch.DivertTo(new GuideSignal.TurnFailed("Pointling couldn't answer: timed out")));
        Assert.Null(watch.DivertTo(new GuideSignal.ReplyReady()));
        Assert.Equal(notLoggedIn, watch.StuckHint(new GuideSignal.TurnFailed(notLoggedIn)));
        Assert.Null(watch.StuckHint(new GuideSignal.ReplyReady()));
    }

    [Fact]
    public void HandsFree_IsDoneWhenTheTapThatEndsHandsFreeListeningSendsTheTurn()
    {
        GuideStep handsFree = TalkChapter.Steps(DefaultConfiguration)[2];
        Assert.True(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: true)));
        Assert.False(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndAnswer, EndsHandsFree: false)));
        Assert.False(handsFree.IsDone(new GuideSignal.GestureAction(PushToTalkGestureAction.StopAndDiscard, EndsHandsFree: true)));
        Assert.False(handsFree.IsDone(new GuideSignal.HandsFreeStarted()));
    }

    [Fact]
    public void TheVoiceStep_OffersWoofWithItsLicenceAndKokoro_PickingWoofAcceptsTheLicence_AndShowsWoofsSetup()
    {
        GuideStep voice = TalkChapter.Steps(DefaultConfiguration)[^1];
        Assert.Equal((TalkChapter.VoiceStepId, "Pointling's voice"), (voice.Id, voice.Title));
        Assert.Equal(["Woof Juno", "Kokoro"], voice.Choices.Select(choice => choice.Label));
        GuideContext context = new(DefaultConfiguration, null);
        Assert.Equal("The most natural voice; free for personal, non-commercial use only — by choosing it you accept Underdog's licence",
            voice.ChoiceState(TalkChapter.WoofChoice, context).Detail);
        Assert.Equal("A good voice for any use, including work", voice.ChoiceState(TalkChapter.KokoroChoice, context).Detail);
        Assert.Equal(new GuideAction("Read the licence", TalkChapter.OpenWoofLicenseActionId), voice.Action);
        Assert.Equal("https://huggingface.co/LoyalAI/Underdog-Woof/blob/be702960539777fc3f698e54335276a8391b00f9/LICENSE", TalkChapter.WoofLicenseUrl);

        ClickyConfiguration configuration = new();
        voice.Choose(TalkChapter.WoofChoice, configuration);
        Assert.Equal((TextToSpeechEngineKind.WoofJuno, true), (configuration.Voice.VoiceEngine, configuration.Voice.WoofLicenseAccepted));
        voice.Choose(TalkChapter.KokoroChoice, configuration);
        Assert.Equal((TextToSpeechEngineKind.Kokoro, true), (configuration.Voice.VoiceEngine, configuration.Voice.WoofLicenseAccepted));

        Assert.True(voice.IsDone(new GuideSignal.ChoiceMade(TalkChapter.VoiceStepId, TalkChapter.KokoroChoice)));
        Assert.False(voice.IsDone(new GuideSignal.ChoiceMade(TalkChapter.VoiceStepId, TalkChapter.WoofChoice))); // Stays to show the setup.
        Assert.False(voice.IsDone(new GuideSignal.ChoiceMade(SignInChapter.MainStepId, TalkChapter.KokoroChoice)));
        Assert.Equal("Woof Juno is ready. Voice by Underdog Woof.", voice.StuckHint(new GuideSignal.VoiceStatus("Woof Juno is ready. Voice by Underdog Woof.")));
        Assert.Null(voice.StuckHint(new GuideSignal.VoiceStatus("Downloading voice model: 42%"))); // Kokoro's own progress isn't this step's.
        Assert.Null(voice.StuckHint(new GuideSignal.ReplyReady()));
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
