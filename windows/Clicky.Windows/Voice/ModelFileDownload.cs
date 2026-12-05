using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace Clicky.Windows.Voice;

/// <summary>
/// Downloads the local voice models (Whisper for speech-to-text, Kokoro for text-to-speech) into
/// <see cref="ModelsFolderPath"/> with a real progress percentage. Done here rather than through the
/// libraries' own downloaders: Whisper.net's returns a stream with no length, and KokoroSharp's saves to
/// the current directory (wherever Clicky happened to be started from).
/// </summary>
internal static class ModelFileDownload
{
    public static HttpClient SharedModelDownloadHttpClient { get; } = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static string DefaultModelsFolderPath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky", "models");

    /// <summary>Where every model is downloaded to and loaded from: "modelsFolder" in clicky.config.json, set once at start-up.</summary>
    public static string ModelsFolderPath { get; private set; } = DefaultModelsFolderPath;

    /// <summary>Points <see cref="ModelsFolderPath"/> at the configured folder. Call before any model loads; a later change needs a restart.</summary>
    public static void UseModelsFolder(string? configuredModelsFolder)
    {
        ModelsFolderPath = ResolveModelsFolderPath(configuredModelsFolder);
        if (ModelsFolderPath == DefaultModelsFolderPath && !string.IsNullOrWhiteSpace(configuredModelsFolder))
        {
            Console.WriteLine($"Pointling config: modelsFolder \"{configuredModelsFolder}\" isn't a full local path like D:\\ClickyData\\models; using {DefaultModelsFolderPath}.");
        }
    }

    /// <returns>The configured folder (environment variables like %USERPROFILE% expanded), or the default when it's empty, not a full
    /// path, or on a network share (\\server\share: models load as native code, and a share is someone else's disk).</returns>
    internal static string ResolveModelsFolderPath(string? configuredModelsFolder)
    {
        if (string.IsNullOrWhiteSpace(configuredModelsFolder))
        {
            return DefaultModelsFolderPath;
        }

        string expandedModelsFolder = Environment.ExpandEnvironmentVariables(configuredModelsFolder.Trim());
        // A relative path would land wherever Clicky happened to be started from. "\\" starts a share (\\server, \\?\UNC) or a
        // device path: never a plain local folder.
        return Path.IsPathFullyQualified(expandedModelsFolder) && !expandedModelsFolder.StartsWith(@"\\", StringComparison.Ordinal)
            ? Path.GetFullPath(expandedModelsFolder) : DefaultModelsFolderPath;
    }

    /// <summary>Downloads <paramref name="modelDownloadUrl"/> to <paramref name="modelFilePath"/>, reporting 0..100.</summary>
    /// <param name="modelDescription">Names the model in the error message, e.g. <c>the Whisper model "base.en"</c>.</param>
    /// <param name="maximumByteCount">When the file's size is known: a bigger body is refused instead of filling the disk.</param>
    /// <param name="stallTimeout">A server that sends nothing for this long (60 s) fails the download with a <see cref="TimeoutException"/>.</param>
    public static async Task DownloadAsync(string modelDownloadUrl, string modelFilePath, string modelDescription,
        Action<int> reportDownloadPercent, HttpClient modelDownloadHttpClient, CancellationToken cancellationToken,
        long? maximumByteCount = null, TimeSpan? stallTimeout = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(modelFilePath)!);
        // Written to a .part file and renamed at the end, so a cancelled or failed download never
        // leaves a truncated model that would be loaded on the next start.
        string partialModelFilePath = modelFilePath + ".part";

        using HttpResponseMessage downloadResponse = await modelDownloadHttpClient.GetAsync(modelDownloadUrl,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!downloadResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Couldn't download {modelDescription} (HTTP {(int)downloadResponse.StatusCode}).");
        }

        long? totalByteCount = downloadResponse.Content.Headers.ContentLength;
        TimeSpan chunkTimeout = stallTimeout ?? TimeSpan.FromSeconds(60);
        using CancellationTokenSource stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using (Stream downloadStream = await downloadResponse.Content.ReadAsStreamAsync(cancellationToken))
        await using (FileStream partialModelFileStream = File.Create(partialModelFilePath))
        {
            byte[] copyBuffer = new byte[1 << 16];
            long downloadedByteCount = 0;
            int lastReportedPercent = -1;
            while (true)
            {
                stall.CancelAfter(chunkTimeout);
                int readByteCount;
                try { readByteCount = await downloadStream.ReadAsync(copyBuffer, stall.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Couldn't download {modelDescription}: the server sent nothing for {chunkTimeout.TotalSeconds:0} s.");
                }
                if (readByteCount == 0) break;
                downloadedByteCount += readByteCount;
                if (downloadedByteCount > maximumByteCount)
                    throw new InvalidDataException($"Couldn't download {modelDescription}: the server sent more than its {maximumByteCount} bytes.");
                await partialModelFileStream.WriteAsync(copyBuffer.AsMemory(0, readByteCount), cancellationToken);
                int downloadPercent = totalByteCount > 0 ? (int)(downloadedByteCount * 100 / totalByteCount.Value) : 0;
                if (downloadPercent != lastReportedPercent)
                {
                    lastReportedPercent = downloadPercent;
                    reportDownloadPercent(downloadPercent);
                }
            }
        }

        File.Move(partialModelFilePath, modelFilePath, overwrite: true);
    }

    /// <summary>
    /// Checks <paramref name="filePath"/> against its SHA-256 on every load: ONNX Runtime, llama.cpp and Whisper parse the file
    /// natively, so only the expected bytes go in. A wrong or corrupt file is deleted, to be downloaded again next time.
    /// </summary>
    /// <exception cref="InvalidDataException">The file doesn't match.</exception>
    public static async Task VerifyAsync(string filePath, string sha256, CancellationToken cancellationToken)
    {
        string actualSha256;
        await using (FileStream file = File.OpenRead(filePath))
            actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).ToLowerInvariant();
        if (actualSha256 == sha256) return;
        File.Delete(filePath);
        throw new InvalidDataException($"{Path.GetFileName(filePath)} doesn't match its expected hash.");
    }
}
