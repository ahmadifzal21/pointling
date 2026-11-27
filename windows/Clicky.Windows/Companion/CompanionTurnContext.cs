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
    public static string Fence(string untrustedText, string startMarker, string endMarker)
    {
        string text = untrustedText;
        while (DataMarkers.FirstOrDefault(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)) is { } foundMarker)
            text = text.Replace(foundMarker, "", StringComparison.OrdinalIgnoreCase);
        return $"{startMarker} {text} {endMarker}";
    }

    public static string Build(DateTime localTime, ForegroundAppInfo? frontApp, bool isVoice, int? walkthroughStep,
        IEnumerable<string> appLines)
    {
        List<string> parts = [localTime.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture)];
        if (frontApp is not null)
        {
            string title = frontApp.WindowTitle.Trim();
            if (title.Length > 160) title = title[..160] + "…";
            parts.Add(title.Length > 0 ? $"app: {frontApp.ProcessName} \"{title}\"" : $"app: {frontApp.ProcessName}");
        }
        parts.Add(isVoice ? "voice" : "typed");
        if (walkthroughStep is { } step and > 0) parts.Add($"walkthrough step {step}");
        return string.Join("\n", [$"[context] {string.Join(" · ", parts)}", .. appLines.Where(line => !string.IsNullOrWhiteSpace(line))]);
    }
}
