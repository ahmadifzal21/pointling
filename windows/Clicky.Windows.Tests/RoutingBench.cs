using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>
/// E12 T12.5 follow-up, opt-in (CLICKY_ROUTING_BENCH=1; no model calls): how often each routing variant sends questions to the
/// wrong backend. Cases: windows/bench/routing/questions.jsonl (questions written and labelled by Claude and Codex without
/// seeing the rule, ties broken by the user; the embedding classifier learns from "tune", "test" is the score), plus every
/// saved turn (debug.saveTurns) with a route-label.txt ("simple" or "complex") beside it. The embedding variants need the
/// MiniLM files in %LOCALAPPDATA%\Clicky\models and are skipped without them. Writes windows/bench/results/routing-*.md.
/// </summary>
public sealed class RoutingBench
{
    private sealed record RoutingCase(string Question, bool IsComplex, string Split, string Source);

    private static readonly string WindowsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    [Fact]
    public void MeasureRoutingOnUnseenQuestions()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_ROUTING_BENCH") is not { Length: > 0 }) return;
        List<RoutingCase> cases = [.. GeneratedCases(), .. SavedTurnCases()];
        Assert.NotEmpty(cases);

        List<(string Name, Func<string, (bool IsComplex, string Reason)> Route)> variants =
            [("keyword rule", question => QuestionComplexityRule.Classify(question))];
        string modelFile = Path.Combine(ModelFileDownload.ModelsFolderPath, MiniLmSentenceEmbedder.ModelFileName);
        string vocabFile = Path.Combine(ModelFileDownload.ModelsFolderPath, MiniLmSentenceEmbedder.VocabFileName);
        using MiniLmSentenceEmbedder? embedder = File.Exists(modelFile) && File.Exists(vocabFile) ? MiniLmSentenceEmbedder.Load(modelFile, vocabFile) : null;
        string timing = "MiniLM files not found: embedding variants skipped.";
        if (embedder is not null)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            QuestionEmbeddingClassifier classifier = new(embedder.Embed,
                cases.Where(routingCase => routingCase.Split == "tune").Select(routingCase => (routingCase.Question, routingCase.IsComplex)));
            double examplesMs = stopwatch.Elapsed.TotalMilliseconds;
            List<double> embedMs = cases.Select(routingCase =>
            {
                long start = Stopwatch.GetTimestamp();
                embedder.Embed(routingCase.Question);
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }).Order().ToList();
            timing = $"MiniLM (1 thread): {examplesMs:0} ms to embed the tune examples; per question median {embedMs[embedMs.Count / 2]:0.0} ms, " +
                     $"max {embedMs[^1]:0.0} ms. The tune split is the classifier's training data, so its row is in-sample.";
            variants.Add(("embedding only", question => classifier.Classify(question) is var (isComplex, score) ? (isComplex, $"{score:+0.000;-0.000}") : default));
            variants.Add(("keyword, else embedding", question => QuestionComplexityRule.Classify(question, classifier)));
        }

        StringBuilder report = new();
        report.AppendLine($"# Routing bench {DateTime.Now:yyyy-MM-dd HH:mm}").AppendLine();
        report.AppendLine("\"Hard sent fast\" = complex questions routed to the fast backend. " + timing).AppendLine();
        report.AppendLine("| Variant | Split | Questions | Misrouted | Hard sent fast | Easy sent slow |");
        report.AppendLine("|---|---|---|---|---|---|");
        StringBuilder misroutes = new();
        foreach ((string name, Func<string, (bool IsComplex, string Reason)> route) in variants)
        foreach (IGrouping<string, RoutingCase> split in cases.GroupBy(routingCase => routingCase.Split).OrderBy(split => split.Key))
        {
            int complexCount = split.Count(routingCase => routingCase.IsComplex), simpleCount = split.Count() - complexCount;
            int hardSentFast = 0, easySentSlow = 0;
            misroutes.AppendLine($"## Misrouted: {name}, {split.Key}").AppendLine();
            foreach (RoutingCase routingCase in split)
            {
                (bool isComplex, string reason) = route(routingCase.Question);
                if (isComplex == routingCase.IsComplex) continue;
                if (routingCase.IsComplex) hardSentFast++; else easySentSlow++;
                misroutes.AppendLine($"- {(routingCase.IsComplex ? "complex -> fast" : "simple -> slow")} ({reason}): {routingCase.Question}");
            }
            misroutes.AppendLine();
            report.AppendLine($"| {name} | {split.Key} | {split.Count()} | {hardSentFast + easySentSlow} ({Percent(hardSentFast + easySentSlow, split.Count())}) | " +
                              $"{hardSentFast}/{complexCount} ({Percent(hardSentFast, complexCount)}) | {easySentSlow}/{simpleCount} ({Percent(easySentSlow, simpleCount)}) |");
        }
        report.AppendLine().Append(misroutes);

        string resultsFolder = Path.Combine(WindowsFolder, "bench", "results");
        Directory.CreateDirectory(resultsFolder);
        string resultsFile = Path.Combine(resultsFolder, $"routing-{DateTime.Now:yyyyMMdd-HHmm}.md");
        File.WriteAllText(resultsFile, report.ToString());
        Console.WriteLine(report);
        Console.WriteLine($"Bench results: {resultsFile}");
    }

    private static string Percent(int part, int whole) => whole == 0 ? "-" : $"{100.0 * part / whole:0.#} %";

    private static IEnumerable<RoutingCase> GeneratedCases()
    {
        foreach (string line in File.ReadLines(Path.Combine(WindowsFolder, "bench", "routing", "questions.jsonl")))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument entry = JsonDocument.Parse(line);
            JsonElement root = entry.RootElement;
            yield return new RoutingCase(root.GetProperty("question").GetString()!, root.GetProperty("label").GetString() == "complex",
                root.GetProperty("split").GetString()!, root.GetProperty("source").GetString()!);
        }
    }

    /// <summary>A saved turn's question is the last line of request.txt (the user's words; an app fact, if any, comes before).</summary>
    private static IEnumerable<RoutingCase> SavedTurnCases()
    {
        if (!Directory.Exists(TurnRecorder.TurnsFolder)) yield break;
        foreach (string labelFile in Directory.EnumerateFiles(TurnRecorder.TurnsFolder, "route-label.txt", SearchOption.AllDirectories))
        {
            string folder = Path.GetDirectoryName(labelFile)!;
            string requestFile = Path.Combine(folder, "request.txt");
            string label = File.ReadAllText(labelFile).Trim().ToLowerInvariant();
            if (!File.Exists(requestFile) || label is not ("simple" or "complex")) continue;
            string? question = File.ReadLines(requestFile).LastOrDefault(line => line.Trim().Length > 0);
            if (question is not null) yield return new RoutingCase(question.Trim(), label == "complex", "real", $"turn/{Path.GetFileName(folder)}");
        }
    }
}
