using System.IO;
using System.Text.Json;

namespace Clicky.Windows.Guide;

/// <summary>
/// A local JSONL record of how people move through the guide, for testing only: it writes nothing unless the environment
/// variable CLICKY_GUIDE_EVENTS is 1, and it never sends anything anywhere. Only chapter and step ids, how a step was left and
/// times are written: never transcripts, keys or window titles.
/// </summary>
internal sealed class GuideEventLog
{
    public const string EnvironmentVariableName = "CLICKY_GUIDE_EVENTS";

    private readonly string eventsFilePath;
    private readonly Func<DateTimeOffset> clock;
    private bool hasFirstSuccess;

    public GuideEventLog(string eventsFilePath, Func<DateTimeOffset> clock)
    {
        this.eventsFilePath = eventsFilePath;
        this.clock = clock;
    }

    public static string DefaultFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky", "guide", "events.jsonl");

    /// <summary>A log when <paramref name="environmentValue"/> (CLICKY_GUIDE_EVENTS) is "1", else null: users are never recorded.</summary>
    public static GuideEventLog? CreateIfEnabled(string? environmentValue, string eventsFilePath, Func<DateTimeOffset> clock) =>
        environmentValue == "1" ? new GuideEventLog(eventsFilePath, clock) : null;

    public void Attach(GuideRunner runner)
    {
        runner.Shown += (chapter, trigger) => Write(new { @event = "guide_shown", chapter = Id(chapter), trigger = Id(trigger) });
        runner.StepViewed += (chapter, step) => Write(new { @event = "step_viewed", chapter = Id(chapter), step = step.Id });
        runner.StepCompleted += (step, method) =>
        {
            Write(new { @event = "step_completed", step = step.Id, method = Id(method) });
            if (method != GuideCompletionMethod.Action || hasFirstSuccess) return;
            hasFirstSuccess = true; // The first real use since Clicky started, rather than a click on Next.
            Write(new { @event = "first_success", step = step.Id });
        };
        runner.Closed += (step, dwell) => Write(new { @event = "step_closed", step = step.Id, dwellMs = (long)dwell.TotalMilliseconds });
    }

    private static string Id<TEnum>(TEnum value) where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private void Write(object payload)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(eventsFilePath)!);
            string line = JsonSerializer.Serialize(payload);
            // "at" first, so the file reads in time order at a glance.
            File.AppendAllText(eventsFilePath, $"{{\"at\":\"{clock():O}\",{line[1..]}{Environment.NewLine}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Couldn't write the guide event log: {exception.Message}");
        }
    }
}
