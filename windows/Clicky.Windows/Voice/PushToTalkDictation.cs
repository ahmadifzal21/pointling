using System.Diagnostics;
using System.Windows.Threading;
using Clicky.Windows.Companion;
using Clicky.Windows.Input;
using Clicky.Windows.Logging;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Voice;

/// <summary>
/// Hold the shortcut to record, release to transcribe. The transcript is logged, shown in the panel and handed to the
/// answer step (Mac: CompanionManager.sendTranscriptToClaudeWithScreenshot); an empty one just returns to idle.
/// All methods run on the WPF dispatcher thread.
/// </summary>
internal sealed class PushToTalkDictation
{
    private readonly CursorOverlayManager cursorOverlayManager;
    private readonly ISpeechToTextTranscriber speechToTextTranscriber;
    private readonly Action<string> showVoiceNote;
    private readonly MicrophoneRecorder microphoneRecorder;
    private readonly CompanionInteractionStateMachine interactionStateMachine;

    /// <summary>
    /// Answers a non-empty transcript (capture, backend, speech, pointing) as the given turn of the event log; null = dictation
    /// only (E6 behaviour).
    /// </summary>
    private readonly Func<string, int, CancellationToken, Task>? answerTranscriptAsync;

    /// <summary>Each release starts a turn here (its clock starts at the release); the transcript is its first stage.</summary>
    private readonly CompanionTurnEventLog turnEventLog;

    /// <summary>Called when a release ends without a question to answer (a tap, silence, an empty transcript).</summary>
    private readonly Action? onReleaseWithoutQuestion;

    /// <summary>Bumped on every press, so a slow transcription from an earlier press can't overwrite a newer state.</summary>
    private int dictationGeneration;

    /// <summary>The released press whose question is not to be answered (<see cref="DropReleasedQuestion"/>); 0: none.</summary>
    private int droppedGeneration;

    /// <summary>The current recording's live transcription (fed from the microphone thread), or null for Whisper-style.</summary>
    private volatile ILiveTranscription? liveTranscription;

    /// <summary>The press still waiting for its first samples to show Listening (0: none). Cleared by the microphone thread.</summary>
    private int generationAwaitingFirstSamples;

    /// <summary>When the current press went down, on <see cref="TimeProvider"/>'s clock.</summary>
    private long pressedTimestamp;

    /// <summary>Times how long the shortcut was held; tests pass a manual clock.</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal const string MicrophoneStillStartingNote = "The microphone was still starting. Hold a moment longer.";

    public PushToTalkDictation(CursorOverlayManager cursorOverlayManager, ISpeechToTextTranscriber speechToTextTranscriber,
        Action<string> showVoiceNote, Dispatcher dispatcher, MicrophoneRecorder? microphoneRecorder = null,
        CompanionInteractionStateMachine? interactionStateMachine = null,
        Func<string, int, CancellationToken, Task>? answerTranscriptAsync = null, CompanionTurnEventLog? turnEventLog = null,
        Action? onReleaseWithoutQuestion = null)
    {
        this.onReleaseWithoutQuestion = onReleaseWithoutQuestion;
        this.turnEventLog = turnEventLog ?? new CompanionTurnEventLog();
        this.answerTranscriptAsync = answerTranscriptAsync;
        this.interactionStateMachine = interactionStateMachine ?? new CompanionInteractionStateMachine(cursorOverlayManager.SetVoiceState);
        this.microphoneRecorder = microphoneRecorder ?? new MicrophoneRecorder();
        this.cursorOverlayManager = cursorOverlayManager;
        this.speechToTextTranscriber = speechToTextTranscriber;
        this.showVoiceNote = showVoiceNote;
        // Levels arrive on NAudio's callback thread; the waveform lives on the UI thread.
        this.microphoneRecorder.AudioPowerLevelChanged += audioPowerLevel =>
            dispatcher.BeginInvoke(() => cursorOverlayManager.SetAudioPowerLevel(audioPowerLevel));
        this.microphoneRecorder.SamplesRecorded += samples =>
        {
            liveTranscription?.Append(samples);
            int pressGeneration = Interlocked.Exchange(ref generationAwaitingFirstSamples, 0);
            if (pressGeneration != 0) dispatcher.BeginInvoke(() => ShowListening(pressGeneration));
        };
    }

