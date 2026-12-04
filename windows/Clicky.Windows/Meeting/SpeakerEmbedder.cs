using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Clicky.Windows.Voice;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Clicky.Windows.Meeting;

/// <summary>
/// A voice "fingerprint" for one utterance of meeting audio: 3D-Speaker's CAM++ (VoxCeleb, English, Apache-2.0, 29.6 MB ONNX
/// from sherpa-onnx's releases), run by the ONNX Runtime Clicky already ships. Embeddings exist only in memory; no audio or
/// voice data is written anywhere. Pieces under <see cref="MinimumSamples"/> (0.5 s) give no embedding: too little voice to
/// tell speakers apart. Embed took a median 45 / 126 / 226 ms for 2 / 5 / 15 s pieces on this PC's Core Ultra 5 125H
/// (MeetingSpeakerLiveTests, 2 Dec 2026).
/// </summary>
internal sealed class SpeakerEmbedder : IDisposable
{
    public const string ModelFileName = "3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx";
    public const int MinimumSamples = 8000;
    internal const string ModelDownloadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_en_voxceleb_16k.onnx";

    /// <summary>SHA-256 of the release file, downloaded and hashed 2 Dec 2026.</summary>
    internal const string ModelSha256 = "98daf9bcf1c8abf3db374fec4c27a5eda7c58705bb3f180d057b085a72a88bb5";

    private readonly InferenceSession session;
    private readonly float sampleScale;
    private readonly bool subtractsMean;

    /// <summary>Reads the model's metadata as sherpa-onnx does: "normalize_samples" 0 means Kaldi's ±32768 sample range.</summary>
    internal SpeakerEmbedder(string modelFilePath)
    {
        // 2 threads, no spin-waiting: embeddings run beside the call and transcription, and spinning threads starve them (#48).
        SessionOptions options = new() { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        session = new InferenceSession(modelFilePath, options);
        Dictionary<string, string> metadata = session.ModelMetadata.CustomMetadataMap;
        sampleScale = metadata.GetValueOrDefault("normalize_samples", "1") == "0" ? 32768 : 1;
        string normalizeType = metadata.GetValueOrDefault("feature_normalize_type", "");
        if (normalizeType is not ("" or "global-mean"))
        {
            session.Dispose();
            throw new InvalidDataException($"The speaker model asks for feature normalisation \"{normalizeType}\", which Pointling doesn't do.");
        }
        subtractsMean = normalizeType == "global-mean";
    }

    [ExcludeFromCodeCoverage(Justification = "Downloads (on first use) and loads the real 29.6 MB CAM++ model; tests run the overload below offline.")]
    public static Task<SpeakerEmbedder> LoadAsync(Action<string> reportStatus, CancellationToken cancellationToken) =>
        LoadAsync(Path.Combine(ModelFileDownload.ModelsFolderPath, ModelFileName), ModelDownloadUrl, ModelSha256,
            ModelFileDownload.SharedModelDownloadHttpClient, reportStatus, cancellationToken);

    internal static async Task<SpeakerEmbedder> LoadAsync(string modelFilePath, string modelDownloadUrl, string modelSha256,
        HttpClient downloadHttpClient, Action<string> reportStatus, CancellationToken cancellationToken)
    {
        if (!File.Exists(modelFilePath))
            await ModelFileDownload.DownloadAsync(modelDownloadUrl, modelFilePath, "the speaker model (CAM++)",
                percent => reportStatus($"Downloading speaker model: {percent}%"), downloadHttpClient, cancellationToken);
        reportStatus("Loading speaker model...");
        // Checked on every load: ONNX Runtime parses the file natively, so only the expected bytes go in.
        string actualSha256;
        await using (FileStream file = File.OpenRead(modelFilePath))
            actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (actualSha256 != modelSha256)
        {
            File.Delete(modelFilePath); // A wrong or corrupt file is downloaded again on the next attempt.
            throw new InvalidDataException($"{Path.GetFileName(modelFilePath)} doesn't match its expected hash.");
        }
        SpeakerEmbedder embedder = await Task.Run(() => new SpeakerEmbedder(modelFilePath), cancellationToken);
        reportStatus("Speaker model ready.");
        return embedder;
    }

    /// <summary>The L2-normalised embedding of 16 kHz mono samples (-1..1), or null under <see cref="MinimumSamples"/>. Thread-safe.</summary>
    public float[]? Embed(float[] samples16k)
    {
        if (samples16k.Length < MinimumSamples) return null;
        float[] features = KaldiFbank.Compute(samples16k, sampleScale);
        if (subtractsMean) KaldiFbank.SubtractMean(features);
        int frameCount = features.Length / KaldiFbank.BinCount;
        using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs = session.Run(
            [NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(features, [1, frameCount, KaldiFbank.BinCount]))]);
        float[] embedding = outputs.First(output => output.Name == "embedding").AsEnumerable<float>().ToArray();
        float length = MathF.Sqrt(embedding.Sum(value => value * value));
        for (int index = 0; index < embedding.Length; index++) embedding[index] /= length;
        return embedding;
    }

    public void Dispose() => session.Dispose();
}
