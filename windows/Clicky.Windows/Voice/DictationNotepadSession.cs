using System.Diagnostics;
using System.Windows.Threading;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Voice;

/// <summary>What the dictation session needs from the notepad window (a fake in tests).</summary>
internal interface IDictationNotepadView
{
    /// <summary>The user closed the notepad: stop without typing anything.</summary>
    event Action? CancelRequested;

    void Open();
    void ShowText(string settledText, string pendingText);
    void SetStatus(string status);
    void FadeOutAndClose();
}

/// <summary>
/// One dictation into the notepad (E12): the shortcut (or a reply's <c>dictate()</c>) starts it, the words appear as they are
/// spoken, each phrase is rule-cleaned at once and corrected by the local model after a pause, and the shortcut again types the
/// whole note into the window that was in front when it started. Runs on the UI thread.
/// </summary>
internal sealed class DictationNotepadSession
{
    /// <summary>The live speech model sends words about every 0.55 s while someone talks, so a longer gap is a pause.</summary>
    public static readonly TimeSpan PauseBeforePolish = TimeSpan.FromSeconds(1.2);

    /// <summary>dictation.pauseBeforePolishSeconds, read at each new word; the app reads the live config.</summary>
    public Func<TimeSpan> GetPauseBeforePolish { get; set; } = () => PauseBeforePolish;

    /// <summary>How long the last phrases may take to correct after the stop before the note is typed in as it is.</summary>
    public static readonly TimeSpan FinishPolishBudget = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan MaximumDuration = TimeSpan.FromMinutes(10);

    private readonly MicrophoneRecorder microphoneRecorder;
    private readonly ISpeechToTextTranscriber speechToTextTranscriber;
    private readonly Func<IDictationCorrector?> getCorrector;
    private readonly Func<IntPtr, IDictationNotepadView> createView;
    private readonly Func<IntPtr> getForegroundWindow;
    private readonly Func<IntPtr, string, Task<TextInsertionResult>> insertText;
    private readonly Func<string> stopHint;
    private readonly Action<string> copyText;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer pauseTimer;
    private readonly DispatcherTimer maximumDurationTimer;

    private IDictationNotepadView? view;
    private DictationTranscript transcript = new();
    private volatile ILiveTranscription? liveTranscription;
    private CancellationTokenSource sessionCancellation = new();
    private Task polishTask = Task.CompletedTask;
    private IntPtr targetWindow;
    private int generation;
    private bool isListening;
    private bool isPauseWaiting;

    public DictationNotepadSession(MicrophoneRecorder microphoneRecorder, ISpeechToTextTranscriber speechToTextTranscriber,
        Func<IDictationCorrector?> getCorrector, Func<IntPtr, IDictationNotepadView> createView, Func<IntPtr> getForegroundWindow,
        Func<IntPtr, string, Task<TextInsertionResult>> insertText, Func<string> stopHint, Action<string>? copyText = null)
    {
        this.microphoneRecorder = microphoneRecorder;
        this.speechToTextTranscriber = speechToTextTranscriber;
        this.getCorrector = getCorrector;
        this.createView = createView;
        this.getForegroundWindow = getForegroundWindow;
        this.insertText = insertText;
        this.stopHint = stopHint;
        this.copyText = copyText ?? (_ => { });
        dispatcher = Dispatcher.CurrentDispatcher;
        pauseTimer = new DispatcherTimer { Interval = PauseBeforePolish };
        pauseTimer.Tick += (_, _) => HandlePause();
        maximumDurationTimer = new DispatcherTimer { Interval = MaximumDuration };
        // Unattended for 10 minutes: whatever window is in front then isn't one the user chose, so nothing is typed.
        maximumDurationTimer.Tick += (_, _) => _ = StopAndInsertAsync(typeIn: false);
        // Samples arrive on NAudio's thread and go straight to the speech model, only while this session records.
        microphoneRecorder.SamplesRecorded += samples => liveTranscription?.Append(samples);
    }

    /// <summary><see cref="FinishPolishBudget"/>; tests shorten it so a correction that never returns needn't hold them 2 s.</summary>
    internal TimeSpan FinishPolishTimeLimit { get; init; } = FinishPolishBudget;

    /// <summary>
    /// The note was handed to the window in front, with how that went (<see cref="TextInsertionResult.Inserted"/> or why not).
    /// Raised on the UI thread, once per typed-in note, even if a newer dictation started meanwhile (the text landed anyway).
    /// </summary>
    public event Action<TextInsertionResult>? Finished;

    /// <summary>From the start until the notepad has closed (or been left open showing why the note couldn't be typed in).</summary>
    public bool IsListening => isListening;

