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
            OpenFile: filePath => Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }),
            SetPeopleCount: count => SetPeopleCount(meeting, count, setByUser: true),
            SetMicTranscribed: isOn => meeting.MicTranscribedByUser = isOn,
            ListDevices: () => MeetingAudioDevices.ListOptions(configurationStore.CurrentConfiguration.Meeting),
            // Saved for the next meeting too; the running one follows through the settings change.
            ChooseDevice: option => configurationStore.UpdateAndSave(configuration => MeetingAudioDevices.Choose(configuration.Meeting, option))));
        // A clearly new voice past the count: the meeting window is checked now, and the count goes up only if it shows someone joined.
        meeting.Speakers.VoiceBeyondExpected += meeting.Attendees.RequestCheck;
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

            MeetingTranscriptionSettings transcription = meeting.Configuration.Meeting.Transcription;
            string provider = transcription.GetProvider();
            MeetingServiceSettings? service = transcription.GetService(provider);
            string missingKeyNote = "";
            if (service is { HasKey: false })
            {
                missingKeyNote = $" No {MeetingTranscriptionSettings.DisplayName(provider)} key is saved, so this PC transcribes it; add the key in Settings.";
                Console.WriteLine($"Meeting: {provider} has no key; using local transcription.");
                service = null;
            }
            string? cloudName = service is null ? null : MeetingTranscriptionSettings.DisplayName(provider);
            string localModel = transcription.GetLocalModel();
            string localName = MeetingTranscriptionSettings.LocalModelName(localModel);
            meeting.CloudName = cloudName;
            await dispatcher.InvokeAsync(() =>
            {
                if (meeting.Panel is not { } panel) return;
                panel.CloudServiceName = cloudName;
                panel.ReadsNames = meeting.Configuration.Meeting.ReadNames;
                panel.SetSource(cloudName is null ? $"Local ({localName})" : $"Connecting to {cloudName}…");
            });

            ShowStatus(meeting, $"Loading the speech model ({localName})…");
            (ISpeechToTextTranscriber engine, Task loaded, Func<bool> isReady) = LocalEngine(localModel, meeting.Configuration.Voice);
            meeting.LocalEngine = engine;
            engine.StatusChanged += status => ShowStatus(meeting, status);
            await loaded.ConfigureAwait(false);
            if (!isReady())
            {
                // With a cloud service the local model only fills gaps, so the meeting goes on without it.
                if (cloudName is null) throw new InvalidOperationException($"the speech model ({localName}) didn't load");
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
                ResponseTimeoutSeconds = Math.Max(claude.ResponseTimeoutSeconds, 120), SessionIdleMinutes = 240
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
            object decodeLock = new(); // One decode at a time: the two channels share the model.
            Func<float[], string>? transcribeLocally = localEngine is null ? null
                : samples => { lock (decodeLock) return localEngine.TranscribeAsync(samples, CancellationToken.None).GetAwaiter().GetResult(); };
            MeetingStreamProtocol? streamProtocol = service is null ? null : MeetingStreamProtocol.ForProvider(provider);
            Func<float[], string> transcribe = (service, streamProtocol) switch
            {
                (null, _) => transcribeLocally!,
                (_, not null) => samples => transcribeLocally?.Invoke(samples) ?? "", // Only the gaps the stream missed reach here.
                _ => new MeetingPieceTranscriber(cloudName!, PieceService(provider, service, transcription.Language), transcribeLocally,
                    status => { ShowStatus(meeting, status); ShowSource(meeting, "Local (key turned down)"); }).Transcribe
            };
            if (service is not null && streamProtocol is null) ShowSource(meeting, $"{cloudName}, piece by piece");
            MeetingSession session = new(new MeetingSessionParts(
                Transcribe: transcribe,
                // A cloud line too short to compare voices is labelled with the closest speaker so far.
                SpeakerOf: samples => meeting.Speakers.Classify(samples.Length < SpeechClip.SampleRateHertz / 2 ? null : embedder.Embed(samples),
                    samples.Length / (double)SpeechClip.SampleRateHertz),
                LiveBackend: meeting.Backends[0], SearchBackend: meeting.Backends[1], NotesBackend: meeting.Backends[2],
                DocumentsText: documents.Text, DocumentNames: documents.UsedFiles, IsClickySpeaking: isClickySpeaking,
                RegroupSpeakers: meeting.Speakers.Regroup,
                SpeakerNames: () => meeting.Attendees.NamesBySpeaker,
                UncertainFinalSpeakers: () => meeting.Speakers.UncertainFinalSpeakers,
                // A speaker the service told apart itself is a new speaker, taken as the service says (once it can be fingerprinted).
                EnrollSpeaker: samples => samples.Length < SpeechClip.SampleRateHertz / 2 || embedder.Embed(samples) is not { } voicePrint ? null
                    : meeting.Speakers.Enroll(voicePrint, samples.Length / (double)SpeechClip.SampleRateHertz)))
            {
                AutoAnswer = meeting.Configuration.Meeting.AutoAnswer
            };
            session.LineAdded += line => dispatcher.BeginInvoke(() => meeting.Panel?.AddLine(line with { Speaker = meeting.Attendees.Display(line.Speaker) }));
            session.SuggestionChanged += suggestion => dispatcher.BeginInvoke(() => meeting.Panel?.ShowSuggestion(suggestion));
            meeting.Session = session;

            foreach (MeetingAudioSource source in MeetingAudioSources.All)
            {
                MeetingChannelSegmenter segmenter = new(source.Channel(), meeting.VoiceDetector?.CreateStream() ?? new LoudnessSpeechDetector());
                // Without headphones the mic hears the call too: those pieces are dropped before they're decoded.
                Action<MeetingAudioPiece> decodeLocally = source == MeetingAudioSource.Microphone
                    ? piece => { if (!meeting.EchoGate.IsEcho(piece)) session.AddPiece(piece); }
                    : session.AddPiece;
                if (streamProtocol is null)
                {
                    segmenter.PieceReady += decodeLocally;
                }
                else
                {
                    MeetingCloudCoverage coverage = new(TimeSpan.FromSeconds(30));
                    segmenter.PieceReady += piece => { foreach (MeetingAudioPiece uncovered in coverage.PieceReady(piece)) decodeLocally(uncovered); };
                    // Opened on the source's first audio: a device that isn't there (or is the same as another) costs no connection.
                    // A protocol per stream: ElevenLabs' keeps each stream's lines waiting for their speakers.
                    meeting.StreamStarters[source] = () => StartStream(meeting, source, MeetingStreamProtocol.ForProvider(provider)!, service!,
                        transcription.Language, session, coverage, decodeLocally);
                }
                meeting.Segmenters[source] = segmenter;
            }
            meeting.Capture = new MeetingAudioCapture();
            meeting.Capture.UseDevices(meeting.Configuration.Meeting.MicrophoneDevice, meeting.Configuration.Meeting.OutputDevice);
            meeting.Capture.DeviceNote += note => ShowStatus(meeting, note);
            meeting.Capture.CallHeardOnChanged += heardOn => dispatcher.BeginInvoke(() => meeting.Panel?.SetCallHeardOn(heardOn));
            MeetingAudioCapture capture = meeting.Capture;
            meeting.FollowDeviceSettings = configuration =>
                Task.Run(() => capture.UseDevices(configuration.Meeting.MicrophoneDevice, configuration.Meeting.OutputDevice));
            configurationStore.ConfigurationChanged += meeting.FollowDeviceSettings;
            meeting.Capture.SamplesCaptured += (source, samples, arrivedAt) =>
            {
                // The sound output sends nothing while the call is quiet: that time becomes silence, so every source keeps one clock.
                TimeSpan start = arrivedAt - TimeSpan.FromSeconds(samples.Length / (double)SpeechClip.SampleRateHertz);
                // Muted in the call, or switched off on the panel: the user's mic is heard as silence, so the clock runs on.
                if (source == MeetingAudioSource.Microphone && (!meeting.MicTranscribedByUser || meeting.MicMutedInCall)) samples = new float[samples.Length];
                MeetingChannelSegmenter segmenter = meeting.Segmenters[source];
                segmenter.AppendSilenceUntil(start);
                segmenter.Append(samples);
                if (source != MeetingAudioSource.Microphone) meeting.EchoGate.AddOutput(start, samples);
                if (meeting.StreamFor(source) is { } stream)
                {
                    stream.History.Append(start, samples);
                    // Clicky's own voice comes back through the sound output: the service hears silence instead.
                    stream.Live.Append(start, source != MeetingAudioSource.Microphone && isClickySpeaking() ? new float[samples.Length] : samples);
                }
            };
            await meeting.Capture.StartAsync().ConfigureAwait(false);
            string documentNote = documents.UsedFiles.Count == 0 ? $"no documents in {documentsFolder}" : $"{documents.UsedFiles.Count} document(s) loaded";
            // A service that already turned the key down said so during start-up; that stays in the status.
            if (meeting.Configuration.Meeting.ReadNames) _ = Task.Run(() => ReadAttendeesAsync(meeting, session));
            _ = Task.Run(() => FollowMuteAsync(meeting));
            ShowStatus(meeting, $"Listening ({documentNote}). Paste the consent note in the meeting chat.{missingKeyNote}" +
                (meeting.CloudProblem is { } problem ? " " + problem : "") + (meeting.Capture.DeviceProblem is { } deviceProblem ? " " + deviceProblem : ""));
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
        configurationStore.ConfigurationChanged -= meeting.FollowDeviceSettings;
        meeting.Capture?.Dispose();
        foreach (MeetingChannelSegmenter segmenter in meeting.Segmenters.Values) segmenter.Flush();
        TimeSpan duration = DateTime.Now - meeting.StartedAt;
        try
        {
            CloudStream[] streams;
            lock (meeting.Streams) streams = [.. meeting.Streams.Values];
            if (streams.Length > 0)
            {
                ShowStatus(meeting, $"Getting the last words from {meeting.CloudName}…");
                await Task.WhenAll(streams.Select(stream => stream.Live.FinishAsync(TimeSpan.FromSeconds(8))));
                // Whatever the service never covered is decoded here, before the notes.
                foreach (CloudStream stream in streams)
                    foreach (MeetingAudioPiece uncovered in stream.Coverage.CloudDown()) stream.DecodeLocally(uncovered);
            }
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
            lock (meeting.Streams)
                foreach (CloudStream stream in meeting.Streams.Values) stream.History.Clear(); // Nor does any audio.
            foreach (ICompanionChatBackend backend in meeting.Backends) backend.Shutdown();
            meeting.Embedder?.Dispose();
            meeting.VoiceDetector?.Dispose();
            meeting.LocalEngine?.Dispose();
            run = null;
            await dispatcher.InvokeAsync(() => RunningChanged?.Invoke(false));
        }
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
    /// no mute button can be read (the call window closed, a share toolbar hides it), the last known state stays.
    /// </summary>
    private async Task FollowMuteAsync(MeetingRun meeting)
    {
        while (!meeting.IsStopping)
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            try
            {
                if (MeetingWindowFinder.PickMeetingWindow(MeetingWindowFinder.EnumerateTopLevelWindows()) is not { } window) continue;
                if (MeetingMuteWatch.IsMuted(MeetingMuteWatch.ReadButtonNames(window.Window.Handle)) is not { } muted || muted == meeting.MicMutedInCall) continue;
                meeting.MicMutedInCall = muted;
                Console.WriteLine($"Meeting: {(muted ? "muted" : "unmuted")} in {window.Platform}; your mic is {(muted ? "left out" : "transcribed again")}.");
                await dispatcher.InvokeAsync(() => meeting.Panel?.SetMicMutedInCall(muted));
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: couldn't read the mute button ({exception.GetType().Name}).");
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
    /// The local speech model the settings name, starting to load: whisper.cpp base.en or small.en (on the GPU through Vulkan when it
    /// can), or Parakeet. Each meeting gets its own instance, released when it ends.
    /// </summary>
    private static (ISpeechToTextTranscriber Engine, Task Loaded, Func<bool> IsReady) LocalEngine(string localModel, VoiceSettings voice)
    {
        if (localModel == MeetingTranscriptionSettings.ParakeetLocalModel)
        {
            ParakeetTranscriber parakeet = new();
            parakeet.Prepare(voice);
            return (parakeet, parakeet.LoadTask, () => parakeet.IsReady);
        }
        WhisperLocalTranscriber whisper = new();
        whisper.Prepare(new VoiceSettings { WhisperModel = localModel == MeetingTranscriptionSettings.WhisperSmallLocalModel ? "small.en" : "base.en" });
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
    /// Streams one source to the service. Its lines join the transcript with their audio (for the speaker and echo checks);
    /// while it is down, local Parakeet hears the pieces it missed.
    /// </summary>
    private CloudStream StartStream(MeetingRun meeting, MeetingAudioSource source, MeetingStreamProtocol protocol, MeetingServiceSettings service,
        string language, MeetingSession session, MeetingCloudCoverage coverage, Action<MeetingAudioPiece> decodeLocally)
    {
        MeetingChannel channel = source.Channel();
        MeetingLiveStream live = new(protocol, protocol.BuildUri(service, language, speakerLabels: channel == MeetingChannel.Them),
            protocol.Headers(UserSecret.RevealKey(service.ApiKey, $"the {meeting.CloudName} key")), () => new ClientMeetingSocket());
        CloudStream stream = new(live, new MeetingAudioHistory(TimeSpan.FromSeconds(60)), coverage, decodeLocally);
        live.Connected += meetingTime =>
        {
            meeting.CloudProblem = null;
            coverage.CloudUp(meetingTime);
            ShowSource(meeting, $"Live: {meeting.CloudName}");
            Console.WriteLine($"Meeting: {source.Describe()} streaming to {meeting.CloudName} from {meetingTime:hh\\:mm\\:ss}.");
        };
        live.Disconnected += (reason, isPermanent) =>
        {
            foreach (MeetingAudioPiece uncovered in coverage.CloudDown()) decodeLocally(uncovered);
            Console.WriteLine($"Meeting: {source.Describe()} lost {meeting.CloudName} ({reason}){(isPermanent ? "; not retrying" : "; retrying")}.");
            if (meeting.IsStopping) return;
            ShowSource(meeting, $"Local ({meeting.CloudName} {(isPermanent ? "refused" : "offline")})");
            string problem = isPermanent
                ? $"{meeting.CloudName} can't be used ({reason}), so this meeting is transcribed on this PC. Check its key and model in Settings."
                : $"{meeting.CloudName} dropped ({reason}); this PC is transcribing until it's back.";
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
            coverage.CloudLineFinished(end);
            MeetingAudioPiece piece = new(channel, start, end, stream.History.Slice(start, end));
            if (channel == MeetingChannel.Me && meeting.EchoGate.IsEcho(piece)) return;
            // The stream's key is "{connection}:{speaker}". Prefixed with the source, the sound output's and the call device's
            // speakers stay apart; the first connection's numbering is the meeting's own, a reconnect's is matched by voice.
            session.AddTranscribedPiece(piece, text, serviceSpeaker is null ? null : $"{source}/{serviceSpeaker}",
                fromFirstConnection: serviceSpeaker?.StartsWith("1:", StringComparison.Ordinal) == true);
        };
        live.Start();
        return stream;
    }

    /// <summary>One source's live stream and what goes with it.</summary>
    private sealed record CloudStream(MeetingLiveStream Live, MeetingAudioHistory History, MeetingCloudCoverage Coverage, Action<MeetingAudioPiece> DecodeLocally);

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
        public ICompanionChatBackend[] Backends { get; set; } = [];
        public MeetingSession? Session { get; set; }
        public Dictionary<MeetingAudioSource, MeetingChannelSegmenter> Segmenters { get; } = [];
        public Dictionary<MeetingAudioSource, CloudStream> Streams { get; } = [];
        public Dictionary<MeetingAudioSource, Func<CloudStream>> StreamStarters { get; } = [];
        public string? CloudName { get; set; }
        public volatile bool PeopleCountSetByUser;
        public volatile bool MicTranscribedByUser = true;
        public volatile bool MicMutedInCall;
        public volatile string? CloudProblem;

        /// <summary>The source's live stream, started on its first audio; null when the meeting isn't streamed or is stopping.</summary>
        public CloudStream? StreamFor(MeetingAudioSource source)
        {
            lock (Streams)
            {
                if (Streams.TryGetValue(source, out CloudStream? stream)) return stream;
                if (IsStopping || !StreamStarters.TryGetValue(source, out Func<CloudStream>? start)) return null;
                return Streams[source] = start();
            }
        }
        public MeetingAudioCapture? Capture { get; set; }
        /// <summary>Hands a device picked mid-meeting (panel or Settings) to the capture.</summary>
        public Action<ClickyConfiguration>? FollowDeviceSettings { get; set; }
        public volatile bool IsStopping;
    }
}
