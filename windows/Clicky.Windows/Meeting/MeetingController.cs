using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Starts and stops meeting notes from the tray: loads the speech, speaker and voice-detector models, reads the meeting
/// documents, opens the panel, wires the audio sources through the echo check and the pause cutter into a
/// <see cref="MeetingSession"/>, and on stop writes
/// the notes file and unloads everything. Only one meeting runs at a time. All of this is wiring around real devices,
/// models and processes; the decisions it relies on live in the tested classes it calls.
/// </summary>
[System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification =
    "Opens the real microphone and sound output, loads the 670 MB speech model and starts Claude processes; its parts are tested on their own.")]
internal sealed class MeetingController(ClickyConfigurationStore configurationStore, Func<bool> isClickySpeaking, Dispatcher dispatcher)
{
    /// <summary>The documents' share of the warm session's prompt: about 30k tokens, under the session's 60k-token limit.</summary>
    internal const int DocumentCharacterLimit = 120_000;

    private MeetingRun? run;

    public bool IsRunning => run is not null;

    /// <summary>The running meeting's parts, for the end-to-end smoke test.</summary>
    internal MeetingSession? Session => run?.Session;
    internal MeetingPanelWindow? Panel => run?.Panel;
    internal TimeSpan MeetingTime => run?.Capture?.MeetingTime ?? TimeSpan.Zero;

    /// <summary>Raised on the UI thread when a meeting starts or its notes are saved.</summary>
    public event Action<bool>? RunningChanged;