    /// <summary>Starts a dictation into the window in front now. Does nothing while one is running or push-to-talk records.</summary>
    public async Task StartAsync()
    {
        if (isListening) return;
        if (microphoneRecorder.IsRecording)
        {
            Console.WriteLine("Dictation notepad: the microphone is busy with push-to-talk.");
            return;
        }

        view?.FadeOutAndClose(); // A notepad still showing why the last note wasn't typed in.
        int thisGeneration = ++generation;
        sessionCancellation = new CancellationTokenSource();
        transcript = new DictationTranscript();
        polishTask = Task.CompletedTask;
        targetWindow = getForegroundWindow();
        isListening = true;
        IDictationNotepadView notepad = createView(targetWindow);
        view = notepad;
        notepad.CancelRequested += () => { if (thisGeneration == generation) _ = CancelAsync(); };
        notepad.Open();
        Refresh();
        getCorrector(); // The correction model loads (downloading the first time) as the notepad opens, not at start-up.

        ILiveTranscription? live = speechToTextTranscriber.BeginLiveTranscription(); // Before the microphone, so no buffer is missed.
        if (live is not null)
            live.TextChanged += heardText =>
            {
                int? stableWordCount = live.StableWordCount; // Read here: it goes with this text, on the thread that raised it.
                dispatcher.BeginInvoke(() => HandleHeard(thisGeneration, heardText, stableWordCount));
            };
        liveTranscription = live;
        notepad.SetStatus(live is null
            ? $"Listening… {speechToTextTranscriber.ListeningNotice ?? "The live speech model isn't ready, so your words appear when you stop."} " + stopHint()
            : "Listening… " + stopHint());
        maximumDurationTimer.Start();
        try
        {
            await microphoneRecorder.StartAsync(MicrophoneRecorder.DictationOpenKind);
        }
        catch (MicrophoneUnavailableException microphoneUnavailableException)
        {
            if (thisGeneration != generation) return;
            EndListening();
            notepad.SetStatus(microphoneUnavailableException.Message); // Stays open: the X closes it.
        }
    }

    /// <summary>Stops listening, finishes the corrections within <see cref="FinishPolishBudget"/>, and types the note in.</summary>
    public async Task StopAndInsertAsync(bool typeIn = true)
    {
        if (!isListening || view is not { } notepad) return;
        int thisGeneration = generation;
        ILiveTranscription? live = liveTranscription;
        EndListening();
        notepad.SetStatus("Finishing…");
        Stopwatch sinceStop = Stopwatch.StartNew();

        float[] samples = await microphoneRecorder.StopAsync(); // The last buffers still reach the live transcription.
        liveTranscription = null;
        string heardText = await FinalTranscriptAsync(live, samples);
        long transcriptMs = sinceStop.ElapsedMilliseconds;
        if (thisGeneration != generation) return;
        transcript.SetHeardText(heardText);
        if (ClickyLogFile.LogText) Console.WriteLine($"Dictation heard: \"{heardText}\"");
        await FinishPolishingAsync(thisGeneration);
        if (thisGeneration != generation) return;
        sessionCancellation.Cancel(); // A correction still running is dropped; its phrase goes in rule-cleaned.
        transcript.AlignSentenceEndsWithHeardText();

        string note = transcript.Text;
        if (note.Length == 0)
        {
            notepad.SetStatus("Didn't hear anything.");
            await Task.Delay(1200);
            if (thisGeneration == generation) CloseView();
            return;
        }

        notepad.ShowText(note, "");
        if (!typeIn)
        {
            copyText(note);
            notepad.SetStatus("Stopped after 10 minutes. The note is on the clipboard: paste it with Ctrl+V.");
            return;
        }
        notepad.SetStatus("Typing it in…");
        // Into the window in front now: people often start talking, then click where the text should go (13 Nov test).
        TextInsertionResult result = await insertText(getForegroundWindow(), note);
        Console.WriteLine($"Dictation notepad: {note.Length} characters, {result}; transcript {transcriptMs} ms and typed in {sinceStop.ElapsedMilliseconds} ms after the stop."
            + (ClickyLogFile.LogText ? $" Note: \"{note}\"" : ""));
        bool isCurrent = thisGeneration == generation;
        if (isCurrent && result == TextInsertionResult.Inserted) CloseView(); // Closing first: the guide's next step mustn't point into a fading notepad.
        Finished?.Invoke(result);
        if (!isCurrent || result == TextInsertionResult.Inserted) return;
        // The note stays visible with the reason; the X closes it, and so does the next dictation.
        notepad.SetStatus(FailureText(result));
    }

