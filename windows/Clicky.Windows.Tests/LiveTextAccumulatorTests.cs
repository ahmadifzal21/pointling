using Clicky.Windows.Voice;
using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Tests;

public sealed class LiveTextAccumulatorTests
{
    [Fact]
    public void WordPieces_AppendAsNemotronSendsThem()
    {
        LiveTextAccumulator text = new();
        foreach (string piece in new[] { " H", "i", " S", "ar", "ah", ",", " um" }) text.Apply(SpeechSegmentKind.None, piece);

        Assert.Equal("Hi Sarah, um", text.Text);
    }

    [Fact]
    public void Partials_ReplaceTheOpenSegment_AndFinalCommitsIt()
    {
        LiveTextAccumulator text = new();
        text.Apply(SpeechSegmentKind.Final, "Hello there.");
        text.Apply(SpeechSegmentKind.Partial, "how are");
        Assert.Equal("Hello there. how are", text.Text);

        Assert.True(text.Apply(SpeechSegmentKind.Partial, "how are you"));
        text.Apply(SpeechSegmentKind.Final, "How are you?");
        Assert.Equal("Hello there. How are you?", text.Text);
    }

    [Fact]
    public void NoChange_ReportsFalse()
    {
        LiveTextAccumulator text = new();
        Assert.False(text.Apply(SpeechSegmentKind.None, ""));
        Assert.True(text.Apply(SpeechSegmentKind.None, " hi"));
        Assert.False(text.Apply(SpeechSegmentKind.Partial, ""));
    }
}
