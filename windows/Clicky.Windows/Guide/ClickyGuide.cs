using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;

namespace Clicky.Windows.Guide;

/// <summary>
/// The guide as the app uses it: runner, presenter, signal hub and saved progress put together, the first-run launcher, and
/// the tray's "Show me around…". App.OnStartup builds one and feeds it the tray click, other apps coming forward and dictation results (meeting start/stop comes through GuideMeetingPanel.Follow).
/// </summary>
internal sealed class ClickyGuide
{
    private readonly string progressFilePath;
    private readonly Dictionary<string, Action> actions = [];

    public ClickyGuide(ClickyConfigurationStore configurationStore, GuideTargetResolver resolver, GuideOverlay overlay,
        Func<GuideCardWindow> createCard, Func<bool> areAnimationsOn, Dispatcher dispatcher, Func<DateTimeOffset> clock, GuideEventLog? eventLog)
    {
        progressFilePath = GuideProgress.PathNextTo(configurationStore.ConfigurationFilePath);
        Progress = GuideProgress.Load(progressFilePath);
        Runner = new GuideRunner(chapter => GuideChapters.Steps(chapter, configurationStore.CurrentConfiguration),
            target => resolver.Resolve(target) is not null, () => WelcomeChapter.AllSet(configurationStore.CurrentConfiguration), clock);
        Progress.Track(Runner, progressFilePath);
        eventLog?.Attach(Runner);
        Presenter = new GuidePresenter(Runner, resolver, overlay, createCard, areAnimationsOn, dispatcher);
        Signals.Published += Presenter.HandleSignal;
        Presenter.ActionRequested += RunAction;
        Signals.WatchConfiguration(configurationStore);
    }

    public GuideSignalHub Signals { get; } = new();
    public GuideRunner Runner { get; }
    public GuidePresenter Presenter { get; }
    public GuideProgress Progress { get; }

    /// <summary>After "tray ready": the launcher card, on first launch only.</summary>
    public void OfferFirstRun(ConversationLog history)
    {
        if (Progress.ShouldOfferFirstRun(isHistoryEmpty: history.Sessions().Count == 0)) Runner.Start(GuideChapterId.Welcome, GuideTrigger.FirstRun);
    }

    /// <summary>Tray "Show me around…": the first chapter not finished yet.</summary>
    public void ShowMeAround() => Runner.Start(Progress.ResumeChapter(), GuideTrigger.Tray);

    /// <summary>What a card action (<see cref="GuideActionIds"/>) does; the app registers the real ones.</summary>
    public void RegisterAction(string id, Action run) => actions[id] = run;

    /// <summary>Runs a card action; an id nothing registered does nothing.</summary>
    internal void RunAction(string id)
    {
        if (actions.TryGetValue(id, out Action? run)) run();
    }

    public void PublishTrayClick(System.Drawing.Point clickPoint) => Signals.Publish(new GuideSignal.TrayClicked(clickPoint.X, clickPoint.Y));

    public void PublishOtherAppFocused() => Signals.Publish(new GuideSignal.OtherAppFocused());

    public void PublishDictationFinished(Input.TextInsertionResult result) => Signals.Publish(new GuideSignal.DictationFinished(result));
}
