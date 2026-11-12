using System.IO;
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
    /// <summary>v1.0 symbols v1.1 has no id for (rare in English): dropped, so their old ids can't land on a v1.1 Chinese symbol.</summary>
    private static readonly HashSet<int> TokensWithoutASymbol =
        [.. "ꭧɚɥɻɤ↓→↗↘".Where(Tokenizer.Vocab.ContainsKey).Select(symbol => Tokenizer.Vocab[symbol])];

    public static KokoroInference Load(string modelFilePath) => LoadByInputNames(modelFilePath, TokensWithoutASymbol.Contains);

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
    private static KokoroInference LoadByInputNames(string modelFilePath, Func<int, bool> dropToken)
    {
        InferenceSession session = new(modelFilePath, new SessionOptions { InterOpNumThreads = 1 });
        string tokensInput = session.InputMetadata.First(input => input.Value.ElementType == typeof(long)).Key;

        float[] Synthesize(int[] tokens, float[,,] voiceStyle, float speed)
        {
            tokens = [.. tokens.Where(token => !dropToken(token)).Take(KokoroModel.maxTokens)];
            if (tokens.Length == 0) return [];
            int styleSize = voiceStyle.GetLength(2);
            DenseTensor<long> tokenTensor = new([1, tokens.Length + 2]); // <pad>{tokens}<pad>
            for (int index = 0; index < tokens.Length; index++) tokenTensor[0, index + 1] = tokens[index] >= 0 ? tokens[index] : 4;
            DenseTensor<float> style = new([1, styleSize]);
            for (int feature = 0; feature < styleSize; feature++) style[0, feature] = voiceStyle[tokens.Length - 1, 0, feature];
            lock (session)
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(
                [
                    NamedOnnxValue.CreateFromTensor(tokensInput, tokenTensor),
                    NamedOnnxValue.CreateFromTensor("style", style),
                    NamedOnnxValue.CreateFromTensor("speed", new DenseTensor<float>(new[] { speed }, [1]))
                ]);
                return [.. results[0].AsTensor<float>()];
            }
        }

        return new KokoroInference(Synthesize, session.Dispose);
    }
}
