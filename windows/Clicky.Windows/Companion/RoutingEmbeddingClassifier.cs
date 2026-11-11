using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Companion;

/// <summary>
/// The app's embedding classifier for routing (11 Nov routing bench: with the keyword rule first, 9.3 % of unseen complex
/// questions went to the fast backend, against 22 % with the word count). It learns from the "tune" questions of
/// windows/bench/routing/questions.jsonl, the same 40 the bench scored it with. MiniLM (23 MB) is downloaded on first use,
/// only when routing is on, into %LOCALAPPDATA%\Clicky\models, from a pinned revision with checked hashes.
/// </summary>
internal static class RoutingEmbeddingClassifier
{
    private const string ModelRevisionUrl = "https://huggingface.co/Xenova/all-MiniLM-L6-v2/resolve/751bff37182d3f1213fa05d7196b954e230abad9/";

    // shortcut: a failed download or load isn't retried until Clicky restarts; the word count routes meanwhile.
    private static readonly Lazy<Task<QuestionEmbeddingClassifier?>> Loading = new(() => Task.Run(LoadAsync));

    /// <summary>The classifier once it has loaded, else null; the first call starts the download and load in the background.</summary>
    public static QuestionEmbeddingClassifier? GetOrStartLoading() =>
        Loading.Value.IsCompletedSuccessfully ? Loading.Value.Result : null;

    private static async Task<QuestionEmbeddingClassifier?> LoadAsync()
    {
        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            string modelFile = await EnsureDownloadedAsync("onnx/model_quantized.onnx", MiniLmSentenceEmbedder.ModelFileName,
                "afdb6f1a0e45b715d0bb9b11772f032c399babd23bfc31fed1c170afc848bdb1");
            string vocabFile = await EnsureDownloadedAsync("vocab.txt", MiniLmSentenceEmbedder.VocabFileName,
                "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3");
            MiniLmSentenceEmbedder embedder = MiniLmSentenceEmbedder.Load(modelFile, vocabFile); // Kept for the app's lifetime.
            List<(string Question, bool IsComplex)> examples = ReadExamples();
            QuestionEmbeddingClassifier classifier = new(embedder.Embed, examples);
            Console.WriteLine($"Routing classifier ready: {examples.Count} examples, {stopwatch.ElapsedMilliseconds} ms");
            return classifier;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"Routing classifier unavailable, routing by word count: {exception.Message}");
            return null;
        }
    }

    private static async Task<string> EnsureDownloadedAsync(string remotePath, string fileName, string sha256)
    {
        string filePath = Path.Combine(ModelFileDownload.ModelsFolderPath, fileName);
        if (!File.Exists(filePath))
            await ModelFileDownload.DownloadAsync(ModelRevisionUrl + remotePath, filePath, $"the routing model file {fileName}",
                _ => { }, ModelFileDownload.SharedModelDownloadHttpClient, CancellationToken.None);
        await using FileStream file = File.OpenRead(filePath);
        string actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
        if (actualSha256 == sha256) return filePath;
        file.Close();
        File.Delete(filePath); // A wrong or corrupt file is downloaded again on the next start.
        throw new InvalidDataException($"{fileName} doesn't match its expected hash.");
    }

    private static List<(string Question, bool IsComplex)> ReadExamples()
    {
        using Stream stream = typeof(RoutingEmbeddingClassifier).Assembly.GetManifestResourceStream("Clicky.Routing.questions.jsonl")
            ?? throw new InvalidOperationException("The routing questions resource is missing from the build.");
        using StreamReader reader = new(stream);
        List<(string Question, bool IsComplex)> examples = [];
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using JsonDocument entry = JsonDocument.Parse(line);
            if (entry.RootElement.GetProperty("split").GetString() != "tune") continue;
            examples.Add((entry.RootElement.GetProperty("question").GetString()!, entry.RootElement.GetProperty("label").GetString() == "complex"));
        }
        return examples;
    }
}
