using System.IO;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class MeetingSessionTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"clicky-meeting-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    /// <summary>Answers with a scripted reply, streamed in two pieces; a gate holds it until a test releases it.</summary>
    private sealed class ScriptedBackend(Func<CompanionChatRequest, string> reply) : ICompanionChatBackend
    {
        public List<CompanionChatRequest> Requests { get; } = [];
        public List<string> Prestarted { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "scripted";
        public void Prestart(string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots) => Prestarted.Add(systemPrompt);

        public int RequestCount
        {
            get { lock (Requests) return Requests.Count; }
        }

        public async Task<string> GetResponseTextAsync(CompanionChatRequest request, CancellationToken cancellationToken, Action<string>? onTextDelta = null)
        {
            lock (Requests) Requests.Add(request);
            if (Gate is { } gate) await gate.Task;
            string text = reply(request);
            onTextDelta?.Invoke(text[..(text.Length / 2)]);
            onTextDelta?.Invoke(text[(text.Length / 2)..]);
            return text;
        }
    }

    private const string NotesJson = """{"title":"Weekly sync","summary":["We agreed the launch date"],"decisions":[],"openQuestions":[],"actionItems":[]}""";

    private sealed class Rig
    {
        private float nextId = 1;

        public ScriptedBackend Live { get; }
        public ScriptedBackend Search { get; } = new(_ => "It shipped in March (example.com).");
        public ScriptedBackend Notes { get; }
        public bool IsClickySpeaking { get; set; }
        public Dictionary<float, string> Texts { get; } = [];
        public Dictionary<float, int> Speakers { get; } = [];
        public Dictionary<float, int> Uncertain { get; } = []; // Pieces whose speaker is a guess, by their uncertain id.
        public HashSet<float> Unprintable { get; } = []; // Pieces too short to fingerprint: no voice print...
        public int UnprintableSpeaker { get; set; } = 1; // ...so the voice check gives this speaker.
        public List<MeetingLine> Changed { get; } = []; // Lines the user's corrections relabelled, in order.
        public List<MeetingSuggestion> Changes { get; } = [];
        public List<(int Id, MeetingSuggestionState State)> StateLog { get; } = []; // Each change as it happened: the object itself moves on.
        public List<MeetingLine> Lines { get; } = [];
        public MeetingSession Session { get; }

        public Rig(string documents = "", Func<CompanionChatRequest, string>? liveReply = null, Func<CompanionChatRequest, string>? notesReply = null,
            bool isWatched = true, Func<IReadOnlyDictionary<int, int>>? regroupSpeakers = null, Func<IReadOnlyDictionary<int, string>>? speakerNames = null,
            Func<IReadOnlyList<int>>? uncertainFinalSpeakers = null, Func<float[], double, int>? enrollSpeaker = null,
            Action<int, int>? mergeSpeakers = null, Func<float[]?, double, int, int>? separateSpeaker = null, bool printsVoices = true,
            Func<Task<IReadOnlyList<LabeledScreenshotImage>>>? screenForAnswer = null)
        {
            Live = new ScriptedBackend(liveReply ?? (_ => "Yes, by Friday.\n- The draft is ready"));
            Notes = new ScriptedBackend(notesReply ?? (_ => NotesJson));
            // A piece's voice print is its samples (the first one identifies it), so the fakes below can tell pieces apart.
            Session = new MeetingSession(new MeetingSessionParts(
                Transcribe: samples => Texts.TryGetValue(samples[0], out string? text) ? text : throw new InvalidOperationException("no model"),
                SpeakerOf: (voicePrint, _) => voicePrint is null ? new SpeakerAssignment(UnprintableSpeaker)
                    : Uncertain.TryGetValue(voicePrint[0], out int uncertainId)
                    ? new SpeakerAssignment(Speakers.GetValueOrDefault(voicePrint[0], 1), uncertainId)
                    : new SpeakerAssignment(Speakers.GetValueOrDefault(voicePrint[0], 1)),
                LiveBackend: Live, SearchBackend: Search, NotesBackend: Notes,
                DocumentsText: documents, DocumentNames: documents.Length > 0 ? ["brief.pdf"] : [],
                IsClickySpeaking: () => IsClickySpeaking, RegroupSpeakers: regroupSpeakers, SpeakerNames: speakerNames,
                UncertainFinalSpeakers: uncertainFinalSpeakers, EnrollSpeaker: enrollSpeaker,
                VoicePrintOf: printsVoices ? samples => Unprintable.Contains(samples[0]) ? null : samples : null,
                MergeSpeakers: mergeSpeakers, SeparateSpeaker: separateSpeaker, ScreenForAnswer: screenForAnswer));
            if (!isWatched) return;
            Session.LinesChanged += lines => { lock (Lines) Changed.AddRange(lines); };
            Session.SuggestionChanged += suggestion =>
            {
                lock (Changes)
                {
                    Changes.Add(suggestion);
                    StateLog.Add((suggestion.Id, suggestion.State));
                }
            };
            Session.LineAdded += line => { lock (Lines) Lines.Add(line); };
        }

        /// <summary>A piece whose first sample identifies the text it transcribes to.</summary>
        public void Say(MeetingChannel channel, string text, int speaker = 1, double atSeconds = 0)
        {
            float id = nextId++;
            Texts[id] = text;
            Speakers[id] = speaker;
            Session.AddPiece(new MeetingAudioPiece(channel, TimeSpan.FromSeconds(atSeconds), TimeSpan.FromSeconds(atSeconds + 1), [id]));
        }

        public void SayUntranscribable(MeetingChannel channel) =>
            Session.AddPiece(new MeetingAudioPiece(channel, TimeSpan.Zero, TimeSpan.FromSeconds(1), [-1f]));

        public int LineCount
        {
            get { lock (Lines) return Lines.Count; }
        }

        public MeetingSuggestionState[] StatesOf(int suggestionId)
        {
            lock (Changes) return [.. StateLog.Where(change => change.Id == suggestionId).Select(change => change.State)];
        }

        public MeetingSuggestion[] Finished()
        {
            lock (Changes)
                return [.. Changes.Where(change => change.State is not (MeetingSuggestionState.Thinking or MeetingSuggestionState.Streaming)).DistinctBy(change => change.Id)];
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 500 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition(), "timed out");
    }

    [Fact]
    public async Task Pieces_BecomeLines_MeForTheMicrophone_AndNumberedSpeakersForTheCall()
    {
        Rig rig = new();
        rig.Say(MeetingChannel.Me, "Morning all.");
        rig.Say(MeetingChannel.Them, "Hi there.", speaker: 2, atSeconds: 2);
        rig.Say(MeetingChannel.Them, "   ", atSeconds: 3); // Nothing heard: no line.
        rig.SayUntranscribable(MeetingChannel.Them); // A failed decode is skipped, and the next piece still comes through.
        rig.Say(MeetingChannel.Them, "Shall we start", speaker: 1, atSeconds: 4);
        await WaitForAsync(() => rig.LineCount == 3);

        Assert.Equal(["Me: Morning all.", "Speaker 2: Hi there.", "Speaker 1: Shall we start"], rig.Lines.Select(line => $"{line.Speaker}: {line.Text}"));
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Lines[1].Start);
        Assert.Equal([rig.Session.LiveSystemPrompt], rig.Live.Prestarted); // The documents are read before the first question.
    }

    [Fact]
    public async Task ALineACloudServiceTranscribed_SkipsLocalDecoding_ButGetsTheSpeakerCheck_EchoCheck_AndAnswers()
    {
        Rig rig = new() { IsClickySpeaking = true }; // Arrives seconds after its audio, which was already silenced: not dropped.
        rig.Speakers[7f] = 3;
        rig.Session.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(7), [7f]), " Can we ship today? ");
        rig.Session.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Me, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(7), [8f]), "can we ship today");
        rig.Session.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Me, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(9), [9f]), "Yes, after lunch.");
        await WaitForAsync(() => rig.LineCount == 2 && rig.Finished().Length == 1);

        Assert.Equal(["Speaker 3: Can we ship today?", "Me: Yes, after lunch."], rig.Lines.Select(line => $"{line.Speaker}: {line.Text}"));
        Assert.Equal(TimeSpan.FromSeconds(5), rig.Lines[0].Start);
    }

    [Fact]
    public async Task AServiceSpeaker_IsNamedByTheVoiceCheckOnce_OnALineLongEnoughToTrust_ThenFollowsTheService()
    {
        Rig rig = new();
        rig.Speakers[1f] = 4; // A short first line: the voice check names it but isn't trusted for the rest.
        rig.Speakers[2f] = 2;
        rig.Speakers[3f] = 5; // The voice check would say otherwise, but the service says it's the same person.
        rig.Speakers[4f] = 6; // No service speaker: the voice check alone.
        void Add(float id, double start, double end, string text, string? serviceSpeaker) => rig.Session.AddTranscribedPiece(
            new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), [id]), text, serviceSpeaker);
        Add(1f, 0, 1, "Yeah.", "1:0");
        Add(2f, 2, 6, "So the plan is simple.", "1:0");
        Add(3f, 7, 8, "Right.", "1:0");
        Add(4f, 9, 12, "Agreed.", null);
        await WaitForAsync(() => rig.LineCount == 4);

        Assert.Equal(["Speaker 4", "Speaker 2", "Speaker 2", "Speaker 6"], rig.Lines.Select(line => line.Speaker));
    }

    [Fact]
    public async Task AServiceSpeaker_FromTheFirstConnection_IsTakenAsTheServiceSays_ButAfterAReconnectTheVoiceCheckMatchesIt()
    {
        List<float> enrolled = [];
        Rig rig = new(enrollSpeaker: (voicePrint, _) =>
        {
            enrolled.Add(voicePrint[0]);
            return 7;
        });
        rig.Unprintable.Add(1f); // Piece 1 is too short to fingerprint...
        rig.UnprintableSpeaker = 4; // ...so it is the closest speaker so far, not kept for the service speaker.
        rig.Speakers[2f] = 5; // The voice check would say otherwise; the service's speaker becomes a new speaker instead.
        rig.Speakers[4f] = 2; // After a reconnect: matched by voice, and kept.
        rig.Speakers[5f] = 3;
        void Add(float id, double start, double end, string serviceSpeaker, bool fromFirstConnection) => rig.Session.AddTranscribedPiece(
            new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end), [id]), "Words.", serviceSpeaker,
            fromFirstConnection);
        Add(1f, 0, 1, "output/1:0", fromFirstConnection: true);
        Add(2f, 2, 6, "output/1:0", fromFirstConnection: true);
        Add(3f, 7, 8, "output/1:0", fromFirstConnection: true);
        Add(4f, 9, 13, "output/2:0", fromFirstConnection: false);
        Add(5f, 14, 15, "output/2:0", fromFirstConnection: false);
        await WaitForAsync(() => rig.LineCount == 5);

        Assert.Equal(["Speaker 4", "Speaker 7", "Speaker 7", "Speaker 2", "Speaker 2"], rig.Lines.Select(line => line.Speaker));
        Assert.Equal([2f], enrolled);
    }

    [Fact]
    public async Task WhileClickySpeaks_TheSoundOutputIsClicky_SoItsPiecesAreDropped_ButTheMicrophoneStillCounts()
    {
        Rig rig = new() { IsClickySpeaking = true };
        rig.Say(MeetingChannel.Them, "Opening Settings now.");
        rig.Say(MeetingChannel.Me, "Thanks.");
        await WaitForAsync(() => rig.LineCount == 1);
        await Task.Delay(50);

        Assert.Equal("Me", Assert.Single(rig.Lines).Speaker);
    }

    [Fact]
    public async Task AQuestionFromTheCall_GetsASuggestedAnswer_ThatStreamsIn_FromTheWarmSessionWithTheDocuments()
    {
        Rig rig = new("=== brief.pdf ===\nLaunch is on Friday.");
        rig.Say(MeetingChannel.Them, "Can you confirm the launch date?", speaker: 2);
        await WaitForAsync(() => rig.Finished().Length == 1);

        MeetingSuggestion answer = Assert.Single(rig.Finished());
        Assert.Equal(MeetingSuggestionKind.Automatic, answer.Kind);
        Assert.Equal(MeetingSuggestionState.Done, answer.State);
        Assert.Equal("Yes, by Friday.\n- The draft is ready", answer.Text);
        Assert.Equal("Speaker 2", answer.Question.Speaker);
        Assert.Equal([MeetingSuggestionState.Thinking, MeetingSuggestionState.Streaming, MeetingSuggestionState.Done], rig.StatesOf(answer.Id).Distinct());
        CompanionChatRequest request = Assert.Single(rig.Live.Requests);
        Assert.Equal(rig.Session.LiveSystemPrompt, request.SystemPrompt);
        Assert.Contains("Launch is on Friday.", request.SystemPrompt);
        Assert.Equal(0, request.HistoryVersion);
        Assert.Contains("Can you confirm the launch date?", request.UserPrompt);
        Assert.Empty(rig.Search.Requests);
    }

    [Fact]
    public async Task EachAnswer_JoinsTheSessionsHistory_SoTheNextRequestMatchesTheLiveSession()
    {
        Rig rig = new();
        rig.Say(MeetingChannel.Them, "What's the budget?");
        await WaitForAsync(() => rig.Finished().Length == 1);
        rig.Say(MeetingChannel.Them, "And who owns it?", atSeconds: 10);
        await WaitForAsync(() => rig.Finished().Length == 2);

        Assert.Equal([0L, 1L], rig.Live.Requests.Select(request => request.HistoryVersion ?? -1));
        Assert.Single(rig.Live.Requests[1].ConversationHistory);
    }

    [Fact]
    public async Task WithMyScreenOn_ALiveAnswerCarriesTheScreenshot_AndAFailedCaptureAnswersWithoutIt()
    {
        LabeledScreenshotImage shot = new([1, 2, 3], "screen 1 of 1");
        int captures = 0;
        Rig rig = new(screenForAnswer: () => ++captures == 1
            ? Task.FromResult<IReadOnlyList<LabeledScreenshotImage>>([shot])
            : throw new InvalidOperationException("no display"));
        rig.Say(MeetingChannel.Them, "What's on this slide?");
        await WaitForAsync(() => rig.Finished().Length == 1);
        rig.Say(MeetingChannel.Them, "And what does it cost?", atSeconds: 10);
        await WaitForAsync(() => rig.Finished().Length == 2);

        Assert.Equal([shot], rig.Live.Requests[0].LabeledScreenshotImages);
        Assert.Contains("Attached: a screenshot", rig.Live.Requests[0].UserPrompt);
        Assert.Empty(rig.Live.Requests[1].LabeledScreenshotImages);
        Assert.DoesNotContain("Attached: a screenshot", rig.Live.Requests[1].UserPrompt);
    }

    [Fact]
    public async Task ALongMeeting_ReplaysOnlyTheLastFewAnswers_ButKeepsCountingThemAll()
    {
        Rig rig = new();
        int questions = MeetingSession.ReplayedExchanges + 2;
        for (int index = 0; index < questions; index++)
        {
            rig.Say(MeetingChannel.Them, $"What is item {index}?", atSeconds: 10 * index);
            await WaitForAsync(() => rig.Finished().Length == index + 1);
        }

        CompanionChatRequest last = rig.Live.Requests[^1];
        Assert.Equal(questions - 1, last.HistoryVersion);
        Assert.Equal(MeetingSession.ReplayedExchanges, last.ConversationHistory.Count);
        Assert.Equal(rig.Live.Requests[^2].UserPrompt, last.ConversationHistory[^1].UserTranscript);
        Assert.Equal(rig.Live.Requests[1].UserPrompt, last.ConversationHistory[0].UserTranscript); // The first answer is no longer replayed.
    }

    [Theory]
    [InlineData("PASS", true)]
    [InlineData(" pass. ", true)]
    [InlineData("Passing the file now is fine.", false)]
    public async Task AnAutomaticAnswerOfPass_TakesTheCardAway(string reply, bool isPassed)
    {
        Rig rig = new(liveReply: _ => reply);
        rig.Say(MeetingChannel.Them, "Is that the right launch date?");
        await WaitForAsync(() => rig.Finished().Length == 1);

        Assert.Equal(isPassed ? MeetingSuggestionState.Passed : MeetingSuggestionState.Done, rig.Finished()[0].State);
    }

    [Fact]
    public async Task NoAutomaticAnswer_ForMyOwnQuestions_ForStatements_OrWithAutoAnswerOff()
    {
        Rig rig = new();
        rig.Say(MeetingChannel.Me, "Can everyone hear me?");
        rig.Say(MeetingChannel.Them, "The numbers look good.");
        await WaitForAsync(() => rig.LineCount == 2);
        rig.Session.AutoAnswer = false;
        rig.Say(MeetingChannel.Them, "What do you think about the plan?");
        await WaitForAsync(() => rig.LineCount == 3);
        await Task.Delay(50);

        Assert.Empty(rig.Live.Requests);
        Assert.Empty(rig.Changes);
    }

    [Fact]
    public async Task WhileAnAnswerRuns_OnlyTheNewestWaitingQuestionIsAnsweredNext()
    {
        Rig rig = new();
        rig.Live.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Say(MeetingChannel.Them, "What's the budget?");
        await WaitForAsync(() => rig.Live.RequestCount == 1);
        rig.Say(MeetingChannel.Them, "Who signs it off?", atSeconds: 5);
        rig.Say(MeetingChannel.Them, "When is the deadline?", atSeconds: 9);
        await WaitForAsync(() => rig.LineCount == 3);
        await Task.Delay(50); // Both are waiting behind the first answer.
        rig.Live.Gate.SetResult();
        await WaitForAsync(() => rig.Finished().Length == 2);
        await Task.Delay(50);

        Assert.Equal(["What's the budget?", "When is the deadline?"], rig.Finished().Select(suggestion => suggestion.Question.Text));
        Assert.Equal(2, rig.Live.RequestCount);
    }

    [Fact]
    public async Task AnswerNow_TakesTheLatestLineFromTheCall_AndAlwaysAnswers()
    {
        Rig rig = new(liveReply: _ => "PASS");
        Assert.Null(await rig.Session.AnswerNowAsync()); // Nothing said yet.

        rig.Say(MeetingChannel.Them, "The numbers look good.", speaker: 3);
        rig.Say(MeetingChannel.Me, "Great, thanks.", atSeconds: 2);
        await WaitForAsync(() => rig.LineCount == 2);
        MeetingSuggestion answer = (await rig.Session.AnswerNowAsync())!;

        Assert.Equal(MeetingSuggestionKind.Asked, answer.Kind);
        Assert.Equal("Speaker 3", answer.Question.Speaker);
        Assert.Equal(MeetingSuggestionState.Done, answer.State); // Asked for, so even PASS stays on screen.
    }

    [Fact]
    public async Task AnswerNow_WithOnlyMyLines_AnswersMyLatestLine()
    {
        Rig rig = new();
        rig.Say(MeetingChannel.Me, "How do I explain the delay?");
        await WaitForAsync(() => rig.LineCount == 1);

        Assert.Equal("Me", (await rig.Session.AnswerNowAsync())!.Question.Speaker);
    }

    [Fact]
    public async Task SearchWeb_UsesTheSearchSession_WithItsOwnHistory_AndDoesntWaitForALiveAnswer()
    {
        Rig rig = new();
        Assert.Null(await rig.Session.SearchWebAsync());
        rig.Live.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Say(MeetingChannel.Them, "When did version 2 ship?");
        await WaitForAsync(() => rig.Live.RequestCount == 1);

        MeetingSuggestion web = (await rig.Session.SearchWebAsync())!;
        rig.Live.Gate.SetResult();

        Assert.Equal(MeetingSuggestionKind.Web, web.Kind);
        Assert.Equal("It shipped in March (example.com).", web.Text);
        Assert.Equal(0, Assert.Single(rig.Search.Requests).HistoryVersion);
    }

    [Fact]
    public async Task AnAnswerTheDocumentsDontHave_SearchesTheWebByItself_ForTheSameQuestion()
    {
        Rig rig = new(liveReply: _ => "Not in the docs.\n- Offer to follow up by email");
        rig.Say(MeetingChannel.Them, "When did version 2 ship?", speaker: 2);
        await WaitForAsync(() => rig.Finished().Length == 2);

        MeetingSuggestion[] finished = rig.Finished();
        Assert.Equal([MeetingSuggestionKind.Automatic, MeetingSuggestionKind.Web], finished.Select(suggestion => suggestion.Kind));
        Assert.Equal("It shipped in March (example.com).", finished[1].Text);
        Assert.Same(finished[0].Question, finished[1].Question);
        Assert.Contains("When did version 2 ship?", Assert.Single(rig.Search.Requests).UserPrompt);
    }

    [Fact]
    public async Task WebSearches_RunOneAtATime_SoASecondDoesntEndTheFirstInTheSearchSession()
    {
        Rig rig = new();
        rig.Search.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Session.AutoAnswer = false;
        rig.Say(MeetingChannel.Them, "When did version 2 ship?");
        await WaitForAsync(() => rig.LineCount == 1);

        Task<MeetingSuggestion?> first = rig.Session.SearchWebAsync();
        Task<MeetingSuggestion?> second = rig.Session.SearchWebAsync();
        await WaitForAsync(() => rig.Search.RequestCount == 1);
        await Task.Delay(50);
        Assert.Equal(1, rig.Search.RequestCount); // The second waits for the first.
        rig.Search.Gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(2, rig.Search.RequestCount);
        Assert.Equal([0L, 1L], rig.Search.Requests.Select(request => request.HistoryVersion ?? -1));
        Assert.All([first.Result, second.Result], search => Assert.Equal(MeetingSuggestionState.Done, search!.State));
    }

    [Fact]
    public async Task SetDocuments_WhileAnAnswerStreams_LeavesItsSessionAlone_AndTheNextQuestionUsesTheNewDocuments()
    {
        Rig rig = new("=== brief.pdf ===\nLaunch is on Friday.");
        rig.Live.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Say(MeetingChannel.Them, "Can you confirm the launch date?");
        await WaitForAsync(() => rig.Live.RequestCount == 1);

        rig.Session.SetDocuments("=== pricing.html ===\nTeam plan: 12 per seat", ["pricing.html"]);
        Assert.Single(rig.Live.Prestarted); // Only the start's: a new session now would end the answer streaming.
        rig.Live.Gate.SetResult();
        await WaitForAsync(() => rig.Finished().Length == 1);
        rig.Say(MeetingChannel.Them, "What does the team plan cost?", atSeconds: 10);
        await WaitForAsync(() => rig.Finished().Length == 2);

        Assert.Equal(MeetingSuggestionState.Done, rig.Finished()[0].State);
        Assert.Contains("Team plan: 12 per seat", rig.Live.Requests[1].SystemPrompt);
    }

    [Fact]
    public async Task SetDocuments_ChangesWhatLaterAnswersAndTheNotesUse()
    {
        Rig rig = new("=== brief.pdf ===\nLaunch is on Friday.");
        rig.Session.SetDocuments("=== pricing.html ===\nTeam plan: 12 per seat", ["pricing.html"]);
        rig.Say(MeetingChannel.Them, "What does the team plan cost?");
        await WaitForAsync(() => rig.Finished().Length == 1);
        await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Contains("Team plan: 12 per seat", rig.Session.LiveSystemPrompt);
        Assert.DoesNotContain("Launch is on Friday.", rig.Session.LiveSystemPrompt);
        Assert.Equal(rig.Session.LiveSystemPrompt, rig.Live.Prestarted[^1]); // The new documents are read before the next question.
        Assert.Equal(rig.Session.LiveSystemPrompt, Assert.Single(rig.Live.Requests).SystemPrompt);
        Assert.Contains("Documents added for this meeting: pricing.html", Assert.Single(rig.Notes.Requests).UserPrompt);
    }

    [Fact]
    public async Task AFailedAnswer_SaysSo_OnTheCard()
    {
        Rig rig = new(liveReply: _ => throw new TimeoutException("Claude took too long"));
        rig.Say(MeetingChannel.Them, "Can you send it today?");
        await WaitForAsync(() => rig.Finished().Length == 1);

        MeetingSuggestion failed = rig.Finished()[0];
        Assert.Equal(MeetingSuggestionState.Failed, failed.State);
        Assert.Equal("Couldn't get an answer: Claude took too long", failed.Text);
    }

    [Fact]
    public async Task Finish_TranscribesWhatIsLeft_ThenWritesTheNotesFile()
    {
        Rig rig = new("=== brief.pdf ===\nx");
        rig.Say(MeetingChannel.Me, "Let's agree the launch date.");
        rig.Say(MeetingChannel.Them, "Friday works.", speaker: 1, atSeconds: 3);

        string notesPath = await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(30), CancellationToken.None);

        Assert.Equal(Path.Combine(folder, "2026-12-03 0930 meeting.md"), notesPath);
        string notes = await File.ReadAllTextAsync(notesPath);
        Assert.Contains("We agreed the launch date", notes);
        Assert.Contains("Friday works.", notes);
        CompanionChatRequest request = Assert.Single(rig.Notes.Requests);
        Assert.Null(request.HistoryVersion); // One pass, no session.
        Assert.Contains("brief.pdf", request.UserPrompt);
        Assert.Equal(2, rig.LineCount);
    }

    [Fact]
    public async Task AMeLineRepeatingTheCall_IsLeftOut_WhenDecodedAfterIt_OrAtFinishWhenDecodedBefore()
    {
        using ConsoleCapture console = new();
        Rig rig = new(regroupSpeakers: () => new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 });
        rig.Say(MeetingChannel.Them, "Can you confirm the launch date for the dashboard?", speaker: 1, atSeconds: 10);
        rig.Say(MeetingChannel.Me, "confirm the launch date for the dashboard", atSeconds: 10.4); // The speakers, heard by the mic.
        rig.Say(MeetingChannel.Me, "Yes, Friday.", atSeconds: 13); // My answer stays.
        rig.Say(MeetingChannel.Me, "That works for us", atSeconds: 20.3); // Decoded before the line it echoes...
        rig.Say(MeetingChannel.Them, "That works for us.", speaker: 2, atSeconds: 20);
        rig.Say(MeetingChannel.Them, "Bye", speaker: 3, atSeconds: 30);
        await WaitForAsync(() => rig.LineCount == 5);
        Assert.Contains("Meeting: a Me line at 00:00:10 repeated the call (speaker echo); left out.", console.Text);

        string notesPath = await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);

        // ...so it goes at the end, and speakers 1 and 2 (merged) become one person.
        Assert.Equal(["Speaker 1: Can you confirm the launch date for the dashboard?", "Me: Yes, Friday.", "Speaker 1: That works for us.", "Speaker 2: Bye"],
            rig.Session.Transcript.Snapshot().OrderBy(line => line.Start).Select(line => $"{line.Speaker}: {line.Text}"));
        Assert.DoesNotContain("**[00:20] Me:**", File.ReadAllText(notesPath));
    }

    [Fact]
    public async Task ALineWhoseSpeakerWasAGuess_IsDecidedAtTheEnd_AndAGuessDoesntFixAServiceSpeaker()
    {
        Rig rig = new(regroupSpeakers: () => new Dictionary<int, int> { [1] = 1, [2] = 2 }, uncertainFinalSpeakers: () => [2]);
        rig.Speakers[1f] = 1;
        rig.Uncertain[1f] = 0; // Labelled Speaker 1 for now; the end decides it is Speaker 2.
        rig.Speakers[2f] = 2;
        void Add(float id, double start, string text) => rig.Session.AddTranscribedPiece(
            new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 4), [id]), text, "1:0");
        Add(1f, 0, "Sorry, I joined late.");
        Add(2f, 5, "No problem."); // Same service speaker: checked again, since the first was only a guess.
        Add(2f, 10, "Let's start.");
        await WaitForAsync(() => rig.LineCount == 3);
        Assert.Equal(["Speaker 1", "Speaker 2", "Speaker 2"], rig.Lines.Select(line => line.Speaker));

        await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(["Speaker 2", "Speaker 2", "Speaker 2"], rig.Session.Transcript.Snapshot().OrderBy(line => line.Start).Select(line => line.Speaker));
    }

    [Fact]
    public async Task AtTheEnd_SpeakersGetTheNamesReadFromTheMeetingWindow_AMergedSpeakerTakingItsFirstNamedPart()
    {
        Rig rig = new(regroupSpeakers: () => new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 },
            speakerNames: () => new Dictionary<int, string> { [2] = "Sam", [1] = "Priya", [4] = "Omar" });
        rig.Say(MeetingChannel.Them, "Morning.", speaker: 1, atSeconds: 1);
        rig.Say(MeetingChannel.Them, "Hi all.", speaker: 2, atSeconds: 2);
        rig.Say(MeetingChannel.Them, "Hello.", speaker: 3, atSeconds: 3);
        rig.Say(MeetingChannel.Them, "Sorry I'm late.", speaker: 4, atSeconds: 4); // Not in the merge map: keeps its number.
        rig.Say(MeetingChannel.Me, "No worries.", atSeconds: 5);
        await WaitForAsync(() => rig.LineCount == 5);

        await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(["Priya", "Priya", "Speaker 2", "Omar", "Me"], rig.Session.Transcript.Snapshot().OrderBy(line => line.Start).Select(line => line.Speaker));
    }

    private static string[] TranscriptSpeakers(Rig rig) => [.. rig.Session.Transcript.Snapshot().OrderBy(line => line.Start).Select(line => line.Speaker)];

    [Fact]
    public async Task SamePersonAs_MergesEveryLineOfTheSpeaker_InThePanelAndTheNotes_AndTheEndDoesntGuessThemAgain()
    {
        List<(int Merged, int Kept)> merges = [];
        Rig rig = new(regroupSpeakers: () => new Dictionary<int, int> { [1] = 1, [2] = 1, [3] = 2 }, uncertainFinalSpeakers: () => [2],
            speakerNames: () => new Dictionary<int, string> { [1] = "Priya" }, mergeSpeakers: (merged, kept) => merges.Add((merged, kept)));
        rig.Uncertain[2f] = 0; // A guess the end would make Speaker 2: the user's merge wins.
        rig.Say(MeetingChannel.Them, "Morning.", speaker: 1, atSeconds: 1);
        rig.Say(MeetingChannel.Them, "Hi all.", speaker: 2, atSeconds: 2);
        rig.Say(MeetingChannel.Me, "Hello.", atSeconds: 3);
        rig.Say(MeetingChannel.Them, "Shall we?", speaker: 3, atSeconds: 4);
        rig.Say(MeetingChannel.Them, "Yes.", speaker: 2, atSeconds: 5);
        await WaitForAsync(() => rig.LineCount == 5);
        Assert.Equal([1, 2, 3, 4, 5], rig.Lines.Select(line => line.Id));
        int hiAll = rig.Lines[1].Id;

        Assert.Equal([3, 1], rig.Session.OtherSpeakers(hiAll)); // Most recent first, its own speaker left out.
        Assert.Empty(rig.Session.OtherSpeakers(rig.Lines[2].Id)); // My own line has no speaker to correct.
        Assert.Empty(rig.Session.OtherSpeakers(99));

        rig.Session.SameSpeakerAs(hiAll, 1);

        Assert.Equal([(2, 1)], merges);
        Assert.Equal(["2 Speaker 1: Hi all.", "5 Speaker 1: Yes."], rig.Changed.Select(line => $"{line.Id} {line.Speaker}: {line.Text}"));
        Assert.Equal(["Speaker 1", "Speaker 1", "Me", "Speaker 3", "Speaker 1"], TranscriptSpeakers(rig));
        rig.Session.SameSpeakerAs(hiAll, 1); // Already the same speaker.
        rig.Session.SameSpeakerAs(rig.Lines[3].Id, 2); // A menu left open since: Speaker 2 is gone.
        rig.Session.SameSpeakerAs(rig.Lines[2].Id, 1); // My own line.
        rig.Session.SomeoneElse(hiAll); // Nothing to found a new speaker with.
        Assert.Single(merges);
        Assert.Equal(2, rig.Changed.Count);

        await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.Equal(["Priya", "Priya", "Me", "Speaker 2", "Priya"], TranscriptSpeakers(rig));
        Assert.Empty(rig.Session.OtherSpeakers(hiAll)); // Corrections end with the tidy-up (speakers may be names now).
        rig.Session.SameSpeakerAs(hiAll, 2);
        Assert.Equal(2, rig.Changed.Count);
    }

    [Fact]
    public async Task SamePersonAs_OnACloudLine_SendsThatServiceSpeakerToTheKeptSpeaker_FromThenOn()
    {
        Rig rig = new();
        rig.Speakers[2f] = 2;
        rig.Speakers[3f] = 3;
        rig.Speakers[4f] = 5; // The voice check would say otherwise: the service's speaker is followed.
        void Add(float id, double start, string text, string? serviceSpeaker) => rig.Session.AddTranscribedPiece(
            new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(start + 4), [id]), text, serviceSpeaker);
        Add(1f, 0, "I'm Priya.", null);
        Add(2f, 5, "Can you hear me?", "1:0");
        Add(3f, 10, "I'm Omar.", "1:1");
        await WaitForAsync(() => rig.LineCount == 3);

        rig.Session.SameSpeakerAs(rig.Lines[1].Id, 1);
        Add(4f, 15, "It's Priya again.", "1:0");
        Add(4f, 20, "Omar here.", "1:1");
        await WaitForAsync(() => rig.LineCount == 5);

        Assert.Equal(["Speaker 1", "Speaker 1", "Speaker 3", "Speaker 1", "Speaker 3"], TranscriptSpeakers(rig));
    }

    [Fact]
    public async Task SomeoneElse_MovesTheLineAlone_ToANewSpeakerFoundedOnItsVoicePrint_WhenItIsRecentAndLongEnough()
    {
        List<(float? Print, double Seconds, int ApartFrom)> separated = [];
        Rig rig = new(uncertainFinalSpeakers: () => [1], separateSpeaker: (voicePrint, seconds, apartFrom) =>
        {
            separated.Add((voicePrint?[0], seconds, apartFrom));
            return 8 + separated.Count;
        });
        rig.Unprintable.Add(6f);
        rig.Uncertain[7f] = 0; // A guess the end would make Speaker 1: the user's choice wins.
        for (int line = 1; line <= 7; line++) rig.Say(MeetingChannel.Them, $"Line {line}.", speaker: 1, atSeconds: line);
        rig.Say(MeetingChannel.Me, "Mine.", atSeconds: 8);
        await WaitForAsync(() => rig.LineCount == 8);

        rig.Session.SomeoneElse(7); // Recent, with a voice print.
        rig.Session.SomeoneElse(6); // Recent, too short to fingerprint.
        rig.Session.SomeoneElse(1); // Past the panel's last lines: its voice print is gone.
        rig.Session.SomeoneElse(8); // My own line.

        double seconds = 1.0 / SpeechClip.SampleRateHertz;
        Assert.Equal(new (float?, double, int)[] { (7f, seconds, 1), (null, seconds, 1), (null, 0, 1) }, separated);
        Assert.Equal(["7 Speaker 9", "6 Speaker 10", "1 Speaker 11"], rig.Changed.Select(line => $"{line.Id} {line.Speaker}"));
        await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(["Speaker 11", "Speaker 1", "Speaker 1", "Speaker 1", "Speaker 1", "Speaker 10", "Speaker 9", "Me"], TranscriptSpeakers(rig));
    }

    [Fact]
    public async Task WithoutVoicePrints_TheVoiceCheckGetsNone_AndAServiceSpeakerIsntEnrolled()
    {
        Rig rig = new(printsVoices: false, enrollSpeaker: (_, _) => throw new InvalidOperationException("no voice print to enroll"));
        rig.UnprintableSpeaker = 3;
        rig.Session.AddTranscribedPiece(new MeetingAudioPiece(MeetingChannel.Them, TimeSpan.Zero, TimeSpan.FromSeconds(4), [1f]), "Hello.", "1:0",
            fromFirstConnection: true);
        await WaitForAsync(() => rig.LineCount == 1);

        Assert.Equal("Speaker 3", rig.Lines[0].Speaker);
    }

    [Fact]
    public async Task Finish_KeepsTheTranscript_WhenTheNotesPassFails_AndSkipsThePassWhenNothingWasSaid()
    {
        Rig failing = new(notesReply: _ => throw new InvalidOperationException("Claude is down"));
        failing.Say(MeetingChannel.Them, "Friday works.");
        string failedPath = await failing.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Contains("Friday works.", await File.ReadAllTextAsync(failedPath));

        Rig silent = new();
        string silentPath = await silent.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Empty(silent.Notes.Requests);
        Assert.Equal(Path.Combine(folder, "2026-12-03 0930 meeting (2).md"), silentPath); // Never overwrites earlier notes.
    }

    [Fact]
    public async Task Finish_AfterTheFileCouldntBeWritten_WritesTheSameNotesAgain_WithoutASecondNotesPass()
    {
        Rig rig = new();
        rig.Say(MeetingChannel.Them, "Friday works.");
        Directory.CreateDirectory(folder);
        string blocked = Path.Combine(folder, "not a folder");
        await File.WriteAllTextAsync(blocked, "");

        await Assert.ThrowsAnyAsync<IOException>(() =>
            rig.Session.FinishAsync(blocked, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(5), CancellationToken.None));
        string notesPath = await rig.Session.FinishAsync(folder, new DateTime(2026, 12, 3, 9, 30, 0), TimeSpan.FromMinutes(5), CancellationToken.None);

        string notes = await File.ReadAllTextAsync(notesPath);
        Assert.Contains("We agreed the launch date", notes);
        Assert.Contains("Friday works.", notes);
        Assert.Single(rig.Notes.Requests);
    }

    [Fact]
    public async Task Finish_CutShort_SavesTheTranscriptAlone()
    {
        using ConsoleCapture console = new();
        Rig rig = new(notesReply: _ => throw new OperationCanceledException());
        rig.Say(MeetingChannel.Them, "Friday works.");
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        string notesPath = await rig.Session.FinishAsync(folder, DateTime.Now, TimeSpan.Zero, cancelled.Token);

        Assert.Contains("Friday works.", await File.ReadAllTextAsync(notesPath));
        Assert.Contains("Meeting: the notes pass failed (OperationCanceledException); saving the transcript alone.", console.Text);
    }

    [Fact]
    public async Task WithNoPanelWatching_TheSessionStillTranscribesAnswersAndTakesCorrections()
    {
        Rig rig = new(isWatched: false, separateSpeaker: (_, _, _) => 2);
        rig.Say(MeetingChannel.Them, "Can you send the slides tonight?");
        await WaitForAsync(() => rig.Live.RequestCount == 1);
        MeetingSuggestion asked = (await rig.Session.AnswerNowAsync())!;
        rig.Session.SomeoneElse(1);

        Assert.Equal(MeetingSuggestionState.Done, asked.State);
        Assert.Equal("Speaker 2", rig.Session.Transcript.Snapshot().Single().Speaker);
    }

    [Fact]
    public void UniquePath_CountsUpPastExistingFiles()
    {
        Directory.CreateDirectory(folder);
        Assert.Equal(Path.Combine(folder, "a.md"), MeetingSession.UniquePath(folder, "a"));
        File.WriteAllText(Path.Combine(folder, "a.md"), "");
        File.WriteAllText(Path.Combine(folder, "a (2).md"), "");
        Assert.Equal(Path.Combine(folder, "a (3).md"), MeetingSession.UniquePath(folder, "a"));
    }

    [Fact]
    public void MeetingSettings_Defaults_AutoAnswerOn_OpusNotes_FolderBesideTheModels()
    {
        MeetingSettings settings = new();
        Assert.True(settings.AutoAnswer);
        Assert.Equal("opus", settings.NotesModel);
        Assert.Null(settings.Folder);
    }
}
