using Clicky.Windows.Input;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The 10-minute cap stops a dictation without typing it into whatever window happens to be in front.</summary>
public sealed class DictationSecurityTests
{
    private sealed class QuietView : IDictationNotepadView
    {
        public event Action? CancelRequested { add { } remove { } }
        public List<string> Statuses { get; } = [];
        public void Open() { }
        public void ShowText(string settledText, string pendingText) { }
        public void SetStatus(string status) => Statuses.Add(status);
        public void FadeOutAndClose() { }
    }

    [Fact]
    public void StoppingWithoutTypingIn_CopiesTheNote_AndTypesNothing() => StaTestThread.Run(() =>
    {
        FakeLiveTranscription live = new(() => Task.FromResult("left running"));
        List<string> inserted = [], copied = [];
        QuietView view = new();
        DictationNotepadSession session = new(new MicrophoneRecorder(() => new FakeWaveIn(), () => 1),
            new FakeSpeechToTextTranscriber(_ => Task.FromResult("")) { BeginLive = () => live }, () => null, _ => view, () => new IntPtr(7),
            (_, text) => { inserted.Add(text); return Task.FromResult(TextInsertionResult.Inserted); }, () => "", copied.Add);

        StaTestThread.WaitFor(session.StartAsync());
        live.Hear("left running");
        StaTestThread.DrainDispatcher();
        StaTestThread.WaitFor(session.StopAndInsertAsync(typeIn: false));

        Assert.Empty(inserted);
        Assert.Equal("Left running", Assert.Single(copied));
        Assert.Contains("clipboard", view.Statuses[^1]);
    });
}
