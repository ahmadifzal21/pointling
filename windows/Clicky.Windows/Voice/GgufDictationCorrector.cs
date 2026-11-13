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
    private sealed record GgufModel(string Repository, string Revision, string FileName, string Sha256, bool UsesQuillPrompt = false);

    /// <summary>
    /// <c>dictation.polishModel</c> names this corrector runs: Q4_K_M files from ungated repositories, each pinned to a commit
    /// and checked against its SHA-256 (the Hugging Face LFS record, 13 Nov 2026) before llama.cpp parses it.
    /// </summary>
    private static readonly Dictionary<string, GgufModel> Models = new(StringComparer.OrdinalIgnoreCase)
    {
        ["quill-0.8b"] = new("Quobi/Quill", "4cc2cc3c8e7ea9ee69126becd55be23a3a949899", "quill-0.8b-Q4_K_M.gguf",
            "aa54d6f6108d66e4b60a57bdc04ecca6e84e073504918a64b41ac4a0f816f16d", UsesQuillPrompt: true), // Apache-2.0
        ["gemma-3-1b"] = new("unsloth/gemma-3-1b-it-GGUF", "f0b45be0aac41bd6a100a4b5734cad5f67255bfb", "gemma-3-1b-it-Q4_K_M.gguf",
            "8270790f3ab69fdfe860b7b64008d9a19986d8df7e407bb018184caa08798ebd"), // Gemma terms
        ["gemma-3-4b"] = new("unsloth/gemma-3-4b-it-GGUF", "5a3566e716d80f709ed7b79817eaf7733d2a1fce", "gemma-3-4b-it-Q4_K_M.gguf",
            "04a43a22e8d2003deda5acc262f68ec1005fa76c735a9962a8c77042a74a7d19"),
        ["gemma-3-12b"] = new("unsloth/gemma-3-12b-it-GGUF", "d15e4c7dc21dc55d56bf8549db57a71ad8a2a35d", "gemma-3-12b-it-Q4_K_M.gguf",
            "15b8fd9d8672cd4240c178c217ca781409291f34e353d2e913b29c7602ceb3ff"),
        ["gemma-3n-e2b"] = new("unsloth/gemma-3n-E2B-it-GGUF", "d7bd20d510eff26f3f95260c50f032fee8931a35", "gemma-3n-E2B-it-Q4_K_M.gguf",
            "189d42b4303cb1078ea8d00963f437cd6d884069b7ba2ba80b38cd09585dc415"),
        ["gemma-3n-e4b"] = new("unsloth/gemma-3n-E4B-it-GGUF", "90fa8b0e431faeae50c305828bc260d6f71720e1", "gemma-3n-E4B-it-Q4_K_M.gguf",
            "43b489bb77a81bda85180e7c490d40ad7f1d5c2ce654c9b05e15e104bd3c777e"),
        ["qwen2.5-0.5b-gguf"] = new("Qwen/Qwen2.5-0.5B-Instruct-GGUF", "9217f5db79a29953eb74d5343926648285ec7e67", "qwen2.5-0.5b-instruct-q4_k_m.gguf",
            "74a4da8c9fdbcd15bd1f6d01d621410d31c6fc00986f5eb687824e7b93d7a9db"), // Apache-2.0
        ["qwen2.5-1.5b-gguf"] = new("Qwen/Qwen2.5-1.5B-Instruct-GGUF", "91cad51170dc346986eccefdc2dd33a9da36ead9", "qwen2.5-1.5b-instruct-q4_k_m.gguf",
            "6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e"), // Apache-2.0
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
                await ModelFileDownload.DownloadAsync($"https://huggingface.co/{model.Repository}/resolve/{model.Revision}/{model.FileName}", ModelFilePath,
                    $"the dictation correction model {Name}", percent => StatusChanged?.Invoke($"Downloading correction model: {percent}%"),
                    ModelFileDownload.SharedModelDownloadHttpClient, cancellationToken);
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
