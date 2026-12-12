using System.Collections.Concurrent;
using System.Net.Http;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Settings;

/// <summary>What a service's key can do, as tried: hear speech (questions, dictation and meetings use the same listening) and speak replies.</summary>
internal sealed record ServiceCheckResult(bool CanListen, string ListenNote, bool CanSpeak, string SpeakNote);

/// <summary>Tries a service for real with the saved key, <paramref name="configuration"/> giving its address and models.</summary>
internal delegate Task<ServiceCheckResult> ServiceChecker(string provider, ClickyConfiguration configuration, CancellationToken cancellationToken);

/// <summary>
/// Finds out what a saved key can do by doing it once: half a second of silence to the service's listening, and "Hi." to its
/// voice. Results are remembered for this run, per key, address and models, so Settings offers a service only for what worked.
/// </summary>
internal static class ServiceCheck
{
    /// <summary>The services set up by pasting a key, in the order Settings shows them.</summary>
    public static readonly IReadOnlyList<string> Providers =
    [
        MeetingTranscriptionSettings.ElevenLabsProvider, MeetingTranscriptionSettings.AssemblyAiProvider,
        MeetingTranscriptionSettings.DeepgramProvider, MeetingTranscriptionSettings.OpenAiCompatibleProvider
    ];

    internal static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(10);
    internal static TimeSpan RefusalWait = TimeSpan.FromSeconds(1.5); // A service that takes the connection refuses a key within this.

    private static readonly ConcurrentDictionary<string, ServiceCheckResult> Known = new();

    /// <summary>What the last check of this service found, or null when its key, address or a model changed since (or it was never checked).</summary>
    public static ServiceCheckResult? Result(string provider, ClickyConfiguration configuration) =>
        configuration.Meeting.Transcription.GetService(provider) is { } service && Known.TryGetValue(Signature(provider, service), out ServiceCheckResult? result)
            ? result
            : null;

    internal static void Forget(string provider, ClickyConfiguration configuration)
    {
        if (configuration.Meeting.Transcription.GetService(provider) is { } service) Known.TryRemove(Signature(provider, service), out _);
    }

    /// <summary>Whether <paramref name="provider"/> is offered for <paramref name="job"/>: it has a key, and its check didn't fail at that.</summary>
    public static bool Offers(ClickyConfiguration configuration, string provider, ServiceJob job)
    {
        if (configuration.Meeting.Transcription.GetService(provider) is not { HasKey: true }) return false;
        if (job == ServiceJob.Voice && !VoiceSettings.VoiceServices.Contains(provider)) return false;
        return Result(provider, configuration) is not { } result || (job == ServiceJob.Voice ? result.CanSpeak : result.CanListen);
    }

    public static async Task<ServiceCheckResult> CheckAsync(string provider, ClickyConfiguration configuration, CancellationToken cancellationToken,
        Func<IMeetingSocket>? createSocket = null, HttpClient? httpClient = null)
    {
        MeetingTranscriptionSettings meeting = configuration.Meeting.Transcription;
        MeetingServiceSettings service = meeting.GetService(provider)!;
        Task<(bool Works, string Note)> listening = TryAsync(() => ListenAsync(provider, service, meeting.Language, createSocket, httpClient, cancellationToken));
        Task<(bool Works, string Note)> speaking = TryAsync(() => SpeakAsync(provider, service, httpClient, cancellationToken));
        ServiceCheckResult result = new((await listening).Works, (await listening).Note, (await speaking).Works, (await speaking).Note);
        Console.WriteLine($"Key check: {MeetingTranscriptionSettings.DisplayName(provider)}: hearing: {result.ListenNote} Speaking: {result.SpeakNote}");
        return result;
    }

    /// <summary>What a result holds for: the service with this key, address, models and voice.</summary>
    internal static string Signature(string provider, MeetingServiceSettings service) =>
        string.Join('|', provider, service.BaseUrl, service.Model, service.ApiKey, service.VoiceModel, service.Voice);

    internal static void Remember(string signature, ServiceCheckResult result) => Known[signature] = result;

    private static async Task<(bool, string)> TryAsync(Func<Task<(bool, string)>> attempt)
    {
        try
        {
            return await attempt().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or OperationCanceledException or System.IO.IOException)
        {
            return (false, exception is OperationCanceledException ? "No answer in time." : exception.Message);
        }
    }

    private static async Task<(bool, string)> ListenAsync(string provider, MeetingServiceSettings service, string language,
        Func<IMeetingSocket>? createSocket, HttpClient? httpClient, CancellationToken cancellationToken)
    {
        string name = MeetingTranscriptionSettings.DisplayName(provider);
        string works = service.Model.Length > 0 ? $"Works (model {service.Model})." : "Works.";
        float[] silence = new float[SpeechClip.SampleRateHertz / 2];
        if (MeetingStreamProtocol.ForProvider(provider) is not { } protocol)
        {
            await new ApiDictationTranscriber(service.BaseUrl, service.Model, service.ApiKey, "", "", 20, name,
                "meeting.transcription." + ClickyConfiguration.ServicePropertyName(provider), httpClient).TranscribeAsync(silence, cancellationToken).ConfigureAwait(false);
            return (true, works);
        }

        TaskCompletionSource<string?> connected = new(TaskCreationOptions.RunContinuationsAsynchronously); // null: connected; text: why not.
        TaskCompletionSource<string> refused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MeetingLiveStream stream = new(protocol, protocol.BuildUri(service, language, speakerLabels: false),
            protocol.Headers(UserSecret.RevealKey(service.ApiKey, $"the {name} key")), createSocket ?? (() => new ClientMeetingSocket()));
        stream.Connected += _ => connected.TrySetResult(null);
        stream.Disconnected += (reason, _) =>
        {
            connected.TrySetResult(reason);
            refused.TrySetResult(reason);
        };
        stream.Start();
        try
        {
            if (await Task.WhenAny(connected.Task, Task.Delay(ConnectWait, cancellationToken)).ConfigureAwait(false) != connected.Task)
                return (false, $"{name} didn't answer.");
            if (await connected.Task.ConfigureAwait(false) is { } whyNot) return (false, whyNot);
            stream.Append(TimeSpan.Zero, silence);
            return await Task.WhenAny(refused.Task, Task.Delay(RefusalWait, cancellationToken)).ConfigureAwait(false) == refused.Task
                ? (false, await refused.Task.ConfigureAwait(false))
                : (true, works);
        }
        finally
        {
            _ = stream.FinishAsync(TimeSpan.Zero);
        }
    }

    private static async Task<(bool, string)> SpeakAsync(string provider, MeetingServiceSettings service, HttpClient? httpClient, CancellationToken cancellationToken)
    {
        if (!VoiceSettings.VoiceServices.Contains(provider)) return (false, $"{MeetingTranscriptionSettings.DisplayName(provider)} has no voice.");
        using ServiceVoice voice = ServiceVoice.Create(provider, service, httpClient);
        await foreach (float[] _ in voice.SpeakAsync("Hi.", cancellationToken).ConfigureAwait(false)) break;
        return (true, $"Works: {voice.Description}.");
    }
}