    /// <summary>The returned task finishes when a release has been transcribed (the app ignores it; tests await it).</summary>
    public Task HandleShortcutTransition(PushToTalkShortcutTransition shortcutTransition)
    {
        if (shortcutTransition == PushToTalkShortcutTransition.Pressed)
        {
            return StartRecordingAsync();
        }
        else if (shortcutTransition == PushToTalkShortcutTransition.Released)
        {
            return StopRecordingAndTranscribeAsync();
        }

        return Task.CompletedTask;
    }

    /// <summary>Stops recording and drops it without a word (a quick tap, which is never a question).</summary>
    public Task DiscardRecording() => StopRecordingAndTranscribeAsync(isDiscarded: true);

    /// <summary>
    /// Meeting notes or the dictation notepad take over: a question already released but still being transcribed is never
    /// answered (it would be said into the note, or answered under the meeting). A talk key still held keeps its question.
    /// </summary>
    public void DropReleasedQuestion()
    {
        if (!microphoneRecorder.IsRecording) droppedGeneration = dictationGeneration;
    }

    /// <summary>
    /// The state is Listening from the press, but the overlay and panel show it only once the first samples arrive: a closed
    /// microphone takes 0.35–1.4 s to open, and words said before then are lost (the way Handy times its start chime).
    /// </summary>
    private async Task StartRecordingAsync()
    {
        int thisDictationGeneration = ++dictationGeneration;
        pressedTimestamp = TimeProvider.GetTimestamp();
        cursorOverlayManager.ShowTransiently();
        liveTranscription?.Dispose();
        liveTranscription = speechToTextTranscriber.BeginLiveTranscription(); // Before the microphone, so no buffer is missed.
        // Pressed from now on for everything that reads the state; only the visible cue waits for the first samples.
        cursorOverlayManager.HoldListeningCue(true);
        interactionStateMachine.Apply(CompanionInteractionTrigger.ShortcutPressed);
        Volatile.Write(ref generationAwaitingFirstSamples, thisDictationGeneration);
        try
        {
            await microphoneRecorder.StartAsync(MicrophoneRecorder.PushToTalkOpenKind);
        }
        catch (MicrophoneUnavailableException microphoneUnavailableException)
        {
            if (thisDictationGeneration != dictationGeneration) return; // A newer press owns the state.
            liveTranscription?.Dispose();
            liveTranscription = null;
            FinishWithNote(microphoneUnavailableException.Message);
        }
    }

