using System.IO;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clicky.Windows.Voice;

/// <summary>
/// NVIDIA Parakeet TDT 0.6B v3 (CC-BY-4.0) as plain ONNX (istupakov's export: mel features, int8 encoder, int8 decoder+joint),
/// run by the ONNX Runtime Clicky already ships, on the CPU. Decoding is greedy TDT, as onnx-asr does it: at each encoder frame
/// the joint picks a token and how many frames to skip. Each encoder frame is 80 ms of audio. One transcription at a time.
/// </summary>
internal sealed partial class ParakeetTdtModel : IDisposable
{
    public const int SamplesPerEncoderFrame = 1280; // 10 ms feature hop x 8 subsampling, at 16 kHz.
    private const int MaxTokensPerFrame = 10;
    private const int DurationCount = 5; // The joint's last 5 outputs score skipping 0..4 frames.

    private readonly InferenceSession featureSession;
    private readonly InferenceSession encoderSession;
    private readonly InferenceSession decoderJointSession;
    private readonly string[] tokenTexts; // Token id -> text, "▁" already a space.
    private readonly int blankToken;
    private readonly object runLock = new();

    public ParakeetTdtModel(string modelFolderPath)
    {
        // 4 threads: more were slower on the Core Ultra 5 125H (its efficiency cores hold the encoder back; 20 Nov 2026 timing).
        SessionOptions options = new() { IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), InterOpNumThreads = 1 };
        featureSession = new InferenceSession(Path.Combine(modelFolderPath, "nemo128.onnx"), options);
        encoderSession = new InferenceSession(Path.Combine(modelFolderPath, "encoder-model.int8.onnx"), options);
        decoderJointSession = new InferenceSession(Path.Combine(modelFolderPath, "decoder_joint-model.int8.onnx"), options);
        tokenTexts = ReadVocabulary(File.ReadLines(Path.Combine(modelFolderPath, "vocab.txt")));
        blankToken = Array.IndexOf(tokenTexts, "<blk>");
        if (blankToken < 0) throw new InvalidDataException("Parakeet's vocab.txt has no <blk> token.");
    }

    /// <summary>The tokens heard in 16 kHz mono <paramref name="samples"/>, each with the encoder frame it was emitted at.</summary>
    public List<(int Token, int Frame)> Transcribe(float[] samples)
    {
        // Audio that starts right on speech loses its first words (a whole phrase in the 20 Nov test), and words at the very end
        // can come out late; 0.48 s of silence each side fixes both. Frames are reported against the unpadded samples.
        float[] padded = new float[samples.Length + 2 * PaddingFrames * SamplesPerEncoderFrame];
        samples.CopyTo(padded, PaddingFrames * SamplesPerEncoderFrame);
        return [.. TranscribePadded(padded).Select(token => (token.Token, Math.Max(0, token.Frame - PaddingFrames)))];
    }

    private const int PaddingFrames = 6;

    private List<(int Token, int Frame)> TranscribePadded(float[] samples)
    {
        lock (runLock)
        {
            using var features = featureSession.Run(
            [
                NamedOnnxValue.CreateFromTensor("waveforms", new DenseTensor<float>(samples, [1, samples.Length])),
                NamedOnnxValue.CreateFromTensor("waveforms_lens", new DenseTensor<long>(new[] { (long)samples.Length }, [1])),
            ]);
            using var encoded = encoderSession.Run(
            [
                NamedOnnxValue.CreateFromTensor("audio_signal", features.First(output => output.Name == "features").AsTensor<float>()),
                NamedOnnxValue.CreateFromTensor("length", features.First(output => output.Name == "features_lens").AsTensor<long>()),
            ]);
            Tensor<float> encoderOutput = encoded.First(output => output.Name == "outputs").AsTensor<float>(); // [1, 1024, frames]
            int frameCount = (int)encoded.First(output => output.Name == "encoded_lengths").AsTensor<long>()[0];
            int dimensions = encoderOutput.Dimensions[1];

            int stateLength = decoderJointSession.InputMetadata["input_states_1"].Dimensions[2];
            (DenseTensor<float>, DenseTensor<float>) initialState = (new DenseTensor<float>([2, 1, stateLength]), new DenseTensor<float>([2, 1, stateLength]));
            return DecodeGreedy(frameCount, blankToken, initialState, (frame, previousToken, state) =>
            {
                DenseTensor<float> frameVector = new([1, dimensions, 1]);
                for (int dimension = 0; dimension < dimensions; dimension++) frameVector[0, dimension, 0] = encoderOutput[0, dimension, frame];
                using var outputs = decoderJointSession.Run(
                [
                    NamedOnnxValue.CreateFromTensor("encoder_outputs", frameVector),
                    NamedOnnxValue.CreateFromTensor("targets", new DenseTensor<int>(new[] { previousToken }, [1, 1])),
                    NamedOnnxValue.CreateFromTensor("target_length", new DenseTensor<int>(new[] { 1 }, [1])),
                    NamedOnnxValue.CreateFromTensor("input_states_1", state.Item1),
                    NamedOnnxValue.CreateFromTensor("input_states_2", state.Item2),
                ]);
                float[] scores = outputs.First(output => output.Name == "outputs").AsTensor<float>().ToArray();
                int token = ArgMax(scores, 0, tokenTexts.Length);
                int duration = ArgMax(scores, tokenTexts.Length, DurationCount) - tokenTexts.Length;
                var nextState = (Copy(outputs.First(output => output.Name == "output_states_1").AsTensor<float>()),
                    Copy(outputs.First(output => output.Name == "output_states_2").AsTensor<float>()));
                return (token, duration, nextState);
            });
        }
    }

    /// <summary>The text of <paramref name="tokens"/>: word pieces joined, spaces only before words (none before ",", ".").</summary>
    public string TextOf(IEnumerable<int> tokens) => JoinPieces(tokens.Select(token => tokenTexts[token]).Where(text => !IsControlToken(text)));

    /// <summary>The words of <paramref name="tokens"/>, each with the frame of its first piece.</summary>
    public List<(string Word, int Frame)> WordsOf(IEnumerable<(int Token, int Frame)> tokens) =>
        GroupWords(tokens.Select(token => (tokenTexts[token.Token], token.Frame)).Where(piece => !IsControlToken(piece.Item1)));

    /// <summary>
    /// Word pieces into words: a piece that starts with a space starts a word; the rest (word endings, and punctuation, which
    /// the model often emits a little later, in the pause after the word) join the word before.
    /// </summary>
    internal static List<(string Word, int Frame)> GroupWords(IEnumerable<(string Piece, int Frame)> pieces)
    {
        List<(string Word, int Frame)> words = [];
        List<string> wordPieces = [];
        int wordFrame = 0;
        foreach ((string piece, int frame) in pieces)
        {
            if (piece.StartsWith(' ') && wordPieces.Count > 0)
            {
                words.Add((JoinPieces(wordPieces), wordFrame));
                wordPieces.Clear();
            }
            if (wordPieces.Count == 0) wordFrame = frame;
            wordPieces.Add(piece);
        }
        if (wordPieces.Count > 0) words.Add((JoinPieces(wordPieces), wordFrame));
        return words;
    }

    public void Dispose()
    {
        featureSession.Dispose();
        encoderSession.Dispose();
        decoderJointSession.Dispose();
    }

    /// <summary>
    /// Greedy TDT decoding (onnx-asr's loop): the joint scores a token and a frame skip for the frame and the last token. A
    /// non-blank token is kept, and only then does the decoder state move on. The frame advances by the skip, or by one on a
    /// blank or after <see cref="MaxTokensPerFrame"/> tokens on the same frame.
    /// </summary>
    internal static List<(int Token, int Frame)> DecodeGreedy<TState>(int frameCount, int blankToken, TState initialState,
        Func<int, int, TState, (int Token, int Duration, TState State)> joint)
    {
        List<(int Token, int Frame)> tokens = [];
        TState state = initialState;
        int frame = 0;
        int tokensOnThisFrame = 0;
        while (frame < frameCount)
        {
            (int token, int duration, TState nextState) = joint(frame, tokens.Count > 0 ? tokens[^1].Token : blankToken, state);
            if (token != blankToken)
            {
                state = nextState;
                tokens.Add((token, frame));
                tokensOnThisFrame++;
            }
            if (duration > 0)
            {
                frame += duration;
                tokensOnThisFrame = 0;
            }
            else if (token == blankToken || tokensOnThisFrame == MaxTokensPerFrame)
            {
                frame++;
                tokensOnThisFrame = 0;
            }
        }
        return tokens;
    }

    /// <summary>"token id" lines; the word-start mark "▁" becomes a space.</summary>
    internal static string[] ReadVocabulary(IEnumerable<string> lines)
    {
        Dictionary<int, string> byId = [];
        foreach (string line in lines)
        {
            int space = line.LastIndexOf(' ');
            if (space > 0) byId[int.Parse(line[(space + 1)..])] = line[..space].Replace('▁', ' ');
        }
        return Enumerable.Range(0, byId.Count).Select(id => byId[id]).ToArray();
    }

    internal static string JoinPieces(IEnumerable<string> pieces) =>
        SpaceRegex().Replace(string.Concat(pieces), match => match.Groups[1].Success ? " " : "");

    private static bool IsControlToken(string text) => text.Length > 2 && text[0] == '<' && text[^1] == '>';

    private static int ArgMax(float[] values, int start, int count)
    {
        int best = start;
        for (int index = start + 1; index < start + count; index++) if (values[index] > values[best]) best = index;
        return best;
    }

    private static DenseTensor<float> Copy(Tensor<float> tensor) => new(tensor.ToArray(), tensor.Dimensions.ToArray());

    /// <summary>onnx-asr's rule: drop a leading space and a space not followed by a word; keep a space before a word.</summary>
    [GeneratedRegex(@"\A\s|\s\B|(\s)\b")]
    private static partial Regex SpaceRegex();
}
