using System.Diagnostics;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

public sealed class OverlayCaptureExclusionTests
{
    [Fact]
    public void AWindowThatCantBeHiddenFromCapture_IsLogged_AndOneThatCan_IsNot()
    {
        Func<IntPtr, uint, bool> realCall = CaptureExclusion.SetDisplayAffinity;
        List<(IntPtr, uint)> calls = [];
        bool succeeds = false;
        CaptureExclusion.SetDisplayAffinity = (handle, affinity) => { calls.Add((handle, affinity)); return succeeds; };
        using WarningRecorder warnings = new();
        try
        {
            CaptureExclusion.Exclude(42, "result card");
            succeeds = true;
            CaptureExclusion.Exclude(43, "guide card");
        }
        finally
        {
            CaptureExclusion.SetDisplayAffinity = realCall;
        }

        Assert.Equal([(42, 0x11u), (43, 0x11u)], calls); // WDA_EXCLUDEFROMCAPTURE
        Assert.Contains(warnings.Messages, message => message.Contains("Could not exclude the result card from screen capture"));
        Assert.DoesNotContain(warnings.Messages, message => message.Contains("guide card"));
    }

    private sealed class WarningRecorder : TraceListener
    {
        public readonly List<string> Messages = [];
        public WarningRecorder() => Trace.Listeners.Add(this);
        public override void Write(string? message) { lock (Messages) Messages.Add(message ?? ""); }
        public override void WriteLine(string? message) => Write(message);
        protected override void Dispose(bool disposing)
        {
            Trace.Listeners.Remove(this);
            base.Dispose(disposing);
        }
    }
}
