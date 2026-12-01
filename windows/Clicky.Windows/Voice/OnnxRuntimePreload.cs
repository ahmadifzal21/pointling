using System.IO;

namespace Clicky.Windows.Voice;

/// <summary>
/// Kokoro and Foundry Local find onnxruntime.dll by name, and Windows ships a different build of it in System32 (Windows ML).
/// Loading the app's own copy by full path first makes every later by-name load bind to that one.
/// </summary>
internal static class OnnxRuntimePreload
{
    /// <summary>Loads <c>onnxruntime.dll</c> from <paramref name="appFolder"/> with <paramref name="tryLoad"/>; returns the log line.</summary>
    internal static string Preload(string appFolder, Func<string, bool> tryLoad)
    {
        string libraryPath = Path.Combine(appFolder, "onnxruntime.dll");
        return tryLoad(libraryPath)
            ? $"ONNX Runtime preloaded from {libraryPath}"
            : $"Warning: couldn't preload ONNX Runtime from {libraryPath}; it will be found by name.";
    }
}
