using System.IO;
using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace Clicky.Windows.Voice;

/// <summary>
/// A GGUF model from Hugging Face as the dictation corrector, run in-process by LLamaSharp/llama.cpp (on the GPU through
/// Vulkan when there is one). The file downloads into Clicky's models folder on first use. Quill gets the exact prompt its
/// model card gives; every other model gets Clicky's instructions and examples through its own chat template.
/// </summary>
internal sealed class GgufDictationCorrector : IDictationCorrector
{
    private sealed record GgufModel(string Repository, string FileName, bool UsesQuillPrompt = false);

    /// <summary><c>dictation.polishModel</c> names this corrector runs (Q4_K_M files, ungated repositories).</summary>
    private static readonly Dictionary<string, GgufModel> Models = new(StringComparer.OrdinalIgnoreCase)
    {
        ["quill-0.8b"] = new("Quobi/Quill", "quill-0.8b-Q4_K_M.gguf", UsesQuillPrompt: true), // Apache-2.0
        ["gemma-3-1b"] = new("unsloth/gemma-3-1b-it-GGUF", "gemma-3-1b-it-Q4_K_M.gguf"), // Gemma terms
        ["gemma-3-4b"] = new("unsloth/gemma-3-4b-it-GGUF", "gemma-3-4b-it-Q4_K_M.gguf"),
        ["gemma-3-12b"] = new("unsloth/gemma-3-12b-it-GGUF", "gemma-3-12b-it-Q4_K_M.gguf"),
        ["gemma-3n-e2b"] = new("unsloth/gemma-3n-E2B-it-GGUF", "gemma-3n-E2B-it-Q4_K_M.gguf"),
        ["gemma-3n-e4b"] = new("unsloth/gemma-3n-E4B-it-GGUF", "gemma-3n-E4B-it-Q4_K_M.gguf"),
        ["qwen2.5-0.5b-gguf"] = new("Qwen/Qwen2.5-0.5B-Instruct-GGUF", "qwen2.5-0.5b-instruct-q4_k_m.gguf"), // Apache-2.0
        ["qwen2.5-1.5b-gguf"] = new("Qwen/Qwen2.5-1.5B-Instruct-GGUF", "qwen2.5-1.5b-instruct-q4_k_m.gguf"), // Apache-2.0
    };

    public static bool IsGgufModel(string polishModel) => Models.ContainsKey(polishModel);

    private readonly GgufModel model;
    private readonly CancellationTokenSource disposal = new();
    private readonly SemaphoreSlim oneAtATime = new(1, 1);
    private LLamaWeights? weights;
    private ModelParams? parameters;
    private int isLoadStarted;

    public GgufDictationCorrector(string polishModel)
    {
        Name = polishModel;
        model = Models[polishModel];
    }

    public event Action<string>? StatusChanged;

    public string Name { get; }

    public bool IsReady => parameters is not null;

    public string ModelFilePath => Path.Combine(ModelFileDownload.ModelsFolderPath, model.FileName);

    public void Prepare()
    {
        if (Interlocked.Exchange(ref isLoadStarted, 1) == 0) _ = LoadAsync(disposal.Token);
    }

    public async Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken)
    {
        if (weights is not { } loadedWeights || parameters is not { } contextParameters) throw new InvalidOperationException("The correction model isn't loaded.");
        await oneAtATime.WaitAsync(cancellationToken);
        try
        {
            // A fresh executor per phrase: reusing one let earlier phrases leak in, and Quill drifted into chatting (bench, 13 Nov).
            StatelessExecutor inference = new(loadedWeights, contextParameters);
            InferenceParams inferenceParams = new()
            {
                MaxTokens = 2 * DictationTranscript.MaxPhraseWords + 40,
                AntiPrompts = ["<|im_end|>", "<end_of_turn>"],
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0 },
            };
            StringBuilder reply = new();
            await foreach (string piece in inference.InferAsync(Prompt(loadedWeights, phrase), inferenceParams, cancellationToken)) reply.Append(piece);
            return reply.Replace("<|im_end|>", "").Replace("<end_of_turn>", "").ToString();
        }
        finally
        {
            oneAtATime.Release();
        }
    }

    private string Prompt(LLamaWeights loadedWeights, string phrase)
    {
        if (model.UsesQuillPrompt)
            return "<|im_start|>system\nYou clean up dictated text.<|im_end|>\n" +
                   $"<|im_start|>user\n{phrase}<|im_end|>\n<|im_start|>assistant\n<think>\n</think>\n";
        LLamaTemplate template = new(loadedWeights, strict: false) { AddAssistant = true };
        template.Add("system", DictationPrompt.Instructions);
        foreach ((string heard, string cleaned) in DictationPrompt.Examples)
        {
            template.Add("user", heard);
            template.Add("assistant", cleaned);
        }
        template.Add("user", phrase);
        return Encoding.UTF8.GetString(template.Apply());
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(ModelFilePath))
            {
                await ModelFileDownload.DownloadAsync($"https://huggingface.co/{model.Repository}/resolve/main/{model.FileName}", ModelFilePath,
                    $"the dictation correction model {Name}", percent => StatusChanged?.Invoke($"Downloading correction model: {percent}%"),
                    ModelFileDownload.SharedModelDownloadHttpClient, cancellationToken);
            }
            StatusChanged?.Invoke("Loading correction model...");
            QuietNativeLogs();
            ModelParams modelParameters = new(ModelFilePath) { ContextSize = 1024, GpuLayerCount = 99 };
            weights = await LLamaWeights.LoadFromFileAsync(modelParameters, cancellationToken);
            parameters = modelParameters;
            await CorrectAsync("uh hello there", cancellationToken); // Pays first-run setup (GPU shaders) now.
            StatusChanged?.Invoke("Correction model ready.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            parameters = null;
            Interlocked.Exchange(ref isLoadStarted, 0); // The next Prepare retries.
            Console.WriteLine($"Dictation correction model failed to load: {exception}");
            StatusChanged?.Invoke($"Correction model failed to load ({exception.Message}); dictation uses rules only.");
        }
    }

    private static int areNativeLogsQuiet;

    /// <summary>llama.cpp prints every tensor while loading; only its warnings and errors reach Clicky's log.</summary>
    private static void QuietNativeLogs()
    {
        if (Interlocked.Exchange(ref areNativeLogsQuiet, 1) == 1) return;
        try
        {
            NativeLibraryConfig.All.WithLogCallback((level, message) =>
            {
                // n_ctx_seq < n_ctx_train is expected: a phrase needs 1024 tokens, not the model's full context.
                if (level is LLamaLogLevel.Warning or LLamaLogLevel.Error && !message.Contains("n_ctx_seq")) Console.Write($"llama.cpp: {message}");
            });
        }
        catch (InvalidOperationException)
        {
            // The native library was loaded already: its log setting stays as it was.
        }
    }

    public void Dispose()
    {
        disposal.Cancel();
        parameters = null;
        if (oneAtATime.Wait(0)) weights?.Dispose(); // Mid-correction, the weights are left to Clicky's exit instead.
    }
}
