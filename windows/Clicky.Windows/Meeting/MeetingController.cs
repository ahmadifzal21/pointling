using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Starts meeting notes (the tray, the meeting shortcut, the "meeting detected" offer) and stops them from the panel: loads the speech, speaker and voice-detector models, reads the meeting
/// documents, opens the panel, wires the audio sources through the echo canceller, the echo check and the pause cutter into a
/// <see cref="MeetingSession"/>, and on stop writes
/// the notes file and unloads everything. Only one meeting runs at a time. All of this is wiring around real devices,
/// models and processes; the decisions it relies on live in the tested classes it calls.
/// </summary>
[System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage(Justification =
    "Opens the real microphone and sound output, loads the 670 MB speech model and starts Claude processes; its parts are tested on their own.")]
/// <param name="openSettings">Opens Settings at a page: the panel's "Add a service key…" goes to the Meetings page.</param>
/// <param name="captureScreen">The user's screens, labelled, for answers while "My screen" is on; runs on the UI thread.</param>
internal sealed class MeetingController(ClickyConfigurationStore configurationStore, Func<bool> isClickySpeaking, Dispatcher dispatcher,
    Action<string?>? openSettings = null, Func<Task<IReadOnlyList<LabeledScreenshotImage>>>? captureScreen = null)
{
    /// <summary>How long a service has for its last words: when the meeting stops, and when the user switches away from it.</summary>
    private static readonly TimeSpan LastWordsTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// When Clicky quits mid-meeting: the services' last words, then the notes pass, are cut short so the transcript is saved
    /// within a few seconds; past <see cref="ExitTimeout"/> quitting goes on without it.
    /// </summary>
    private static readonly TimeSpan ExitLastWordsTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ExitNotesTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The documents' share of the warm session's prompt: about 100k tokens (<see cref="MeetingDocuments.Cost"/> counts a wide
    /// character as 4), under <see cref="SessionTokenLimit"/> with room for the conversation; a bigger set would have its session
    /// restart every turn.
    /// </summary>
    internal const int DocumentCharacterLimit = 400_000;

    /// <summary>
    /// The live and search sessions start afresh past this many input tokens (the backend's 60k is too small for the documents).
    /// Below Claude Code's own compaction on a 200k model (about 165k), which would otherwise run inside a live answer.
    /// </summary>
    internal const int SessionTokenLimit = 150_000;

    // shortcut: remembered only until Pointling quits, so the first folder list after a restart opens at Documents; save it in the settings if that annoys.
    private string? lastPickedFolder;

    private MeetingRun? run;

    public bool IsRunning => run is not null;

    /// <summary>The running meeting's parts, for the end-to-end smoke test.</summary>
    internal MeetingSession? Session => run?.Session;
    internal MeetingPanelWindow? Panel => run?.Panel;
    internal TimeSpan MeetingTime => run?.Capture?.MeetingTime ?? TimeSpan.Zero;

    /// <summary>The running meeting's echo canceller: <see cref="MeetingEchoCanceller.Enabled"/> can be switched off with headphones.</summary>
    internal MeetingEchoCanceller? EchoCanceller => run?.EchoCanceller;

    /// <summary>Raised on the UI thread when a meeting starts or its notes are saved.</summary>
    public event Action<bool>? RunningChanged;

    public static string MeetingsFolder(MeetingSettings settings) =>
        string.IsNullOrWhiteSpace(settings.Folder)
            ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ModelFileDownload.ModelsFolderPath))!, "meetings")
            : Environment.ExpandEnvironmentVariables(settings.Folder);

    /// <summary>
    /// The meeting shortcut and the tray's item: brings the running meeting's window back (it has no taskbar button), else
    /// starts meeting notes. It never stops them: that is the window's Stop &amp; save.
    /// </summary>
    public void ShowOrStart()
    {
        if (run is not { } running) Start();
        else running.Panel?.ShowAgain();
    }

    /// <summary>Starts meeting notes, or stops and saves the running ones: the real-meeting test harnesses.</summary>
    public void Toggle()
    {
        if (run is { } running)
        {
            running.Panel?.ShowSaving(); // As after the panel's own Stop & save: its ✕ stays off until the save ends.
            _ = StopAsync(running);
        }
        else Start();
    }

    private void Start()
    {
        ClickyConfiguration configuration = configurationStore.CurrentConfiguration;
        MeetingRun meeting = new(configuration, DateTime.Now);
        meeting.Stop = new MeetingStop(() => StopListeningAsync(meeting), () => SaveNotesAsync(meeting));
        run = meeting;
        RunningChanged?.Invoke(true);
        meeting.Panel = new MeetingPanelWindow(new MeetingPanelActions(
            AnswerNow: () => _ = meeting.Session?.AnswerNowAsync(),
            SearchWeb: () => _ = meeting.Session?.SearchWebAsync(),
            SetAutoAnswer: isOn => { if (meeting.Session is { } session) session.AutoAnswer = isOn; },
            Stop: () => _ = StopAsync(meeting),
            CopyText: Companion.CompanionActions.Copy,
            OpenFile: filePath => Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true })?.Dispose(),
            SetPeopleCount: count => SetPeopleCount(meeting, count, setByUser: true),
            SetMicTranscribed: isOn => meeting.MicTranscribedByUser = isOn,
            SetScreenIncluded: isOn => meeting.ScreenIncluded = isOn,
            TranscriberChoices: () => MeetingTranscriberChoices.For(configurationStore.CurrentConfiguration.Meeting.Transcription,
                meeting.Route?.Provider ?? MeetingTranscriberChoices.Resolve(configurationStore.CurrentConfiguration.Meeting.Transcription, meeting.Provider),
                meeting.LocalName),
            ChooseTranscriber: choice => ChooseTranscriber(meeting, choice),
            CorrectSpeakers: new MeetingSpeakerCorrections(
                OtherSpeakers: lineId => meeting.Session is { } session
                    ? [.. session.OtherSpeakers(lineId).Select(speaker => (speaker, meeting.Attendees.Display($"Speaker {speaker}")))] : [],
                SameSpeakerAs: (lineId, speaker) => meeting.Session?.SameSpeakerAs(lineId, speaker),
                SomeoneElse: lineId => meeting.Session?.SomeoneElse(lineId)),
            ListDevices: () => MeetingAudioDevices.ListOptions(configurationStore.CurrentConfiguration.Meeting),
            // Saved for the next meeting too; the running one follows through the settings change.
            ChooseDevice: option => configurationStore.UpdateAndSave(configuration => MeetingAudioDevices.Choose(configuration.Meeting, option)),
            ChooseFolder: folder => ChooseFolder(meeting, folder))) { BrowseStartFolder = lastPickedFolder };
        // After a failed save, closing the panel (Close anyway) gives the meeting up; at any other time it keeps running or saving.
        meeting.Panel.Closed += (_, _) =>
        {
            meeting.PanelClosed = true;
            if (meeting.Stop.LastSaveFailed) Release(meeting);
        };
        // A clearly new voice past the count: the meeting window is checked now, and the count goes up only if it shows someone joined.
        meeting.Speakers.VoiceBeyondExpected += meeting.Attendees.RequestCheck;
        meeting.Panel.Show();
        _ = Task.Run(() => FollowCallButtonsAsync(meeting));
        meeting.Timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => meeting.Panel?.SetElapsed(DateTime.Now - meeting.StartedAt), dispatcher);
        meeting.Starting = Task.Run(() => StartPartsAsync(meeting));
    }

    private async Task StartPartsAsync(MeetingRun meeting)
    {
        try
        {
            string defaultDocumentsFolder = DocumentsFolder(meeting);
            Directory.CreateDirectory(defaultDocumentsFolder);
            MeetingDocumentSet defaultDocuments = MeetingDocuments.Load(defaultDocumentsFolder, DocumentCharacterLimit);
            // A folder picked on the panel meanwhile is read by its own task, and wins.
            lock (meeting) if (meeting.ChosenFolder is null) meeting.Documents = defaultDocuments;

            MeetingTranscriptionSettings transcription = meeting.Configuration.Meeting.Transcription;
            string provider = meeting.Provider;
            string missingKeyNote = "";
            if (transcription.GetService(provider) is { HasKey: false })
            {
                missingKeyNote = $" No {MeetingTranscriptionSettings.DisplayName(provider)} key is saved, so this PC transcribes it; add the key in Settings.";
                Console.WriteLine($"Meeting: {provider} has no key; using local transcription.");
            }
            const string localName = MeetingTranscriptionSettings.LocalModelName;
            ShowTranscriber(meeting, MeetingTranscriberChoices.Resolve(transcription, provider));
            // Not awaited: quitting waits for start-up on the UI thread.
            _ = dispatcher.BeginInvoke(() => { if (meeting.Panel is { } panel) panel.ReadsNames = meeting.Configuration.Meeting.ReadNames; });

            ShowStatus(meeting, $"Loading the speech model ({localName})…");
            (ISpeechToTextTranscriber engine, Task loaded, Func<bool> isReady) = LocalEngine();
            meeting.LocalEngine = engine;
            engine.StatusChanged += status => ShowStatus(meeting, status);
            await loaded.ConfigureAwait(false);
            if (!isReady())
            {
                // With a cloud service the local model only fills gaps, so the meeting goes on without it.
                if (meeting.CloudName is not { } cloudName) throw new InvalidOperationException($"the speech model ({localName}) didn't load");
                Console.WriteLine($"Meeting: {localName} didn't load; {cloudName} hears the meeting with no local fallback.");
                engine.Dispose();
                meeting.LocalEngine = null;
            }
            else Console.WriteLine($"Meeting: local speech model {localName} ready.");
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
                ResponseTimeoutSeconds = Math.Max(claude.ResponseTimeoutSeconds, 120), SessionIdleMinutes = 240, SessionInputTokenLimit = SessionTokenLimit
            };
            ClaudeCodeCliBackendSettings live = Copy(claude.Model, webTools: false, keepAlive: true);
            ClaudeCodeCliBackendSettings search = Copy(claude.Model, webTools: true, keepAlive: true);
            ClaudeCodeCliBackendSettings notes = Copy(meeting.Configuration.Meeting.NotesModel, webTools: false, keepAlive: false);
            notes.ResponseTimeoutSeconds = 600; // An hour's transcript in one careful pass.
            // Reads the meeting window's screenshots: a short, one-off request each time, so no kept session.
            ClaudeCodeCliBackendSettings attendees = Copy("sonnet", webTools: false, keepAlive: false);
            meeting.Backends = [new ClaudeCodeCliChatBackend(() => live), new ClaudeCodeCliChatBackend(() => search), new ClaudeCodeCliChatBackend(() => notes),
                new ClaudeCodeCliChatBackend(() => attendees)];

            ISpeechToTextTranscriber? localEngine = meeting.LocalEngine;
            SpeakerEmbedder embedder = meeting.Embedder;
            MeetingDocumentSet documents;
            lock (meeting) documents = meeting.Documents;
            object decodeLock = new(); // One decode at a time: the two channels share the model.
            meeting.TranscribeLocally = localEngine is null ? null
                : samples => { lock (decodeLock) return localEngine.TranscribeAsync(samples, CancellationToken.None).GetAwaiter().GetResult(); };
            MeetingSession session = new(new MeetingSessionParts(
                // Whatever hears the meeting when the piece's turn comes: the user can switch mid-meeting.
                Transcribe: samples => meeting.Route!.Transcribe(samples),
                // A cloud line too short to compare voices is labelled with the closest speaker so far.
                SpeakerOf: meeting.Speakers.Classify,
                LiveBackend: meeting.Backends[0], SearchBackend: meeting.Backends[1], NotesBackend: meeting.Backends[2],
                DocumentsText: documents.Text, DocumentNames: documents.UsedFiles, IsClickySpeaking: isClickySpeaking,
                RegroupSpeakers: meeting.Speakers.Regroup,
                SpeakerNames: () => meeting.Attendees.NamesBySpeaker,
                UncertainFinalSpeakers: () => meeting.Speakers.UncertainFinalSpeakers,
                // A speaker the service told apart itself is a new speaker, taken as the service says (once it can be fingerprinted).
                EnrollSpeaker: meeting.Speakers.Enroll,
                VoicePrintOf: samples => samples.Length < SpeechClip.SampleRateHertz / 2 ? null : embedder.Embed(samples),
                // The panel's corrections: the voice check and the names read from the meeting window follow a merge.
                MergeSpeakers: (merged, kept) => { meeting.Speakers.Merge(merged, kept); meeting.Attendees.MergeSpeakers(merged, kept); },
                SeparateSpeaker: meeting.Speakers.Separate,
                ScreenForAnswer: captureScreen is null ? null
                    // Not once Stop & save is pressed (checked again when the UI thread gets to it): answers to the last words
                    // don't see what's on the screen after the call.
                    : () => meeting.ScreenIncluded && !meeting.IsStopping
                        ? dispatcher.InvokeAsync(() => meeting.IsStopping ? NoScreen() : captureScreen()).Task.Unwrap() : NoScreen()))
            {
                AutoAnswer = meeting.Configuration.Meeting.AutoAnswer
            };
            session.LineAdded += line => dispatcher.BeginInvoke(() => meeting.Panel?.AddLine(line with { Speaker = meeting.Attendees.Display(line.Speaker) }));
            session.LinesChanged += lines => dispatcher.BeginInvoke(() =>
                meeting.Panel?.UpdateLines([.. lines.Select(line => line with { Speaker = meeting.Attendees.Display(line.Speaker) })]));
            session.SuggestionChanged += suggestion => dispatcher.BeginInvoke(() => meeting.Panel?.ShowSuggestion(suggestion));
            lock (meeting)
            {
                meeting.Session = session;
                // A folder picked while the session was being made.
                if (!ReferenceEquals(meeting.Documents, documents)) session.SetDocuments(meeting.Documents.Text, meeting.Documents.UsedFiles);
            }
            MeetingTranscriberRoute route;
            lock (meeting) // A pick in the panel while the models loaded is what this route starts with.
            {
                (MeetingTranscriberPlan startingPlan, string? planProblem) =
                    MeetingTranscriberChoices.StartingPlan(meeting.Provider, provider => PlanFor(meeting, provider));
                if (planProblem is not null)
                {
                    Console.WriteLine($"Meeting: {planProblem}");
                    meeting.CloudProblem = planProblem; // Shown with the "Listening" status.
                }
                route = meeting.Route = new MeetingTranscriberRoute(startingPlan, (source, piece) =>
                {
                    // Without headphones the mic hears the call too: those pieces are dropped before they're decoded.
                    if (source != MeetingAudioSource.Microphone || !meeting.EchoGate.IsEcho(piece)) session.AddPiece(piece);
                });
                ShowTranscriber(meeting, route.Provider);
            }

            foreach (MeetingAudioSource source in MeetingAudioSources.All)
            {
                MeetingChannelSegmenter segmenter = new(source.Channel(), meeting.VoiceDetector?.CreateStream() ?? new LoudnessSpeechDetector());
                segmenter.PieceReady += piece => route.PieceReady(source, piece);
                meeting.Segmenters[source] = segmenter;
            }
            meeting.Capture = new MeetingAudioCapture();
            meeting.Capture.UseDevices(meeting.Configuration.Meeting.MicrophoneDevice, meeting.Configuration.Meeting.OutputDevice);
            meeting.Capture.DeviceNote += note => ShowStatus(meeting, note);
            meeting.Capture.CallHeardOnChanged += heardOn =>
            {
                // On headphones the mic can't hear the call: no echo to take out, and no start-up mute to lose words to.
                meeting.EchoCanceller.Enabled = heardOn.OnHeadphones != true;
                Console.WriteLine($"Meeting: echo canceller {(meeting.EchoCanceller.Enabled ? "on" : "off")} (call heard on {heardOn.Kind}).");
                dispatcher.BeginInvoke(() => meeting.Panel?.SetCallHeardOn(heardOn));
            };
            MeetingAudioCapture capture = meeting.Capture;
            meeting.FollowDeviceSettings = configuration =>
                Task.Run(() => capture.UseDevices(configuration.Meeting.MicrophoneDevice, configuration.Meeting.OutputDevice));
            configurationStore.ConfigurationChanged += meeting.FollowDeviceSettings;
            meeting.Capture.SamplesCaptured += (source, samples, arrivedAt) =>
            {
                // The sound output sends nothing while the call is quiet: that time becomes silence, so every source keeps one clock.
                TimeSpan start = arrivedAt - TimeSpan.FromSeconds(samples.Length / (double)SpeechClip.SampleRateHertz);
                // Without headphones the mic hears the call: the PC's sound is taken out before anything else hears the mic.
                if (source == MeetingAudioSource.Microphone) (samples, start) = (meeting.EchoCanceller.Process(start, samples), start - MeetingEchoCanceller.Latency);
                else meeting.EchoCanceller.AddReference(source, start, samples);
                // Muted in the call, or switched off on the panel: the user's mic is heard as silence, so the clock runs on.
                if (source == MeetingAudioSource.Microphone && (!meeting.MicTranscribedByUser || meeting.MicMutedInCall)) samples = new float[samples.Length];
                MeetingChannelSegmenter segmenter = meeting.Segmenters[source];
                segmenter.AppendSilenceUntil(start);
                segmenter.Append(samples);
                if (source != MeetingAudioSource.Microphone) meeting.EchoGate.AddOutput(start, samples);
                // Clicky's own voice comes back through the sound output: the service hears silence instead.
                route.Append(source, start, samples, silenceForService: source != MeetingAudioSource.Microphone && isClickySpeaking());
            };
            await meeting.Capture.StartAsync().ConfigureAwait(false);
            // A service that already turned the key down said so during start-up; that stays in the status.
            if (meeting.Configuration.Meeting.ReadNames) _ = Task.Run(() => ReadAttendeesAsync(meeting, session));
            ShowStatus(meeting, $"Listening ({DocumentNote(meeting)}). Paste the consent note in the meeting chat.{missingKeyNote}" +
                (meeting.CloudProblem is { } problem ? " " + problem : "") + (meeting.Capture.DeviceProblem is { } deviceProblem ? " " + deviceProblem : ""));
            Console.WriteLine($"Meeting started: {meeting.Documents.UsedFiles.Count} document(s), {meeting.Documents.Text.Length} characters.");
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting couldn't start: {exception}");
            ShowStatus(meeting, $"Couldn't start: {exception.Message}");
            _ = dispatcher.BeginInvoke(() => meeting.Panel?.ShowAgain()); // Hidden right after starting: the failure has to be seen.
        }
    }

    private static Task<IReadOnlyList<LabeledScreenshotImage>> NoScreen() => Task.FromResult<IReadOnlyList<LabeledScreenshotImage>>([]);

    /// <summary>Where this meeting's documents are read from: the folder picked on the panel, else "docs" in the meetings folder.</summary>
    private static string DocumentsFolder(MeetingRun meeting) =>
        meeting.ChosenFolder ?? Path.Combine(MeetingsFolder(meeting.Configuration.Meeting), "docs");

    private static string DocumentNote(MeetingRun meeting)
    {
        MeetingDocumentSet documents = meeting.Documents;
        string folder = DocumentsFolder(meeting);
        if (documents.UsedFiles.Count == 0) return $"no documents in {folder}";
        return $"{documents.UsedFiles.Count} document(s) loaded from {folder}" +
            (documents.Skipped.Count > 0 ? $", {documents.Skipped.Count} left out or cut short" : "");
    }

    /// <summary>
    /// A folder picked on the panel (UI thread), for this meeting only: its documents replace the ones read so far, and the
    /// notes are saved in it. Read off the UI thread; the latest pick wins.
    /// </summary>
    private void ChooseFolder(MeetingRun meeting, string folder)
    {
        if (meeting.IsStopping) return;
        lastPickedFolder = meeting.ChosenFolder = folder;
        ShowStatus(meeting, $"Reading the documents in {folder}…");
        _ = Task.Run(() =>
        {
            try
            {
                MeetingDocumentSet documents = MeetingDocuments.Load(folder, DocumentCharacterLimit);
                lock (meeting)
                {
                    // A later pick won; or the meeting stopped while this folder was read, and nothing may start a Claude session now.
                    if (meeting.ChosenFolder != folder || meeting.IsStopping) return;
                    meeting.Documents = documents;
                    meeting.Session?.SetDocuments(documents.Text, documents.UsedFiles);
                }
                Console.WriteLine($"Meeting: folder picked on the panel: {documents.UsedFiles.Count} document(s), {documents.Text.Length} characters.");
                string note = DocumentNote(meeting);
                ShowStatus(meeting, $"{char.ToUpperInvariant(note[0])}{note[1..]}. The notes will be saved there too.");
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: the picked folder couldn't be read ({exception.GetType().Name}).");
                ShowStatus(meeting, $"Couldn't read {folder}: {exception.Message}");
            }
        });
    }

    /// <summary>
    /// Stop &amp; save, from the panel (or Toggle in the test harnesses; UI thread). The meeting stops once. A failed save keeps the meeting, so the
    /// next press saves the same notes again; what the meeting holds is let go once they are saved.
    /// </summary>
    private async Task StopAsync(MeetingRun meeting)
    {
        try
        {
            string? notesFilePath = await meeting.Stop.RunAsync().ConfigureAwait(false);
            _ = dispatcher.BeginInvoke(() =>
            {
                if (notesFilePath is null) meeting.Panel?.Close();
                else meeting.Panel?.ShowSaved(notesFilePath);
            });
            Release(meeting);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting notes couldn't be saved: {exception}");
            _ = dispatcher.BeginInvoke(() => meeting.Panel?.ShowSaveFailed(exception.Message));
        }
    }

    /// <summary>Stops hearing the meeting: the capture closes, the last pieces are cut and the services send their last words.</summary>
    private async Task StopListeningAsync(MeetingRun meeting)
    {
        meeting.IsStopping = true; // Start-up gives up at its next check.
        meeting.Duration = DateTime.Now - meeting.StartedAt;
        meeting.Timer?.Stop();
        // Start-up may still be loading the models or opening the capture: it ends first, so everything it made is let go here.
        await meeting.Starting.ConfigureAwait(false);
        configurationStore.ConfigurationChanged -= meeting.FollowDeviceSettings;
        meeting.Capture?.Dispose();
        foreach (MeetingChannelSegmenter segmenter in meeting.Segmenters.Values) segmenter.Flush();
        MeetingTranscriberRoute? route;
        lock (meeting) route = meeting.Route;
        if (route is null) return;
        if (route.IsStreaming) ShowStatus(meeting, $"Getting the last words from {meeting.CloudName}…");
        // Whatever the services never covered (a switched-away one's too) is decoded here, before the notes.
        await route.FinishAsync(meeting.LastWordsTimeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the notes file; null when the meeting never got going. It goes into the folder picked on the panel; when that
    /// folder can't be written (a read-only share, a drive's root), and when none was picked, into the folder the settings name
    /// now, so one fixed in Settings after a failed save is used for the next try.
    /// </summary>
    private async Task<string?> SaveNotesAsync(MeetingRun meeting)
    {
        if (meeting.Session is not { } session) return null;
        ShowStatus(meeting, "Saving the transcript and writing the notes…");
        Task<string> SaveInto(string folder) =>
            Task.Run(() => session.FinishAsync(folder, meeting.StartedAt, meeting.Duration, meeting.NotesCancellation.Token));
        string notesFilePath;
        try
        {
            notesFilePath = await SaveInto(meeting.ChosenFolder ?? MeetingsFolder(configurationStore.CurrentConfiguration.Meeting)).ConfigureAwait(false);
        }
        catch (Exception exception) when (meeting.ChosenFolder is not null)
        {
            // The notes are made once: this only writes the same file again, where Settings says.
            Console.WriteLine($"Meeting: the notes couldn't be saved in the picked folder ({exception.GetType().Name}); saving them in the meetings folder.");
            notesFilePath = await SaveInto(MeetingsFolder(configurationStore.CurrentConfiguration.Meeting)).ConfigureAwait(false);
        }
        Console.WriteLine($"Meeting notes saved ({session.Transcript.Snapshot().Count} lines, {meeting.Duration.TotalMinutes:F0} min).");
        return notesFilePath;
    }

    /// <summary>
    /// Clicky is quitting (UI thread): a running meeting is stopped and saved, or a failed save tried again, waiting
    /// <see cref="ExitTimeout"/> at most; then everything it held is let go, saved or not.
    /// </summary>
    public void StopForExit()
    {
        if (run is not { } meeting) return;
        if (!meeting.IsStopping) meeting.LastWordsTimeout = ExitLastWordsTimeout;
        meeting.NotesCancellation.CancelAfter(ExitNotesTimeout); // The notes pass is cut short; the transcript is saved alone.
        // Off the UI thread, which waits here: nothing the stop awaits can need it.
        if (!Task.Run(() => StopAsync(meeting)).Wait(ExitTimeout)) Console.WriteLine("Meeting: Pointling quit before the meeting's notes were saved.");
        Release(meeting);
    }

    /// <summary>Lets go of everything the meeting held, once: the voices' fingerprints, the Claude processes and the models.</summary>
    private void Release(MeetingRun meeting)
    {
        lock (meeting)
        {
            if (meeting.IsReleased) return;
            meeting.IsReleased = true;
        }
        meeting.Speakers.Clear(); // The voices' fingerprints never outlive the meeting; the route already cleared its audio.
        foreach (ICompanionChatBackend backend in meeting.Backends) backend.Shutdown();
        meeting.Embedder?.Dispose();
        meeting.VoiceDetector?.Dispose();
        meeting.LocalEngine?.Dispose();
        run = null;
        dispatcher.BeginInvoke(() => RunningChanged?.Invoke(false));
    }

    private void ShowStatus(MeetingRun meeting, string status) => dispatcher.BeginInvoke(() => meeting.Panel?.SetStatus(status));

    /// <summary>
    /// Takes the scheduled screenshots of the meeting app's window (only that window) and reads who is on the call. Names are
    /// matched to voices once the transcript has the lines for that moment. Nothing is kept but the names and the count; names
    /// reach the log only with logText on.
    /// </summary>
    private async Task ReadAttendeesAsync(MeetingRun meeting, MeetingSession session)
    {
        MeetingAttendeeReader reader = new(meeting.Backends[3], meeting.Configuration.LogText);
        // Long enough for the lines spoken at the screenshot to be transcribed: about 11 s locally, 5 s through a service.
        TimeSpan transcriptCatchUp = TimeSpan.FromSeconds(15);
        while (!meeting.IsStopping)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                TimeSpan now = meeting.Capture?.MeetingTime ?? TimeSpan.Zero;
                if (meeting.IsStopping || !meeting.Attendees.ShouldSnap(now, session.Transcript.Snapshot())) continue;
                // No meeting window (or a minimised one): offered again in 30 s.
                if (MeetingWindowFinder.PickMeetingWindow(MeetingWindowFinder.EnumerateTopLevelWindows()) is not { } window) continue;
                if (await MeetingWindowCapture.CaptureWindowAsJpegAsync(window.Window.Handle, CancellationToken.None).ConfigureAwait(false) is not { } jpeg) continue;
                MeetingAttendeeSnapshot? snapshot = await reader.ReadAsync(
                    new LabeledScreenshotImage(jpeg, $"{window.Platform} meeting window"), now, CancellationToken.None).ConfigureAwait(false);
                if (snapshot is null) continue;
                meeting.Attendees.Snapped(now);
                while (!meeting.IsStopping && (meeting.Capture?.MeetingTime ?? TimeSpan.Zero) < now + transcriptCatchUp)
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                (int highlighted, int talking) = meeting.Attendees.Add(snapshot, session.Transcript.Snapshot());
                Console.WriteLine($"Meeting names: {window.Platform} window read at {now:hh\\:mm\\:ss}: {snapshot.AttendeeCount?.ToString() ?? "unknown"} people " +
                    $"({snapshot.CountSource}, {snapshot.Layout}), {highlighted} highlighted, {talking} voice(s) talking, " +
                    $"{meeting.Attendees.NamesBySpeaker.Count} speaker(s) named so far.");
                if (meeting.Attendees.AttendeeCount is { } count && (!meeting.PeopleCountSetByUser || count > meeting.Speakers.ExpectedSpeakers + 1))
                    SetPeopleCount(meeting, count, setByUser: false);
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting names: reading the meeting window failed ({exception.GetType().Name}); trying again later.");
            }
        }
    }

    /// <summary>
    /// Reads the meeting app's mute button every second: while the user is muted there, Clicky leaves their mic out too. When
    /// no mute button can be read (the call window closed, a share toolbar hides it), the last known state stays. Runs from
    /// the panel's opening until it closes, past Stop &amp; save: Open notes and Settings wait while the user shares.
    /// </summary>
    private async Task FollowCallButtonsAsync(MeetingRun meeting)
    {
        while (!meeting.PanelClosed)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            try
            {
                IReadOnlyList<TopLevelWindow> windows = MeetingWindowFinder.EnumerateTopLevelWindows();
                MeetingWindowCandidate? window = MeetingWindowFinder.PickMeetingWindow(windows);
                IReadOnlyList<string> buttons = window is null ? [] : MeetingMuteWatch.ReadButtonNames(window.Window.Handle);
                if (window is not null)
                {
                    meeting.CallProcessName = window.Window.ProcessName;
                    if (MeetingMuteWatch.IsMuted(buttons) is { } muted && muted != meeting.MicMutedInCall)
                    {
                        meeting.MicMutedInCall = muted;
                        Console.WriteLine($"Meeting: {(muted ? "muted" : "unmuted")} in {window.Platform}; your mic is {(muted ? "left out" : "transcribed again")}.");
                        await dispatcher.InvokeAsync(() => meeting.Panel?.SetMicMutedInCall(muted));
                    }
                }
                if (meeting.CallProcessName is not { } callProcess) continue;
                // shortcut: a browser tab shared from another tab reads as not sharing (the Meet tab, with its button, is behind);
                // "My screen" then goes off and the user turns it on, which sticks. Read the tab strip if that annoys.
                bool sharing = MeetingMuteWatch.IsSharing([.. buttons, .. MeetingMuteWatch.SharingBars(windows, callProcess, window?.Window.Handle ?? IntPtr.Zero)
                    .SelectMany(bar => MeetingMuteWatch.ReadButtonNames(bar.Handle))]);
                if (sharing == meeting.SharingInCall) continue;
                meeting.SharingInCall = sharing;
                // Only with the meeting window's screenshots allowed (Read names): sharing then also shows answers every screen.
                // The panel turns "My screen" (and ScreenIncluded) to this unless the user has flipped it.
                bool includeScreen = sharing && meeting.Configuration.Meeting.ReadNames;
                Console.WriteLine($"Meeting: {(sharing ? "sharing the screen" : "stopped sharing")}.");
                await dispatcher.InvokeAsync(() => meeting.Panel?.SetSharing(sharing, includeScreen));
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: couldn't read the call's buttons ({exception.GetType().Name}).");
            }
        }
    }

    /// <summary>The panel's − / + for the running meeting, for the recording harness.</summary>
    internal void SetPeopleCount(int count)
    {
        if (run is { } meeting) SetPeopleCount(meeting, count, setByUser: true);
    }

    /// <summary>People on the call, the user included (0: not known). The voice check expects one voice fewer: the user is "Me".</summary>
    private void SetPeopleCount(MeetingRun meeting, int count, bool setByUser)
    {
        if (setByUser) meeting.PeopleCountSetByUser = count > 0;
        meeting.Speakers.ExpectedSpeakers = count > 1 ? count - 1 : 0;
        if (!setByUser) dispatcher.BeginInvoke(() => meeting.Panel?.SetPeopleCount(count));
        Console.WriteLine($"Meeting: {(count > 0 ? $"{count} people" : "people count automatic")} ({(setByUser ? "set in the panel" : "worked out")}).");
    }

    /// <summary>
    /// The local speech model, starting to load: whisper.cpp base.en (on the GPU through Vulkan when it can). Each meeting gets
    /// its own instance, released when it ends.
    /// </summary>
    private static (ISpeechToTextTranscriber Engine, Task Loaded, Func<bool> IsReady) LocalEngine()
    {
        WhisperLocalTranscriber whisper = new();
        whisper.Prepare(new VoiceSettings { WhisperModel = "base.en" });
        return (whisper, whisper.LoadTask, () => whisper.IsReady);
    }

    private void ShowSource(MeetingRun meeting, string source) => dispatcher.BeginInvoke(() => meeting.Panel?.SetSource(source));

    /// <summary>The per-piece request of an OpenAI- or Gemini-compatible service.</summary>
    private static Func<float[], CancellationToken, Task<string>> PieceService(string provider, MeetingServiceSettings service, string language)
    {
        if (provider == MeetingTranscriptionSettings.GeminiCompatibleProvider) return new GeminiPieceTranscriber(service, language).TranscribeAsync;
        ApiDictationTranscriber openAi = new(service.BaseUrl, service.Model, service.ApiKey, language, "", 60,
            "meeting transcription API", "meeting.transcription.openAiCompatible");
        return openAi.TranscribeAsync;
    }

    /// <summary>
    /// A pick in the panel's list: saved, so the tray, Settings and the next meeting agree, and the running meeting switches to
    /// it. Before the models have loaded it only changes what the meeting starts with. Runs on the UI thread, one pick at a time.
    /// </summary>
    private void ChooseTranscriber(MeetingRun meeting, MeetingTranscriberChoice choice)
    {
        if (choice.Provider is not { } provider)
        {
            openSettings?.Invoke(Settings.SettingsCatalog.MeetingsPage);
            return;
        }
        configurationStore.UpdateAndSave(configuration => configuration.Meeting.Transcription.Provider = provider);
        lock (meeting)
        {
            meeting.Provider = provider;
            if (meeting.Route is not { } route)
            {
                ShowTranscriber(meeting, MeetingTranscriberChoices.Resolve(configurationStore.CurrentConfiguration.Meeting.Transcription, provider));
                return;
            }
            if (meeting.IsStopping) return;
            MeetingTranscriberPlan plan;
            try
            {
                plan = PlanFor(meeting, provider);
            }
            catch (InvalidOperationException exception) // An address Clicky won't send a key to.
            {
                ShowStatus(meeting, $"Couldn't switch to {MeetingTranscriptionSettings.DisplayName(provider)}: {exception.Message}");
                return;
            }
            if (plan.Provider == route.Provider) return;
            Console.WriteLine($"Meeting: switched from {MeetingTranscriptionSettings.DisplayName(route.Provider)} to " +
                $"{MeetingTranscriptionSettings.DisplayName(plan.Provider)} at {meeting.Capture?.MeetingTime ?? TimeSpan.Zero:hh\\:mm\\:ss}.");
            meeting.CloudProblem = null;
            ShowTranscriber(meeting, plan.Provider);
            ShowStatus(meeting, MeetingTranscriberChoices.SwitchedStatus(plan.Provider, meeting.LocalName));
            _ = route.SwitchAsync(plan, LastWordsTimeout); // Stop & save waits for its last words too.
        }
    }

    /// <summary>The panel's source line and the consent note's service follow what hears the meeting.</summary>
    private void ShowTranscriber(MeetingRun meeting, string provider)
    {
        string? cloudName = meeting.CloudName = MeetingTranscriberChoices.CloudName(provider);
        string source = MeetingTranscriberChoices.SourceLabel(provider, meeting.LocalName);
        dispatcher.BeginInvoke(() =>
        {
            if (meeting.Panel is not { } panel) return;
            panel.CloudServiceName = cloudName;
            panel.SetSource(source);
        });
    }

    /// <summary>
    /// How a provider hears the meeting, from the current settings (a key added mid-meeting counts); one with no key is local.
    /// A streaming service's gaps, and a per-piece service's failures, go to the local model.
    /// </summary>
    /// <exception cref="InvalidOperationException">A per-piece service's address Clicky won't send a key to.</exception>
    private MeetingTranscriberPlan PlanFor(MeetingRun meeting, string provider)
    {
        MeetingTranscriptionSettings transcription = configurationStore.CurrentConfiguration.Meeting.Transcription;
        provider = MeetingTranscriberChoices.Resolve(transcription, provider);
        Func<float[], string> transcribeLocally = samples => meeting.TranscribeLocally?.Invoke(samples) ?? "";
        if (transcription.GetService(provider) is not { } service) return new MeetingTranscriberPlan(provider, transcribeLocally);
        string cloudName = MeetingTranscriptionSettings.DisplayName(provider);
        if (MeetingStreamProtocol.ForProvider(provider) is null)
            return new MeetingTranscriberPlan(provider, new MeetingPieceTranscriber(cloudName, PieceService(provider, service, transcription.Language),
                meeting.TranscribeLocally, status => { ShowStatus(meeting, status); ShowSource(meeting, "Local (key turned down)"); }).Transcribe);
        // A protocol per stream: ElevenLabs' keeps each stream's lines waiting for their speakers.
        return new MeetingTranscriberPlan(provider, transcribeLocally, (origin, history) =>
            StartStream(meeting, origin, MeetingStreamProtocol.ForProvider(provider)!, service, transcription.Language, cloudName, history));
    }

    /// <summary>
    /// Streams one source to the service. Its lines join the transcript with their audio (for the speaker and echo checks);
    /// while it is down, the local model hears the pieces it missed. Once the user switches away, it only finishes its last words.
    /// </summary>
    private MeetingLiveStream StartStream(MeetingRun meeting, MeetingStreamOrigin origin, MeetingStreamProtocol protocol, MeetingServiceSettings service,
        string language, string cloudName, MeetingAudioHistory history)
    {
        MeetingAudioSource source = origin.Source;
        MeetingChannel channel = source.Channel();
        MeetingLiveStream live = new(protocol, protocol.BuildUri(service, language, speakerLabels: channel == MeetingChannel.Them),
            protocol.Headers(UserSecret.RevealKey(service.ApiKey, $"the {cloudName} key")), () => new ClientMeetingSocket());
        bool IsCurrent() => meeting.Route?.IsCurrent(live) == true;
        live.Connected += meetingTime =>
        {
            Console.WriteLine($"Meeting: {source.Describe()} streaming to {cloudName} from {meetingTime:hh\\:mm\\:ss}.");
            if (!IsCurrent()) return;
            meeting.CloudProblem = null;
            ShowSource(meeting, $"Live: {cloudName}");
        };
        live.Disconnected += (reason, isPermanent) =>
        {
            Console.WriteLine($"Meeting: {source.Describe()} lost {cloudName} ({reason}){(isPermanent ? "; not retrying" : "; retrying")}.");
            if (meeting.IsStopping || !IsCurrent()) return;
            ShowSource(meeting, $"Local ({cloudName} {(isPermanent ? "refused" : "offline")})");
            string problem = isPermanent
                ? $"{cloudName} can't be used ({reason}), so this meeting is transcribed on this PC. Check its key and model in Settings."
                : $"{cloudName} dropped ({reason}); this PC is transcribing until it's back.";
            meeting.CloudProblem = problem;
            ShowStatus(meeting, problem);
        };
        // The words still being said, shown live in the panel (only while the mic isn't muted or switched off).
        live.PartialText += text =>
        {
            if (channel == MeetingChannel.Me && (!meeting.MicTranscribedByUser || meeting.MicMutedInCall)) return;
            dispatcher.BeginInvoke(() => meeting.Panel?.SetLiveText(channel == MeetingChannel.Me ? "Me: " + text : text));
        };
        live.LineFinished += (start, end, text, serviceSpeaker) =>
        {
            MeetingAudioPiece piece = new(channel, start, end, history.Slice(start, end));
            if (channel == MeetingChannel.Me && meeting.EchoGate.IsEcho(piece)) return;
            // Keyed by source and stream, so no two streams' speakers meet; only the source's first stream's first connection
            // numbers speakers as the meeting's own, the rest are matched by voice.
            meeting.Session!.AddTranscribedPiece(piece, text, origin.SpeakerKey(serviceSpeaker), origin.IsFirstConnection(serviceSpeaker));
        };
        return live;
    }

    /// <summary>Everything one meeting holds, so stopping can release it all.</summary>
    private sealed class MeetingRun(ClickyConfiguration configuration, DateTime startedAt)
    {
        public ClickyConfiguration Configuration { get; } = configuration;
        public DateTime StartedAt { get; } = startedAt;
        public MeetingPanelWindow? Panel { get; set; }
        public DispatcherTimer? Timer { get; set; }
        public ISpeechToTextTranscriber? LocalEngine { get; set; }
        public SpeakerEmbedder? Embedder { get; set; }
        public SileroVoiceDetector? VoiceDetector { get; set; }
        public SpeakerClusterer Speakers { get; } = new();
        public MeetingAttendeeWatch Attendees { get; } = new();
        public MeetingEchoGate EchoGate { get; } = new();
        public MeetingEchoCanceller EchoCanceller { get; } = new();
        public ICompanionChatBackend[] Backends { get; set; } = [];
        public MeetingSession? Session { get; set; }
        /// <summary>The folder picked on the panel for this meeting; null until one is picked.</summary>
        public volatile string? ChosenFolder;
        /// <summary>The documents the answers use; replaced (under a lock on the run) when a folder is picked.</summary>
        public MeetingDocumentSet Documents { get; set; } = new("", [], []);
        public Dictionary<MeetingAudioSource, MeetingChannelSegmenter> Segmenters { get; } = [];
        /// <summary>What hears the meeting and where each piece goes; null until the models have loaded (lock the run to set it).</summary>
        public MeetingTranscriberRoute? Route { get; set; }
        /// <summary>The provider picked for this meeting: from the settings, then from the panel's list.</summary>
        public volatile string Provider = configuration.Meeting.Transcription.GetProvider();
        public string LocalName { get; } = MeetingTranscriptionSettings.LocalModelName;
        public Func<float[], string>? TranscribeLocally { get; set; }
        public volatile string? CloudName;
        public volatile bool PeopleCountSetByUser;
        public volatile bool MicTranscribedByUser = true;
        public volatile bool MicMutedInCall;
        /// <summary>Answers see the screen: the panel's "My screen", which follows <see cref="SharingInCall"/> until the user flips it.</summary>
        public volatile bool ScreenIncluded;
        public volatile bool SharingInCall;
        /// <summary>The call app's process, remembered: while sharing, Teams may minimize the call window, leaving only its sharing bar.</summary>
        public volatile string? CallProcessName;
        public volatile string? CloudProblem;
        public MeetingAudioCapture? Capture { get; set; }
        /// <summary>Hands a device picked mid-meeting (panel or Settings) to the capture.</summary>
        public Action<ClickyConfiguration>? FollowDeviceSettings { get; set; }
        public volatile bool IsStopping;
        /// <summary>The panel has closed: nothing of this meeting is on screen any more.</summary>
        public volatile bool PanelClosed;
        /// <summary>Stop &amp; save: stops once, and saves again after a failed save.</summary>
        public MeetingStop Stop { get; set; } = null!;
        /// <summary>Loading the models and opening the capture; never fails (a failure is shown on the panel).</summary>
        public Task Starting { get; set; } = Task.CompletedTask;
        /// <summary>How long the services get for their last words when the meeting stops; shorter when Clicky quits.</summary>
        public TimeSpan LastWordsTimeout { get; set; } = MeetingController.LastWordsTimeout;
        /// <summary>Cancelled a few seconds into quitting: the notes pass stops and the transcript is saved alone.</summary>
        public CancellationTokenSource NotesCancellation { get; } = new();
        /// <summary>From the start to the first Stop press.</summary>
        public TimeSpan Duration { get; set; }
        /// <summary>The notes are saved (or Clicky quit) and the models, processes and fingerprints let go.</summary>
        public bool IsReleased { get; set; }
    }
}
