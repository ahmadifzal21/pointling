using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;

namespace Clicky.Windows.Guide;

/// <summary>
/// The guide as the app uses it: runner, presenter, signal hub and saved progress put together, the first-run launcher, and
/// the tray's "Show me around…". App.OnStartup builds one and feeds it the tray click and dictation results (meeting start/stop comes through GuideMeetingPanel.Follow).
/// </summary>
internal sealed class ClickyGuide
{
    private readonly string progressFilePath;
    private readonly ClickyConfigurationStore configurationStore;
    private readonly Dictionary<string, Action> actions = [];

    public ClickyGuide(ClickyConfigurationStore configurationStore, GuideTargetResolver resolver, GuideOverlay overlay,
        Func<GuideCardWindow> createCard, Func<bool> areAnimationsOn, Dispatcher dispatcher, Func<DateTimeOffset> clock, GuideEventLog? eventLog)
    {
        this.configurationStore = configurationStore;
        progressFilePath = GuideProgress.PathNextTo(configurationStore.ConfigurationFilePath);
        Progress = GuideProgress.Load(progressFilePath);
        Runner = new GuideRunner(chapter => GuideChapters.Steps(chapter, configurationStore.CurrentConfiguration),
            target => resolver.Resolve(target) is not null, () => WelcomeChapter.AllSet(configurationStore.CurrentConfiguration), clock,
            () => new GuideContext(configurationStore.CurrentConfiguration, Signals.LatestCliReport));
        Progress.Track(Runner, progressFilePath);
        Runner.Closed += (_, _) => Overlay.CaptureExclusion.SetFirstTourShowing(false); // ×, Later, Done or Skip on the last card
        eventLog?.Attach(Runner);
        Presenter = new GuidePresenter(Runner, resolver, overlay, createCard, areAnimationsOn, dispatcher);
        Signals.Published += Presenter.HandleSignal;
        Presenter.ActionRequested += RunAction;
        RegisterAction(GuideActionIds.ShowTrayMenu, Presenter.MarkTargetAgain); // Opens the tray menu again and rings its item.
        Presenter.ChoiceRequested += MakeChoice;
        Signals.WatchConfiguration(configurationStore);
    }

    public GuideSignalHub Signals { get; } = new();
    public GuideRunner Runner { get; }
    public GuidePresenter Presenter { get; }
    public GuideProgress Progress { get; }

    /// <summary>After "tray ready": the launcher card, on first launch only.</summary>
    public void OfferFirstRun(ConversationLog history)
    {
        if (!Progress.ShouldOfferFirstRun(isHistoryEmpty: history.Sessions().Count == 0)) return;
        Overlay.CaptureExclusion.SetFirstTourShowing(true); // Only the very first tour shows Pointling in screen shares.
        Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
    }

    /// <summary>Tray "Show me around…": the first chapter not finished yet.</summary>
    public void ShowMeAround()
    {
        Overlay.CaptureExclusion.SetFirstTourShowing(false); // Start doesn't raise Closed for a first tour still open.
        Runner.Start(Progress.ResumeChapter(), GuideTrigger.Tray);
    }

    /// <summary>What a card action (<see cref="GuideActionIds"/>) does; the app registers the real ones.</summary>
    public void RegisterAction(string id, Action run) => actions[id] = run;

    /// <summary>Runs a card action; an id nothing registered does nothing.</summary>
    internal void RunAction(string id)
    {
        if (actions.TryGetValue(id, out Action? run)) run();
    }

    /// <summary>A choice on the showing step: its change is saved first (ConfigChanged follows, the tray and panel update), then the step hears of it.</summary>
    internal void MakeChoice(string choiceId)
    {
        if (Runner.CurrentStep is not { } step) return; // A click on the card as it fades out after closing.
        configurationStore.UpdateAndSave(configuration => step.Choose(choiceId, configuration));
        Signals.Publish(new GuideSignal.ChoiceMade(step.Id, choiceId));
    }

    public void PublishTrayClick(System.Drawing.Point clickPoint) => Signals.Publish(new GuideSignal.TrayClicked(clickPoint.X, clickPoint.Y));

    public void PublishDictationFinished(Input.TextInsertionResult result) => Signals.Publish(new GuideSignal.DictationFinished(result));
}
