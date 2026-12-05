using System.IO;

namespace Clicky.Windows.Voice;

/// <summary>
/// Once per models folder (a marker file there remembers it): deletes the files Pointling itself downloaded for models it no
/// longer offers, by their exact names: Parakeet's four files (dictation and meetings), the dropped GGUF correction models, and
/// Whisper small.en (once a meeting choice) unless push-to-talk's <c>voice.whisperModel</c> is small.en. Nothing else is
/// touched, no folder is deleted, and a file reached through a junction (the models folder often is one) is deleted only there.
/// </summary>
internal static class RemovedModelCleanup
{
    public const string MarkerFileName = "removed-models-cleanup-1.done";

    private const string ParakeetFolderName = "parakeet-tdt-0.6b-v3";
    private static readonly string[] ParakeetFileNames = ["nemo128.onnx", "decoder_joint-model.int8.onnx", "vocab.txt", "encoder-model.int8.onnx"];

    private static readonly string[] RemovedGgufFileNames =
    [
        "quill-0.8b-Q4_K_M.gguf", "gemma-3-1b-it-Q4_K_M.gguf", "gemma-3-4b-it-Q4_K_M.gguf", "gemma-3-12b-it-Q4_K_M.gguf",
        "gemma-3n-E2B-it-Q4_K_M.gguf", "gemma-3n-E4B-it-Q4_K_M.gguf", "qwen2.5-0.5b-instruct-q4_k_m.gguf",
    ];

    private const string WhisperSmallModelName = "small.en";

    /// <summary>The files to delete in <paramref name="modelsFolderPath"/>, each with the ".part" a cut-off download leaves.</summary>
    internal static IReadOnlyList<string> FilesToDelete(string modelsFolderPath, string pushToTalkWhisperModel)
    {
        List<string> fileNames = [.. ParakeetFileNames.Select(fileName => Path.Combine(ParakeetFolderName, fileName)), .. RemovedGgufFileNames];
        if (!string.Equals(pushToTalkWhisperModel.Trim(), WhisperSmallModelName, StringComparison.OrdinalIgnoreCase))
            fileNames.Add($"ggml-{WhisperSmallModelName}.bin");
        return [.. fileNames.SelectMany(fileName => new[] { fileName, fileName + ".part" }).Select(fileName => Path.Combine(modelsFolderPath, fileName))];
    }

    /// <summary>Deletes them once, logging each; a file that can't be deleted now (in use) is tried again at the next start.</summary>
    public static void RunOnce(string modelsFolderPath, string pushToTalkWhisperModel)
    {
        string markerFilePath = Path.Combine(modelsFolderPath, MarkerFileName);
        if (!Directory.Exists(modelsFolderPath) || File.Exists(markerFilePath)) return;
        bool isEveryFileGone = true;
        foreach (string filePath in FilesToDelete(modelsFolderPath, pushToTalkWhisperModel))
        {
            if (!File.Exists(filePath)) continue;
            try
            {
                File.Delete(filePath); // A link is removed itself; what it points to stays.
                Console.WriteLine($"Removed model cleanup: deleted {filePath}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                isEveryFileGone = false;
                Console.WriteLine($"Removed model cleanup: couldn't delete {filePath} ({exception.Message}); trying again at the next start.");
            }
        }
        if (!isEveryFileGone) return;
        try
        {
            File.WriteAllText(markerFilePath, "Pointling deleted the files of the models it no longer offers (Parakeet, Gemma, Quill, " +
                "Qwen 2.5 0.5B GGUF, Whisper small.en for meetings). Delete this file to run that cleanup again.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Removed model cleanup: couldn't write {markerFilePath} ({exception.Message}); it runs again at the next start.");
        }
    }
}
