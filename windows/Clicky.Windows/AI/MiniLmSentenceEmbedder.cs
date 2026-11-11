using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clicky.Windows.AI;

/// <summary>
/// all-MiniLM-L6-v2 (int8 ONNX, 23 MB) sentence embeddings on the ONNX Runtime Kokoro already ships: BERT-uncased WordPiece
/// tokens in, the mean of the last hidden states out, L2-normalised (so a dot product is the cosine similarity).
/// </summary>
internal sealed class MiniLmSentenceEmbedder : IDisposable
{
    public const string ModelFileName = "minilm-l6-v2-int8.onnx";
    public const string VocabFileName = "minilm-l6-v2-vocab.txt";
    private const int MaxTokens = 128;

    private readonly InferenceSession session;
    private readonly Dictionary<string, int> vocabulary;

    private MiniLmSentenceEmbedder(InferenceSession session, Dictionary<string, int> vocabulary)
    {
        this.session = session;
        this.vocabulary = vocabulary;
    }

    public static MiniLmSentenceEmbedder Load(string modelFilePath, string vocabFilePath)
    {
        Dictionary<string, int> vocabulary = File.ReadLines(vocabFilePath).Select((token, index) => (token, index))
            .ToDictionary(entry => entry.token, entry => entry.index);
        SessionOptions options = new() { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        return new MiniLmSentenceEmbedder(new InferenceSession(modelFilePath, options), vocabulary);
    }

    public float[] Embed(string text)
    {
        List<int> tokenIds = [vocabulary["[CLS]"], .. Tokenize(text, vocabulary).Take(MaxTokens - 2), vocabulary["[SEP]"]];
        int tokenCount = tokenIds.Count;
        int[] shape = [1, tokenCount];
        DenseTensor<long> inputIds = new(tokenIds.Select(id => (long)id).ToArray(), shape);
        DenseTensor<long> attentionMask = new(Enumerable.Repeat(1L, tokenCount).ToArray(), shape);
        DenseTensor<long> tokenTypeIds = new(new long[tokenCount], shape);
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(
        [
            NamedOnnxValue.CreateFromTensor("input_ids", inputIds),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMask),
            NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIds)
        ]);
        Tensor<float> hiddenStates = outputs.First(output => output.Name == "last_hidden_state").AsTensor<float>();
        int dimensions = hiddenStates.Dimensions[2];
        float[] embedding = new float[dimensions];
        for (int token = 0; token < tokenCount; token++)
            for (int dimension = 0; dimension < dimensions; dimension++)
                embedding[dimension] += hiddenStates[0, token, dimension] / tokenCount;
        float length = MathF.Sqrt(embedding.Sum(value => value * value));
        for (int dimension = 0; dimension < dimensions; dimension++) embedding[dimension] /= length;
        return embedding;
    }

    public void Dispose() => session.Dispose();

    /// <summary>
    /// BERT's uncased tokenizer: lowercase, drop accents, split on whitespace and punctuation, then greedy longest-match
    /// WordPiece. shortcut: CJK characters aren't split one by one as BERT does; Clicky's questions are English.
    /// </summary>
    internal static IEnumerable<int> Tokenize(string text, IReadOnlyDictionary<string, int> vocabulary)
    {
        foreach (string word in BasicTokens(text))
        {
            List<int> pieces = [];
            int start = 0;
            while (start < word.Length)
            {
                int end = word.Length;
                int? pieceId = null;
                for (; end > start; end--)
                {
                    string piece = (start > 0 ? "##" : "") + word[start..end];
                    if (vocabulary.TryGetValue(piece, out int id)) { pieceId = id; break; }
                }
                if (pieceId is null) { pieces = [vocabulary["[UNK]"]]; break; }
                pieces.Add(pieceId.Value);
                start = end;
            }
            foreach (int id in pieces) yield return id;
        }
    }

    private static IEnumerable<string> BasicTokens(string text)
    {
        StringBuilder current = new();
        foreach (char character in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (char.IsWhiteSpace(character))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark || char.IsControl(character) ||
                     character == (char)0xFFFD) { }
            else if (IsPunctuation(character))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                yield return character.ToString();
            }
            else current.Append(character);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    /// <summary>BERT counts every non-alphanumeric ASCII symbol (e.g. $, ^, `) as punctuation, plus Unicode's P* categories.</summary>
    private static bool IsPunctuation(char character) =>
        character is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~' || char.IsPunctuation(character);
}
