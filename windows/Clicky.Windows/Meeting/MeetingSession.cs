using System.IO;
using System.Threading.Channels;
using Clicky.Windows.AI;

namespace Clicky.Windows.Meeting;

/// <summary>Where a suggested answer came from: a question Clicky spotted, the answer-now hotkey, or the web-search button.</summary>
internal enum MeetingSuggestionKind { Automatic, Asked, Web }

/// <summary>Thinking until the first words arrive, then Streaming; Passed means the model saw nothing worth answering.</summary>
internal enum MeetingSuggestionState { Thinking, Streaming, Done, Passed, Failed }

/// <summary>One suggested answer card. Its text grows while the answer streams in.</summary>
internal sealed class MeetingSuggestion(int id, MeetingSuggestionKind kind, MeetingLine question)
{
    public int Id { get; } = id;
    public MeetingSuggestionKind Kind { get; } = kind;
    public MeetingLine Question { get; } = question;
    public string Text { get; internal set; } = "";
    public MeetingSuggestionState State { get; internal set; } = MeetingSuggestionState.Thinking;
}

/// <summary>What a meeting session needs from the rest of the app; tests pass fakes.</summary>
/// <param name="Transcribe">Speech to text for one piece (16 kHz mono), called on the session's decode thread.</param>
/// <param name="SpeakerOf">A "Them" piece's speaker number within this meeting, with an id when it is a guess the end decides
/// again; voices are compared in memory only.</param>
/// <param name="LiveBackend">Answers questions from a warm session that holds the meeting documents (no web search).</param>
/// <param name="SearchBackend">The same, with web search, for the search button.</param>
/// <param name="NotesBackend">The one pass after the call that writes the summary and action items.</param>
/// <param name="IsClickySpeaking">True while Clicky's own voice plays: the PC's sound output then holds Clicky, not the call.</param>
/// <param name="RegroupSpeakers">After the call: each speaker number's final one, once speakers who turned out alike are merged.</param>
/// <param name="SpeakerNames">After the call: names read from the meeting window, by the speaker numbers used during the call.</param>
/// <param name="EnrollSpeaker">A new speaker a service told apart itself, from a stretch of its voice: always a new number; null
/// when the stretch is too short to fingerprint.</param>
internal sealed record MeetingSessionParts(
    Func<float[], string> Transcribe,
    Func<float[], SpeakerAssignment> SpeakerOf,
    ICompanionChatBackend LiveBackend,
    ICompanionChatBackend SearchBackend,
    ICompanionChatBackend NotesBackend,
    string DocumentsText,
    IReadOnlyList<string> DocumentNames,
    Func<bool> IsClickySpeaking,
    Func<IReadOnlyDictionary<int, int>>? RegroupSpeakers = null,
    Func<IReadOnlyDictionary<int, string>>? SpeakerNames = null,
    Func<IReadOnlyList<int>>? UncertainFinalSpeakers = null,
    Func<float[], int?>? EnrollSpeaker = null);

/// <summary>
/// One meeting: audio pieces from the two channels become transcript lines ("Me" for the microphone, "Speaker N" for the
/// call's voices), a finished question from the other side gets a suggested answer, and stopping writes the notes file. No
/// audio leaves this class: each piece is dropped once it is transcribed, and only the transcript and the notes are saved.
/// </summary>
internal sealed class MeetingSession
{
    /// <summary>How much of the conversation goes with each question: enough for the thread, small enough to stay fast.</summary>
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(3);

    private readonly MeetingSessionParts parts;
    /// <summary>
    /// Pieces to decode here, or pieces a cloud service already transcribed (Text set, with the service's speaker if it gave
    /// one): one reader keeps lines in order.
    /// </summary>
    private readonly Channel<(MeetingAudioPiece Piece, string? Text, string? ServiceSpeaker, bool FromFirstConnection)> pieces =
        Channel.CreateUnbounded<(MeetingAudioPiece, string?, string?, bool)>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>
    /// Which speaker number each of a service's speakers turned out to be. Short cloud lines make poor voice prints, so the
    /// voice check names a service speaker once, on a line long enough to trust, and its later lines follow the service.
    /// </summary>
    private readonly Dictionary<string, int> speakerOfServiceSpeaker = [];

    /// <summary>Lines whose speaker was a guess, with the id the end of the meeting decides them by (decode thread only).</summary>
    private readonly Dictionary<MeetingLine, int> uncertainIdOfLine = new(ReferenceEqualityComparer.Instance);
    private readonly Task decoding;
    private readonly SemaphoreSlim answering = new(1, 1);
    private readonly List<ConversationExchange> liveExchanges = [];
    private readonly List<ConversationExchange> searchExchanges = [];
    private MeetingLine? pendingAutomaticQuestion;
    private int nextSuggestionId;

