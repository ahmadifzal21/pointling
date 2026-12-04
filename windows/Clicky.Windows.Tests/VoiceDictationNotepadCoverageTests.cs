using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// The dictation notepad's edge cases on an STA dispatcher: a busy or missing microphone, no live text, stops and cancels that
/// land mid-way, corrections that are slow or outlive the session, and the ways typing the note in can end.
/// </summary>
public sealed class VoiceDictationNotepadCoverageTests
{
    private sealed class NotepadView : IDictationNotepadView
    {
        public event Action? CancelRequested;
        public List<(string Settled, string Pending)> Shown { get; } = [];
        public List<string> Statuses { get; } = [];
        public bool IsOpen { get; private set; }
        public void Open() => IsOpen = true;
        public void ShowText(string settledText, string pendingText) => Shown.Add((settledText, pendingText));
        public void SetStatus(string status) => Statuses.Add(status);
        public void FadeOutAndClose() => IsOpen = false;
        public void ClickClose() => CancelRequested?.Invoke();
    }

    private sealed class NotepadTranscriber : ISpeechToTextTranscriber
    {
        public Func<ILiveTranscription?> BeginLive { get; init; } = () => null;
        public Func<float[], Task<string>> Transcribe { get; init; } = _ => Task.FromResult("");
        public string? ListeningNotice { get; init; }
        public List<float[]> TranscribedClips { get; } = [];
        public event Action<string>? StatusChanged { add { } remove { } }
        public void Prepare(Configuration.VoiceSettings voiceSettings) { }
        public ILiveTranscription? BeginLiveTranscription() => BeginLive();

        public Task<string> TranscribeAsync(float[] samples, CancellationToken cancellationToken)
        {
            TranscribedClips.Add(samples);
            return Transcribe(samples);
        }

        public void Dispose() { }
    }

    private sealed class ScriptedCorrector(Func<string, CancellationToken, Task<string>> correct) : IDictationCorrector
    {
        public List<string> Phrases { get; } = [];
        public event Action<string>? StatusChanged { add { } remove { } }
        public bool IsReady => true;
        public string Name => "scripted";
        public void Prepare() { }

        public Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken)
        {
            Phrases.Add(phrase);
            return correct(phrase, cancellationToken);
        }

