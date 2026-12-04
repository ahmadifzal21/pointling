using Clicky.Windows.Configuration;

namespace Clicky.Windows.Meeting;

/// <summary>One line of the panel's list of what can hear the meeting; a null provider is "Add a service key…".</summary>
internal sealed record MeetingTranscriberChoice(string Label, string? Provider, bool IsCurrent = false);

/// <summary>
/// What the meeting panel offers when the user switches transcribers mid-meeting, and what it says about the switch. Only
/// services with a saved key are offered, so a switch never lands on one that can't work.
/// </summary>
internal static class MeetingTranscriberChoices
{
    internal const string AddKeyLabel = "Add a service key…";

    /// <summary>The provider that really hears the meeting: a service with no saved key is heard locally instead.</summary>
    public static string Resolve(MeetingTranscriptionSettings transcription, string provider) =>
        transcription.GetService(provider) is { HasKey: false } ? MeetingTranscriptionSettings.LocalProvider : provider;

    /// <summary>Local first, then every service with a key in the tray's order, the current one checked; no keys offers to add one.</summary>
    public static IReadOnlyList<MeetingTranscriberChoice> For(MeetingTranscriptionSettings transcription, string current, string localName)
    {
        List<MeetingTranscriberChoice> choices =
            [new($"Local ({localName})", MeetingTranscriptionSettings.LocalProvider, current == MeetingTranscriptionSettings.LocalProvider)];
        foreach (string provider in MeetingTranscriptionSettings.Providers.Where(provider => transcription.GetService(provider) is { HasKey: true }))
            choices.Add(new(MeetingTranscriptionSettings.PickerLabel(provider), provider, provider == current));
        if (choices.Count == 1) choices.Add(new(AddKeyLabel, null));
        return choices;
    }

    /// <summary>The paid service the audio goes to, for the consent note; null when this PC hears the meeting.</summary>
    public static string? CloudName(string provider) =>
        provider == MeetingTranscriptionSettings.LocalProvider ? null : MeetingTranscriptionSettings.DisplayName(provider);

    /// <summary>The panel's source line as a provider takes over; a streaming service's says "Live" once it connects.</summary>
    public static string SourceLabel(string provider, string localName) => CloudName(provider) switch
    {
        null => $"Local ({localName})",
        { } cloudName when MeetingStreamProtocol.ForProvider(provider) is null => $"{cloudName}, piece by piece",
        { } cloudName => $"Connecting to {cloudName}…"
    };

    /// <summary>
    /// What a meeting starts with. A per-piece service Clicky won't send to (no model, plain http to another PC) leaves the
    /// meeting to this PC, with the reason for the panel, as a streaming service that fails does.
    /// </summary>
    public static (MeetingTranscriberPlan Plan, string? Problem) StartingPlan(string provider, Func<string, MeetingTranscriberPlan> planFor)
    {
        try
        {
            return (planFor(provider), null);
        }
        catch (InvalidOperationException exception)
        {
            return (planFor(MeetingTranscriptionSettings.LocalProvider), $"Couldn't use {MeetingTranscriptionSettings.DisplayName(provider)} " +
                $"({exception.Message}), so this PC transcribes the meeting. Check its address and model in Settings.");
        }
    }

    /// <summary>The panel's status after a switch mid-meeting: the audio now goes somewhere else, so the consent note changes too.</summary>
    public static string SwitchedStatus(string provider, string localName) => CloudName(provider) is { } cloudName
        ? $"Switched to {cloudName}: the audio now goes there, so copy the consent note again and paste it in the meeting chat."
        : $"Switched to this PC ({localName}): the audio no longer leaves it.";
}
