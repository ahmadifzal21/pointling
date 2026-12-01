using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using KokoroSharp.Core;
using KokoroSharp.Processing;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clicky.Windows.Voice;

/// <summary>
/// Kokoro-82M v1.1-zh (hexgrad, Apache-2.0; ONNX export by onnx-community, revision 6cc0f0d), under evaluation: its English
/// voices are af_maple, af_sol (American) and bf_vale (British). Its ONNX inputs are input_ids/style/speed and its output
/// "waveform", where KokoroSharp's KokoroModel hardcodes "tokens"/"audio", so it is loaded here instead; KokoroSharp's
/// tokenizer still produces its tokens (v1.1 keeps every English phoneme id of v1.0).
/// </summary>
internal static class KokoroV11Zh
{
    private const string DownloadBaseUrl = "https://huggingface.co/onnx-community/Kokoro-82M-v1.1-zh-ONNX/resolve/6cc0f0d2ebe369a68b0df87c2b65c1af8c0ac3e3/";
    private const string ModelSha256 = "94b973941b1852754f979be5d5e20be666d5c81d9bb886b88ae1dc85c9b895ca";

    /// <summary>The English voices v1.1-zh has, with each file's SHA-256: choosing one of them makes Clicky load this model.</summary>
    private static readonly Dictionary<string, string> EnglishVoiceSha256 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["af_maple"] = "bd5b230b916ea98c67a3a7a833a3ce43e535ce56a81503f4166ee9390b9ddeeb",
        ["af_sol"] = "87c1d6d6a3f13f89ed54a6a67cc1ff75b926aebc3a2aac3086e6dd109a8147e6",
        ["bf_vale"] = "2536f7922d31d96e994135ac2bb73f5a3c01326476200513c57d988822c6ca4d"
    };

    /// <summary>%LOCALAPPDATA%\Clicky\models\kokoro-v1.1-zh: the model (339 MB) and the voices chosen so far.</summary>
    public static string FolderPath => Path.Combine(ModelFileDownload.ModelsFolderPath, "kokoro-v1.1-zh");

    public static bool IsV11Voice(string voiceName) => EnglishVoiceSha256.ContainsKey(voiceName);

    public static bool IsModelFile(string modelFilePath) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(modelFilePath)), Path.GetFullPath(FolderPath), StringComparison.OrdinalIgnoreCase);

    public static string VoiceFilePath(string voiceName) => VoiceFilePath(FolderPath, voiceName);

    private static string VoiceFilePath(string folderPath, string voiceName) => Path.Combine(folderPath, $"{voiceName.ToLowerInvariant()}.bin");

    /// <summary>Downloads the model and <paramref name="voiceName"/> if missing (each checked against its hash); returns the model's path.</summary>
    [ExcludeFromCodeCoverage(Justification = "Downloads into the real models folder; the overload it calls is tested with a fake server and a temp folder.")]
    public static Task<string> EnsureDownloadedAsync(string voiceName, Action<int> reportDownloadPercent, CancellationToken cancellationToken) =>
        EnsureDownloadedAsync(voiceName, reportDownloadPercent, FolderPath, ModelFileDownload.SharedModelDownloadHttpClient, ModelSha256,
            EnglishVoiceSha256, cancellationToken);

    /// <summary>Takes the folder, download client and hashes so tests run without the network or the real files.</summary>
    internal static async Task<string> EnsureDownloadedAsync(string voiceName, Action<int> reportDownloadPercent, string folderPath,
        HttpClient modelDownloadHttpClient, string modelSha256, IReadOnlyDictionary<string, string> voiceSha256, CancellationToken cancellationToken)
    {
        string modelFilePath = Path.Combine(folderPath, "model.onnx");
        await EnsureFileAsync("onnx/model.onnx", modelFilePath, modelSha256, reportDownloadPercent, modelDownloadHttpClient, cancellationToken);
        await EnsureFileAsync($"voices/{voiceName.ToLowerInvariant()}.bin", VoiceFilePath(folderPath, voiceName), voiceSha256[voiceName], _ => { },
            modelDownloadHttpClient, cancellationToken);
        return modelFilePath;
    }

    private static async Task EnsureFileAsync(string remotePath, string filePath, string sha256, Action<int> reportDownloadPercent,
        HttpClient modelDownloadHttpClient, CancellationToken cancellationToken)
    {
        if (!File.Exists(filePath))
            await ModelFileDownload.DownloadAsync(DownloadBaseUrl + remotePath, filePath, $"the Kokoro v1.1 file {Path.GetFileName(filePath)}",
                reportDownloadPercent, modelDownloadHttpClient, cancellationToken);
        string actualSha256;
        await using (FileStream file = File.OpenRead(filePath))
            actualSha256 = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (actualSha256 == sha256) return;
        File.Delete(filePath); // A wrong or corrupt file is downloaded again on the next attempt.
        throw new InvalidDataException($"{Path.GetFileName(filePath)} doesn't match its expected hash.");
    }

    /// <summary>v1.0 symbols v1.1 has no id for (rare in English): dropped, so their old ids can't land on a v1.1 Chinese symbol.</summary>
    private static readonly HashSet<int> TokensWithoutASymbol =
        [.. "ꭧɚɥɻɤ↓→↗↘".Where(Tokenizer.Vocab.ContainsKey).Select(symbol => Tokenizer.Vocab[symbol])];

    public static KokoroInference Load(string modelFilePath, bool spinning) => LoadByInputNames(modelFilePath, spinning, TokensWithoutASymbol.Contains);

    /// <summary>A v1.1 voice file: raw float32 [510, 1, 256], the same shape KokoroSharp's .npy voices hold.</summary>
    public static KokoroVoice ReadVoice(string voiceFilePath)
    {
        byte[] bytes = File.ReadAllBytes(voiceFilePath);
        if (bytes.Length != 510 * 256 * sizeof(float)) throw new InvalidDataException($"{voiceFilePath} isn't a [510, 1, 256] voice.");
        float[,,] features = new float[510, 1, 256];
        Buffer.BlockCopy(bytes, 0, features, 0, bytes.Length);
        return new KokoroVoice { Name = Path.GetFileNameWithoutExtension(voiceFilePath), Features = features };
    }

    /// <summary>
    /// A Kokoro ONNX export run as KokoroModel.Infer runs one (pad, tokens, pad; the style row for the token count; up to 510
    /// tokens; app threads), but with the token input found by type rather than by name.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "Opens and runs a real ONNX model; Synthesize, which builds its inputs, is tested with a fake run.")]
    private static KokoroInference LoadByInputNames(string modelFilePath, bool spinning, Func<int, bool> dropToken)
    {
        InferenceSession session = new(modelFilePath, KokoroInference.CreateSessionOptions(spinning));
        string tokensInput = session.InputMetadata.First(input => input.Value.ElementType == typeof(long)).Key;

        float[] Run(IReadOnlyCollection<NamedOnnxValue> inputs)
        {
            lock (session)
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs);
                return [.. results[0].AsTensor<float>()];
            }
        }

        return new KokoroInference((tokens, voiceStyle, speed) => Synthesize(tokens, voiceStyle, speed, tokensInput, dropToken, Run), session.Dispose);
    }

    /// <summary>The inputs of one run (<paramref name="tokensInput"/>, "style", "speed") handed to <paramref name="run"/>; no tokens, no run.</summary>
    internal static float[] Synthesize(int[] tokens, float[,,] voiceStyle, float speed, string tokensInput, Func<int, bool> dropToken,
        Func<IReadOnlyCollection<NamedOnnxValue>, float[]> run)
    {
        tokens = [.. tokens.Where(token => !dropToken(token)).Take(KokoroModel.maxTokens)];
        if (tokens.Length == 0) return [];
        int styleSize = voiceStyle.GetLength(2);
        DenseTensor<long> tokenTensor = new([1, tokens.Length + 2]); // <pad>{tokens}<pad>
        for (int index = 0; index < tokens.Length; index++) tokenTensor[0, index + 1] = tokens[index] >= 0 ? tokens[index] : 4;
        DenseTensor<float> style = new([1, styleSize]);
        for (int feature = 0; feature < styleSize; feature++) style[0, feature] = voiceStyle[tokens.Length - 1, 0, feature];
        return run(
        [
            NamedOnnxValue.CreateFromTensor(tokensInput, tokenTensor),
            NamedOnnxValue.CreateFromTensor("style", style),
            NamedOnnxValue.CreateFromTensor("speed", new DenseTensor<float>(new[] { speed }, [1]))
        ]);
    }
}
