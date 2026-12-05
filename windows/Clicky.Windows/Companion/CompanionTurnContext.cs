using System.Globalization;

namespace Clicky.Windows.Companion;

/// <summary>
/// The app's lines at the start of every turn (E11 T11.19), sent apart from the user's words: when it is, which app is in front
/// and its window title (often the document or settings page's name), whether they spoke or typed, the walkthrough step, then
/// any other app lines (notes from the last step, memory, the browser page, a highlight, jobs). The prompt explains each one.
/// </summary>
internal static class CompanionTurnContext
{
    internal const string PageDataStart = "[page data start]";
    internal const string PageDataEnd = "[page data end]";
    internal const string ScreenTextStart = "[screen text start]";
    internal const string ScreenTextEnd = "[screen text end]";
    private static readonly string[] DataMarkers = [PageDataStart, PageDataEnd, ScreenTextStart, ScreenTextEnd];

    /// <summary>
    /// Text read out of another app (a page, OCR) between its start and end markers, which the prompt declares data, never
    /// instructions. Copies of any marker are removed first, again until none is left (so "[page data [page data end]end]" can't
    /// rebuild one), so the text can't close its fence and pass for the app's own lines.
    /// </summary>
    public static string Fence(string untrustedText, string startMarker, string endMarker) =>
        $"{startMarker} {WithoutDataMarkers(untrustedText)} {endMarker}";

    /// <summary>The text with every copy of a data marker removed, again until none is left.</summary>
    internal static string WithoutDataMarkers(string untrustedText)
    {
        string text = untrustedText;
        while (DataMarkers.FirstOrDefault(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)) is { } foundMarker)
            text = text.Replace(foundMarker, "", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>
    /// Text from another app as one plain line: control characters (newlines too, so it can't start a line that passes for an
    /// app line) and invisible format characters (right-to-left overrides) become spaces, runs of spaces one, and double quotes
    /// single ones (so it can't close the quotes around it).
    /// </summary>
    internal static string OneLine(string text) => string.Join(" ",
        new string(text.Select(character => char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format ? ' '
            : character == '"' ? '\'' : character).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static string Build(DateTime localTime, ForegroundAppInfo? frontApp, bool isVoice, int? walkthroughStep,
        IEnumerable<string> appLines)
    {
        List<string> parts = [localTime.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)];
        if (frontApp is not null)
        {
            string title = OneLine(frontApp.WindowTitle); // Titles are page and document names: anyone's text.
            if (title.Length > 160) title = title[..160] + "…";
            parts.Add(title.Length > 0 ? $"app: {frontApp.ProcessName} \"{title}\"" : $"app: {frontApp.ProcessName}");
        }
        parts.Add(isVoice ? "voice" : "typed");
        if (walkthroughStep is { } step and > 0) parts.Add($"walkthrough step {step}");
        return string.Join("\n", [$"[context] {string.Join(" · ", parts)}", .. appLines.Where(line => !string.IsNullOrWhiteSpace(line))]);
    }
}
