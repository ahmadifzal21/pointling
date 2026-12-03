using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in (CLICKY_COMPARE_WAV=clip.wav, CLICKY_COMPARE_OUT=folder, CLICKY_COMPARE_PROVIDERS=deepgram,elevenlabs,assemblyai;
/// optional CLICKY_COMPARE_VIDEO=recording.mp4 with CLICKY_COMPARE_VIDEO_START=seconds for the meeting-window frames): feeds one
/// recorded clip, at speaking pace, to several transcription services at once through Clicky's own meeting code (stream
/// protocols, voice check, head-count cap, hand-over fix, names from the meeting window), with no speakers or microphone. The
/// whole recording is the call ("Them"). Each service's key is read from %USERPROFILE%\.clicky-keys\{provider}.txt and never
/// written anywhere. Writes {provider}-lines.tsv (start_s, end_s, live label, final label, text) into the output folder.
/// Frames are read every 30 s here, more often than in a meeting, so a clip can show what name matching does.
/// </summary>
public sealed class MeetingProviderComparison
{
    /// <summary>Every 30 s from 10 s, up to 20 minutes.</summary>
    private static readonly double[] FrameTimes = [.. Enumerable.Range(0, 40).Select(index => 10.0 + index * 30)];

    private sealed class NoAnswers : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "none";
        public Task<string> GetResponseTextAsync(CompanionChatRequest request, CancellationToken cancellationToken, Action<string>? onTextDelta = null) =>
            throw new InvalidOperationException("No notes in the comparison."); // The transcript is saved alone.
    }

    private sealed class Run(string provider)
    {
        public string Provider { get; } = provider;
        public SpeakerClusterer Speakers { get; } = new();
        public MeetingAttendeeWatch Attendees { get; } = new();
        public MeetingAudioHistory History { get; } = new(TimeSpan.FromSeconds(120));
        public ConcurrentDictionary<TimeSpan, TimeSpan> EndOfLineAt { get; } = new();
        public ConcurrentDictionary<TimeSpan, string> LiveLabelAt { get; } = new();
        public ConcurrentDictionary<TimeSpan, string> ServiceSpeakerAt { get; } = new();
        public List<string> Drops { get; } = [];
        public ConcurrentDictionary<TimeSpan, double> ArrivedAt { get; } = new();
        public MeetingSession? Session { get; set; }
        public MeetingLiveStream? Live { get; set; }

        // Piece-based models (Parakeet, Whisper, gpt-transcribe): Silero cuts the sound at pauses, each piece is written in turn.
        public MeetingChannelSegmenter? Segmenter { get; set; }
        public Func<float[], Task<string>>? TranscribePiece { get; set; }
        public System.Threading.Channels.Channel<MeetingAudioPiece> Pieces { get; } = System.Threading.Channels.Channel.CreateUnbounded<MeetingAudioPiece>();
        public Task Writing { get; set; } = Task.CompletedTask;
        public List<double> WriteSeconds { get; } = [];

        // Replayed lines of a model run outside Clicky (start, end, text, its speaker or "-", when it showed live).
        public Queue<(double Start, double End, string Text, string Speaker, double Arrived)>? Replay { get; set; }
    }

    /// <summary>A pause this long ends a piece (Silero's 13 frames of 32 ms): part of every piece-based model's delay.</summary>
    private const double PauseBeforeCut = 0.416;

    [Fact]
    public void FeedAClipToEachServiceAtOnce_AndKeepTheirLines()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_COMPARE_WAV") is not { Length: > 0 } wavPath) return;
        string outputFolder = Environment.GetEnvironmentVariable("CLICKY_COMPARE_OUT")!;
        string[] providers = Environment.GetEnvironmentVariable("CLICKY_COMPARE_PROVIDERS")!.Split(',', StringSplitOptions.TrimEntries);
        string? videoPath = Environment.GetEnvironmentVariable("CLICKY_COMPARE_VIDEO");
        double videoStart = double.Parse(Environment.GetEnvironmentVariable("CLICKY_COMPARE_VIDEO_START") ?? "0", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(outputFolder);
        double clipSeconds;
        using (WaveFileReader probe = new(wavPath)) clipSeconds = probe.TotalTime.TotalSeconds;

        ClickyConfiguration userConfiguration = ClickyConfigurationStore.ParseConfigurationJson(File.ReadAllText(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "clicky.config.json")));
        ModelFileDownload.UseModelsFolder(userConfiguration.ModelsFolder);
        using SpeakerEmbedder embedder = SpeakerEmbedder.LoadAsync(_ => { }, CancellationToken.None).GetAwaiter().GetResult();
        object embedLock = new();
        Stopwatch clock = new();

        List<Run> runs = [];
        SileroVoiceDetector? silero = null;
        // Only local models: the sound is fed as fast as they can take it (their delay is measured per piece, not by the clock).
        bool fast = Environment.GetEnvironmentVariable("CLICKY_COMPARE_FAST") == "1";
        foreach (string provider in providers)
        {
            // "replay=name=lines.tsv": lines from a model run outside Clicky, given to Clicky's speaker step as the audio passes.
            string[] replayParts = provider.Split('=', 3);
            Run run = new(replayParts.Length == 3 ? replayParts[1] : provider);
            MeetingStreamProtocol? protocol = MeetingStreamProtocol.ForProvider(provider);
            string KeyOf(string name) => File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".clicky-keys", name + ".txt")).Trim();
            run.Session = new MeetingSession(new MeetingSessionParts(
                Transcribe: _ => "",
                SpeakerOf: samples =>
                {
                    float[]? embedding;
                    lock (embedLock) embedding = samples.Length < SpeechClip.SampleRateHertz / 2 ? null : embedder.Embed(samples);
                    return run.Speakers.Classify(embedding, samples.Length / (double)SpeechClip.SampleRateHertz);
                },
                LiveBackend: new NoAnswers(), SearchBackend: new NoAnswers(), NotesBackend: new NoAnswers(),
                DocumentsText: "", DocumentNames: [], IsClickySpeaking: () => false,
                RegroupSpeakers: run.Speakers.Regroup, SpeakerNames: () => run.Attendees.NamesBySpeaker,
                UncertainFinalSpeakers: () => run.Speakers.UncertainFinalSpeakers,
                EnrollSpeaker: samples =>
                {
                    float[]? embedding;
                    lock (embedLock) embedding = samples.Length < SpeechClip.SampleRateHertz / 2 ? null : embedder.Embed(samples);
                    return embedding is null ? null : run.Speakers.Enroll(embedding, samples.Length / (double)SpeechClip.SampleRateHertz);
                })) { AutoAnswer = false };
            run.Session.LineAdded += line => run.LiveLabelAt[line.Start] = line.Speaker;
            if (replayParts.Length == 3)
            {
                run.Replay = new(File.ReadAllLines(replayParts[2]).Skip(1).Select(row => row.Split('\t')).Select(cells => (
                    double.Parse(cells[0], CultureInfo.InvariantCulture), double.Parse(cells[1], CultureInfo.InvariantCulture), cells[2], cells[3],
                    double.Parse(cells[4], CultureInfo.InvariantCulture))).OrderBy(line => line.Item2));
                runs.Add(run);
                continue;
            }
            if (protocol is null)
            {
                run.TranscribePiece = PieceTranscriber(provider, userConfiguration, KeyOf);
                silero ??= SileroVoiceDetector.LoadAsync(_ => { }, CancellationToken.None).GetAwaiter().GetResult();
                run.Segmenter = new MeetingChannelSegmenter(MeetingChannel.Them, silero.CreateStream());
                run.Segmenter.PieceReady += piece => run.Pieces.Writer.TryWrite(piece);
                run.Writing = Task.Run(async () =>
                {
                    await foreach (MeetingAudioPiece piece in run.Pieces.Reader.ReadAllAsync())
                    {
                        Stopwatch writing = Stopwatch.StartNew();
                        string text;
                        try
                        {
                            text = await run.TranscribePiece(piece.Samples);
                        }
                        catch (Exception exception)
                        {
                            lock (run.Drops) run.Drops.Add(exception.GetType().Name + ": " + exception.Message);
                            continue;
                        }
                        double seconds = writing.Elapsed.TotalSeconds;
                        lock (run.WriteSeconds) run.WriteSeconds.Add(seconds);
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        run.EndOfLineAt[piece.Start] = piece.End;
                        run.ServiceSpeakerAt[piece.Start] = "-";
                        // Live, a piece's line shows once the pause has ended it and it is written (fast runs measure the same way).
                        run.ArrivedAt[piece.Start] = piece.End.TotalSeconds + PauseBeforeCut + seconds;
                        run.Session.AddTranscribedPiece(piece, text);
                    }
                });
                runs.Add(run);
                continue;
            }
            MeetingServiceSettings service = new MeetingTranscriptionSettings().GetService(provider)!;
            run.Live = new MeetingLiveStream(protocol, protocol.BuildUri(service, "en", speakerLabels: true), protocol.Headers(KeyOf(provider)), () => new ClientMeetingSocket());
            run.Live.LineFinished += (start, end, text, serviceSpeaker) =>
            {
                run.EndOfLineAt[start] = end;
                run.ServiceSpeakerAt[start] = serviceSpeaker ?? "-";
                run.ArrivedAt[start] = clock.Elapsed.TotalSeconds;
                run.Session.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Them, start, end, run.History.Slice(start, end)), text, serviceSpeaker,
                    fromFirstConnection: serviceSpeaker?.StartsWith("1:", StringComparison.Ordinal) == true); // As MeetingController does.
            };
            run.Live.Disconnected += (reason, isPermanent) => { lock (run.Drops) run.Drops.Add($"{reason}{(isPermanent ? " (permanent)" : "")}"); };
            runs.Add(run);
        }

        // Frames of the meeting window, read once and given to every service's run.
        ClaudeCodeCliBackendSettings visionSettings = new() { Model = "sonnet", Effort = "low", KeepSessionAlive = false, WebTools = false, ResponseTimeoutSeconds = 120 };
        MeetingAttendeeReader reader = new(new ClaudeCodeCliChatBackend(() => visionSettings), logText: false);
        Task framesRead = videoPath is null ? Task.CompletedTask : Task.Run(async () =>
        {
            // Only frames within the clip; the loop ends with the clip's clock (a stopped clock never reaches a later frame).
            foreach (double frameTime in FrameTimes.Where(frameTime => frameTime < clipSeconds))
            {
                while (clock.Elapsed.TotalSeconds < frameTime && (clock.IsRunning || clock.Elapsed == TimeSpan.Zero)) await Task.Delay(200);
                if (clock.Elapsed.TotalSeconds < frameTime) return;
                byte[] jpeg = Frame(videoPath, videoStart + frameTime);
                MeetingAttendeeSnapshot? snapshot = await reader.ReadAsync(new LabeledScreenshotImage(jpeg, "Microsoft Teams meeting window"),
                    TimeSpan.FromSeconds(frameTime), CancellationToken.None);
                if (snapshot is null) continue;
                foreach (Run run in runs)
                {
                    // The count includes everyone: in a recording, the user's own voice is part of the call audio too.
                    if (snapshot.AttendeeCount is { } count) run.Speakers.ExpectedSpeakers = count;
                    double frameAt = frameTime;
                    _ = Task.Run(async () =>
                    {
                        while (clock.IsRunning && clock.Elapsed.TotalSeconds < frameAt + 12) await Task.Delay(500);
                        run.Attendees.Add(snapshot, run.Session!.Transcript.Snapshot());
                    });
                }
                Console.WriteLine($"Frame at {frameTime:F0} s: {snapshot.AttendeeCount} people ({snapshot.Layout}), {snapshot.Speaking.Count} highlighted.");
            }
        });

        // A known head count (people in the recording), when no meeting window is read for it.
        if (int.TryParse(Environment.GetEnvironmentVariable("CLICKY_COMPARE_PEOPLE"), out int people))
            foreach (Run run in runs) run.Speakers.ExpectedSpeakers = people;
        foreach (Run run in runs) run.Live?.Start();
        if (runs.Any(run => run.Live is not null)) StaTestThread.WaitFor(Task.Delay(3000)); // Let the sockets connect before the first words.
        Assert.False(fast && runs.Any(run => run.Live is not null), "Streaming services need speaking pace.");
        using (WaveFileReader audio = new(wavPath))
        {
            Assert.Equal(16000, audio.WaveFormat.SampleRate);
            ISampleProvider samples = audio.ToSampleProvider();
            float[] buffer = new float[SpeechClip.SampleRateHertz / 10];
            clock.Start();
            int read;
            for (long sent = 0; (read = samples.Read(buffer, 0, buffer.Length)) > 0; sent += read)
            {
                TimeSpan start = TimeSpan.FromSeconds(sent / (double)SpeechClip.SampleRateHertz);
                float[] chunk = buffer[..read];
                foreach (Run run in runs)
                {
                    run.History.Append(start, chunk);
                    run.Live?.Append(start, chunk);
                    run.Segmenter?.Append(chunk);
                    double heardUntil = start.TotalSeconds + chunk.Length / (double)SpeechClip.SampleRateHertz;
                    while (run.Replay is { Count: > 0 } replay && replay.Peek().End <= heardUntil)
                    {
                        (double lineStart, double lineEnd, string text, string speaker, double arrived) = replay.Dequeue();
                        TimeSpan from = TimeSpan.FromSeconds(lineStart), to = TimeSpan.FromSeconds(lineEnd);
                        run.EndOfLineAt[from] = to;
                        run.ServiceSpeakerAt[from] = speaker;
                        run.ArrivedAt[from] = arrived;
                        run.Session!.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Them, from, to, run.History.Slice(from, to)), text,
                            speaker == "-" ? null : "1:" + speaker);
                    }
                }
                TimeSpan due = start + TimeSpan.FromSeconds(read / (double)SpeechClip.SampleRateHertz);
                if (!fast && due > clock.Elapsed) Thread.Sleep(due - clock.Elapsed); // Speaking pace, as a call arrives.
            }
        }
        foreach (Run run in runs.Where(run => run.Segmenter is not null))
        {
            run.Segmenter!.Flush();
            run.Pieces.Writer.TryComplete();
        }
        StaTestThread.WaitFor(Task.WhenAll(runs.Select(run => run.Live?.FinishAsync(TimeSpan.FromSeconds(10)) ?? run.Writing)));
        if (videoPath is not null) StaTestThread.WaitFor(Task.Delay(13000)); // The last frame's names wait for the lines spoken then.
        clock.Stop();
        StaTestThread.WaitFor(framesRead);

        foreach (Run run in runs)
        {
            StaTestThread.WaitFor(run.Session!.FinishAsync(outputFolder, DateTime.Now, clock.Elapsed, CancellationToken.None));
            List<string> rows = ["start_s\tend_s\tlive\tfinal\ttext\tservice\tarrived_s"];
            foreach (MeetingLine line in run.Session.Transcript.Snapshot().OrderBy(line => line.Start))
            {
                TimeSpan end = run.EndOfLineAt.GetValueOrDefault(line.Start, line.Start);
                rows.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{line.Start.TotalSeconds:F2}\t{end.TotalSeconds:F2}\t{run.LiveLabelAt.GetValueOrDefault(line.Start, "?")}\t{line.Speaker}\t{line.Text.Replace('\t', ' ')}\t{run.ServiceSpeakerAt.GetValueOrDefault(line.Start, "-")}\t{run.ArrivedAt.GetValueOrDefault(line.Start, -1):F2}"));
            }
            File.WriteAllLines(Path.Combine(outputFolder, $"{run.Provider}-lines.tsv"), rows);
            if (run.WriteSeconds.Count > 0)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{run.Provider}: {run.WriteSeconds.Count} pieces, writing took {run.WriteSeconds.Order().ElementAt(run.WriteSeconds.Count / 2):F2} s median, {run.WriteSeconds.Max():F2} s at most"));
            Console.WriteLine($"{run.Provider}: {rows.Count - 1} lines, {run.Speakers.SpeakerCount} voices, names {run.Attendees.NamesBySpeaker.Count}, " +
                $"drops {run.Drops.Count}{(run.Drops.Count > 0 ? ": " + run.Drops[0] : "")}");
        }
    }

    /// <summary>A piece-based model, set up as Clicky sets it up: local Parakeet, local Whisper, or OpenAI's gpt-transcribe.</summary>
    private static Func<float[], Task<string>> PieceTranscriber(string provider, ClickyConfiguration configuration, Func<string, string> keyOf)
    {
        switch (provider)
        {
            case "parakeet":
                ParakeetTranscriber parakeet = new();
                parakeet.Prepare(configuration.Voice);
                parakeet.LoadTask.GetAwaiter().GetResult();
                Assert.True(parakeet.IsReady, "Parakeet didn't load.");
                return samples => parakeet.TranscribeAsync(samples, CancellationToken.None);
            case "whisper-small" or "whisper-base":
                WhisperLocalTranscriber whisper = new();
                whisper.Prepare(new VoiceSettings { WhisperModel = provider == "whisper-small" ? "small.en" : "base.en" });
                for (int waited = 0; ; waited++) // Loads in the background: ready once a silent clip goes through.
                {
                    try
                    {
                        whisper.TranscribeAsync(new float[SpeechClip.SampleRateHertz], CancellationToken.None).GetAwaiter().GetResult();
                        break;
                    }
                    catch (InvalidOperationException) when (waited < 600)
                    {
                        Thread.Sleep(500);
                    }
                }
                return samples => whisper.TranscribeAsync(samples, CancellationToken.None);
            case "openai":
                ApiDictationTranscriber openAi = new("https://api.openai.com/v1", "gpt-transcribe", keyOf("openai"), "en", "", 60,
                    "meeting transcription API", "meeting.transcription.openAiCompatible");
                return samples => openAi.TranscribeAsync(samples, CancellationToken.None);
            default:
                throw new ArgumentException($"Unknown provider {provider}.");
        }
    }

    /// <summary>One frame of the recording as a JPEG the size Clicky sends (1280 wide).</summary>
    private static byte[] Frame(string videoPath, double seconds)
    {
        string jpegPath = Path.Combine(Path.GetTempPath(), $"clicky-frame-{Guid.NewGuid():N}.jpg");
        using (Process ffmpeg = Process.Start(new ProcessStartInfo("ffmpeg",
            ["-v", "error", "-y", "-ss", seconds.ToString(CultureInfo.InvariantCulture), "-i", videoPath, "-frames:v", "1", "-vf", "scale=1280:-1", jpegPath])
            { UseShellExecute = false, CreateNoWindow = true })!)
            ffmpeg.WaitForExit();
        byte[] jpeg = File.ReadAllBytes(jpegPath);
        File.Delete(jpegPath);
        return jpeg;
    }
}
