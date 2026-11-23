using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Clicky.Windows.ScreenCapture;

/// <summary>
/// The text on screen (SN-1): the built-in Windows OCR reads each screenshot the turn already has, so the model gets the
/// words as text alongside the picture. 1.5 s at most for all screens, read in parallel; nothing when OCR isn't installed,
/// is too slow, or finds no text. The text is only sent to the model, never logged.
/// </summary>
internal static class ScreenTextReader
{
    internal const int MaximumScreenTextCharacters = 4000;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(1500);

    /// <summary>The [screen text] context line for these captures, or null. Never throws.</summary>
    public static async Task<string?> ReadContextLineAsync(IReadOnlyList<CompanionScreenCapture> screenCaptures)
    {
        if (screenCaptures.Count == 0) return null;
        Stopwatch stopwatch = Stopwatch.StartNew();
        // Task.Run keeps the WinRT decode and OCR continuations off the caller's dispatcher.
        Task<string?> read = Task.Run(async () =>
        {
            try
            {
                if (OcrEngine.TryCreateFromUserProfileLanguages() is null) return null; // no OCR language installed
                IReadOnlyList<string>[] linesPerScreen = await Task.WhenAll(screenCaptures.Select(capture => ReadLinesAsync(capture.JpegImageBytes)));
                return FormatContextLine(linesPerScreen);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"Screen text not read: {exception.Message}");
                return null;
            }
        });
        if (await Task.WhenAny(read, Task.Delay(Budget)) != read)
        {
            Trace.WriteLine("Screen text read took longer than 1.5 s; skipped.");
            return null;
        }
        string? line = await read;
        if (line is not null) Trace.WriteLine($"Screen text read in {stopwatch.ElapsedMilliseconds} ms ({line.Length} characters).");
        return line;
    }

    private static async Task<IReadOnlyList<string>> ReadLinesAsync(byte[] jpegImageBytes)
    {
        // One bad screen (empty or undecodable JPEG) counts as no text, so the other screens are still read.
        if (jpegImageBytes.Length == 0) return [];
        try { return await RecognizeLinesAsync(jpegImageBytes); }
        catch (Exception exception)
        {
            Trace.WriteLine($"Screen text not read for one screen: {exception.Message}");
            return [];
        }
    }

    private static async Task<IReadOnlyList<string>> RecognizeLinesAsync(byte[] jpegImageBytes)
    {
        using InMemoryRandomAccessStream stream = new();
        await stream.WriteAsync(jpegImageBytes.AsBuffer());
        stream.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
        using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        // One engine per screen: screens are read in parallel and the engine isn't documented as safe to share.
        OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new InvalidOperationException("OCR is unavailable.");
        OcrResult result = await engine.RecognizeAsync(bitmap);
        return result.Lines.Select(ocrLine => ocrLine.Text).ToList();
    }

    /// <summary>"[screen text] screen 1: ... · screen 2: ...", in capture order, skipping screens with no text; null when none has any.</summary>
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
        if (joined.Length > MaximumScreenTextCharacters) joined = joined[..MaximumScreenTextCharacters] + "…";
        return $"[screen text] {joined}";
    }
}