        public void Dispose() { }
    }

    private static ScriptedCorrector EchoCorrector() => new((phrase, _) => Task.FromResult(phrase));

    /// <summary>A correction that waits for <paramref name="gate"/>, deaf to cancellation, as a model mid-run is.</summary>
    private static ScriptedCorrector GatedCorrector(Task<string> gate) => new((_, _) => gate);

    private sealed class Harness
    {
        public List<NotepadView> Views { get; } = [];
        public NotepadView View => Views[^1];
        public List<FakeWaveIn> WaveIns { get; } = [];
        public List<(IntPtr Window, string Text)> Inserted { get; } = [];
        public List<string> Copied { get; } = [];
        public MicrophoneRecorder Recorder { get; }
        public DictationNotepadSession Session { get; }
        public Func<string, Task<TextInsertionResult>> Insert { get; set; } = _ => Task.FromResult(TextInsertionResult.Inserted);

        public Harness(NotepadTranscriber transcriber, IDictationCorrector? corrector, Func<int>? getInputDeviceCount = null,
            TimeSpan? finishPolishTimeLimit = null)
        {
            Recorder = new MicrophoneRecorder(() =>
            {
                FakeWaveIn waveIn = new();
                lock (WaveIns) WaveIns.Add(waveIn);
                return waveIn;
            }, getInputDeviceCount ?? (() => 1));
            Session = new DictationNotepadSession(Recorder, transcriber, () => corrector, _ =>
                {
                    NotepadView view = new();
                    Views.Add(view);
                    return view;
                }, () => new IntPtr(7), (window, text) =>
                {
                    Inserted.Add((window, text));
                    return Insert(text);
                }, () => "Press the shortcut to type it in.", Copied.Add)
            { FinishPolishTimeLimit = finishPolishTimeLimit ?? DictationNotepadSession.FinishPolishBudget };
        }

        public void Start() => StaTestThread.WaitFor(Session.StartAsync());

        public void Stop(bool typeIn = true)
        {
            StaTestThread.WaitFor(Session.StopAndInsertAsync(typeIn));
            StaTestThread.DrainDispatcher();
        }

        public void Cancel()
        {
            StaTestThread.WaitFor(Session.CancelAsync());
            StaTestThread.DrainDispatcher();
        }

        public void Hear(FakeLiveTranscription live, string textSoFar)
        {
            live.Hear(textSoFar);
            StaTestThread.DrainDispatcher();
        }
    }

    private static FakeLiveTranscription Live(string finalTranscript) => new(() => Task.FromResult(finalTranscript));

    /// <summary>Pumps the dispatcher until <paramref name="condition"/> holds.</summary>
    private static void PumpUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            StaTestThread.DrainDispatcher();
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void WhilePushToTalkRecords_OrADictationRuns_StartDoesNothing() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());
        StaTestThread.WaitFor(harness.Recorder.StartAsync()); // Push-to-talk holds the microphone.

        harness.Start();
        Assert.Empty(harness.Views);
        Assert.False(harness.Session.IsListening);

        StaTestThread.WaitFor(harness.Recorder.StopAsync());
        harness.Start();
        harness.Start(); // Already listening.
        Assert.Single(harness.Views);
        Assert.True(harness.Session.IsListening);
    });

    [Fact]
    public void WithoutLiveText_TheNoticeSaysSo_AndTheStopTranscribesTheRecording() => StaTestThread.Run(() =>
    {
        NotepadTranscriber transcriber = new()
        {
            ListeningNotice = "Your words appear when you stop.",
            Transcribe = _ => Task.FromResult("hello world"),
        };
        Harness harness = new(transcriber, EchoCorrector());

        harness.Start();
        Assert.Equal("Listening… Your words appear when you stop. Press the shortcut to type it in.", harness.View.Statuses[^1]);
        harness.WaveIns[0].Feed(VoiceTestAudio.Tone(0.5, 0.5f)); // No live transcription to feed: only recorded.
        harness.Stop();

        Assert.True(Assert.Single(transcriber.TranscribedClips).Length >= 8000);
        Assert.Equal("Hello world", Assert.Single(harness.Inserted).Text);
    });

    [Fact]
    public void LiveText_IsFedTheMicrophone_AndATranscriptThatFails_KeepsTheSettledPhrases() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = new(() => Task.FromException<string>(new InvalidOperationException("model crashed")));
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());

        harness.Start();
        harness.WaveIns[0].Feed(VoiceTestAudio.Tone(0.2, 0.5f));
        harness.Hear(live, "hello there.");
        harness.Stop();

        Assert.True(live.AppendedSampleCount > 0);
        Assert.True(live.IsDisposed);
        Assert.Equal("Hello there.", Assert.Single(harness.Inserted).Text);
    });

    [Fact]
    public void SilenceWithoutLiveText_SaysSo_AndANewDictationStartedMeanwhileStaysOpen() => StaTestThread.Run(() =>
    {
        Harness harness = new(new NotepadTranscriber(), EchoCorrector());

        harness.Start();
        Assert.StartsWith("Listening… The live speech model isn't ready", harness.View.Statuses[^1]);
        Task stopping = harness.Session.StopAndInsertAsync();
        PumpUntil(() => harness.Views[0].Statuses.Contains("Didn't hear anything."));
        harness.Start(); // During the pause before the silent note's notepad closes.
        StaTestThread.WaitFor(stopping);

        Assert.False(harness.Views[0].IsOpen);
        Assert.True(harness.Views[1].IsOpen);
        Assert.True(harness.Session.IsListening);
    });

    [Fact]
    public void NoMicrophone_IsShown_AndTheXThenClosesTheNotepad() => StaTestThread.Run(() =>
    {
        Harness harness = new(new NotepadTranscriber { BeginLive = () => Live("") }, EchoCorrector(), getInputDeviceCount: () => 0);

        harness.Start();
        Assert.False(harness.Session.IsListening);
        Assert.True(harness.View.IsOpen);
        Assert.StartsWith("Pointling can't find a microphone.", harness.View.Statuses[^1]);

        harness.View.ClickClose();
        StaTestThread.DrainDispatcher();
        Assert.False(harness.View.IsOpen);
        harness.Stop(); // Nothing is listening: nothing to stop.
        Assert.Empty(harness.Inserted);
    });

    [Fact]
    public void CancelledWhileTheMicrophoneOpens_AFailureToOpenIsNotShown() => StaTestThread.Run(() =>
    {
        using ManualResetEventSlim openGate = new();
        Harness harness = new(new NotepadTranscriber { BeginLive = () => Live("") }, EchoCorrector(), getInputDeviceCount: () =>
        {
            openGate.Wait(TimeSpan.FromSeconds(10));
            return 0;
        });

        Task starting = harness.Session.StartAsync();
        Task cancelling = harness.Session.CancelAsync();
        openGate.Set();
        StaTestThread.WaitFor(starting);
        StaTestThread.WaitFor(cancelling);

        Assert.False(harness.View.IsOpen);
        Assert.DoesNotContain(harness.View.Statuses, status => status.Contains("microphone"));
    });

    [Theory]
    [InlineData((int)TextInsertionResult.FocusMoved, "Another window came to the front")]
    [InlineData((int)TextInsertionResult.Failed, "Couldn't type the note in.")]
    [InlineData((int)TextInsertionResult.ModifiersHeld, "A key was still held down")]
    [InlineData((int)TextInsertionResult.PasswordField, "Not typed into a password field.")]
    public void ANoteThatCantBeTypedIn_StaysOpen_UntilTheXOrTheNextDictation(int result, string expectedStatus) => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector()) { Insert = _ => Task.FromResult((TextInsertionResult)result) };

        harness.Start();
        harness.Hear(live, "hello");
        harness.Stop();
        Assert.True(harness.View.IsOpen);
        Assert.StartsWith(expectedStatus, harness.View.Statuses[^1]);

        harness.Start(); // The next dictation closes the old notepad.
        Assert.False(harness.Views[0].IsOpen);
        Assert.True(harness.Views[1].IsOpen);
        harness.Views[0].ClickClose(); // The old notepad's X no longer belongs to this dictation.
        StaTestThread.DrainDispatcher();
        Assert.True(harness.Session.IsListening);
    });

    [Fact]
    public void TheXOnANoteThatCouldntBeTypedIn_ClosesIt() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector())
        {
            Insert = _ => Task.FromResult(TextInsertionResult.WindowIsElevated)
        };
        harness.Start();
        harness.Hear(live, "hello");
        harness.Stop();

        harness.View.ClickClose();
        StaTestThread.DrainDispatcher();

        Assert.False(harness.View.IsOpen);
    });

    [Fact]
    public void TheTenMinuteLimit_PutsTheNoteOnTheClipboardInstead_AndLogsTheTextWhenAsked() => StaTestThread.Run(() =>
    {
        bool logTextBefore = ClickyLogFile.LogText;
        ClickyLogFile.LogText = true;
        try
        {
            FakeLiveTranscription live = Live("hello there");
            Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());
            harness.Start();
            harness.Hear(live, "hello there");

            harness.Stop(typeIn: false);

            Assert.Equal(["Hello there"], harness.Copied);
            Assert.Empty(harness.Inserted);
            Assert.True(harness.View.IsOpen);
            Assert.StartsWith("Stopped after 10 minutes.", harness.View.Statuses[^1]);

            FakeLiveTranscription secondLive = Live("typed in");
            Harness typingHarness = new(new NotepadTranscriber { BeginLive = () => secondLive }, EchoCorrector());
            typingHarness.Start();
            typingHarness.Stop();
            Assert.Equal("Typed in", Assert.Single(typingHarness.Inserted).Text);
        }
        finally
        {
            ClickyLogFile.LogText = logTextBefore;
        }
    });

    [Fact]
    public void CancelledDuringTheClosingTranscript_TypesNothing() => StaTestThread.Run(() =>
    {
        TaskCompletionSource<string> closingTranscript = new();
        FakeLiveTranscription live = new(() => closingTranscript.Task);
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());
        harness.Start();
        harness.Hear(live, "never mind");

        Task stopping = harness.Session.StopAndInsertAsync();
        PumpUntil(() => live.IsFinished);
        harness.Cancel();
        closingTranscript.SetResult("never mind");
        StaTestThread.WaitFor(stopping);

        Assert.Empty(harness.Inserted);
        Assert.False(harness.View.IsOpen);
    });

    [Fact]
    public void CancelledWhileTheLastPhraseIsCorrected_TypesNothing() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello there");
        ScriptedCorrector corrector = new(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return "never";
        });
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, corrector);
        harness.Start();
        harness.Hear(live, "hello there");

        Task stopping = harness.Session.StopAndInsertAsync();
        PumpUntil(() => corrector.Phrases.Count == 1);
        harness.Cancel();
        StaTestThread.WaitFor(stopping);

        Assert.Empty(harness.Inserted);
    });

    [Fact]
    public void CancelledWhileTypingIn_LeavesItAtThat() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        TaskCompletionSource<TextInsertionResult> typing = new();
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector()) { Insert = _ => typing.Task };
        harness.Start();
        harness.Hear(live, "hello");

        Task stopping = harness.Session.StopAndInsertAsync();
        PumpUntil(() => harness.Inserted.Count == 1);
        harness.Cancel();
        typing.SetResult(TextInsertionResult.FocusMoved);
        StaTestThread.WaitFor(stopping);

        Assert.Equal("Typing it in…", harness.View.Statuses[^1]); // The failure isn't shown on a cancelled notepad.
        Assert.False(harness.View.IsOpen);
    });

    [Fact]
    public void ACorrectionThatOutlivesTheFinishBudget_IsDropped_AndTheRuleCleanedPhraseIsTypedIn() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello there");
        TaskCompletionSource<string> slowCorrection = new();
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, GatedCorrector(slowCorrection.Task),
            finishPolishTimeLimit: TimeSpan.FromMilliseconds(50));
        harness.Start();
        harness.Hear(live, "hello there");

        harness.Stop();
        Assert.Equal("Hello there", Assert.Single(harness.Inserted).Text);
        Assert.False(harness.View.IsOpen);
        int shownBefore = harness.View.Shown.Count;

        slowCorrection.SetResult("Hello there!"); // Comes back after the note went in: changes nothing on screen.
        StaTestThread.DrainDispatcher();
        Assert.Equal(shownBefore, harness.View.Shown.Count);
    });

    [Fact]
    public void NoFinishBudgetLeft_TypesTheNoteRuleCleaned() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello there");
        ScriptedCorrector corrector = EchoCorrector();
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, corrector, finishPolishTimeLimit: TimeSpan.Zero);
        harness.Start();
        harness.Hear(live, "hello there");

        harness.Stop();

        Assert.Empty(corrector.Phrases);
        Assert.Equal("Hello there", Assert.Single(harness.Inserted).Text);
    });

    // BUG: PolishAsync calls PolishNextPhrase while its own task is still polishTask (not completed), so a pause that came
    // while the model was busy is only stored again, not taken up: the waiting phrase goes to the model at the next words,
    // pause or stop instead of when the correction comes back (DictationNotepadSession.cs, PolishAsync / PolishNextPhrase).
    [Fact]
    public void APauseWhileAPhraseIsWithTheModel_WaitsForTheNextPause() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("one two three four five");
        TaskCompletionSource<string> firstCorrection = new();
        int correctionCount = 0;
        ScriptedCorrector corrector = new((phrase, _) => ++correctionCount == 1 ? firstCorrection.Task : Task.FromResult(phrase));
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, corrector);
        harness.Start();
        harness.Hear(live, "one two three");
        harness.Session.HandlePause();

        harness.Hear(live, "one two three four five"); // The model is busy: waits.
        harness.Session.HandlePause();
        Assert.Equal(["One two three"], corrector.Phrases);
        firstCorrection.SetResult("One two three.");
        StaTestThread.DrainDispatcher();
        Assert.Equal(["One two three"], corrector.Phrases);

        harness.Session.HandlePause();
        StaTestThread.DrainDispatcher();
        Assert.Equal(["One two three", "Four five"], corrector.Phrases);
        Assert.Equal(("One two three. Four five", ""), harness.View.Shown[^1]);
    });

    [Fact]
    public void ACorrectionThatReturnsAfterACancel_IsIgnored() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        TaskCompletionSource<string> slowCorrection = new();
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, GatedCorrector(slowCorrection.Task));
        harness.Start();
        harness.Hear(live, "hello");
        harness.Session.HandlePause();
        int shownBefore = harness.View.Shown.Count;

        harness.Cancel();
        slowCorrection.SetResult("Hello.");
        StaTestThread.DrainDispatcher();

        Assert.Equal(shownBefore, harness.View.Shown.Count);
    });

    [Fact]
    public void WordsFromAnOldDictation_OrHeardAfterTheStop_AreIgnored() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());
        harness.Start();
        int generation = harness.Session.Generation;

        harness.Session.HandleHeard(generation - 1, "from before");
        Assert.DoesNotContain(harness.View.Shown, shown => shown.Pending.Contains("before"));
        harness.Stop();
        int shownAfterStop = harness.View.Shown.Count;
        harness.Session.HandleHeard(generation, "too late");
        harness.Session.HandlePause(); // A pause tick that was already queued: everything has settled, nothing to correct.
        StaTestThread.DrainDispatcher();
        Assert.Equal(shownAfterStop, harness.View.Shown.Count);
    });

    [Fact]
    public void WithNoCorrector_PhrasesSettleRuleCleaned() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("hello there. bye");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, corrector: null);
        harness.Start();

        harness.Hear(live, "hello there. bye");

        Assert.Equal(("Hello there.", "Bye"), harness.View.Shown[^1]);
    });

    [Fact]
    public void AMicrophoneStoppedElsewhere_StillLetsTheXClose_AndASecondCloseIsHarmless() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = Live("");
        Harness harness = new(new NotepadTranscriber { BeginLive = () => live }, EchoCorrector());
        harness.Start();
        StaTestThread.WaitFor(harness.Recorder.StopAsync());

        harness.Cancel();
        harness.Cancel();

        Assert.False(harness.View.IsOpen);
        Assert.True(live.IsDisposed);
        Assert.False(harness.Session.IsListening);
    });
}
