using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace Clicky.Windows.Voice;

/// <summary>
/// A GGUF model from Hugging Face as the dictation corrector, run in-process by LLamaSharp/llama.cpp (on the GPU through
/// Vulkan when there is one). The file downloads into Clicky's models folder on first use. The model gets Clicky's
/// instructions and examples through its own chat template.
/// </summary>
internal sealed class GgufDictationCorrector : IDictationCorrector
{
    internal sealed record GgufModel(string Repository, string Revision, string FileName, string Sha256);

    /// <summary>
    /// <c>dictation.polishModel</c> names this corrector runs (the "fast PC" choice): a Q4_K_M file from an ungated repository,
    /// pinned to a commit and checked against its SHA-256 (the Hugging Face LFS record, 13 Nov 2026) before llama.cpp parses it.
    /// </summary>
    private static readonly Dictionary<string, GgufModel> Models = new(StringComparer.OrdinalIgnoreCase)
    {
        ["qwen2.5-1.5b-gguf"] = new("Qwen/Qwen2.5-1.5B-Instruct-GGUF", "91cad51170dc346986eccefdc2dd33a9da36ead9", "qwen2.5-1.5b-instruct-q4_k_m.gguf",
            "6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e"), // Apache-2.0
    };

    public static bool IsGgufModel(string polishModel) => Models.ContainsKey(polishModel);

    private readonly GgufModel model;
    private readonly string? modelsFolderPath; // Null: Clicky's models folder.
    private readonly HttpClient modelDownloadHttpClient;
    private readonly Func<string, CancellationToken, Task<GgufInference>> loadInferenceAsync;
    private readonly CancellationTokenSource disposal = new();
    private readonly SemaphoreSlim oneAtATime = new(1, 1);
    private GgufInference? inference;
    private bool isLoaded;
    private int isLoadStarted;

    public GgufDictationCorrector(string polishModel)
        : this(polishModel, Models[polishModel], null, ModelFileDownload.SharedModelDownloadHttpClient, GgufInference.LoadAsync)
    {
    }

    /// <summary>Takes the model, folder, download client and loader so tests run without the network or llama.cpp.</summary>
    internal GgufDictationCorrector(string polishModel, GgufModel model, string? modelsFolderPath, HttpClient modelDownloadHttpClient,
        Func<string, CancellationToken, Task<GgufInference>> loadInferenceAsync)
    {
        Name = polishModel;
        this.model = model;
        this.modelsFolderPath = modelsFolderPath;
        this.modelDownloadHttpClient = modelDownloadHttpClient;
        this.loadInferenceAsync = loadInferenceAsync;
    }

    public event Action<string>? StatusChanged;

    public string Name { get; }

    public bool IsReady => isLoaded;

    public string ModelFilePath => Path.Combine(modelsFolderPath ?? ModelFileDownload.ModelsFolderPath, model.FileName);

    public void Prepare()
    {
        if (Interlocked.Exchange(ref isLoadStarted, 1) == 0) _ = LoadAsync(disposal.Token);
    }

    public async Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken)
    {
        if (inference is not { } loadedInference || !isLoaded) throw new InvalidOperationException("The correction model isn't loaded.");
        await oneAtATime.WaitAsync(cancellationToken);
        try
        {
            StringBuilder reply = new();
            await foreach (string piece in loadedInference.InferAsync(Prompt(loadedInference, phrase), cancellationToken)) reply.Append(piece);
            return reply.Replace("<|im_end|>", "").Replace("<end_of_turn>", "").ToString();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    private static string Prompt(GgufInference loadedInference, string phrase)
    {
        List<(string Role, string Text)> messages = [("system", DictationPrompt.Instructions)];
        foreach ((string heard, string cleaned) in DictationPrompt.Examples)
        {
            messages.Add(("user", heard));
            messages.Add(("assistant", cleaned));
        }
        messages.Add(("user", phrase));
        return loadedInference.ApplyChatTemplate(messages);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(ModelFilePath))
            {
                await ModelFileDownload.DownloadAsync($"https://huggingface.co/{model.Repository}/resolve/{model.Revision}/{model.FileName}", ModelFilePath,
                    $"the dictation correction model {Name}", percent => StatusChanged?.Invoke($"Downloading correction model: {percent}%"),
                    modelDownloadHttpClient, cancellationToken);
            }
            StatusChanged?.Invoke("Loading correction model...");
            // Checked on every load, like Kokoro v1.1: llama.cpp parses the file natively, so only the expected bytes go in.
            string actualSha256;
            await using (FileStream file = File.OpenRead(ModelFilePath))
                actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
            if (actualSha256 != model.Sha256)
            {
                File.Delete(ModelFilePath); // A wrong or corrupt file is downloaded again on the next attempt.
                throw new InvalidDataException($"{model.FileName} doesn't match its expected hash.");
            }
            inference = await loadInferenceAsync(ModelFilePath, cancellationToken);
            isLoaded = true;
            await CorrectAsync("uh hello there", cancellationToken); // Pays first-run setup (GPU shaders) now.
            StatusChanged?.Invoke("Correction model ready.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            isLoaded = false;
            Interlocked.Exchange(ref isLoadStarted, 0); // The next Prepare retries.
            Console.WriteLine($"Dictation correction model failed to load: {exception}");
            StatusChanged?.Invoke($"Correction model failed to load ({exception.Message}); dictation uses rules only.");
        }
    }

    public void Dispose()
    {
        disposal.Cancel();
        isLoaded = false;
        if (oneAtATime.Wait(0)) inference?.Release(); // Mid-correction, the weights are left to Clicky's exit instead.
    }
}