    private async Task StopRecordingAndTranscribeAsync(bool isDiscarded = false)
    {
        if (!microphoneRecorder.IsRecording)
        {
            return;
        }

        int thisDictationGeneration = dictationGeneration;
        Interlocked.Exchange(ref generationAwaitingFirstSamples, 0);
        TimeSpan heldFor = TimeProvider.GetElapsedTime(pressedTimestamp);
        int turnId = turnEventLog.StartTurn("release");
        bool isAnswering = false;
        ILiveTranscription? thisLiveTranscription = liveTranscription;
        try
        {
            float[] recordedSamples = await microphoneRecorder.StopAsync(); // The last buffers still reach the live transcription.
            if (liveTranscription == thisLiveTranscription) liveTranscription = null;
            if (thisDictationGeneration != dictationGeneration)
            {
                return; // Pressed again while the device was closing; the new recording owns the state.
            }

            if (isDiscarded)
            {
                FinishWithNote(null);
                return;
            }

            double recordedSeconds = (double)recordedSamples.Length / SpeechClip.SampleRateHertz;

            Console.WriteLine($"Push-to-talk recorded {recordedSeconds:0.00} s while held {heldFor.TotalSeconds:0.00} s, peak {recordedSamples.Select(Math.Abs).DefaultIfEmpty().Max():0.0000}.");
            switch (SpeechClip.GetRejection(recordedSamples))
            {
                case SpeechClipRejection.TooShort:
                    // Held long enough but barely recorded: the microphone was still opening. A tap stays quiet.
                    FinishWithNote(heldFor.TotalSeconds >= SpeechClip.MinimumSpeechDurationSeconds ? MicrophoneStillStartingNote : null);
                    return;
                case SpeechClipRejection.AllZeroSamples:
                    FinishWithNote(MicrophonePrivacy.GetBlockedMessage()
                        ?? "The microphone sent only silence. It may be muted, or " + MicrophonePrivacy.FixInstructions);
                    return;
                case SpeechClipRejection.Silent:
                    FinishWithNote("Didn't hear anything. Is the right microphone selected and unmuted?");
                    return;
            }

            interactionStateMachine.Apply(CompanionInteractionTrigger.RecordingFinished);
            cursorOverlayManager.HoldListeningCue(false); // Processing now; a queued cue no longer matters.
            Stopwatch transcriptionStopwatch = Stopwatch.StartNew();
            string voiceNote;
            string transcript = "";
            try
            {
                string transcribedHow = "after the release";
                if (thisLiveTranscription is not null)
                {
                    try
                    {
                        transcript = await thisLiveTranscription.FinishAsync(CancellationToken.None);
                        transcribedHow = "live";
                    }
                    catch (Exception liveException)
                    {
                        Console.WriteLine($"Live transcription failed ({liveException.Message}); transcribing the recording instead.");
                        transcript = await speechToTextTranscriber.TranscribeAsync(recordedSamples, CancellationToken.None);
                    }
                }
                else
                {
                    transcript = await speechToTextTranscriber.TranscribeAsync(recordedSamples, CancellationToken.None);
                }
                turnEventLog.Append(turnId, CompanionTurnEventKind.TranscriptReady, transcript);
                Console.WriteLine($"Transcribed {recordedSeconds:0.0} s of audio {transcribedHow}, ready {transcriptionStopwatch.ElapsedMilliseconds} ms after: " +
                    (ClickyLogFile.LogText ? $"\"{transcript}\"" : $"{transcript.Length} characters"));
                voiceNote = transcript.Length == 0 ? "Didn't catch any words." : $"Heard: \"{transcript}\"";
            }
            catch (Exception exception)
            {
                // Type and message only: a service's error body or a stack's data could carry what was said into the log file.
                Console.WriteLine($"Transcription failed: {exception.GetType().Name}: {exception.Message}");
                voiceNote = $"Couldn't transcribe: {exception.Message}";
            }

            if (thisDictationGeneration != dictationGeneration) return;
            if (thisDictationGeneration == droppedGeneration)
            {
                FinishWithNote(null);
                return;
            }
            if (transcript.Length > 0 && answerTranscriptAsync is not null)
            {
                showVoiceNote(voiceNote);
                isAnswering = true; // The answer ends the turn in the log.
                await answerTranscriptAsync(transcript, turnId, CancellationToken.None); // Ends Idle and schedules the transient hide itself.
                return;
            }

            // The transcript line above already logged the words (only with LogText on): the note isn't logged again.
            FinishWithNote(voiceNote, isLogged: transcript.Length == 0);
        }
        finally
        {
            thisLiveTranscription?.Dispose(); // Finished, or dropped (a tap, silence, a newer press).
            if (!isAnswering)
            {
                turnEventLog.Append(turnId, CompanionTurnEventKind.TurnEnded);
                if (thisDictationGeneration == dictationGeneration) onReleaseWithoutQuestion?.Invoke(); // A newer press owns its own.
            }
        }
    }

    /// <summary>The press's first samples are in; ignored once it was released or a newer press began.</summary>
    private void ShowListening(int pressGeneration)
    {
        if (pressGeneration == dictationGeneration && microphoneRecorder.IsRecording) cursorOverlayManager.HoldListeningCue(false);
    }

    private void FinishWithNote(string? voiceNote, bool isLogged = true)
    {
        if (voiceNote is not null)
        {
            if (isLogged) Console.WriteLine($"Push-to-talk: {voiceNote}");
            showVoiceNote(voiceNote);
        }

        interactionStateMachine.Apply(CompanionInteractionTrigger.InteractionEnded);
        cursorOverlayManager.HoldListeningCue(false);
        cursorOverlayManager.ScheduleTransientHide();
    }
}
