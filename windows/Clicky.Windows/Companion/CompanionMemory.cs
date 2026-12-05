using System.Diagnostics;
using System.IO;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Companion;

/// <summary>
/// Facts the model chose to remember about the user (E11 T11.24): one per line in memory.md next to clicky.config.json, so
/// the user can read and edit them. Every turn's context carries them as a [memory] line, capped at about 2k tokens (the
/// newest facts win). <c>remember("…")</c> adds one (exact repeats are skipped); <c>forget("…")</c> removes every fact
/// containing those words.
/// </summary>
internal sealed class CompanionMemory(string memoryFilePath)
{
    internal const int MaximumContextCharacters = 8000;
    private const int MaximumFactCharacters = 300;
    private readonly object fileGate = new();

    /// <summary>memory.md in the same folder as the config file, so a test run's copy keeps its own memory too.</summary>
    public static string PathNextTo(string configurationFilePath) =>
        Path.Combine(Path.GetDirectoryName(configurationFilePath) ?? ".", "memory.md");

    public IReadOnlyList<string> Facts => TryReadFacts(out IReadOnlyList<string> facts) ? facts : [];

    /// <summary>False when the file is there but can't be read: then nothing may be saved over it, or every fact would be lost.</summary>
    private bool TryReadFacts(out IReadOnlyList<string> facts)
    {
        lock (fileGate)
        {
            try
            {
                facts = File.Exists(memoryFilePath)
                    // Any line but a # heading is a fact, dash or not: the user may type one by hand, and Save rewrites the file.
                    ? File.ReadAllLines(memoryFilePath).Select(line => line.Trim()).Where(line => !line.StartsWith('#'))
                        .Select(line => line.StartsWith("- ") ? line[2..].Trim() : line).Where(fact => fact.Length > 0).ToArray()
                    : [];
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Couldn't read the memory file: {exception.Message}");
                facts = [];
                return false;
            }
        }
    }

    public void Remember(string fact)
    {
        // Every later turn carries the facts, so one can't hold a data marker or start like an app line ("[jobs] …").
        fact = CompanionTurnContext.WithoutDataMarkers(fact.ReplaceLineEndings(" ")).TrimStart('[', ' ').Trim();
        if (fact.Length == 0) return;
        if (fact.Length > MaximumFactCharacters) fact = fact[..MaximumFactCharacters];
        if (!TryReadFacts(out IReadOnlyList<string> readFacts)) return;
        List<string> facts = [.. readFacts];
        if (facts.Any(existing => existing.Equals(fact, StringComparison.OrdinalIgnoreCase))) return;
        facts.Add(fact);
        Save(facts);
        Trace.WriteLine(ClickyLogFile.LogText ? $"Remembered: {fact}" : $"Remembered a {fact.Length}-character fact.");
    }

    public void Forget(string words)
    {
        words = words.Trim();
        if (words.Length == 0 || !TryReadFacts(out IReadOnlyList<string> readFacts)) return;
        List<string> facts = [.. readFacts];
        int removed = facts.RemoveAll(fact => fact.Contains(words, StringComparison.OrdinalIgnoreCase));
        if (removed == 0) return;
        Save(facts);
        Trace.WriteLine($"Forgot {removed} fact(s){(ClickyLogFile.LogText ? $" containing \"{words}\"" : "")}.");
    }

    /// <summary>The [memory] context line, newest facts first to survive the cap; null with nothing remembered.</summary>
    public string? ContextLine()
    {
        IReadOnlyList<string> facts = Facts;
        if (facts.Count == 0) return null;
        List<string> kept = [];
        int length = 0;
        foreach (string fact in facts.Reverse())
        {
            if (length + fact.Length + 2 > MaximumContextCharacters) break;
            kept.Insert(0, fact);
            length += fact.Length + 2;
        }
        return "[memory] " + string.Join("; ", kept);
    }

    private void Save(IEnumerable<string> facts)
    {
        lock (fileGate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(memoryFilePath)!);
                File.WriteAllLines(memoryFilePath,
                    ["# What Pointling remembers about you. One fact per line; edit or delete freely.", .. facts.Select(fact => "- " + fact)]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"Couldn't save the memory file: {exception.Message}");
            }
        }
    }
}
