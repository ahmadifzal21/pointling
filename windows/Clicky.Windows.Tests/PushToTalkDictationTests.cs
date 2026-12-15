using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Display;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// Drives the press / release flow on an STA dispatcher thread with the real overlay, a fake microphone
/// and a fake transcriber, checking the voice states the overlay (and panel) see and the notes shown.
/// </summary>
public class PushToTalkDictationTests
{
    private sealed class DictationHarness : IDisposable
    {
        private readonly DisplayMonitorCatalog displayMonitorCatalog = new();
        public CursorOverlayManager CursorOverlayManager { get; }
        public List<CompanionVoiceState> VoiceStates { get; } = [];
        public List<string> VoiceNotes { get; } = [];
        public List<FakeWaveIn> CreatedWaveIns { get; } = [];
        public PushToTalkDictation PushToTalkDictation { get; }

        public DictationHarness(Func<float[], Task<string>> transcribe, int inputDeviceCount = 1, bool raisesStoppedWhenStopped = true,
            Func<string, int, CancellationToken, Task>? answerTranscriptAsync = null, Func<ILiveTranscription?>? beginLiveTranscription = null,
            ManualResetEventSlim? startGate = null, NAudio.MmResult? startFailure = null, bool hasReleaseCallback = true)
        {
            CompanionTurnEventLog turnEventLog = new();
            CursorOverlayManager = new CursorOverlayManager(displayMonitorCatalog, isCursorAlwaysVisible: false);
            // The overlay also reports status when it fades in or out; keep only real voice-state changes (starting from Idle).
            CursorOverlayManager.CompanionStatusChanged += (_, voiceState) =>
            {
                if (voiceState != (VoiceStates.Count == 0 ? CompanionVoiceState.Idle : VoiceStates[^1])) VoiceStates.Add(voiceState);
            };
            MicrophoneRecorder microphoneRecorder = new(() =>
            {
                FakeWaveIn fakeWaveIn = new() { RaisesStoppedWhenStopped = raisesStoppedWhenStopped, StartGate = startGate, StartFailure = startFailure };
                CreatedWaveIns.Add(fakeWaveIn);
                return fakeWaveIn;
            }, () => inputDeviceCount);
            StateMachine = new CompanionInteractionStateMachine(CursorOverlayManager.SetVoiceState); // As the app builds it.
            PushToTalkDictation = new PushToTalkDictation(CursorOverlayManager,
                new FakeSpeechToTextTranscriber(transcribe) { BeginLive = beginLiveTranscription },
                VoiceNotes.Add, Dispatcher.CurrentDispatcher, microphoneRecorder, StateMachine, answerTranscriptAsync: answerTranscriptAsync,
                turnEventLog: turnEventLog, onReleaseWithoutQuestion: hasReleaseCallback ? () => ReleasesWithoutQuestion++ : null)
            { TimeProvider = Clock };
        }

        public CompanionInteractionStateMachine StateMachine { get; }

        /// <summary>How long the shortcut is held: it only moves when a test says so.</summary>
        public ManualPressClock Clock { get; } = new();

        /// <summary>How often the press's prestarted answer would have been thrown away.</summary>
        public int ReleasesWithoutQuestion { get; private set; }

        public void Press() => StaTestThread.WaitFor(PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed));

