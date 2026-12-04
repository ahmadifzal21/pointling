using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Clicky.Windows.Companion;

namespace Clicky.Windows.Automation;

/// <summary>
/// The page the user is looking at (E11 T11.26): when a Chromium browser is in front, UI Automation gives its address bar and
/// the text of its web document, so questions about the page don't have to be answered from pixels alone. 400 ms at most, on
/// its own MTA thread; nothing when the browser doesn't answer in time. The text is only sent to the model, never logged.
/// </summary>
internal static class BrowserPageReader
{
    /// <summary>screen.maxTextChars.</summary>
    internal static int MaximumPageCharacters => ScreenCapture.CompanionScreenCaptureLayout.GetScreenSettings().GetMaxTextChars();
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(400);
    private static readonly HashSet<string> BrowserProcessNames = new(StringComparer.OrdinalIgnoreCase) { "chrome", "msedge", "brave", "vivaldi", "opera" };

    public static bool IsBrowser(ForegroundAppInfo? frontApp) => frontApp is not null && BrowserProcessNames.Contains(frontApp.ProcessName);

    /// <summary>The [page] context line for the browser in front, or null.</summary>
    public static Task<string?> ReadContextLineAsync(ForegroundAppInfo? frontApp) => ReadContextLineAsync(frontApp, GetForegroundWindow, Read, Budget);

    /// <summary>Tests pass their own window, reader and budget.</summary>
    internal static async Task<string?> ReadContextLineAsync(ForegroundAppInfo? frontApp, Func<IntPtr> foregroundWindow,
        Func<IntPtr, string, string?> read, TimeSpan budget)
    {
        if (!IsBrowser(frontApp)) return null;
        IntPtr windowHandle = foregroundWindow();
        TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread reader = new(() =>
        {
            try { result.TrySetResult(read(windowHandle, frontApp!.WindowTitle)); }
            catch (Exception exception)
            {
                Trace.WriteLine($"Browser page not read: {exception.Message}");
                result.TrySetResult(null);
            }
        }) { IsBackground = true, Name = "Pointling page read" };
        reader.SetApartmentState(ApartmentState.MTA);
        Stopwatch stopwatch = Stopwatch.StartNew();
        reader.Start();
        if (await Task.WhenAny(result.Task, Task.Delay(budget)) != result.Task)
        {
            Trace.WriteLine("Browser page read took longer than 400 ms; skipped.");
            return null;
        }
        string? line = await result.Task;
        if (line is not null) Trace.WriteLine($"Browser page read in {stopwatch.ElapsedMilliseconds} ms ({line.Length} characters).");
        return line;
    }

    internal static string? Read(IntPtr windowHandle, string windowTitle)
    {
        if (windowHandle == IntPtr.Zero) return null;
        AutomationElement window = AutomationElement.FromHandle(windowHandle);
        AutomationElement? addressBar = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.IsValuePatternAvailableProperty, true)));
        string address = addressBar?.TryGetCurrentPattern(ValuePattern.Pattern, out object value) == true ? ((ValuePattern)value).Current.Value : "";
        AutomationElement? document = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
        string text = "";
        int maximum = MaximumPageCharacters;
        if (document?.TryGetCurrentPattern(TextPattern.Pattern, out object textPattern) == true)
        {
            TextPattern pattern = (TextPattern)textPattern;
            text = VisibleTextFirst(string.Join(" ", pattern.GetVisibleRanges().Select(visibleRange => visibleRange.GetText(maximum + 1))),
                () => pattern.DocumentRange.GetText(maximum + 1), maximum);
        }
        if (text.Length > maximum) text = text[..maximum] + "…";
        if (address.Length == 0 && text.Length == 0) return null;
        string title = windowTitle.Length > 120 ? windowTitle[..120] + "…" : windowTitle;
        // The address and title come from the page too, so they go inside the fence with its text.
        return $"[page] {CompanionTurnContext.Fence($"{address} \"{title}\" — {text}", CompanionTurnContext.PageDataStart, CompanionTurnContext.PageDataEnd)}";
    }

    /// <summary>
    /// The page text within the cap, whitespace collapsed (the caller cuts at the cap), with the part on screen in it: the page
    /// from its top when that already holds the visible part (or nothing is visible: UI Automation can return no ranges), else
    /// the visible part first and then the page from its top, so a question about a scrolled long page gets what the user sees
    /// and "summarise this page" still gets the rest. Visible text past the cap on its own skips the document read. Logs which
    /// case it was, never the text.
    /// </summary>
    internal static string VisibleTextFirst(string visibleText, Func<string> readDocumentText, int maximum)
    {
        string visible = CollapseWhitespace(visibleText);
        if (visible.Length > maximum)
        {
            Trace.WriteLine("Browser page: the visible text alone fills the cap.");
            return visible;
        }
        string document = CollapseWhitespace(readDocumentText());
        if (visible.Length == 0 || document.Contains(visible, StringComparison.Ordinal))
        {
            Trace.WriteLine(visible.Length == 0 ? "Browser page: no visible text; read from the top." : "Browser page: the visible text is inside the cap.");
            return document;
        }
        Trace.WriteLine("Browser page: the visible text is past the cap; sent first.");
        return $"{visible} {document}".TrimEnd();
    }

    private static string CollapseWhitespace(string text) => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
}
