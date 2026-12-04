using System.IO;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in (CLICKY_PARAKEET_FOLDER=folder of 16 kHz mono .wav files): writes each file's words, heard by local Parakeet, to a
/// .txt beside it. Used as the answer key for single-speaker clips in transcription tests: a fourth engine, so none of the
/// services being compared marks its own work. Runs on this PC; nothing is sent anywhere.
/// </summary>
public sealed class ParakeetReferenceTranscripts
{
    [Fact]
    public void WriteWhatEachClipSays()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_PARAKEET_FOLDER") is not { Length: > 0 } folder) return;
        ClickyConfiguration userConfiguration = ClickyConfigurationStore.ParseConfigurationJson(File.ReadAllText(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "clicky.config.json")));
        ModelFileDownload.UseModelsFolder(userConfiguration.ModelsFolder);
        using ParakeetTranscriber parakeet = new();
        parakeet.Prepare(userConfiguration.Voice);
        parakeet.LoadTask.GetAwaiter().GetResult();
        Assert.True(parakeet.IsReady, "Parakeet didn't load.");
        foreach (string wavPath in Directory.GetFiles(folder, "*.wav").Order())
        {
            using WaveFileReader reader = new(wavPath);
            ISampleProvider samples = reader.ToSampleProvider();
            float[] audio = new float[(int)(reader.SampleCount)];
            int read = samples.Read(audio, 0, audio.Length);
            string text = parakeet.TranscribeAsync(audio[..read], CancellationToken.None).GetAwaiter().GetResult();
            File.WriteAllText(Path.ChangeExtension(wavPath, ".txt"), text.Trim());
            Console.WriteLine($"{Path.GetFileName(wavPath)}: {text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length} words");
        }
    }
}