        public Task Release() => PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Released);

        public void SpeakAndRelease(float[] samples)
        {
            Press();
            CreatedWaveIns[^1].Feed(samples);
            StaTestThread.DrainDispatcher(); // The samples arrive, and the overlay shows Listening.
            StaTestThread.WaitFor(Release());
            StaTestThread.DrainDispatcher();
        }

        public void Dispose()
        {
            CursorOverlayManager.Dispose();
            displayMonitorCatalog.Dispose();
        }
    }

    [Fact]
    public void Speech_GoesListeningProcessingIdle_AndShowsTheTranscript() => StaTestThread.Run(() =>
    {
        float[]? transcribedSamples = null;
        using DictationHarness harness = new(samples => { transcribedSamples = samples; return Task.FromResult("what is this button"); });
        float[] spokenSamples = VoiceTestAudio.Tone(1, 0.3f);
        using ConsoleCapture console = new();

        harness.SpeakAndRelease(spokenSamples);

        Assert.Equal([CompanionVoiceState.Listening, CompanionVoiceState.Processing, CompanionVoiceState.Idle], harness.VoiceStates);
        Assert.Equal(["Heard: \"what is this button\""], harness.VoiceNotes);
        Assert.DoesNotContain("Push-to-talk: Heard", console.Text); // Shown, not logged again: the transcript line decides.
        Assert.Equal(spokenSamples.Length, transcribedSamples!.Length);
        Assert.True(harness.CreatedWaveIns.Single().IsDisposed);
    });

    [Fact]
    public void TheTranscriptLine_HoldsTheWordsOnlyWithLogTextOn() => StaTestThread.Run(() =>
    {
        // With the answer step, as in the app: the "Heard" note then goes to the panel only.
        using DictationHarness harness = new(_ => Task.FromResult("where is my violet umbrella"),
            answerTranscriptAsync: (_, _, _) => Task.CompletedTask);
        bool logTextBefore = ClickyLogFile.LogText;
        try
        {
            using ConsoleCapture console = new();
            ClickyLogFile.LogText = false;
            harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));
            Assert.Matches(@"Transcribed \d\.\d s of audio .*, ready \d+ ms after: 27 characters", console.Text);
            Assert.DoesNotContain("violet umbrella", console.Text);

            ClickyLogFile.LogText = true;
            harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));
            Assert.Contains("ms after: \"where is my violet umbrella\"", console.Text);
        }
        finally
        {
            ClickyLogFile.LogText = logTextBefore;
        }
    });

    [Fact]
    public void Transcript_IsHandedToTheAnswerStep_WhichOwnsTheRestOfTheTurn() => StaTestThread.Run(() =>
    {
        List<string> answeredTranscripts = [];
        using DictationHarness harness = new(_ => Task.FromResult("where is save"),
            answerTranscriptAsync: (transcript, _, _) => { answeredTranscripts.Add(transcript); return Task.CompletedTask; });

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(["where is save"], answeredTranscripts);
        Assert.Equal(["Heard: \"where is save\""], harness.VoiceNotes);
        // The answer step (faked here) moves on from Processing; dictation doesn't end the turn itself.
        Assert.Equal([CompanionVoiceState.Listening, CompanionVoiceState.Processing], harness.VoiceStates);
        Assert.Equal(0, harness.ReleasesWithoutQuestion); // The question uses the prestarted answer.
    });

    [Fact]
    public void EmptyTranscript_ReturnsToIdle_WithoutAnswering() => StaTestThread.Run(() =>
    {
        bool wasAnswered = false;
        using DictationHarness harness = new(_ => Task.FromResult(""),
            answerTranscriptAsync: (_, _, _) => { wasAnswered = true; return Task.CompletedTask; });

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.False(wasAnswered);
        Assert.Equal([CompanionVoiceState.Listening, CompanionVoiceState.Processing, CompanionVoiceState.Idle], harness.VoiceStates);
    });

    [Fact]
    public void NoWordsInTranscript_SaysSo() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult(""));

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(["Didn't catch any words."], harness.VoiceNotes);
        Assert.Equal(CompanionVoiceState.Idle, harness.VoiceStates[^1]);
    });

    [Fact]
    public void TranscriberFailure_IsShown_AndReturnsToIdle() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromException<string>(new InvalidOperationException("Speech model base.en failed to load: HTTP 503")));

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(["Couldn't transcribe: Speech model base.en failed to load: HTTP 503"], harness.VoiceNotes);
        Assert.Equal(CompanionVoiceState.Idle, harness.VoiceStates[^1]);
    });

    [Fact]
    public void AccidentalTap_IsIgnoredQuietly() => StaTestThread.Run(() =>
    {
        bool wasTranscribed = false;
        using DictationHarness harness = new(_ => { wasTranscribed = true; return Task.FromResult("x"); });

        harness.SpeakAndRelease(VoiceTestAudio.Tone(0.1, 0.3f));

        Assert.False(wasTranscribed);
        Assert.Empty(harness.VoiceNotes);
        Assert.Equal([CompanionVoiceState.Listening, CompanionVoiceState.Idle], harness.VoiceStates);
        Assert.Equal(1, harness.ReleasesWithoutQuestion);
    });

    [Fact]
    public void LiveTranscription_IsFedWhileTalking_AndItsTextIsAnswered() => StaTestThread.Run(() =>
    {
        bool wasTranscribedAfterRelease = false;
        FakeLiveTranscription liveTranscription = new(() => Task.FromResult("where is save"));
        List<string> answeredTranscripts = [];
        using DictationHarness harness = new(_ => { wasTranscribedAfterRelease = true; return Task.FromResult("x"); },
            answerTranscriptAsync: (transcript, _, _) => { answeredTranscripts.Add(transcript); return Task.CompletedTask; },
            beginLiveTranscription: () => liveTranscription);

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(16000, liveTranscription.AppendedSampleCount);
        Assert.True(liveTranscription.IsFinished);
        Assert.True(liveTranscription.IsDisposed);
        Assert.False(wasTranscribedAfterRelease);
        Assert.Equal(["where is save"], answeredTranscripts);
    });

    [Fact]
    public void FailedLiveTranscription_FallsBackToTheRecording() => StaTestThread.Run(() =>
    {
        List<string> answeredTranscripts = [];
        using DictationHarness harness = new(samples => Task.FromResult($"from the recording ({samples.Length} samples)"),
            answerTranscriptAsync: (transcript, _, _) => { answeredTranscripts.Add(transcript); return Task.CompletedTask; },
            beginLiveTranscription: () => new FakeLiveTranscription(() => Task.FromException<string>(new InvalidOperationException("native error"))));

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(["from the recording (16000 samples)"], answeredTranscripts);
    });

    [Fact]
    public void Tap_DropsTheLiveTranscription_WithoutFinishingIt() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription liveTranscription = new(() => Task.FromResult("never"));
        using DictationHarness harness = new(_ => Task.FromResult("x"), beginLiveTranscription: () => liveTranscription);

        harness.SpeakAndRelease(VoiceTestAudio.Tone(0.1, 0.3f));

        Assert.False(liveTranscription.IsFinished);
        Assert.True(liveTranscription.IsDisposed);
    });

    [Fact]
    public void DiscardedRecording_IsNeverTranscribed_EvenWithSpeechInIt() => StaTestThread.Run(() =>
    {
        bool wasTranscribed = false;
        using DictationHarness harness = new(_ => { wasTranscribed = true; return Task.FromResult("x"); });

        harness.Press();
        harness.CreatedWaveIns[^1].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.WaitFor(harness.PushToTalkDictation.DiscardRecording());
        StaTestThread.DrainDispatcher();

        Assert.False(wasTranscribed);
        Assert.Empty(harness.VoiceNotes);
        Assert.Empty(harness.VoiceStates); // Dropped before the samples' Listening ran: it no longer shows.
        Assert.Equal(1, harness.ReleasesWithoutQuestion);
    });

    [Fact]
    public void QuietClip_AsksAboutTheMicrophone() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult("x"));

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.002f));

        Assert.Equal(["Didn't hear anything. Is the right microphone selected and unmuted?"], harness.VoiceNotes);
    });

    [Fact]
    public void AllZeroAudio_ExplainsTheBlockedOrMutedMicrophone() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult("x"));

        harness.SpeakAndRelease(new float[16000]);

        Assert.Contains(MicrophonePrivacy.FixInstructions, Assert.Single(harness.VoiceNotes));
        Assert.Equal(CompanionVoiceState.Idle, harness.VoiceStates[^1]);
    });

    [Fact]
    public void MissingMicrophone_IsShownOnPress_AndListeningNeverShows() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult("x"), inputDeviceCount: 0);

        harness.Press();
        StaTestThread.WaitFor(harness.Release()); // Nothing was recorded: a quiet no-op.
        StaTestThread.DrainDispatcher();

        Assert.Contains("can't find a microphone", Assert.Single(harness.VoiceNotes));
        Assert.Empty(harness.VoiceStates); // No samples ever came, so it never claimed to listen.
    });

    [Fact]
    public void Press_ShowsListeningOnlyOnceTheFirstSamplesArrive() => StaTestThread.Run(() =>
    {
        using ManualResetEventSlim openGate = new();
        using DictationHarness harness = new(_ => Task.FromResult("where is save"), startGate: openGate);

        Task press = harness.PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
        StaTestThread.DrainDispatcher();
        Assert.False(press.IsCompleted); // The device is still opening on a worker thread...
        Assert.Empty(harness.VoiceStates); // ...and words said now would be lost, so it doesn't show Listening...
        Assert.Equal(CompanionVoiceState.Listening, harness.StateMachine.CurrentState); // ...though the press counts as held.

        openGate.Set();
        StaTestThread.WaitFor(press);
        StaTestThread.DrainDispatcher();
        Assert.Empty(harness.VoiceStates); // Open, but nothing recorded yet.

        harness.CreatedWaveIns.Single().Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.DrainDispatcher();
        Assert.Equal([CompanionVoiceState.Listening], harness.VoiceStates);
        StaTestThread.WaitFor(harness.Release());
    });

    [Fact]
    public void AHeldPressReleasedBeforeTheMicrophoneOpened_SaysItWasStillStarting() => StaTestThread.Run(() =>
    {
        using ManualResetEventSlim openGate = new();
        using DictationHarness harness = new(_ => Task.FromResult("x"), startGate: openGate);

        Task press = harness.PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
        harness.Clock.Advance(TimeSpan.FromSeconds(0.7));
        Task release = harness.Release(); // The release waits for the device, which then has nothing.
        openGate.Set();
        StaTestThread.WaitFor(press);
        StaTestThread.WaitFor(release);
        StaTestThread.DrainDispatcher();

        Assert.Equal([PushToTalkDictation.MicrophoneStillStartingNote], harness.VoiceNotes);
        Assert.Empty(harness.VoiceStates);
        Assert.True(harness.CreatedWaveIns.Single().IsDisposed);
    });

    [Fact]
    public void WithoutAnInjectedRecorder_UsesTheRealMicrophone_AndReleaseWithoutPressIsANoOp() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        List<string> voiceNotes = [];
        PushToTalkDictation pushToTalkDictation = new(cursorOverlayManager, new FakeSpeechToTextTranscriber(_ => Task.FromResult("x")),
            voiceNotes.Add, Dispatcher.CurrentDispatcher);

        // No press, so the real microphone is never opened.
        StaTestThread.WaitFor(pushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Released));

        Assert.Empty(voiceNotes);
    });

    [Fact]
    public void NoneTransition_DoesNothing() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult("x"));

        StaTestThread.WaitFor(harness.PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.None));

        Assert.Empty(harness.VoiceStates);
        Assert.Empty(harness.CreatedWaveIns);
    });

    [Fact]
    public void NewPressDuringSlowTranscription_KeepsTheOldResultFromOverwritingTheNewRecording() => StaTestThread.Run(() =>
    {
        TaskCompletionSource<string> firstTranscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue<Task<string>> transcriptions = new([firstTranscription.Task, Task.FromResult("second question")]);
        using DictationHarness harness = new(_ => transcriptions.Dequeue());

        harness.Press();
        harness.CreatedWaveIns[0].Feed(VoiceTestAudio.Tone(1, 0.3f));
        Task firstRelease = harness.Release();
        StaTestThread.DrainDispatcher();
        harness.Press(); // Talking again before the first answer arrived.
        firstTranscription.SetResult("first question");
        StaTestThread.WaitFor(firstRelease);
        StaTestThread.DrainDispatcher();

        Assert.Empty(harness.VoiceNotes);
        Assert.Equal(CompanionVoiceState.Idle, harness.VoiceStates[^1]); // The old spinner went; Listening waits for samples.

        harness.CreatedWaveIns[1].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.WaitFor(harness.Release());
        Assert.Equal(["Heard: \"second question\""], harness.VoiceNotes);
    });

    [Fact]
    public void AQuestionStillBeingTranscribed_IsDroppedWhenTheNotepadOrMeetingNotesTakeOver_ButAHeldOneIsNot() => StaTestThread.Run(() =>
    {
        TaskCompletionSource<string> slowTranscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue<Task<string>> transcriptions = new([slowTranscription.Task, Task.FromResult("second question")]);
        List<string> answeredTranscripts = [];
        using DictationHarness harness = new(_ => transcriptions.Dequeue(),
            answerTranscriptAsync: (transcript, _, _) => { answeredTranscripts.Add(transcript); return Task.CompletedTask; });

        harness.Press();
        harness.CreatedWaveIns[0].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.DrainDispatcher();
        Task release = harness.Release();
        StaTestThread.DrainDispatcher();
        Assert.Equal(CompanionVoiceState.Processing, harness.StateMachine.CurrentState); // Released: the words are on their way.
        harness.PushToTalkDictation.DropReleasedQuestion();
        slowTranscription.SetResult("first question");
        StaTestThread.WaitFor(release);
        StaTestThread.DrainDispatcher();

        Assert.Empty(answeredTranscripts); // Never said into the note, nor answered under the meeting.
        Assert.Equal(CompanionVoiceState.Idle, harness.StateMachine.CurrentState);
        Assert.Equal(1, harness.ReleasesWithoutQuestion); // Its prestarted answer is thrown away.

        harness.Press();
        harness.PushToTalkDictation.DropReleasedQuestion(); // Still held: the question is the user's to finish.
        harness.CreatedWaveIns[1].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.DrainDispatcher();
        StaTestThread.WaitFor(harness.Release());
        StaTestThread.DrainDispatcher();
        Assert.Equal(["second question"], answeredTranscripts);
    });

    [Fact]
    public void NewPressWhileTheDeviceIsStillClosing_LeavesTheNewRecordingAlone() => StaTestThread.Run(() =>
    {
        bool wasTranscribed = false;
        // The fake driver never reports "stopped", so the first release waits out the recorder's 1 s timeout.
        using DictationHarness harness = new(_ => { wasTranscribed = true; return Task.FromResult("x"); }, raisesStoppedWhenStopped: false);

        harness.Press();
        harness.CreatedWaveIns[0].Feed(VoiceTestAudio.Tone(1, 0.3f));
        Task firstRelease = harness.Release();
        harness.Press();
        StaTestThread.WaitFor(firstRelease);
        StaTestThread.DrainDispatcher();

        Assert.False(wasTranscribed);
        Assert.Empty(harness.VoiceNotes);
        Assert.Equal(2, harness.CreatedWaveIns.Count);
        harness.CreatedWaveIns[1].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.DrainDispatcher();
        Assert.Equal(CompanionVoiceState.Listening, harness.VoiceStates[^1]); // The new press's samples are its own.
    });

    [Fact]
    public void SecondPressWithoutARelease_DropsTheFirstLiveTranscription() => StaTestThread.Run(() =>
    {
        List<FakeLiveTranscription> liveTranscriptions = [];
        using DictationHarness harness = new(_ => Task.FromResult("x"), beginLiveTranscription: () =>
        {
            FakeLiveTranscription live = new(() => Task.FromResult("second press"));
            liveTranscriptions.Add(live);
            return live;
        });

        harness.Press();
        harness.CreatedWaveIns[0].Feed(VoiceTestAudio.Tone(0.1, 0.3f));
        harness.Press(); // A release the hook missed: the new press starts over...
        Assert.Empty(harness.VoiceStates); // ...and the first press's late Listening is dropped.
        harness.CreatedWaveIns[0].Feed(VoiceTestAudio.Tone(1, 0.3f));
        StaTestThread.WaitFor(harness.Release());
        StaTestThread.DrainDispatcher();

        Assert.Equal(2, liveTranscriptions.Count);
        Assert.True(liveTranscriptions[0].IsDisposed);
        Assert.False(liveTranscriptions[0].IsFinished);
        Assert.True(liveTranscriptions[1].IsFinished);
        Assert.Equal(["Heard: \"second press\""], harness.VoiceNotes);
    });

    [Fact]
    public void MissingMicrophone_DropsTheLiveTranscriptionStartedForThePress() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = new(() => Task.FromResult("never"));
        using DictationHarness harness = new(_ => Task.FromResult("x"), inputDeviceCount: 0, beginLiveTranscription: () => live);

        harness.Press();
        StaTestThread.DrainDispatcher();

        Assert.True(live.IsDisposed);
        Assert.False(live.IsFinished);
        Assert.Contains("can't find a microphone", Assert.Single(harness.VoiceNotes));
        Assert.Empty(harness.VoiceStates);
    });

    [Fact]
    public void MicrophoneThatFailsToOpen_IsReportedOnce_ByTheNewestPress() => StaTestThread.Run(() =>
    {
        using ManualResetEventSlim openGate = new(false);
        using DictationHarness harness = new(_ => Task.FromResult("x"), startGate: openGate, startFailure: NAudio.MmResult.AlreadyAllocated);

        Task firstPress = harness.PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
        Task secondPress = harness.PushToTalkDictation.HandleShortcutTransition(PushToTalkShortcutTransition.Pressed);
        openGate.Set();
        StaTestThread.WaitFor(firstPress);
        StaTestThread.WaitFor(secondPress);
        StaTestThread.DrainDispatcher();

        Assert.Single(harness.VoiceNotes); // The older press leaves the state to the newer one.
        Assert.Empty(harness.VoiceStates); // Never Listening: the microphone never sent a sample.
    });

    [Fact]
    public void ReleaseWithoutQuestion_NeedsNoCallback() => StaTestThread.Run(() =>
    {
        using DictationHarness harness = new(_ => Task.FromResult(""), hasReleaseCallback: false);

        harness.SpeakAndRelease(VoiceTestAudio.Tone(1, 0.3f));

        Assert.Equal(["Didn't catch any words."], harness.VoiceNotes);
        Assert.Equal(CompanionVoiceState.Idle, harness.VoiceStates[^1]);
        Assert.Equal(0, harness.ReleasesWithoutQuestion);
    });
}

internal sealed class ManualPressClock : TimeProvider
{
    private long timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => timestamp;

    public void Advance(TimeSpan time) => timestamp += time.Ticks;
}
