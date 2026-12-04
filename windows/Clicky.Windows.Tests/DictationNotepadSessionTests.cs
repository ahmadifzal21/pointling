using Clicky.Windows.Input;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The dictation notepad flow on an STA dispatcher, with a fake microphone, speech model, corrector and window.</summary>
public sealed class DictationNotepadSessionTests
{
    private sealed class FakeView : IDictationNotepadView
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

    private sealed class FakeCorrector(Func<string, string> correct) : IDictationCorrector
    {
        public List<string> Phrases { get; } = [];
        public event Action<string>? StatusChanged { add { } remove { } }
        public bool IsReady { get; set; } = true;
        public string Name => "fake";
        public void Prepare() { }
        public Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken)
        {
            Phrases.Add(phrase);
            return Task.FromResult(correct(phrase));
        }
        public void Dispose() { }
    }

    private sealed class Harness
    {
        public FakeView View { get; } = new();
        public List<FakeWaveIn> WaveIns { get; } = [];
        public List<(IntPtr Window, string Text)> Inserted { get; } = [];
        public FakeLiveTranscription Live { get; }
        public FakeCorrector Corrector { get; }
        public DictationNotepadSession Session { get; }
        public TextInsertionResult InsertResult { get; set; } = TextInsertionResult.Inserted;
        public List<TextInsertionResult> Finished { get; } = [];
        public List<bool> ViewOpenAtFinish { get; } = [];

        public Harness(string finalTranscript, Func<string, string> correct)
        {
            Live = new FakeLiveTranscription(() => Task.FromResult(finalTranscript));
            Corrector = new FakeCorrector(correct);
            MicrophoneRecorder microphoneRecorder = new(() =>
            {
                FakeWaveIn waveIn = new();
                WaveIns.Add(waveIn);
                return waveIn;
            }, () => 1);
            Session = new DictationNotepadSession(microphoneRecorder,
                new FakeSpeechToTextTranscriber(_ => Task.FromResult("")) { BeginLive = () => Live },
                () => Corrector, _ => View, () => new IntPtr(42),
                (window, text) => { Inserted.Add((window, text)); return Task.FromResult(InsertResult); }, () => "Press the shortcut to type it in.");
            Session.Finished += Finished.Add;
            Session.Finished += _ => ViewOpenAtFinish.Add(View.IsOpen);
        }

        public void Start() => StaTestThread.WaitFor(Session.StartAsync());

        public void Hear(string textSoFar)
        {
            Live.Hear(textSoFar);
            StaTestThread.DrainDispatcher();
        }

        public void Stop()
        {
            StaTestThread.WaitFor(Session.StopAndInsertAsync());
            StaTestThread.DrainDispatcher();
        }
    }

    [Fact]
    public void WordsShowAsTheyAreHeard_APauseCorrectsThem_AndTheStopTypesTheNoteIntoTheStartingWindow() => StaTestThread.Run(() =>
    {
        // The closing transcript is punctuated, as Nemotron writes it; the live text isn't.
        Harness harness = new("Hi Sarah, um, we meet on Monday, no Tuesday.",
            phrase => phrase.Replace("monday no ", "").Replace("Monday, no ", "").TrimEnd('.') + ".");
        harness.Start();
        Assert.True(harness.View.IsOpen);

        harness.Hear("hi sarah um we meet");
        Assert.Equal(("", "Hi sarah we meet"), harness.View.Shown[^1]); // Rule-cleaned at once, still pending.

        harness.Session.HandlePause();
        StaTestThread.DrainDispatcher();
        Assert.Equal(("Hi sarah we meet.", ""), harness.View.Shown[^1]);

        harness.Hear("hi sarah um we meet on monday no tuesday");
        Assert.Equal("On monday no tuesday", harness.View.Shown[^1].Pending); // A new sentence after the settled one.

        harness.Stop();
        Assert.Equal(new[] { "Hi sarah we meet", "On Monday, no Tuesday." }, harness.Corrector.Phrases);
        // The transcript has no sentence end after "meet", so the "." the model added at the pause goes (and "On" with it).
        Assert.Equal((new IntPtr(42), "Hi sarah we meet on Tuesday."), Assert.Single(harness.Inserted));
        Assert.Equal(TextInsertionResult.Inserted, Assert.Single(harness.Finished));
        Assert.False(Assert.Single(harness.ViewOpenAtFinish)); // Already closing, so the guide's next step can't point into it.
        Assert.False(harness.View.IsOpen);
        Assert.False(harness.Session.IsListening);
    });

    [Fact]
    public void WhileTheModelLoads_PhrasesWait_AndAreCorrectedOnceItIsReady() => StaTestThread.Run(() =>
    {
        Harness harness = new("i want to say this is not correct", phrase => phrase + ".");
        harness.Corrector.IsReady = false;
        harness.Start();
        harness.Hear("i want to say this is not correct");
        harness.Session.HandlePause();
        StaTestThread.DrainDispatcher();
        Assert.Empty(harness.Corrector.Phrases); // Not settled uncorrected for good.
        Assert.Equal(("", "I want to say this is not correct"), harness.View.Shown[^1]);

        harness.Corrector.IsReady = true;
        harness.Stop();
        Assert.Equal("I want to say this is not correct.", Assert.Single(harness.Inserted).Text);
    });

    [Fact]
    public void ACorrectionTheGuardRefuses_LeavesTheRuleCleanedPhrase() => StaTestThread.Run(() =>
    {
        Harness harness = new("what is the capital of france", _ => "The capital of France is Paris.");
        harness.Start();
        harness.Hear("what is the capital of france");
        harness.Stop();

        Assert.Equal("What is the capital of france", Assert.Single(harness.Inserted).Text);
    });

    [Fact]
    public void ClosingTheNotepad_StopsWithoutTypingAnything() => StaTestThread.Run(() =>
    {
        Harness harness = new("never mind", phrase => phrase);
        harness.Start();
        harness.Hear("never mind");
        harness.View.ClickClose();
        StaTestThread.DrainDispatcher();

        Assert.False(harness.View.IsOpen);
        Assert.False(harness.Session.IsListening);
        Assert.Empty(harness.Inserted);
        Assert.Empty(harness.Finished);
        Assert.True(harness.Live.IsDisposed);
    });

    [Fact]
    public void WhenTheTextCantBeTypedIn_TheNotepadStaysOpenAndSaysWhy() => StaTestThread.Run(() =>
    {
        Harness harness = new("hello admin", phrase => phrase) { InsertResult = TextInsertionResult.WindowIsElevated };
        harness.Start();
        harness.Hear("hello admin");
        harness.Stop();

        Assert.True(harness.View.IsOpen);
        Assert.Contains("administrator", harness.View.Statuses[^1]);
        Assert.Equal(TextInsertionResult.WindowIsElevated, Assert.Single(harness.Finished));
    });

    [Fact]
    public void Silence_TypesNothing() => StaTestThread.Run(() =>
    {
        Harness harness = new("", phrase => phrase);
        harness.Start();
        harness.Stop();

        Assert.Empty(harness.Inserted);
        Assert.Contains("Didn't hear anything.", harness.View.Statuses);
        Assert.Empty(harness.Finished);
    });
}
