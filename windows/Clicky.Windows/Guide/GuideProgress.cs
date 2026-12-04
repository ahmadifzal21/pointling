using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky.Windows.Guide;

/// <summary>
/// What the guide remembers between launches, in guide.json beside clicky.config.json (not in the config itself: every config
/// property is a Settings row). A missing or unreadable file means a fresh start; a failed save is logged and forgotten.
/// </summary>
internal sealed class GuideProgress
{
    public const string FileName = "guide.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>The first-run launcher was shown and the user did something with it, so it never opens by itself again.</summary>
    public bool FirstRunOffered { get; set; }

    public List<GuideChapterId> ChaptersDone { get; set; } = [];

    public static string PathNextTo(string configurationFilePath) =>
        Path.Combine(Path.GetDirectoryName(configurationFilePath) ?? "", FileName);

    public static GuideProgress Load(string progressFilePath)
    {
        try
        {
            return JsonSerializer.Deserialize<GuideProgress>(File.ReadAllText(progressFilePath), JsonOptions) ?? new GuideProgress();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new GuideProgress();
        }
    }

    public void Save(string progressFilePath)
    {
        try
        {
            string temporaryFilePath = progressFilePath + ".tmp";
            File.WriteAllText(temporaryFilePath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temporaryFilePath, progressFilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Couldn't save the guide's progress: {exception.Message}");
        }
    }

    /// <summary>First launch: never offered, and no conversation yet (so people upgrading from an older Clicky never see it).</summary>
    public bool ShouldOfferFirstRun(bool isHistoryEmpty) => !FirstRunOffered && isHistoryEmpty;

    /// <summary>Where "Show me around…" opens: the first chapter after the launcher not finished yet, else Talk.</summary>
    public GuideChapterId ResumeChapter() =>
        Enum.GetValues<GuideChapterId>().Skip(1).Where(chapter => !ChaptersDone.Contains(chapter)).DefaultIfEmpty(GuideChapterId.Talk).First();

    /// <summary>Saves the runner's progress as it happens: finished chapters, and the launcher once the user leaves it.</summary>
    public void Track(GuideRunner runner, string progressFilePath)
    {
        runner.ChapterFinished += chapter =>
        {
            if (ChaptersDone.Contains(chapter)) return;
            ChaptersDone.Add(chapter);
            Save(progressFilePath);
        };
        runner.StepCompleted += (_, _) => MarkOffered(progressFilePath);
        runner.Closed += (_, _) => MarkOffered(progressFilePath);
    }

    private void MarkOffered(string progressFilePath)
    {
        if (FirstRunOffered) return;
        FirstRunOffered = true;
        Save(progressFilePath);
    }
}
