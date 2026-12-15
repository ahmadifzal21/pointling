using System.IO;
using System.Threading.Channels;
using Clicky.Windows.AI;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>Where a suggested answer came from: a question Clicky spotted, the answer-now hotkey, or a web search (the button, or by itself when the documents fell short).</summary>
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
/// <param name="SpeakerOf">A "Them" piece's speaker number within this meeting, from its voice print (null when it is too short
/// to fingerprint) and its length in seconds, with an id when it is a guess the end decides again; voices are compared in
/// memory only.</param>
/// <param name="LiveBackend">Answers questions from a warm session that holds the meeting documents (no web search).</param>
/// <param name="SearchBackend">The same, with web search, for the search button.</param>
/// <param name="NotesBackend">The one pass after the call that writes the summary and action items.</param>
/// <param name="IsClickySpeaking">True while Clicky's own voice plays: the PC's sound output then holds Clicky, not the call.</param>
/// <param name="RegroupSpeakers">After the call: each speaker number's final one, once speakers who turned out alike are merged.</param>
/// <param name="SpeakerNames">After the call: names read from the meeting window, by the speaker numbers used during the call.</param>
/// <param name="EnrollSpeaker">A new speaker a service told apart itself, from a voice print and its length: always a new number.</param>
/// <param name="VoicePrintOf">A piece's voice print (16 kHz mono), null when it is too short to fingerprint. Taken once per "Them"
/// line on the decode thread; the last few lines' prints stay in memory, for the panel's speaker corrections.</param>
/// <param name="MergeSpeakers">The user said the first speaker is the same person as the second: the voice check and the names
/// read from the meeting window follow.</param>
/// <param name="SeparateSpeaker">The user said a line of the third speaker was someone else: a new speaker number, from the line's
/// voice print (null when it had none) and length, that the end never merges back into the third.</param>
internal sealed record MeetingSessionParts(
    Func<float[], string> Transcribe,
    Func<float[]?, double, SpeakerAssignment> SpeakerOf,
    ICompanionChatBackend LiveBackend,
    ICompanionChatBackend SearchBackend,
    ICompanionChatBackend NotesBackend,
    string DocumentsText,
    IReadOnlyList<string> DocumentNames,
    Func<bool> IsClickySpeaking,
    Func<IReadOnlyDictionary<int, int>>? RegroupSpeakers = null,
    Func<IReadOnlyDictionary<int, string>>? SpeakerNames = null,
    Func<IReadOnlyList<int>>? UncertainFinalSpeakers = null,
    Func<float[], double, int>? EnrollSpeaker = null,
    Func<float[], float[]?>? VoicePrintOf = null,
    Action<int, int>? MergeSpeakers = null,
    Func<float[]?, double, int, int>? SeparateSpeaker = null,
    Func<Task<IReadOnlyList<LabeledScreenshotImage>>>? ScreenForAnswer = null);

/// <summary>
/// One meeting: audio pieces from the two channels become transcript lines ("Me" for the microphone, "Speaker N" for the
/// call's voices), a finished question from the other side gets a suggested answer, and stopping writes the notes file. No
/// audio leaves this class: each piece is dropped once it is transcribed, and only the transcript and the notes are saved.
/// </summary>
internal sealed class MeetingSession
{
    /// <summary>How much of the conversation goes with each question: enough for the thread, small enough to stay fast.</summary>
    internal static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A fresh session (the old one hit its token limit) is given this many past answers, not all of them: each one carries its
    /// own three minutes of transcript, and replaying a long meeting's worth would fill the new session at once.
    /// </summary>
    internal const int ReplayedExchanges = 10;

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

    /// <summary>Lines whose speaker was a guess, with the id the end of the meeting decides them by (under <see cref="speakerGate"/>).</summary>
    private readonly Dictionary<MeetingLine, int> uncertainIdOfLine = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Taken while a line is labelled and added, and while the user corrects a speaker (UI thread) or the end tidies: the
    /// transcript, the service speakers and the voice check change together.
    /// </summary>
    private readonly Lock speakerGate = new();