/// <summary>The loaded GGUF model, reduced to what the corrector needs, so tests can stand in a fake.</summary>
/// <param name="InferAsync">A prompt -> the reply's pieces (greedy, up to the chat templates' end-of-turn markers).</param>
/// <param name="ApplyChatTemplate">(role, text) messages -> the prompt in the model's own chat template, ending on the assistant's turn.</param>
internal sealed record GgufInference(Func<string, CancellationToken, IAsyncEnumerable<string>> InferAsync,
    Func<IReadOnlyList<(string Role, string Text)>, string> ApplyChatTemplate, Action Release)
{
    [ExcludeFromCodeCoverage(Justification = "Loads llama.cpp and a real GGUF model file; tests stand in a fake GgufInference.")]
    public static async Task<GgufInference> LoadAsync(string modelFilePath, CancellationToken cancellationToken)
    {
        QuietNativeLogs();
        ModelParams modelParameters = new(modelFilePath) { ContextSize = 1024, GpuLayerCount = 99 };
        LLamaWeights weights = await LLamaWeights.LoadFromFileAsync(modelParameters, cancellationToken);
        return new GgufInference([ExcludeFromCodeCoverage] (prompt, inferenceCancellationToken) =>
        {
            // A fresh executor per phrase: reusing one let earlier phrases leak in, and Quill drifted into chatting (bench, 13 Nov).
            StatelessExecutor executor = new(weights, modelParameters);
            InferenceParams inferenceParams = new()
            {
                MaxTokens = 2 * DictationTranscript.MaxPhraseWords + 40,
                AntiPrompts = ["<|im_end|>", "<end_of_turn>"],
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0 },
            };
            return executor.InferAsync(prompt, inferenceParams, inferenceCancellationToken);
        }, [ExcludeFromCodeCoverage] (messages) =>
        {
            LLamaTemplate template = new(weights, strict: false) { AddAssistant = true };
            foreach ((string role, string text) in messages) template.Add(role, text);
            return Encoding.UTF8.GetString(template.Apply());
        }, weights.Dispose);
    }

    private static int areNativeLogsQuiet;

    /// <summary>llama.cpp prints every tensor while loading; only its warnings and errors reach Clicky's log.</summary>
    [ExcludeFromCodeCoverage(Justification = "Sets llama.cpp's process-wide native log callback; its filter IsWorthLogging is tested.")]
    private static void QuietNativeLogs()
    {
        if (Interlocked.Exchange(ref areNativeLogsQuiet, 1) == 1) return;
        try
        {
            NativeLibraryConfig.All.WithLogCallback((level, message) =>
            {
                if (IsWorthLogging(level, message)) Console.Write($"llama.cpp: {message}");
            });
        }
        catch (InvalidOperationException)
        {
            // The native library was loaded already: its log setting stays as it was.
        }
    }

    /// <summary>Warnings and errors, but not n_ctx_seq &lt; n_ctx_train: expected, as a phrase needs 1024 tokens, not the model's full context.</summary>
    internal static bool IsWorthLogging(LLamaLogLevel level, string message) =>
        level is LLamaLogLevel.Warning or LLamaLogLevel.Error && !message.Contains("n_ctx_seq");
}