    public static string MeetingsFolder(MeetingSettings settings) =>
        string.IsNullOrWhiteSpace(settings.Folder)
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ModelFileDownload.ModelsFolderPath))!, "meetings")
            : Environment.ExpandEnvironmentVariables(settings.Folder);

    public void Toggle()
    {
        if (run is { } running) _ = StopAsync(running);
        else Start();
    }

    private void Start()
    {
        ClickyConfiguration configuration = configurationStore.CurrentConfiguration;
        MeetingRun meeting = new(configuration, DateTime.Now);
        run = meeting;
        RunningChanged?.Invoke(true);
        meeting.Panel = new MeetingPanelWindow(new MeetingPanelActions(
            AnswerNow: () => _ = meeting.Session?.AnswerNowAsync(),
            SearchWeb: () => _ = meeting.Session?.SearchWebAsync(),
            SetAutoAnswer: isOn => { if (meeting.Session is { } session) session.AutoAnswer = isOn; },
            Stop: () => _ = StopAsync(meeting),
            CopyText: Companion.CompanionActions.Copy,
            OpenFile: filePath => Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true })));
        meeting.Panel.Show();
        meeting.Timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => meeting.Panel?.SetElapsed(DateTime.Now - meeting.StartedAt), dispatcher);
        _ = Task.Run(() => StartPartsAsync(meeting));
    }

    private async Task StartPartsAsync(MeetingRun meeting)
    {
        try
        {
            string meetingsFolder = MeetingsFolder(meeting.Configuration.Meeting);
            string documentsFolder = Path.Combine(meetingsFolder, "docs");
            Directory.CreateDirectory(documentsFolder);
            MeetingDocumentSet documents = MeetingDocuments.Load(documentsFolder, DocumentCharacterLimit);

            ShowStatus(meeting, "Loading the speech model…");
            meeting.Parakeet = new ParakeetTranscriber();
            meeting.Parakeet.Prepare(meeting.Configuration.Voice);
            await meeting.Parakeet.LoadTask.ConfigureAwait(false);
            if (!meeting.Parakeet.IsReady) throw new InvalidOperationException("the speech model (Parakeet) didn't load");
            ShowStatus(meeting, "Loading the speaker model…");
            meeting.Embedder = await SpeakerEmbedder.LoadAsync(status => ShowStatus(meeting, status), CancellationToken.None).ConfigureAwait(false);
            try
            {
                meeting.VoiceDetector = await SileroVoiceDetector.LoadAsync(status => ShowStatus(meeting, status), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: the voice detector (Silero VAD) didn't load ({exception.Message}); pauses are found by loudness.");
            }
            if (meeting.IsStopping) return;

            ClaudeCodeCliBackendSettings claude = meeting.Configuration.ClaudeCodeCli;
            ClaudeCodeCliBackendSettings Copy(string? model, bool webTools, bool keepAlive) => new()
            {
                ExecutablePath = claude.ExecutablePath, Model = model, Effort = claude.Effort, KeepSessionAlive = keepAlive, WebTools = webTools,
                ResponseTimeoutSeconds = Math.Max(claude.ResponseTimeoutSeconds, 120), SessionIdleMinutes = 240
            };
            ClaudeCodeCliBackendSettings live = Copy(claude.Model, webTools: false, keepAlive: true);
            ClaudeCodeCliBackendSettings search = Copy(claude.Model, webTools: true, keepAlive: true);
            ClaudeCodeCliBackendSettings notes = Copy(meeting.Configuration.Meeting.NotesModel, webTools: false, keepAlive: false);
            notes.ResponseTimeoutSeconds = 600; // An hour's transcript in one careful pass.
            meeting.Backends = [new ClaudeCodeCliChatBackend(() => live), new ClaudeCodeCliChatBackend(() => search), new ClaudeCodeCliChatBackend(() => notes)];

            ParakeetTranscriber parakeet = meeting.Parakeet;
            SpeakerEmbedder embedder = meeting.Embedder;
            object decodeLock = new(); // One decode at a time: the two channels share the model.
            MeetingSession session = new(new MeetingSessionParts(
                Transcribe: samples => { lock (decodeLock) return parakeet.TranscribeAsync(samples, CancellationToken.None).GetAwaiter().GetResult(); },
                SpeakerOf: samples => meeting.Speakers.Assign(embedder.Embed(samples), samples.Length / (double)SpeechClip.SampleRateHertz),
                LiveBackend: meeting.Backends[0], SearchBackend: meeting.Backends[1], NotesBackend: meeting.Backends[2],
                DocumentsText: documents.Text, DocumentNames: documents.UsedFiles, IsClickySpeaking: isClickySpeaking,
                RegroupSpeakers: meeting.Speakers.Regroup))
            {
                AutoAnswer = meeting.Configuration.Meeting.AutoAnswer
            };
            session.LineAdded += line => dispatcher.BeginInvoke(() => meeting.Panel?.AddLine(line));
            session.SuggestionChanged += suggestion => dispatcher.BeginInvoke(() => meeting.Panel?.ShowSuggestion(suggestion));
            meeting.Session = session;

            foreach (MeetingAudioSource source in MeetingAudioSources.All)
            {
                MeetingChannelSegmenter segmenter = new(source.Channel(), meeting.VoiceDetector?.CreateStream() ?? new LoudnessSpeechDetector());
                // Without headphones the mic hears the call too: those pieces are dropped before they're decoded.
                segmenter.PieceReady += source == MeetingAudioSource.Microphone
                    ? piece => { if (!meeting.EchoGate.IsEcho(piece)) session.AddPiece(piece); }
                    : session.AddPiece;
                meeting.Segmenters[source] = segmenter;
            }
            meeting.Capture = new MeetingAudioCapture();
            meeting.Capture.SamplesCaptured += (source, samples, arrivedAt) =>
            {
                // The sound output sends nothing while the call is quiet: that time becomes silence, so every source keeps one clock.
                TimeSpan start = arrivedAt - TimeSpan.FromSeconds(samples.Length / (double)SpeechClip.SampleRateHertz);
                MeetingChannelSegmenter segmenter = meeting.Segmenters[source];
                segmenter.AppendSilenceUntil(start);
                segmenter.Append(samples);
                if (source != MeetingAudioSource.Microphone) meeting.EchoGate.AddOutput(start, samples);
            };
            await meeting.Capture.StartAsync().ConfigureAwait(false);
            string documentNote = documents.UsedFiles.Count == 0 ? $"no documents in {documentsFolder}" : $"{documents.UsedFiles.Count} document(s) loaded";
            ShowStatus(meeting, $"Listening ({documentNote}). Paste the consent note in the meeting chat.");
            Console.WriteLine($"Meeting started: {documents.UsedFiles.Count} document(s), {documents.Text.Length} characters.");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting couldn't start: {exception}");
            ShowStatus(meeting, $"Couldn't start: {exception.Message}");
        }
    }

    private async Task StopAsync(MeetingRun meeting)
    {
        if (meeting.IsStopping) return;
        meeting.IsStopping = true;
        meeting.Timer?.Stop();
        meeting.Capture?.Dispose();
        foreach (MeetingChannelSegmenter segmenter in meeting.Segmenters.Values) segmenter.Flush();
        TimeSpan duration = DateTime.Now - meeting.StartedAt;
        try
        {
            if (meeting.Session is not { } session)
            {
                meeting.Panel?.Close();
                return;
            }
            ShowStatus(meeting, "Saving the transcript and writing the notes…");
            string notesFilePath = await Task.Run(() => session.FinishAsync(MeetingsFolder(meeting.Configuration.Meeting), meeting.StartedAt, duration, CancellationToken.None));
            Console.WriteLine($"Meeting notes saved ({session.Transcript.Snapshot().Count} lines, {duration.TotalMinutes:F0} min).");
            await dispatcher.InvokeAsync(() => meeting.Panel?.ShowSaved(notesFilePath));
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting notes couldn't be saved: {exception}");
            await dispatcher.InvokeAsync(() => meeting.Panel?.ShowSaveFailed(exception.Message));
        }
        finally
        {
            meeting.Speakers.Clear(); // The voices' fingerprints never outlive the meeting.
            foreach (ICompanionChatBackend backend in meeting.Backends) backend.Shutdown();
            meeting.Embedder?.Dispose();
            meeting.VoiceDetector?.Dispose();
            meeting.Parakeet?.Dispose();
            run = null;
            await dispatcher.InvokeAsync(() => RunningChanged?.Invoke(false));
        }
    }

    private void ShowStatus(MeetingRun meeting, string status) => dispatcher.BeginInvoke(() => meeting.Panel?.SetStatus(status));

    /// <summary>Everything one meeting holds, so stopping can release it all.</summary>
    private sealed class MeetingRun(ClickyConfiguration configuration, DateTime startedAt)
    {
        public ClickyConfiguration Configuration { get; } = configuration;
        public DateTime StartedAt { get; } = startedAt;
        public MeetingPanelWindow? Panel { get; set; }
        public DispatcherTimer? Timer { get; set; }
        public ParakeetTranscriber? Parakeet { get; set; }
        public SpeakerEmbedder? Embedder { get; set; }
        public SileroVoiceDetector? VoiceDetector { get; set; }
        public SpeakerClusterer Speakers { get; } = new();
        public MeetingEchoGate EchoGate { get; } = new();
        public ICompanionChatBackend[] Backends { get; set; } = [];
        public MeetingSession? Session { get; set; }
        public Dictionary<MeetingAudioSource, MeetingChannelSegmenter> Segmenters { get; } = [];
        public MeetingAudioCapture? Capture { get; set; }
        public volatile bool IsStopping;
    }
}
