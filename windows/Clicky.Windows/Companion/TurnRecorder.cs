using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using Clicky.Windows.AI;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Companion;

/// <summary>
/// debug.saveTurns (E11 T11.28): each turn as the model saw it — the screenshots actually sent (highlight painted in), the
/// context, the prompt, the raw reply and the timing line — in %LOCALAPPDATA%\Clicky\turns\&lt;time&gt;-&lt;turn&gt;\. A turn worth
/// keeping becomes a bench case by adding an expect.json (pointing bench) or route-label.txt (routing bench) beside it. Off by
/// default: screenshots are private. Other turns are deleted after <see cref="SavedTurnLifetime"/>, and beyond the newest
/// <see cref="MaximumSavedTurns"/>.
/// </summary>
/// <summary>
/// Whether this turn is saved: saveTurns is on and saveTurnsUntil hasn't passed. saveTurns without an end date saves nothing,
/// and says why once in the log.
/// </summary>
internal sealed class TurnSavingSwitch(Func<ClickyConfiguration> getConfiguration, TimeProvider timeProvider, Action<string> log)
{
    private bool hasLoggedMissingEndDate;

    public bool ShouldSave()
    {
        ClickyConfiguration configuration = getConfiguration();
        if (!configuration.SaveTurns) return false;
        if (configuration.SaveTurnsUntil is not { } saveTurnsUntil)
        {
            if (!hasLoggedMissingEndDate) log("saveTurns needs saveTurnsUntil: no turn is saved without an end date.");
            hasLoggedMissingEndDate = true;
            return false;
        }
        return timeProvider.GetLocalNow().DateTime < saveTurnsUntil;
    }
}

internal static class TurnRecorder
{
    public static string TurnsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky", "turns");

    [ExcludeFromCodeCoverage(Justification = "Writes into the user's real %LOCALAPPDATA%\\Clicky\\turns; tests save through the overload below.")]
    public static void Save(int turnId, CompanionChatRequest request, string replyText, string backend, string timingLine) =>
        Save(TurnsFolder, turnId, request, replyText, backend, timingLine);

    /// <summary>Tests save into a temporary folder instead of %LOCALAPPDATA%.</summary>
    internal static void Save(string turnsFolder, int turnId, CompanionChatRequest request, string replyText, string backend, string timingLine)
    {
        try
        {
            string folder = Path.Combine(turnsFolder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{turnId}");
            Directory.CreateDirectory(folder);
            StringBuilder requestText = new();
            requestText.AppendLine(request.TurnContext ?? "");
            for (int index = 0; index < request.LabeledScreenshotImages.Count; index++)
            {
                LabeledScreenshotImage screenshot = request.LabeledScreenshotImages[index];
                File.WriteAllBytes(Path.Combine(folder, $"screen-{index + 1}.jpg"), screenshot.JpegImageBytes);
                requestText.AppendLine($"screen-{index + 1}.jpg: {screenshot.ImageLabel}");
            }
            requestText.AppendLine().AppendLine(request.UserPrompt);
            File.WriteAllText(Path.Combine(folder, "request.txt"), requestText.ToString());
            File.WriteAllText(Path.Combine(folder, "reply.txt"), $"{backend}\n\n{replyText}");
            File.WriteAllText(Path.Combine(folder, "timing.txt"), timingLine);
            Trace.WriteLine($"Turn saved to {folder}.");
            Prune(turnsFolder, DateTime.Now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't save the turn: {exception.Message}");
        }
    }

    public const int MaximumSavedTurns = 200;
    public static readonly TimeSpan SavedTurnLifetime = TimeSpan.FromDays(14);

    /// <summary>Files that make a saved turn a bench case: the owner labelled it, so it is never deleted.</summary>
    private static readonly string[] BenchCaseFileNames = ["expect.json", "route-label.txt"];

    [ExcludeFromCodeCoverage(Justification = "Deletes from the user's real %LOCALAPPDATA%\\Clicky\\turns; tests prune through the overload below.")]
    public static void Prune() => Prune(TurnsFolder, DateTime.Now);

    /// <summary>
    /// Deletes saved turns older than <see cref="SavedTurnLifetime"/>, then the oldest beyond <see cref="MaximumSavedTurns"/>.
    /// Bench cases, and folders whose name isn't a saved turn's, are left alone. Runs at start-up and after each save.
    /// </summary>
    internal static void Prune(string turnsFolder, DateTime now)
    {
        if (!Directory.Exists(turnsFolder)) return;
        List<(string Folder, DateTime SavedAt)> unlabelledTurns = [];
        foreach (string folder in Directory.EnumerateDirectories(turnsFolder))
        {
            if (SavedAt(Path.GetFileName(folder)) is not { } savedAt) continue;
            if (BenchCaseFileNames.Any(fileName => File.Exists(Path.Combine(folder, fileName)))) continue;
            unlabelledTurns.Add((folder, savedAt));
        }
        string[] foldersToDelete = unlabelledTurns.OrderByDescending(turn => turn.SavedAt)
            .Where((turn, newestFirstIndex) => newestFirstIndex >= MaximumSavedTurns || now - turn.SavedAt > SavedTurnLifetime)
            .Select(turn => turn.Folder).ToArray();
        int deletedCount = 0;
        foreach (string folder in foldersToDelete)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                deletedCount++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Couldn't delete the saved turn {Path.GetFileName(folder)}: {exception.Message}");
            }
        }
        if (deletedCount > 0) Trace.WriteLine($"Saved turns: deleted {deletedCount} older than {SavedTurnLifetime.TotalDays:0} days or beyond the newest {MaximumSavedTurns}.");
    }

    /// <summary>When a turn folder named &lt;yyyyMMdd-HHmmss&gt;-&lt;turn&gt; was saved; null for any other name.</summary>
    internal static DateTime? SavedAt(string folderName) =>
        folderName.Length > 16 && folderName[15] == '-'
            && DateTime.TryParseExact(folderName[..15], "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime savedAt)
            ? savedAt : null;
}