    /// <summary>The voice prints of the last few "Them" lines (no audio), so "Someone else" can found a speaker on one.</summary>
    private readonly Queue<(int LineId, float[]? VoicePrint, double Seconds)> recentVoicePrints = new();

    /// <summary>The panel shows this many lines, so only those can be corrected with their voice.</summary>
    internal const int CorrectableLineCount = MeetingPanelWindow.ShownLineCount;

    private int lastLineId;
    private bool isTidied;
    private readonly Task decoding;
    private readonly SemaphoreSlim answering = new(1, 1);
    /// <summary>One web search at a time: a second request to the search session would end the one it is running.</summary>
    private readonly SemaphoreSlim searching = new(1, 1);
    private readonly List<ConversationExchange> liveExchanges = [];
    private readonly List<ConversationExchange> searchExchanges = [];
    private MeetingLine? pendingAutomaticQuestion;
    private int nextSuggestionId;

    public MeetingTranscript Transcript { get; } = new();
    public string LiveSystemPrompt { get; private set; }
    private IReadOnlyList<string> documentNames;

    /// <summary>Asked questions are answered on their own; Clicky's own spotting can be switched off from the panel.</summary>
    public bool AutoAnswer { get; set; } = true;

    /// <summary>Raised on the decode thread with each new transcript line.</summary>
    public event Action<MeetingLine>? LineAdded;

    /// <summary>Raised with the lines whose speaker the user just corrected (on the thread that corrected them).</summary>
    public event Action<IReadOnlyList<MeetingLine>>? LinesChanged;

    /// <summary>Raised (on any thread) when a suggestion is created and each time its text or state changes.</summary>
    public event Action<MeetingSuggestion>? SuggestionChanged;

    public MeetingSession(MeetingSessionParts parts)
    {
        this.parts = parts;
        documentNames = parts.DocumentNames;
        LiveSystemPrompt = MeetingPrompts.LiveAnswerSystemPrompt(parts.DocumentsText);
        parts.LiveBackend.Prestart(LiveSystemPrompt, []); // The documents are read once now, not on the first question.
        decoding = Task.Run(DecodePiecesAsync);
    }

