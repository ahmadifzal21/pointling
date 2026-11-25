using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
    private static Lazy<Task<QuestionEmbeddingClassifier?>>? loading;

    /// <summary>The classifier once it has loaded, else null; the first call starts the download and load in the background.</summary>
    [ExcludeFromCodeCoverage(Justification = "Starts the real MiniLM download and load; CompletedClassifierOrNull and LoadAsync hold the logic.")]
    public static QuestionEmbeddingClassifier? GetOrStartLoading() => CompletedClassifierOrNull(
        // Racing first calls may each make a Lazy, but only the one kept is ever started.
        LazyInitializer.EnsureInitialized(ref loading, [ExcludeFromCodeCoverage] () => new([ExcludeFromCodeCoverage] () => Task.Run([ExcludeFromCodeCoverage] () => LoadAsync(DownloadAndLoadMiniLmAsync)))).Value);

    internal static QuestionEmbeddingClassifier? CompletedClassifierOrNull(Task<QuestionEmbeddingClassifier?> loading) =>
        loading.IsCompletedSuccessfully ? loading.Result : null;

    /// <summary>Tests pass a fake embedder; the app passes one that downloads and loads MiniLM.</summary>
    internal static async Task<QuestionEmbeddingClassifier?> LoadAsync(Func<Task<Func<string, float[]>>> downloadAndLoadEmbedder)
    {
        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            Func<string, float[]> embed = await downloadAndLoadEmbedder();
            List<(string Question, bool IsComplex)> examples = ReadExamples(
                typeof(RoutingEmbeddingClassifier).Assembly.GetManifestResourceStream("Clicky.Routing.questions.jsonl"));
            QuestionEmbeddingClassifier classifier = new(embed, examples);
            Console.WriteLine($"Routing classifier ready: {examples.Count} examples, {stopwatch.ElapsedMilliseconds} ms");
            return classifier;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"Routing classifier unavailable, routing by word count: {exception.Message}");
            return null;
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Downloads (on first use) and loads the real 23 MB MiniLM model; tests pass LoadAsync a fake embedder.")]
    private static async Task<Func<string, float[]>> DownloadAndLoadMiniLmAsync()
    {
        static Task DownloadAsync(string url, string filePath, string description) => ModelFileDownload.DownloadAsync(url, filePath,
            description, _ => { }, ModelFileDownload.SharedModelDownloadHttpClient, CancellationToken.None);
        string modelFile = await EnsureDownloadedAsync(ModelFileDownload.ModelsFolderPath, "onnx/model_quantized.onnx",
            MiniLmSentenceEmbedder.ModelFileName, "afdb6f1a0e45b715d0bb9b11772f032c399babd23bfc31fed1c170afc848bdb1", DownloadAsync);
        string vocabFile = await EnsureDownloadedAsync(ModelFileDownload.ModelsFolderPath, "vocab.txt", MiniLmSentenceEmbedder.VocabFileName,
            "07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3", DownloadAsync);
        return MiniLmSentenceEmbedder.Load(modelFile, vocabFile).Embed; // Kept for the app's lifetime.
    }

    /// <summary>The file in <paramref name="modelsFolderPath"/>, downloaded first when missing; one that fails its hash is deleted.</summary>
    internal static async Task<string> EnsureDownloadedAsync(string modelsFolderPath, string remotePath, string fileName, string sha256,
        Func<string, string, string, Task> downloadAsync)
    {
        string filePath = Path.Combine(modelsFolderPath, fileName);
        if (!File.Exists(filePath))
            await downloadAsync(ModelRevisionUrl + remotePath, filePath, $"the routing model file {fileName}");
        await using FileStream file = File.OpenRead(filePath);
        string actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
        if (actualSha256 == sha256) return filePath;
        file.Close();
        File.Delete(filePath); // A wrong or corrupt file is downloaded again on the next start.
        throw new InvalidDataException($"{fileName} doesn't match its expected hash.");
    }

    /// <summary>The "tune" questions of the routing bench's questions.jsonl, embedded in the build.</summary>
    internal static List<(string Question, bool IsComplex)> ReadExamples(Stream? questionsResource)
    {
        using Stream stream = questionsResource ?? throw new InvalidOperationException("The routing questions resource is missing from the build.");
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
