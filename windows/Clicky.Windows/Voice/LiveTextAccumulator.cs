using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Voice;

/// <summary>
/// Builds "everything heard so far" from Foundry's streaming speech items. Nemotron (probe, 13 Nov 2026) sends NONE items that
/// are word pieces to append (" H", "i", " S", "ar"…); the SDK also documents PARTIAL (the whole current guess for the open
/// segment, replacing the last one) and FINAL (closing that segment).
/// </summary>
internal sealed class LiveTextAccumulator
{
    private string committedText = "";
    private string openSegmentText = "";

    public string Text => (committedText + openSegmentText).Trim();

    /// <summary>Returns whether <see cref="Text"/> changed.</summary>
    public bool Apply(SpeechSegmentKind kind, string? text)
    {
        string before = Text;
        switch (kind)
        {
            case SpeechSegmentKind.Partial:
                openSegmentText = Spaced(text ?? "");
                break;
            case SpeechSegmentKind.Final:
                committedText += Spaced(text ?? "");
                openSegmentText = "";
                break;
            default:
                committedText += openSegmentText + (text ?? "");
                openSegmentText = "";
                break;
        }
        return Text != before;
    }

    /// <summary>A whole-segment text joins the text before it with a space; word pieces carry their own.</summary>
    private string Spaced(string segmentText) =>
        committedText.Length == 0 || segmentText.StartsWith(' ') ? segmentText : " " + segmentText.TrimStart();
}
