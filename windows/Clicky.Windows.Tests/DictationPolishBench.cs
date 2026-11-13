using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Clicky.Windows.Voice;
using Microsoft.AI.Foundry.Local;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// E12 T4, opt-in (CLICKY_DICTATION_BENCH=1): how well and how fast each local correction model cleans dictated phrases, with
/// the app's prompt and guard. Cases: windows/bench/dictation/phrases.jsonl ("heard" is what the live speech model writes:
/// mostly unpunctuated, per the 13 Nov probe). Models: CLICKY_DICTATION_BENCH_MODELS (Foundry aliases, comma-separated).
/// "Words right" compares words only; "exact" also needs the same punctuation and capitals. Writes
/// windows/bench/results/dictation-polish-*.md.
/// </summary>
public sealed partial class DictationPolishBench(ITestOutputHelper output)
{
    private sealed record PhraseCase(string Heard, string Expected);

    private static readonly string WindowsFolder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    [Fact]
    public async Task MeasureCorrectionModels()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_DICTATION_BENCH") != "1") return;
        List<PhraseCase> cases = [.. File.ReadAllLines(Path.Combine(WindowsFolder, "bench", "dictation", "phrases.jsonl"))
            .Where(line => line.Trim().Length > 0)
            .Select(line => JsonSerializer.Deserialize<PhraseCase>(line, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!)];
        string[] aliases = (Environment.GetEnvironmentVariable("CLICKY_DICTATION_BENCH_MODELS") ?? "qwen2.5-1.5b-gguf,qwen2.5-0.5b")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        StringBuilder setup = new();
        if (Environment.GetEnvironmentVariable("CLICKY_DICTATION_BENCH_EPS") is { Length: > 0 } executionProviders)
        {
            // Opt-in GPU test: Foundry downloads and registers the named execution providers (e.g. OpenVINOExecutionProvider).
            await FoundryLocalRuntime.CreateManagerOnceAsync();
            Stopwatch registration = Stopwatch.StartNew();
            await FoundryLocalManager.Instance.DownloadAndRegisterEpsAsync(executionProviders.Split(','), (name, percent) => { });
            setup.AppendLine($"Registered {executionProviders} in {registration.ElapsedMilliseconds} ms. Providers: " +
                string.Join(", ", FoundryLocalManager.Instance.DiscoverEps().Select(ep => $"{ep.Name}{(ep.IsRegistered ? " (registered)" : "")}")));
            setup.AppendLine();
            ICatalog catalog = await FoundryLocalManager.Instance.GetCatalogAsync();
            foreach (string alias in aliases)
                if (await catalog.GetModelAsync(alias) is { } model)
                    setup.AppendLine($"- {alias} variants: {string.Join(", ", model.Variants.Select(variant => variant.Id))}");
            setup.AppendLine();
        }

        StringBuilder summary = new();
        StringBuilder details = new();
        summary.AppendLine("| Model | Words right | Exact | Rejected by guard | Median ms | p95 ms |").AppendLine("|---|---|---|---|---|---|");
        AddRow("rules only", cases.Select(phraseCase => (phraseCase, DictationRuleCleanup.Clean(phraseCase.Heard), false, 0.0)).ToList());

        foreach (string alias in aliases)
        {
            using IDictationCorrector corrector = DictationCorrectors.Create(alias);
            TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            corrector.StatusChanged += status =>
            {
                output.WriteLine($"{alias}: {status}");
                if (status.EndsWith("ready.")) ready.TrySetResult();
                if (status.Contains("failed")) ready.TrySetException(new Exception(status));
            };
            corrector.Prepare();
            try { await ready.Task.WaitAsync(TimeSpan.FromMinutes(20)); }
            catch (Exception exception) { summary.AppendLine($"| {alias} | failed to load: {exception.Message} | | | | |"); continue; }

            List<(PhraseCase Case, string Result, bool Rejected, double Ms)> results = [];
            foreach (PhraseCase phraseCase in cases)
            {
                string phrase = DictationRuleCleanup.Clean(phraseCase.Heard);
                Stopwatch stopwatch = Stopwatch.StartNew();
                string modelOutput = await corrector.CorrectAsync(phrase, CancellationToken.None);
                double ms = stopwatch.Elapsed.TotalMilliseconds;
                string? accepted = DictationCorrectionGuard.Accept(phrase, modelOutput);
                results.Add((phraseCase, accepted ?? phrase, accepted is null, ms));
                details.AppendLine($"| {alias} | {phraseCase.Heard} | {OneLine(modelOutput)} | {(accepted is null ? "rejected" : "kept")} | {ms:0} |");
            }
            AddRow(corrector is FoundryDictationCorrector foundry ? $"{alias} ({foundry.LoadedModelId})" : $"{alias} (GGUF, LLamaSharp)", results);
            if (corrector is FoundryDictationCorrector loadedFoundryModel) await loadedFoundryModel.UnloadAsync(); // One model in memory at a time.
        }

        string report = $"# Dictation polish bench {DateTime.Now:yyyy-MM-dd HH:mm}\n\n{cases.Count} phrases. Guard-rejected phrases fall back to the rule-cleaned text.\n\n{setup}{summary}\n" +
                        $"## Model outputs\n\n| Model | Heard | Model said | Guard | ms |\n|---|---|---|---|---|\n{details}";
        string reportPath = Path.Combine(WindowsFolder, "bench", "results", $"dictation-polish-{DateTime.Now:yyyyMMdd-HHmm}.md");
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        await File.WriteAllTextAsync(reportPath, report);
        output.WriteLine(report);

        void AddRow(string name, List<(PhraseCase Case, string Result, bool Rejected, double Ms)> results)
        {
            int wordsRight = results.Count(result => Words(result.Result) == Words(result.Case.Expected));
            int exact = results.Count(result => result.Result.Trim() == result.Case.Expected);
            List<double> times = [.. results.Select(result => result.Ms).Order()];
            summary.AppendLine($"| {name} | {wordsRight}/{results.Count} | {exact}/{results.Count} | {results.Count(result => result.Rejected)} | " +
                               $"{times[times.Count / 2]:0} | {times[(int)Math.Ceiling(times.Count * 0.95) - 1]:0} |");
        }
    }

    private static string Words(string text) => string.Join(" ", WordRegex().Matches(text.ToLowerInvariant()).Select(match => match.Value));

    private static string OneLine(string text) => text.Replace("\n", "\\n").Replace("|", "/");

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex WordRegex();
}