    public MeetingTranscript Transcript { get; } = new();
    public string LiveSystemPrompt { get; }

    /// <summary>Asked questions are answered on their own; Clicky's own spotting can be switched off from the panel.</summary>
    public bool AutoAnswer { get; set; } = true;

    /// <summary>Raised on the decode thread with each new transcript line.</summary>
    public event Action<MeetingLine>? LineAdded;

    /// <summary>Raised (on any thread) when a suggestion is created and each time its text or state changes.</summary>
    public event Action<MeetingSuggestion>? SuggestionChanged;

    public MeetingSession(MeetingSessionParts parts)
    {
        this.parts = parts;
        LiveSystemPrompt = MeetingPrompts.LiveAnswerSystemPrompt(parts.DocumentsText);
        parts.LiveBackend.Prestart(LiveSystemPrompt, []); // The documents are read once now, not on the first question.
        decoding = Task.Run(DecodePiecesAsync);
    }

    /// <summary>A piece cut at a pause on either channel (any thread).</summary>
    public void AddPiece(MeetingAudioPiece piece)
    {
        // Clicky's own voice comes back through the PC's sound output: it isn't the call.
        if (piece.Channel == MeetingChannel.Them && parts.IsClickySpeaking()) return;
        pieces.Writer.TryWrite((piece, null, null, false));
    }

    /// <summary>
    /// A line a cloud service transcribed, with that stretch of audio for the speaker check (any thread), and the service's own
    /// speaker for it when it labels speakers. It isn't checked against Clicky's voice here: the line arrives seconds after
    /// its audio, and that audio was already silenced.
    /// </summary>
    /// <param name="fromFirstConnection">The service speaker comes from the service's first connection of the meeting, where its
    /// numbering is the meeting's own; after a reconnect it may renumber, so those speakers are matched by voice instead.</param>
    public void AddTranscribedPiece(MeetingAudioPiece piece, string text, string? serviceSpeaker = null, bool fromFirstConnection = false) =>
        pieces.Writer.TryWrite((piece, text, serviceSpeaker, fromFirstConnection));

    private async Task DecodePiecesAsync()
    {
        await foreach ((MeetingAudioPiece piece, string? transcribedText, string? serviceSpeaker, bool fromFirstConnection) in pieces.Reader.ReadAllAsync())
        {
            string text;
            string speaker;
            int? uncertainId = null;
            try
            {
                text = (transcribedText ?? parts.Transcribe(piece.Samples)).Trim();
                if (text.Length == 0) continue;
                if (piece.Channel == MeetingChannel.Me) speaker = "Me";
                else
                {
                    SpeakerAssignment assignment = SpeakerNumber(piece, serviceSpeaker, fromFirstConnection);
                    (speaker, uncertainId) = ($"Speaker {assignment.Speaker}", assignment.UncertainId);
                }
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: a {piece.Channel} piece at {piece.Start:hh\\:mm\\:ss} couldn't be transcribed ({exception.GetType().Name}).");
                continue;
            }
            MeetingLine line = new(piece.Start, speaker, text);
            if (piece.Channel == MeetingChannel.Me && IsEcho(line, Transcript.Snapshot()))
            {
                Console.WriteLine($"Meeting: a Me line at {piece.Start:hh\\:mm\\:ss} repeated the call (speaker echo); left out.");
                continue;
            }
            Transcript.Add(line);
            if (uncertainId is { } id) uncertainIdOfLine[line] = id;
            LineAdded?.Invoke(line);
            if (piece.Channel == MeetingChannel.Them && AutoAnswer && QuestionDetector.IsQuestion(text)) _ = AnswerAutomaticallyAsync(line);
        }
    }

