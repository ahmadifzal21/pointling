using Clicky.Windows.Configuration;

namespace Clicky.Windows.Voice;

/// <summary>
/// A primary transcriber (Foundry Local) with a fallback (Whisper) that is only loaded when needed: when the primary says it
/// is unavailable (downloading or failed to load), or when it fails on a clip. Until then the fallback costs no memory, and
/// once the primary says it is ready a loaded fallback is released again (after any clip it is still transcribing).
/// </summary>
internal sealed class FallbackSpeechToTextTranscriber : ISpeechToTextTranscriber
{
    private readonly ISpeechToTextTranscriber primaryTranscriber;
    private readonly Func<ISpeechToTextTranscriber> createFallbackTranscriber;
    private readonly object fallbackLock = new();
    private ISpeechToTextTranscriber? fallbackTranscriber;
    private int fallbackClipsInProgress;
    private bool isFallbackReleaseWaiting; // The primary got ready while a clip was on the fallback: it goes when that clip ends.
    private VoiceSettings? lastVoiceSettings;

    /// <param name="createPrimaryTranscriber">Builds the primary, given the callbacks it runs when it can't serve clips yet and when it is ready.</param>
    public FallbackSpeechToTextTranscriber(Func<Action, Action, ISpeechToTextTranscriber> createPrimaryTranscriber,
        Func<ISpeechToTextTranscriber> createFallbackTranscriber)
    {
        this.createFallbackTranscriber = createFallbackTranscriber;
        primaryTranscriber = createPrimaryTranscriber(() => EnsureFallbackPrepared(), ReleaseFallback);
        primaryTranscriber.StatusChanged += status => StatusChanged?.Invoke(status);
    }

    public event Action<string>? StatusChanged;

    public void Prepare(VoiceSettings voiceSettings)
    {
        lastVoiceSettings = voiceSettings;
        primaryTranscriber.Prepare(voiceSettings);
        lock (fallbackLock) fallbackTranscriber?.Prepare(voiceSettings); // A changed Whisper model applies to a loaded fallback.
    }

    public ILiveTranscription? BeginLiveTranscription() => primaryTranscriber.BeginLiveTranscription();

    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        try
        {
            return await primaryTranscriber.TranscribeAsync(samples, cancellationToken);
        }
        catch (Exception primaryException) when (primaryException is not OperationCanceledException)
        {
            Console.WriteLine($"Live speech model couldn't transcribe ({primaryException.Message}); using Whisper.");
        }
        ISpeechToTextTranscriber fallback;
        lock (fallbackLock)
        {
            fallback = EnsureFallbackPrepared();
            fallbackClipsInProgress++;
        }
        try
        {
            return await fallback.TranscribeAsync(samples, cancellationToken);
        }
        finally
        {
            lock (fallbackLock)
            {
                fallbackClipsInProgress--;
                if (isFallbackReleaseWaiting) ReleaseFallback();
            }
        }
    }

    private ISpeechToTextTranscriber EnsureFallbackPrepared()
    {
        lock (fallbackLock)
        {
            if (fallbackTranscriber is not null) return fallbackTranscriber;
            fallbackTranscriber = createFallbackTranscriber();
            fallbackTranscriber.StatusChanged += status => StatusChanged?.Invoke(status);
            fallbackTranscriber.Prepare(lastVoiceSettings ?? new VoiceSettings());
            return fallbackTranscriber;
        }
    }

    /// <summary>The primary is ready: a loaded fallback's memory is freed, never under a clip. A clip the primary fails later loads it again.</summary>
    private void ReleaseFallback()
    {
        lock (fallbackLock)
        {
            isFallbackReleaseWaiting = fallbackClipsInProgress > 0;
            if (isFallbackReleaseWaiting || fallbackTranscriber is null) return;
            fallbackTranscriber.Dispose();
            fallbackTranscriber = null;
            Console.WriteLine("Live speech model ready: Whisper, its fallback, released.");
        }
    }

    public void Dispose()
    {
        primaryTranscriber.Dispose();
        lock (fallbackLock) fallbackTranscriber?.Dispose();
    }
}
