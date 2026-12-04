using System.Threading.Channels;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Settings;

namespace Clicky.Windows.Guide;

/// <summary>
/// One place every guide signal goes through. The app publishes into it from events that already exist (tray click, the
/// push-to-talk gestures, meeting start and stop); the turn event log and the config store are followed here. Everything is
/// published on the UI thread.
/// </summary>
internal sealed class GuideSignalHub
{
    private int lastAnsweredTurnId;

    public event Action<GuideSignal>? Published;

    /// <summary>The CLI probe's last report, each poll's status folded in (null until the first report); kept before steps see the signal.</summary>
    public CliSignInReport? LatestCliReport { get; private set; }

    public void Publish(GuideSignal signal)
    {
        LatestCliReport = signal switch
        {
            GuideSignal.CliReportReady ready => ready.Report,
            GuideSignal.CliStatusChanged { Status: var status } when LatestCliReport is { } report =>
                status.Tool == CliTool.ClaudeCode ? report with { ClaudeCode = status } : report with { Codex = status },
            _ => LatestCliReport
        };
        Published?.Invoke(signal);
    }

    /// <summary>
    /// Follows the turn log until it completes (the follow's cancellation completes it); started on the UI thread, so each
    /// signal is published there.
    /// </summary>
    public async Task FollowTurnsAsync(ChannelReader<CompanionTurnEvent> turnEvents)
    {
        await foreach (CompanionTurnEvent turnEvent in turnEvents.ReadAllAsync())
        {
            if (ToSignal(turnEvent) is { } signal) Publish(signal);
        }
    }

    internal GuideSignal? ToSignal(CompanionTurnEvent turnEvent)
    {
        switch (turnEvent.Kind)
        {
            case CompanionTurnEventKind.TurnStarted when turnEvent.Text == "question": return new GuideSignal.TypedTurnStarted();
            case CompanionTurnEventKind.TranscriptReady: return new GuideSignal.TranscriptReady(turnEvent.Text);
            case CompanionTurnEventKind.PointerLanded: return new GuideSignal.PointerLanded();
            case CompanionTurnEventKind.ReplyReady:
                lastAnsweredTurnId = turnEvent.TurnId;
                return new GuideSignal.ReplyReady();
            case CompanionTurnEventKind.Failed: return new GuideSignal.TurnFailed(turnEvent.Text);
            case CompanionTurnEventKind.TurnEnded: return new GuideSignal.TurnEnded(Answered: turnEvent.TurnId == lastAnsweredTurnId);
            default: return null;
        }
    }

    /// <summary>
    /// Publishes <see cref="GuideSignal.ConfigChanged"/> for every Settings row whose value changed in a save. The store changes
    /// its configuration in place, so the values are compared with a snapshot taken after each save.
    /// </summary>
    public void WatchConfiguration(ClickyConfigurationStore configurationStore)
    {
        // A setting shown on two pages is listed twice; its value is compared once.
        IReadOnlyList<SettingDescriptor> settings = SettingsCatalog.Create([]).DistinctBy(setting => setting.JsonPath).ToArray();
        Dictionary<string, object?> lastValues = Snapshot(settings, configurationStore.CurrentConfiguration);
        configurationStore.ConfigurationChanged += configuration =>
        {
            Dictionary<string, object?> values = Snapshot(settings, configuration);
            foreach ((string path, object? value) in values)
            {
                if (!Equals(lastValues[path], value)) Publish(new GuideSignal.ConfigChanged(path));
            }
            lastValues = values;
        };
    }

    private static Dictionary<string, object?> Snapshot(IReadOnlyList<SettingDescriptor> settings, ClickyConfiguration configuration) =>
        settings.ToDictionary(setting => setting.JsonPath, setting => setting.Get(configuration));
}
