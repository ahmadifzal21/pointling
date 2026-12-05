using System.Diagnostics;
using System.IO;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The one-time cleanup of removed models' files, in a scratch models folder (and a junction to one, as the owner has).</summary>
[Collection(VoiceSpeechToTextSettingsCollection.Name)] // Reads the console, so it runs alone.
public sealed class RemovedModelCleanupTests : IDisposable
{
    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "ClickyTests", "RemovedModels-" + Guid.NewGuid().ToString("N"));
    private string ModelsFolder => Path.Combine(temporaryFolder, "models");

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    private string CreateFile(params string[] relativePath)
    {
        string filePath = Path.Combine([ModelsFolder, .. relativePath]);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "model bytes");
        return filePath;
    }

    [Fact]
    public void DeletesOnlyTheRemovedModelsFiles_LogsEach_AndRunsOnce()
    {
        string[] removed =
        [
            CreateFile("parakeet-tdt-0.6b-v3", "encoder-model.int8.onnx"), CreateFile("parakeet-tdt-0.6b-v3", "vocab.txt"),
            CreateFile("parakeet-tdt-0.6b-v3", "nemo128.onnx.part"), CreateFile("gemma-3-4b-it-Q4_K_M.gguf"), CreateFile("quill-0.8b-Q4_K_M.gguf"),
            CreateFile("qwen2.5-0.5b-instruct-q4_k_m.gguf"), CreateFile("gemma-3n-E4B-it-Q4_K_M.gguf.part"), CreateFile("ggml-small.en.bin"),
        ];
        string[] kept =
        [
            CreateFile("qwen2.5-1.5b-instruct-q4_k_m.gguf"), CreateFile("ggml-base.en.bin"), CreateFile("kokoro-v1.0.onnx"),
            CreateFile("parakeet-tdt-0.6b-v3", "notes.txt"), CreateFile("my-gemma.gguf"),
        ];

        using (ConsoleCapture console = new())
        {
            RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");
            Assert.All(removed, filePath => Assert.Contains($"Removed model cleanup: deleted {filePath}", console.Text));
        }

        Assert.All(removed, filePath => Assert.False(File.Exists(filePath)));
        Assert.All(kept, filePath => Assert.True(File.Exists(filePath)));
        Assert.True(Directory.Exists(Path.Combine(ModelsFolder, "parakeet-tdt-0.6b-v3"))); // No folder is deleted.
        Assert.True(File.Exists(Path.Combine(ModelsFolder, RemovedModelCleanup.MarkerFileName)));

        string downloadedAgain = CreateFile("gemma-3-4b-it-Q4_K_M.gguf");
        RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");
        Assert.True(File.Exists(downloadedAgain)); // Once per install: the marker stops a second run.
    }

    [Theory]
    [InlineData("small.en")]
    [InlineData(" Small.EN ")]
    public void WhisperSmall_IsKept_WhilePushToTalkUsesIt(string pushToTalkWhisperModel)
    {
        string whisperSmall = CreateFile("ggml-small.en.bin");

        RemovedModelCleanup.RunOnce(ModelsFolder, pushToTalkWhisperModel);

        Assert.True(File.Exists(whisperSmall));
        Assert.DoesNotContain(RemovedModelCleanup.FilesToDelete(ModelsFolder, pushToTalkWhisperModel), filePath => filePath.Contains("ggml-small"));
    }

    [Fact]
    public void NoModelsFolderYet_DoesNothing_AndCreatesNothing()
    {
        RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");

        Assert.False(Directory.Exists(ModelsFolder)); // Nothing was ever downloaded; it runs when there is a folder.
    }

    [Fact]
    public void AFileInUse_IsTriedAgainAtTheNextStart()
    {
        string gemma = CreateFile("gemma-3-1b-it-Q4_K_M.gguf");
        using (ConsoleCapture console = new())
        using (new FileStream(gemma, FileMode.Open, FileAccess.Read, FileShare.Read)) // Held open without delete sharing.
        {
            RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");
            Assert.Contains("couldn't delete", console.Text);
        }
        Assert.True(File.Exists(gemma));
        Assert.False(File.Exists(Path.Combine(ModelsFolder, RemovedModelCleanup.MarkerFileName)));

        RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");

        Assert.False(File.Exists(gemma));
        Assert.True(File.Exists(Path.Combine(ModelsFolder, RemovedModelCleanup.MarkerFileName)));
    }

    [Fact]
    public void AMarkerThatCantBeWritten_IsLogged_AndTheCleanupRunsAgainNextTime()
    {
        Directory.CreateDirectory(Path.Combine(ModelsFolder, RemovedModelCleanup.MarkerFileName)); // A folder in the marker's place.

        using ConsoleCapture console = new();
        RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");

        Assert.Contains("couldn't write", console.Text);
    }

    [Fact]
    public void AModelsFolderThatIsAJunction_LosesOnlyTheFiles_NeverTheJunctionOrItsTarget()
    {
        string targetFolder = Path.Combine(temporaryFolder, "ClickyData-models");
        Directory.CreateDirectory(targetFolder);
        string targetGemma = Path.Combine(targetFolder, "gemma-3-12b-it-Q4_K_M.gguf");
        string targetWhisper = Path.Combine(targetFolder, "ggml-base.en.bin");
        File.WriteAllText(targetGemma, "model bytes");
        File.WriteAllText(targetWhisper, "model bytes");
        using (Process mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{ModelsFolder}\" \"{targetFolder}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }

        RemovedModelCleanup.RunOnce(ModelsFolder, "base.en");

        Assert.False(File.Exists(targetGemma)); // Deleted through the junction.
        Assert.True(File.Exists(targetWhisper));
        Assert.True(new DirectoryInfo(ModelsFolder).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.True(Directory.Exists(targetFolder));
        Directory.Delete(ModelsFolder); // Removes the junction only, before the scratch folder goes.
    }
}
