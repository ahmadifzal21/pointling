using System.Diagnostics.CodeAnalysis;
using System.IO;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging.Abstractions;

namespace Clicky.Windows.Voice;

/// <summary>
/// Foundry Local's manager is a process-wide singleton shared by the live speech model and the dictation polish model; it is
/// created once, on the first load.
/// </summary>
internal static class FoundryLocalRuntime
{
    private static Task? managerCreation;
    private static readonly object ManagerCreationLock = new();

    [ExcludeFromCodeCoverage(Justification = "Creates the process-wide Foundry Local manager for real: native runtime, the user's app data, telemetry.")]
    public static Task CreateManagerOnceAsync() =>
        CreateOnceAsync(ref managerCreation, Path.Combine(AppContext.BaseDirectory, "foundry_local.dll"), CreateManagerAsync);

    /// <summary>Loads <paramref name="nativeLibraryPath"/>, then starts <paramref name="createManager"/> once (kept in <paramref name="creation"/>).</summary>
    internal static Task CreateOnceAsync(ref Task? creation, string nativeLibraryPath, Func<Task> createManager)
    {
        // The SDK's native Configuration has a finalizer that crashes the whole process when its constructor failed (seen when
        // foundry_local.dll couldn't load its ONNX Runtime DLLs). So load the native library first: if it can't load, Foundry
        // is reported unavailable and Whisper is used, instead of Clicky crashing.
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(nativeLibraryPath, out _))
        {
            return Task.FromException(new InvalidOperationException($"Foundry Local's native runtime couldn't be loaded from {nativeLibraryPath}."));
        }

        lock (ManagerCreationLock)
        {
            // A failed creation is tried again by the next load (after a config save, say), not kept until Pointling restarts.
            if (creation is null || creation.IsFaulted || creation.IsCanceled) creation = createManager();
            return creation;
        }
    }

    internal static Microsoft.AI.Foundry.Local.Configuration CreateConfiguration()
    {
        string clickyDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky");
        return new Microsoft.AI.Foundry.Local.Configuration
        {
            AppName = "Clicky",
            AppDataDir = Path.Combine(clickyDataFolder, "foundry"),
            ModelCacheDir = Path.Combine(ModelFileDownload.ModelsFolderPath, "foundry"),
            LogsDir = Path.Combine(clickyDataFolder, "logs", "foundry"),
            LogLevel = Microsoft.AI.Foundry.Local.LogLevel.Warning,
            // Clicky keeps what it hears on the PC; Foundry may still send one minimal process event.
            DisableNonessentialTelemetry = true
        };
    }

    [ExcludeFromCodeCoverage(Justification = "Starts Foundry Local's native runtime, which writes to the user's app data and may send a telemetry event.")]
    private static Task CreateManagerAsync() => FoundryLocalManager.CreateAsync(CreateConfiguration(), NullLogger.Instance);
}