    /// <summary>
    /// A "Them" line's speaker. A service speaker keeps the number it was given. A new one from the service's first connection
    /// becomes a new speaker, taken as the service says: re-checking a service's speakers by voice only added speakers in the
    /// 3 Dec tests. A short first line (too short to fingerprint) and speakers after a reconnect go to the voice check.
    /// </summary>
    private SpeakerAssignment SpeakerNumber(MeetingAudioPiece piece, string? serviceSpeaker, bool fromFirstConnection)
    {
        if (serviceSpeaker is not null && speakerOfServiceSpeaker.TryGetValue(serviceSpeaker, out int known)) return new SpeakerAssignment(known);
        if (serviceSpeaker is not null && fromFirstConnection && parts.EnrollSpeaker is { } enroll && enroll(piece.Samples) is { } enrolled)
        {
            speakerOfServiceSpeaker[serviceSpeaker] = enrolled;
            return new SpeakerAssignment(enrolled);
        }
        SpeakerAssignment assignment = parts.SpeakerOf(piece.Samples);
        // A guess isn't kept for the service speaker: its next long line is checked again.
        if (serviceSpeaker is not null && assignment.UncertainId is null && piece.End - piece.Start >= TrustedVoicePrintLength)
            speakerOfServiceSpeaker[serviceSpeaker] = assignment.Speaker;
        return assignment;
    }

    /// <summary>The same length the voice check needs before it starts a new speaker (<see cref="SpeakerClusterer.MinimumNewSpeakerSeconds"/>).</summary>
    internal static readonly TimeSpan TrustedVoicePrintLength = TimeSpan.FromSeconds(SpeakerClusterer.MinimumNewSpeakerSeconds);

    /// <summary>
    /// The newest question waits while an answer is running, and older waiting ones are dropped: one session answers one at a
    /// time, and by the time it is free only the latest question still matters.
    /// </summary>
    private async Task AnswerAutomaticallyAsync(MeetingLine question)
    {
        lock (liveExchanges) pendingAutomaticQuestion = question;
        await answering.WaitAsync().ConfigureAwait(false);
        try
        {
            MeetingLine? latest;
            lock (liveExchanges)
            {
                latest = pendingAutomaticQuestion;
                pendingAutomaticQuestion = null;
            }
            if (latest is not null) await AnswerLockedAsync(latest, MeetingSuggestionKind.Automatic).ConfigureAwait(false);
        }
        finally
        {
            answering.Release();
        }
    }

    /// <summary>The answer-now hotkey or button: the latest line from the other side, else the latest line at all.</summary>
    public Task<MeetingSuggestion?> AnswerNowAsync() => AskAsync(MeetingSuggestionKind.Asked);

    /// <summary>The search button: the same question, answered with web search in a second session so live answers stay quick.</summary>
    public Task<MeetingSuggestion?> SearchWebAsync() => AskAsync(MeetingSuggestionKind.Web);

    private async Task<MeetingSuggestion?> AskAsync(MeetingSuggestionKind kind)
    {
        IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
        MeetingLine? question = lines.LastOrDefault(line => line.Speaker != "Me") ?? lines.LastOrDefault();
        if (question is null) return null;
        // The web search runs in its own session, so it doesn't wait behind a live answer.
        if (kind == MeetingSuggestionKind.Web) return await AnswerLockedAsync(question, kind).ConfigureAwait(false);
        await answering.WaitAsync().ConfigureAwait(false);
        try
        {
            return await AnswerLockedAsync(question, kind).ConfigureAwait(false);
        }
        finally
        {
            answering.Release();
        }
    }

    private async Task<MeetingSuggestion> AnswerLockedAsync(MeetingLine question, MeetingSuggestionKind kind)
    {
        MeetingSuggestion suggestion = new(Interlocked.Increment(ref nextSuggestionId), kind, question);
        SuggestionChanged?.Invoke(suggestion);
        bool isWeb = kind == MeetingSuggestionKind.Web;
        List<ConversationExchange> exchanges = isWeb ? searchExchanges : liveExchanges;
        IReadOnlyList<MeetingLine> recent = Transcript.Recent(RecentWindow);
        string userPrompt = isWeb ? MeetingPrompts.WebAnswerUserPrompt(recent, question)
            : MeetingPrompts.LiveAnswerUserPrompt(recent, question, askedByUser: kind == MeetingSuggestionKind.Asked);
        CompanionChatRequest request;
        lock (exchanges)
            request = new CompanionChatRequest(LiveSystemPrompt, [], [.. exchanges], userPrompt) { HistoryVersion = exchanges.Count };
        try
        {
            ICompanionChatBackend backend = isWeb ? parts.SearchBackend : parts.LiveBackend;
            string answer = await backend.GetResponseTextAsync(request, CancellationToken.None, delta =>
            {
                lock (suggestion)
                {
                    suggestion.Text += delta;
                    suggestion.State = MeetingSuggestionState.Streaming;
                }
                SuggestionChanged?.Invoke(suggestion);
            }).ConfigureAwait(false);
            lock (exchanges) exchanges.Add(new ConversationExchange(userPrompt, answer));
            lock (suggestion)
            {
                suggestion.Text = answer.Trim();
                suggestion.State = kind == MeetingSuggestionKind.Automatic && IsPass(answer) ? MeetingSuggestionState.Passed : MeetingSuggestionState.Done;
            }
        }
        catch (Exception exception)
        {
            lock (suggestion)
            {
                suggestion.Text = $"Couldn't get an answer: {exception.Message}";
                suggestion.State = MeetingSuggestionState.Failed;
            }
        }
        SuggestionChanged?.Invoke(suggestion);
        return suggestion;
    }