    /// <summary>
    /// The user picked another folder mid-meeting: later answers use its documents. The backends start a new session when the
    /// system prompt changes, and the answers so far go with each request, so the thread is kept.
    /// </summary>
    public void SetDocuments(string documentsText, IReadOnlyList<string> names)
    {
        documentNames = names;
        LiveSystemPrompt = MeetingPrompts.LiveAnswerSystemPrompt(documentsText);
        // Read the new documents ahead only while no answer runs: a new session would end the one streaming. Otherwise the
        // next question starts it.
        if (!answering.Wait(0)) return;
        try
        {
            parts.LiveBackend.Prestart(LiveSystemPrompt, []);
        }
        finally
        {
            answering.Release();
        }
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
            float[]? voicePrint = null;
            try
            {
                text = (transcribedText ?? parts.Transcribe(piece.Samples)).Trim();
                if (text.Length == 0) continue;
                if (piece.Channel == MeetingChannel.Them) voicePrint = parts.VoicePrintOf?.Invoke(piece.Samples);
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: a {piece.Channel} piece at {piece.Start:hh\\:mm\\:ss} couldn't be transcribed ({exception.GetType().Name}).");
                continue;
            }
            MeetingLine? line = AddLine(piece, text, voicePrint, serviceSpeaker, fromFirstConnection);
            if (line is not null && piece.Channel == MeetingChannel.Them && AutoAnswer && QuestionDetector.IsQuestion(text)) _ = AnswerAutomaticallyAsync(line);
        }
    }

    /// <summary>
    /// Labels, numbers and adds a line under <see cref="speakerGate"/>, and tells the panel inside it too, so a correction
    /// made meanwhile reaches the panel after the line it corrects. Null for a "Me" line that repeats the call.
    /// </summary>
    private MeetingLine? AddLine(MeetingAudioPiece piece, string text, float[]? voicePrint, string? serviceSpeaker, bool fromFirstConnection)
    {
        lock (speakerGate)
        {
            SpeakerAssignment? assignment = piece.Channel == MeetingChannel.Me ? null : SpeakerNumber(piece, voicePrint, serviceSpeaker, fromFirstConnection);
            MeetingLine line = new(piece.Start, assignment is { } them ? $"Speaker {them.Speaker}" : "Me", text) { Id = ++lastLineId };
            if (assignment is null && IsEcho(line, Transcript.Snapshot()))
            {
                Console.WriteLine($"Meeting: a Me line at {piece.Start:hh\\:mm\\:ss} repeated the call (speaker echo); left out.");
                return null;
            }
            Transcript.Add(line);
            if (assignment?.UncertainId is { } id) uncertainIdOfLine[line] = id;
            if (assignment is not null)
            {
                recentVoicePrints.Enqueue((line.Id, voicePrint, Seconds(piece)));
                if (recentVoicePrints.Count > CorrectableLineCount) recentVoicePrints.Dequeue();
            }
            LineAdded?.Invoke(line);
            return line;
        }
    }

    private static double Seconds(MeetingAudioPiece piece) => piece.Samples.Length / (double)SpeechClip.SampleRateHertz;

    /// <summary>
    /// A "Them" line's speaker. A service speaker keeps the number it was given. A new one from the service's first connection
    /// becomes a new speaker, taken as the service says: re-checking a service's speakers by voice only added speakers in the
    /// 3 Dec tests. A short first line (too short to fingerprint) and speakers after a reconnect go to the voice check.
    /// </summary>
    private SpeakerAssignment SpeakerNumber(MeetingAudioPiece piece, float[]? voicePrint, string? serviceSpeaker, bool fromFirstConnection)
    {
        if (serviceSpeaker is not null && speakerOfServiceSpeaker.TryGetValue(serviceSpeaker, out int known)) return new SpeakerAssignment(known);
        if (serviceSpeaker is not null && fromFirstConnection && parts.EnrollSpeaker is { } enroll && voicePrint is not null)
        {
            int enrolled = enroll(voicePrint, Seconds(piece));
            speakerOfServiceSpeaker[serviceSpeaker] = enrolled;
            return new SpeakerAssignment(enrolled);
        }
        SpeakerAssignment assignment = parts.SpeakerOf(voicePrint, Seconds(piece));
        // A guess isn't kept for the service speaker: its next long line is checked again.
        if (serviceSpeaker is not null && assignment.UncertainId is null && piece.End - piece.Start >= TrustedVoicePrintLength)
            speakerOfServiceSpeaker[serviceSpeaker] = assignment.Speaker;
        return assignment;
    }

    /// <summary>
    /// The panel's "Same person as…" choices for a line: the other side's other speakers heard so far, most recent first.
    /// Empty for a "Me" line, a line no longer in the transcript, or once the end has tidied the speakers.
    /// </summary>
    public IReadOnlyList<int> OtherSpeakers(int lineId)
    {
        lock (speakerGate)
        {
            IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
            if (SpeakerOfLine(lines, lineId) is not { } own) return [];
            return [.. lines.Reverse().Where(line => line.Speaker != "Me").Select(SpeakerNumberOf).Distinct().Where(speaker => speaker != own)];
        }
    }

    /// <summary>
    /// "Same person as…": every line of this line's speaker becomes <paramref name="keptSpeaker"/>'s, and so does that voice
    /// from now on, including a service's speaker that was labelled it. A choice from a menu left open since that speaker was
    /// merged away (no line has it any more) does nothing.
    /// </summary>
    public void SameSpeakerAs(int lineId, int keptSpeaker)
    {
        lock (speakerGate)
        {
            IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
            if (SpeakerOfLine(lines, lineId) is not { } merged || merged == keptSpeaker || lines.All(line => line.Speaker != $"Speaker {keptSpeaker}")) return;
            parts.MergeSpeakers?.Invoke(merged, keptSpeaker);
            foreach ((string serviceSpeaker, int speaker) in speakerOfServiceSpeaker.ToArray())
                if (speaker == merged) speakerOfServiceSpeaker[serviceSpeaker] = keptSpeaker;
            Relabel(lines, line => line.Speaker == $"Speaker {merged}", keptSpeaker);
        }
    }

    /// <summary>
    /// "Someone else": this line alone becomes a new speaker, founded on its voice print when it is one of the last few lines
    /// and was long enough to fingerprint. A service's speaker keeps its number: the service goes on labelling it its own way.
    /// </summary>
    public void SomeoneElse(int lineId)
    {
        lock (speakerGate)
        {
            IReadOnlyList<MeetingLine> lines = Transcript.Snapshot();
            if (SpeakerOfLine(lines, lineId) is not { } labelled || parts.SeparateSpeaker is not { } separate) return;
            (_, float[]? voicePrint, double seconds) = recentVoicePrints.FirstOrDefault(recent => recent.LineId == lineId);
            Relabel(lines, line => line.Id == lineId, separate(voicePrint, seconds, labelled));
        }
    }

    /// <summary>The line's speaker number, or null for "Me", a line that's gone, or after the tidy-up (speakers may be names then).</summary>
    private int? SpeakerOfLine(IReadOnlyList<MeetingLine> lines, int lineId) =>
        !isTidied && lines.FirstOrDefault(line => line.Id == lineId) is { Speaker: not "Me" } line ? SpeakerNumberOf(line) : null;

    private static int SpeakerNumberOf(MeetingLine line) => int.Parse(line.Speaker["Speaker ".Length..]);

    /// <summary>Gives the chosen lines <paramref name="speaker"/>; the user decided them, so the end doesn't guess them again.</summary>
    private void Relabel(IReadOnlyList<MeetingLine> lines, Func<MeetingLine, bool> isMoved, int speaker)
    {
        List<MeetingLine> changed = [];
        Transcript.ReplaceAll(lines.Select(line =>
        {
            if (!isMoved(line)) return line;
            uncertainIdOfLine.Remove(line);
            MeetingLine moved = line with { Speaker = $"Speaker {speaker}" };
            changed.Add(moved);
            return moved;
        }));
        LinesChanged?.Invoke(changed);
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
        if (kind == MeetingSuggestionKind.Web) return await SearchAsync(question).ConfigureAwait(false);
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

    /// <summary>A web search, after the one running (if any) has finished.</summary>
    private async Task<MeetingSuggestion> SearchAsync(MeetingLine question)
    {
        await searching.WaitAsync().ConfigureAwait(false);
        try
        {
            return await AnswerLockedAsync(question, MeetingSuggestionKind.Web).ConfigureAwait(false);
        }
        finally
        {
            searching.Release();
        }
    }

    /// <summary>The user's screens for a live answer while "My screen" is on (none while it's off); a failed capture just leaves them out.</summary>
    private async Task<IReadOnlyList<LabeledScreenshotImage>> ScreenForAnswerAsync()
    {
        if (parts.ScreenForAnswer is not { } capture) return [];
        try
        {
            return await capture().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Meeting: the screen couldn't be captured for an answer ({exception.GetType().Name}); answering without it.");
            return [];
        }
    }

    private async Task<MeetingSuggestion> AnswerLockedAsync(MeetingLine question, MeetingSuggestionKind kind)
    {
        MeetingSuggestion suggestion = new(Interlocked.Increment(ref nextSuggestionId), kind, question);
        SuggestionChanged?.Invoke(suggestion);
        bool isWeb = kind == MeetingSuggestionKind.Web;
        List<ConversationExchange> exchanges = isWeb ? searchExchanges : liveExchanges;
        IReadOnlyList<LabeledScreenshotImage> screen = isWeb ? [] : await ScreenForAnswerAsync().ConfigureAwait(false);
        IReadOnlyList<MeetingLine> recent = Transcript.Recent(RecentWindow);
        string userPrompt = isWeb ? MeetingPrompts.WebAnswerUserPrompt(recent, question)
            : MeetingPrompts.LiveAnswerUserPrompt(recent, question, askedByUser: kind == MeetingSuggestionKind.Asked, withScreen: screen.Count > 0);
        CompanionChatRequest request;
        lock (exchanges)
            request = new CompanionChatRequest(LiveSystemPrompt, screen, [.. exchanges.TakeLast(ReplayedExchanges)], userPrompt) { HistoryVersion = exchanges.Count };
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
        // The documents didn't have it: the web is searched without being asked, in its own session, so live answers go on.
        if (!isWeb && suggestion.State == MeetingSuggestionState.Done && suggestion.Text.Contains(MeetingPrompts.NotInDocsMarker, StringComparison.OrdinalIgnoreCase))
            _ = SearchAsync(question);
        return suggestion;
    }

    /// <summary>A "Me" line that repeats a line from the other side: the call heard through the speakers.</summary>
    private static bool IsEcho(MeetingLine mine, IEnumerable<MeetingLine> lines) =>
        lines.Any(line => line.Speaker != "Me" && MeetingEchoGate.IsEchoOf(mine, line));

    internal static bool IsPass(string answer) => answer.Trim().TrimEnd('.').Equals("PASS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The call has ended: the pieces still waiting are transcribed, then the notes pass runs and the notes file is written
    /// into <paramref name="meetingsFolder"/>. The transcript is saved even when the notes pass fails, or is cut short by
    /// <paramref name="cancellationToken"/> (Clicky quitting). Returns the file's path. Called again after the file couldn't be
    /// written, it only writes the same notes again.
    /// </summary>
    public async Task<string> FinishAsync(string meetingsFolder, DateTime startedAt, TimeSpan duration, CancellationToken cancellationToken)
    {
        string markdown = await (finishedNotes ??= WriteNotesAsync(startedAt, duration, cancellationToken)).ConfigureAwait(false);
        Directory.CreateDirectory(meetingsFolder);
        string filePath = UniquePath(meetingsFolder, $"{startedAt:yyyy-MM-dd HHmm} meeting");
        await File.WriteAllTextAsync(filePath, markdown).ConfigureAwait(false);
        return filePath;
    }

    private Task<string>? finishedNotes;

    private async Task<string> WriteNotesAsync(DateTime startedAt, TimeSpan duration, CancellationToken cancellationToken)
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
                    MeetingPrompts.NotesUserPrompt(lines, documentNames.Count > 0 ? string.Join(", ", documentNames) : null));
                notesJson = await parts.NotesBackend.GetResponseTextAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Meeting: the notes pass failed ({exception.GetType().Name}); saving the transcript alone.");
            }
        }
        MeetingNotes? notes = notesJson is null ? null : MeetingNotes.Parse(notesJson, lines);
        return MeetingNotes.RenderMarkdown(notes, lines, startedAt, duration);
    }

    /// <summary>
    /// Before the notes: speakers merged at the end get their final numbers, or their names when the meeting window showed
    /// them, and a "Me" echo decoded before the line it repeats (so it couldn't be caught then) is left out. Corrections end
    /// here, and the kept voice prints go.
    /// </summary>
    private void TidyTranscript()
    {
        lock (speakerGate)
        {
            isTidied = true;
            recentVoicePrints.Clear();
            TidyLocked();
        }
    }

    private void TidyLocked()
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
