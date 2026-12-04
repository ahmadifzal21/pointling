using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Clicky.Windows.Voice;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Finds speech in meeting audio with Silero VAD v6 (MIT, 2.2 MB ONNX from the snakers4/silero-vad v6.3 tag), run by the ONNX
/// Runtime Clicky already ships. Call audio is rarely quiet enough for a loudness rule to hear a pause, so meeting pieces are
/// cut where this model stops hearing a voice. One session is shared by both channels (Run is thread-safe); each channel gets
/// its own <see cref="CreateStream"/> holding the model's recurrent state and the last 64 samples it saw.
/// </summary>
internal sealed class SileroVoiceDetector : IDisposable
{
    public const string ModelFileName = "silero_vad.onnx";
    internal const string ModelDownloadUrl = "https://github.com/snakers4/silero-vad/raw/v6.3/src/silero_vad/data/silero_vad.onnx";

    /// <summary>SHA-256 of silero_vad.onnx at tag v6.3, downloaded and hashed 2 Dec 2026.</summary>
    internal const string ModelSha256 = "f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31";

    private const int ContextSamples = 64; // At 16 kHz the model sees the previous chunk's last 64 samples before each new one.
    private static readonly int[] StateShape = [2, 1, 128];
    private static readonly DenseTensor<long> SampleRate = new(new long[] { SpeechClip.SampleRateHertz }, ReadOnlySpan<int>.Empty);

    private readonly InferenceSession session;

    internal SileroVoiceDetector(string modelFilePath)
    {
        // One thread, no spin-waiting: a 32 ms chunk takes well under a millisecond, and spinning threads starve the decoder (#48).
        SessionOptions options = new() { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        session = new InferenceSession(modelFilePath, options);
    }

    [ExcludeFromCodeCoverage(Justification = "Downloads (on first use) and loads the real model from the models folder; tests run the overload below offline.")]
    public static Task<SileroVoiceDetector> LoadAsync(Action<string> reportStatus, CancellationToken cancellationToken) =>
        LoadAsync(Path.Combine(ModelFileDownload.ModelsFolderPath, ModelFileName), ModelDownloadUrl, ModelSha256,
            ModelFileDownload.SharedModelDownloadHttpClient, reportStatus, cancellationToken);

    internal static async Task<SileroVoiceDetector> LoadAsync(string modelFilePath, string modelDownloadUrl, string modelSha256,
        HttpClient downloadHttpClient, Action<string> reportStatus, CancellationToken cancellationToken)
    {
        if (!File.Exists(modelFilePath))
            await ModelFileDownload.DownloadAsync(modelDownloadUrl, modelFilePath, "the voice activity model (Silero VAD)",
                percent => reportStatus($"Downloading voice activity model: {percent}%"), downloadHttpClient, cancellationToken);
        reportStatus("Loading voice activity model...");
        // Checked on every load: ONNX Runtime parses the file natively, so only the expected bytes go in.
        string actualSha256;
        await using (FileStream file = File.OpenRead(modelFilePath))
            actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (actualSha256 != modelSha256)
        {
            File.Delete(modelFilePath); // A wrong or corrupt file is downloaded again on the next attempt.
            throw new InvalidDataException($"{Path.GetFileName(modelFilePath)} doesn't match its expected hash.");
        }
        SileroVoiceDetector detector = await Task.Run(() => new SileroVoiceDetector(modelFilePath), cancellationToken);
        reportStatus("Voice activity model ready.");
        return detector;
    }

    /// <summary>A detector for one channel's audio, in order. Not thread-safe on its own; the segmenter calls it under its lock.</summary>
    public IMeetingSpeechDetector CreateStream() => new StreamDetector(session);

    public void Dispose() => session.Dispose();

    private sealed class StreamDetector(InferenceSession session) : IMeetingSpeechDetector
    {
        private readonly float[] input = new float[ContextSamples + IMeetingSpeechDetector.ChunkSamples]; // Context, then the chunk.
        private DenseTensor<float> state = new(StateShape);

        public float SpeechProbability(ReadOnlySpan<float> chunk512)
        {
            chunk512.CopyTo(input.AsSpan(ContextSamples));
            using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(
            [
                NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(input, [1, input.Length])),
                NamedOnnxValue.CreateFromTensor("state", state),
                NamedOnnxValue.CreateFromTensor("sr", SampleRate),
            ]);
            float probability = outputs.First(output => output.Name == "output").AsEnumerable<float>().First();
            state = new DenseTensor<float>(outputs.First(output => output.Name == "stateN").AsEnumerable<float>().ToArray(), StateShape);
            input.AsSpan(input.Length - ContextSamples).CopyTo(input);
            return probability;
        }
    }
}
