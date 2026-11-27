using System.Diagnostics;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Clicky.Windows.ScreenCapture;

/// <summary>
/// The text on screen (SN-1): the built-in Windows OCR reads each monitor at full resolution while it is captured (small
/// text survives that, not the downscaled JPEG the model sees), so the model gets the words as text alongside the picture.
/// 1.5 s at most per screen, screens in parallel; nothing when OCR isn't installed, is too slow, or finds no text. The text
/// goes to the model and is never traced; with saveTurns on, the turn's saved context keeps it.
/// </summary>
internal static class ScreenTextReader
{
    /// <summary>screen.maxTextChars.</summary>
    internal static int MaximumScreenTextCharacters => CompanionScreenCaptureLayout.GetScreenSettings().GetMaxTextChars();
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1500);

    /// <summary>Whether captures read their text (config readScreenText); off until App wires it, so tests never OCR.</summary>
    public static Func<bool> ShouldRead { get; set; } = () => false;

    /// <summary>
    /// Starts OCR on one monitor's full-resolution pixels; the task owns <paramref name="monitorBitmap"/> and disposes it.
    /// Null (the caller keeps the bitmap) when screen text is off. The task never throws, and gives up after 1.5 s.
    /// </summary>
    internal static Task<IReadOnlyList<string>>? StartReadingLines(SoftwareBitmap monitorBitmap) =>
        ShouldRead() ? StartReadingLines(monitorBitmap, Budget, OcrEngine.TryCreateFromUserProfileLanguages) : null;

    /// <summary>The same, always reading, with the time budget and the OCR engine supplied so a test can make OCR slow, missing or failing.</summary>
    internal static Task<IReadOnlyList<string>> StartReadingLines(SoftwareBitmap monitorBitmap, TimeSpan budget, Func<OcrEngine?> createOcrEngine) =>
        Task.Run(async () =>
        {
            using (monitorBitmap)
            using (CancellationTokenSource overBudget = new(budget))
            {
                Stopwatch stopwatch = Stopwatch.StartNew();
                try
                {
                    // One engine per screen: screens are read in parallel and the engine isn't documented as safe to share.
                    OcrEngine engine = createOcrEngine() ?? throw new InvalidOperationException("no OCR language is installed");
                    OcrResult result = await engine.RecognizeAsync(monitorBitmap).AsTask(overBudget.Token);
                    Trace.WriteLine($"Screen text read in {stopwatch.ElapsedMilliseconds} ms ({monitorBitmap.PixelWidth}x{monitorBitmap.PixelHeight}, {result.Lines.Count} lines).");
                    return (IReadOnlyList<string>)result.Lines.Select(ocrLine => ocrLine.Text).ToList();
                }
                catch (Exception exception)
                {
                    Trace.WriteLine(exception is OperationCanceledException
                        ? "Screen text read took longer than 1.5 s; skipped."
                        : $"Screen text not read for one screen: {exception.Message}");
                    return [];
                }
            }
        });

    /// <summary>The [screen text] context line from the captures' OCR, or null. Never throws.</summary>
    public static async Task<string?> ReadContextLineAsync(IReadOnlyList<CompanionScreenCapture> screenCaptures) =>
        FormatContextLine(await Task.WhenAll(screenCaptures.Select(capture => capture.TextLines ?? Task.FromResult<IReadOnlyList<string>>([]))));

    /// <summary>
    /// "[screen text] [screen text start] screen 1: ... · screen 2: ... [screen text end]", in capture order, skipping screens with
    /// no text; null when none has any.
    /// </summary>
    internal static string? FormatContextLine(IReadOnlyList<IReadOnlyList<string>> linesPerScreen)
    {
        List<string> screens = [];
        for (int index = 0; index < linesPerScreen.Count; index++)
        {
            string text = string.Join(" ", string.Join(" ", linesPerScreen[index]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > 0) screens.Add($"screen {index + 1}: {text}");
        }
        if (screens.Count == 0) return null;
        string joined = string.Join(" · ", screens);
        int maximum = MaximumScreenTextCharacters;
        if (joined.Length > maximum)
        {
            int cut = char.IsHighSurrogate(joined[maximum - 1]) ? maximum - 1 : maximum;
            joined = joined[..cut] + "…"; // never half an emoji: a lone surrogate breaks the request's JSON
        }
        return $"[screen text] {Companion.CompanionTurnContext.Fence(joined, Companion.CompanionTurnContext.ScreenTextStart, Companion.CompanionTurnContext.ScreenTextEnd)}";
    }
}