    /// <summary>Why a note wasn't typed in, as the notepad (and the guide) says it.</summary>
    public static string FailureText(TextInsertionResult result) => result switch
    {
        TextInsertionResult.FocusMoved => "Another window came to the front, so nothing was typed. The note is on the clipboard: paste it with Ctrl+V.",
        TextInsertionResult.WindowIsElevated => "That window runs as administrator, and Windows blocks typing into it. The note is on the clipboard.",
        TextInsertionResult.PasswordField => "Not typed into a password field. The note is on the clipboard.",
        TextInsertionResult.ModifiersHeld => "A key was still held down, so nothing was typed. Release the keys, then paste with Ctrl+V.",
        _ => "Couldn't type the note in. Close this and try again.",
    };

    /// <summary>Stops without typing anything.</summary>
    public async Task CancelAsync()
    {
        generation++;
        sessionCancellation.Cancel();
        ILiveTranscription? live = liveTranscription;
        liveTranscription = null;
        bool wasListening = isListening;
        EndListening();
        CloseView();
        if (wasListening && microphoneRecorder.IsRecording) await microphoneRecorder.StopAsync();
        live?.Dispose();
    }

    /// <summary>The live text grew: show it, and correct the phrases that are ready.</summary>
    internal void HandleHeard(int sessionGeneration, string heardText, int? stableWordCount = null)
    {
        if (sessionGeneration != generation || !isListening) return;
        transcript.SetHeardText(heardText, stableWordCount);
        Refresh();
        pauseTimer.Stop();
        pauseTimer.Interval = GetPauseBeforePolish();
        pauseTimer.Start();
        PolishNextPhrase(atPause: false);
    }

    /// <summary>No new words for <see cref="PauseBeforePolish"/>: whatever is pending is a phrase.</summary>
    internal void HandlePause()
    {
        pauseTimer.Stop();
        PolishNextPhrase(atPause: true);
    }

    internal int Generation => generation;

    private void PolishNextPhrase(bool atPause)
    {
        // While the model loads, phrases wait (shown rule-cleaned) instead of settling uncorrected for good (13 Nov test).
        if (isListening && getCorrector() is { IsReady: false }) return;
        if (!polishTask.IsCompleted)
        {
            isPauseWaiting |= atPause; // Taken up when the phrase with the model comes back.
            return;
        }
        if (transcript.TakePhraseToPolish(atPause) is not { } phrase) return;
        Refresh();
        polishTask = PolishAsync(phrase, DictationPolish.LivePhraseTimeLimit, generation);
    }

    private async Task PolishAsync(string phrase, TimeSpan timeLimit, int sessionGeneration)
    {
        string corrected = await DictationPolish.PolishAsync(getCorrector(), phrase, timeLimit, sessionCancellation.Token);
        if (sessionGeneration != generation) return;
        transcript.CompletePhrase(corrected);
        Refresh();
        if (!isListening) return;
        bool atPause = isPauseWaiting;
        isPauseWaiting = false;
        polishTask = Task.CompletedTask; // This task is still running until it returns: without this the waiting phrase would wait again.
        PolishNextPhrase(atPause);
    }

    private async Task<string> FinalTranscriptAsync(ILiveTranscription? live, float[] samples)
    {
        try
        {
            if (live is not null) return await live.FinishAsync(CancellationToken.None);
            return SpeechClip.GetRejection(samples) == SpeechClipRejection.None ? await speechToTextTranscriber.TranscribeAsync(samples, CancellationToken.None) : "";
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Dictation notepad: the closing transcript failed ({exception.Message}); using the live text.");
            return "";
        }
        finally
        {
            live?.Dispose();
        }
    }

    private async Task FinishPolishingAsync(int sessionGeneration)
    {
        Stopwatch budget = Stopwatch.StartNew();
        while (sessionGeneration == generation)
        {
            TimeSpan left = FinishPolishTimeLimit - budget.Elapsed;
            if (left <= TimeSpan.Zero) return;
            if (!polishTask.IsCompleted)
            {
                await Task.WhenAny(polishTask, Task.Delay(left));
                if (!polishTask.IsCompleted) return;
                continue;
            }
            if (transcript.TakePhraseToPolish(atPause: true) is not { } phrase) return;
            polishTask = PolishAsync(phrase, left, sessionGeneration);
        }
    }

    private void Refresh() => view?.ShowText(transcript.SettledText, transcript.PendingText);

    private void EndListening()
    {
        isListening = false;
        isPauseWaiting = false;
        pauseTimer.Stop();
        maximumDurationTimer.Stop();
    }

    private void CloseView()
    {
        view?.FadeOutAndClose();
        view = null;
    }
}
