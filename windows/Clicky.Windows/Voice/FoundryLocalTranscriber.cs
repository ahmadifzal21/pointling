using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Clicky.Windows.Configuration;
using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Voice;

/// <summary>
/// Foundry Local's live speech model (Nemotron Speech Streaming 0.6B, int4, CPU; MIT; in-process, no service), fed while the
/// shortcut is held so the transcript is ready about 0.3 s after the release (E10 T10.7: 284 ms median on the user's voice,
/// 8.8% word errors, against Whisper small.en's 722 ms and 11%). The ~700 MB model downloads into Clicky's models folder on
/// first use. <paramref name="onUnavailable"/> runs (once) when it is downloading or failed to load, so the fallback can get
/// ready meanwhile; <paramref name="onReady"/> runs once it is loaded and warmed up, so the fallback can go again.
/// </summary>
internal sealed class FoundryLocalTranscriber(Action onUnavailable, Action onReady, Func<CancellationToken, Task<ICatalog>> getCatalogAsync,
    Func<IModel, FoundryLocalTranscriber.IFoundryStreamingAudio> openStreamingAudio) : ISpeechToTextTranscriber
{
    public const string ModelAlias = "nemotron-speech-streaming-en-0.6b";

    public FoundryLocalTranscriber(Action onUnavailable, Action onReady) : this(onUnavailable, onReady, GetFoundryCatalogAsync, FoundryStreamingAudio.Open)
    {
    }

    [ExcludeFromCodeCoverage(Justification = "Starts Foundry Local's native runtime, which writes to the user's app data and may send a telemetry event.")]
    private static async Task<ICatalog> GetFoundryCatalogAsync(CancellationToken cancellationToken)
    {
        await FoundryLocalRuntime.CreateManagerOnceAsync().WaitAsync(cancellationToken);
        return await FoundryLocalManager.Instance.GetCatalogAsync(cancellationToken);
    }

    private readonly CancellationTokenSource disposalCancellation = new();
    private IModel? loadedModel;
    private int isLoadStartedOrDone;
    private int hasReportedUnavailable;
    private string currentStatus = "Live speech model not loaded yet.";

    public event Action<string>? StatusChanged;

    /// <summary>The latest load started by Prepare, so tests can wait for it to end.</summary>
    internal Task LoadTask { get; private set; } = Task.CompletedTask;

    public void Prepare(VoiceSettings voiceSettings)
    {
        if (Interlocked.Exchange(ref isLoadStartedOrDone, 1) == 0) LoadTask = LoadAsync(disposalCancellation.Token);
    }

    public ILiveTranscription? BeginLiveTranscription() => loadedModel is { } model ? new FoundryLiveTranscription(openStreamingAudio(model)) : null;

    public async Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
    {
        if (loadedModel is not { } model) throw new InvalidOperationException(currentStatus);
        using FoundryLiveTranscription transcription = new(openStreamingAudio(model));
        for (int offset = 0; offset < samples.Length; offset += SpeechClip.SampleRateHertz / 2)
        {
            transcription.Append(samples[offset..Math.Min(samples.Length, offset + SpeechClip.SampleRateHertz / 2)]);
        }
        return await transcription.FinishAsync(cancellationToken);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            Stopwatch loadStopwatch = Stopwatch.StartNew();
            ReportStatus("Loading live speech model...");
            ICatalog catalog = await getCatalogAsync(cancellationToken);
            IModel model = await catalog.GetModelAsync(ModelAlias, cancellationToken)
                ?? throw new InvalidOperationException($"\"{ModelAlias}\" isn't in the Foundry Local catalog.");
            await model.DownloadAsync(downloadPercent =>
            {
                if (downloadPercent >= 100) return;
                ReportUnavailable(); // A first-run download takes a while; the fallback answers meanwhile.
                ReportStatus($"Downloading live speech model: {(int)downloadPercent}%");
            }, cancellationToken);
            ReportStatus("Loading live speech model...");
            await model.LoadAsync(cancellationToken);
            loadedModel = model;
            await TranscribeAsync(new float[SpeechClip.SampleRateHertz], cancellationToken); // Pays first-run setup now.
            Console.WriteLine($"Foundry Local {model.Id} loaded and warmed up in {loadStopwatch.ElapsedMilliseconds} ms");
            ReportStatus("Live speech model ready.");
            onReady();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            loadedModel = null;
            Interlocked.Exchange(ref isLoadStartedOrDone, 0); // Lets the next Prepare (a config save) retry.
            Console.WriteLine($"Foundry Local failed to load: {exception}");
            ReportStatus($"Live speech model failed to load ({exception.Message}); using Whisper.");
            ReportUnavailable();
        }
    }

    private void ReportUnavailable()
    {
        if (Interlocked.Exchange(ref hasReportedUnavailable, 1) == 0) onUnavailable();
    }

    private void ReportStatus(string status)
    {
        currentStatus = status;
        StatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        disposalCancellation.Cancel();
        // The model and the SDK's native runtime are released when Clicky exits.
    }

    /// <summary>
    /// Foundry Local's native streaming request: 16-bit PCM in, speech segments out. Behind this interface so the transcription's
    /// own logic runs in tests without the native runtime and a downloaded model.
    /// </summary>
    internal interface IFoundryStreamingAudio : IDisposable
    {
        void Push(byte[] pcmBytes);

        void MarkFinished();

        /// <summary>Reads the request to its end: each speech segment as it arrives, then the whole transcript (null if none came).</summary>
        Task<string?> ReadAsync(Action<SpeechSegmentKind, string?> onSegment);
    }

    /// <summary>
    /// One streaming request: samples go in as 16-bit PCM while the user talks; the SDK decodes as they arrive, so finishing
    /// only has to decode the last moment of audio. Native resources are released once the request has ended.
    /// </summary>
    internal sealed class FoundryLiveTranscription : ILiveTranscription
    {
        private readonly IFoundryStreamingAudio streamingAudio;
        private readonly Task<string> transcript;
        private readonly object inputLock = new();
        private bool isInputFinished;

        public event Action<string>? TextChanged;

        public FoundryLiveTranscription(IFoundryStreamingAudio streamingAudio)
        {
            this.streamingAudio = streamingAudio;
            transcript = ReadTranscriptAsync();
            // Once the request has ended (finished or dropped), nothing uses the native objects any more.
            transcript.ContinueWith(_ => streamingAudio.Dispose(), TaskScheduler.Default);
        }

        public void Append(float[] samples)
        {
            byte[] pcmBytes = new byte[samples.Length * 2];
            for (int index = 0; index < samples.Length; index++)
            {
                short sample = (short)Math.Clamp(samples[index] * 32767f, short.MinValue, short.MaxValue);
                pcmBytes[index * 2] = (byte)sample;
                pcmBytes[index * 2 + 1] = (byte)(sample >> 8);
            }
            lock (inputLock)
            {
                if (!isInputFinished) streamingAudio.Push(pcmBytes);
            }
        }

        public async Task<string> FinishAsync(CancellationToken cancellationToken)
        {
            FinishInput();
            return await transcript.WaitAsync(cancellationToken);
        }

        public void Dispose() => FinishInput();

        private void FinishInput()
        {
            lock (inputLock)
            {
                if (isInputFinished) return;
                isInputFinished = true;
                streamingAudio.MarkFinished();
            }
        }

        private async Task<string> ReadTranscriptAsync()
        {
            List<string> finalSegments = [];
            LiveTextAccumulator liveText = new();
            string? fullTranscript = await streamingAudio.ReadAsync((kind, text) =>
            {
                if (kind == SpeechSegmentKind.Final && !string.IsNullOrWhiteSpace(text))
                    finalSegments.Add(text.Trim());
                if (liveText.Apply(kind, text)) TextChanged?.Invoke(liveText.Text);
            });
            return (string.IsNullOrWhiteSpace(fullTranscript) ? string.Join(" ", finalSegments) : fullTranscript).Trim();
        }
    }

    /// <summary>The SDK objects behind one request; they only run with the native runtime and a loaded model.</summary>
    private sealed class FoundryStreamingAudio : IFoundryStreamingAudio
    {
        private readonly AudioSession audioSession;
        private readonly ItemQueue inputQueue = new();
        private readonly Request request = new();

        [ExcludeFromCodeCoverage(Justification = "Opens a native Foundry Local audio session, which needs the downloaded model loaded.")]
        private FoundryStreamingAudio(IModel model)
        {
            audioSession = new AudioSession(model);
            audioSession.SetStreaming(true);
            request.AddItem(AudioItem.CreateFormatDescriptor("pcm", SpeechClip.SampleRateHertz, 1));
            request.AddItem(inputQueue, takeOwnership: false);
        }

        [ExcludeFromCodeCoverage(Justification = "Opens a native Foundry Local audio session, which needs the downloaded model loaded.")]
        public static IFoundryStreamingAudio Open(IModel model) => new FoundryStreamingAudio(model);

        [ExcludeFromCodeCoverage(Justification = "Pushes into a native Foundry Local queue.")]
        public void Push(byte[] pcmBytes) => inputQueue.Push(BytesItem.CreateOwned(pcmBytes));

        [ExcludeFromCodeCoverage(Justification = "Marks a native Foundry Local queue finished.")]
        public void MarkFinished() => inputQueue.MarkFinished();

        [ExcludeFromCodeCoverage(Justification = "Reads a native Foundry Local streaming request.")]
        public async Task<string?> ReadAsync(Action<SpeechSegmentKind, string?> onSegment)
        {
            await using var stream = audioSession.ProcessStreamingRequestAsync(request);
            await foreach (var item in stream)
            {
                using (item)
                {
                    if (item is SpeechSegmentItem segment) onSegment(segment.Kind, segment.Text);
                }
            }
            using var finalResponse = await stream.FinalResponse;
            return finalResponse.OfType<SpeechResultItem>().FirstOrDefault()?.Text;
        }

        [ExcludeFromCodeCoverage(Justification = "Releases native Foundry Local objects.")]
        public void Dispose()
        {
            inputQueue.Dispose();
            request.Dispose();
            audioSession.Dispose();
        }
    }
}