    /// <summary>A "Me" line that repeats a line from the other side: the call heard through the speakers.</summary>
    private static bool IsEcho(MeetingLine mine, IEnumerable<MeetingLine> lines) =>
        lines.Any(line => line.Speaker != "Me" && MeetingEchoGate.IsEchoOf(mine, line));

    internal static bool IsPass(string answer) => answer.Trim().TrimEnd('.').Equals("PASS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The call has ended: the pieces still waiting are transcribed, then the notes pass runs and the notes file is written
    /// into <paramref name="meetingsFolder"/>. The transcript is saved even when the notes pass fails. Returns the file's path.
    /// </summary>
    public async Task<string> FinishAsync(string meetingsFolder, DateTime startedAt, TimeSpan duration, CancellationToken cancellationToken)
    {
        pieces.Writer.TryComplete();
        await decoding.ConfigureAwait(false);
        TidyTranscript();
        IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
        string? notesJson = null;
        if (lines.Count > 0)
        {
            try
            {
                CompanionChatRequest request = new(MeetingPrompts.NotesSystemPrompt, [], [],
                    MeetingPrompts.NotesUserPrompt(lines, parts.DocumentNames.Count > 0 ? string.Join(", ", parts.DocumentNames) : null));
                notesJson = await parts.NotesBackend.GetResponseTextAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine($"Meeting: the notes pass failed ({exception.GetType().Name}); saving the transcript alone.");
            }
        }
        MeetingNotes? notes = notesJson is null ? null : MeetingNotes.Parse(notesJson, lines);
        string markdown = MeetingNotes.RenderMarkdown(notes, lines, startedAt, duration);
        Directory.CreateDirectory(meetingsFolder);
        string filePath = UniquePath(meetingsFolder, $"{startedAt:yyyy-MM-dd HHmm} meeting");
        await File.WriteAllTextAsync(filePath, markdown, cancellationToken).ConfigureAwait(false);
        return filePath;
    }

    /// <summary>
    /// Before the notes: speakers merged at the end get their final numbers, or their names when the meeting window showed
    /// them, and a "Me" echo decoded before the line it repeats (so it couldn't be caught then) is left out.
    /// </summary>
    private void TidyTranscript()
    {
        IReadOnlyDictionary<int, int> finalSpeaker = parts.RegroupSpeakers?.Invoke() ?? new Dictionary<int, int>();
        IReadOnlyList<int> uncertainFinal = parts.UncertainFinalSpeakers?.Invoke() ?? [];
        int FinalNumber(int liveNumber) => finalSpeaker.GetValueOrDefault(liveNumber, liveNumber);
        // A merged speaker takes the name of whichever of its parts was named first.
        Dictionary<int, string> nameOfFinal = [];
        foreach ((int liveNumber, string name) in (parts.SpeakerNames?.Invoke() ?? new Dictionary<int, string>()).OrderBy(pair => pair.Key))
            nameOfFinal.TryAdd(FinalNumber(liveNumber), name);
        IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
        Transcript.ReplaceAll(lines
            .Where(line => line.Speaker != "Me" || !IsEcho(line, lines))
            .Select(line =>
            {
                if (line.Speaker == "Me") return line;
                // A guess made while past the count is decided by the end's own check, already in final numbers.
                int speaker = uncertainIdOfLine.TryGetValue(line, out int uncertainId) && uncertainId < uncertainFinal.Count
                    ? uncertainFinal[uncertainId] : FinalNumber(int.Parse(line.Speaker["Speaker ".Length..]));
                return line with { Speaker = nameOfFinal.TryGetValue(speaker, out string? name) ? name : $"Speaker {speaker}" };
            }));
    }

    internal static string UniquePath(string folder, string baseName)
    {
        string filePath = Path.Combine(folder, baseName + ".md");
        for (int number = 2; File.Exists(filePath); number++) filePath = Path.Combine(folder, $"{baseName} ({number}).md");
        return filePath;
    }
}
