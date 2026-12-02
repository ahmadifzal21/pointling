using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in (CLICKY_MEETING_PLAY=recording.wav, CLICKY_MEETING_OUT=folder; audible, as long as the recording, calls Claude once
/// for the notes): plays a recording through the speakers while the app's own meeting controller listens, exactly as in a call
/// (sound output loopback, Silero, Parakeet, speaker labels, echo check). Automatic answers are off. Writes the notes file and
/// a timing log of every line into the output folder, for comparing transcripts against a reference or another service.
/// CLICKY_MEETING_STT=deepgram (or another provider) with CLICKY_MEETING_STT_KEY_FILE=path hears it through that paid service
/// instead; the key is read from the file and kept in memory only, encrypted, never written to the run folder.
/// CLICKY_MEETING_PEOPLE=5 sets "People on the call" (you included) as the panel's − / + would; the run folder gets "-5people".
/// </summary>
public sealed class MeetingRecordingRun
{
    [Fact]
    public void PlayARecordingThroughAMeeting_AndKeepItsTranscript()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_MEETING_PLAY") is not { Length: > 0 } recordingPath) return;
        string outputFolder = Environment.GetEnvironmentVariable("CLICKY_MEETING_OUT") ?? Path.GetDirectoryName(recordingPath)!;
        string provider = Environment.GetEnvironmentVariable("CLICKY_MEETING_STT") ?? MeetingTranscriptionSettings.LocalProvider;
        string runFolder = Path.Combine(outputFolder, $"{Path.GetFileNameWithoutExtension(recordingPath)}-clicky" +
            (provider == MeetingTranscriptionSettings.LocalProvider ? "" : "-" + provider) +
            (int.TryParse(Environment.GetEnvironmentVariable("CLICKY_MEETING_PEOPLE"), out int people) ? $"-{people}people" : ""));
        Directory.CreateDirectory(runFolder);
        File.Delete(Path.Combine(runFolder, "playing.flag"));
        string configCopy = Path.Combine(runFolder, "clicky.config.json");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "clicky.config.json"), configCopy, overwrite: true);

        StaTestThread.Run(() =>
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configCopy);
            store.CurrentConfiguration.Meeting.Folder = runFolder;
            store.CurrentConfiguration.Meeting.AutoAnswer = false;
            store.CurrentConfiguration.Meeting.ReadNames = false; // A recording has no meeting window; don't read whatever else is open.
            MeetingTranscriptionSettings transcription = store.CurrentConfiguration.Meeting.Transcription;
            transcription.Provider = provider;
            if (transcription.GetService(transcription.GetProvider()) is { } service)
                service.ApiKey = UserSecret.ProtectKey(File.ReadAllText(Environment.GetEnvironmentVariable("CLICKY_MEETING_STT_KEY_FILE")!));
            ModelFileDownload.UseModelsFolder(store.CurrentConfiguration.ModelsFolder);
            MeetingController controller = new(store, () => false, Dispatcher.CurrentDispatcher);
            controller.Toggle();
            WaitUntil(() => controller.Panel?.Status.StartsWith("Listening") == true || controller.Panel?.Status.StartsWith("Couldn't") == true, 180);
            Assert.StartsWith("Listening", controller.Panel!.Status);
            if (people > 0) controller.SetPeopleCount(people);

            List<string> log = [];
            TimeSpan playStart = TimeSpan.Zero;
            controller.Session!.LineAdded += line =>
            {
                // Start from the beginning of the recording, and how long after the line began speaking it appeared.
                double shownAfter = (controller.MeetingTime - line.Start).TotalSeconds;
                lock (log) log.Add($"{(line.Start - playStart).TotalSeconds:F1}\t{shownAfter:F1}\t{line.Speaker}\t{line.Text}");
            };
            playStart = controller.MeetingTime;
            File.WriteAllText(Path.Combine(runFolder, "playing.flag"), ""); // Another engine fed the same recording can start now.
            Play(recordingPath);
            StaTestThread.WaitFor(Task.Delay(3000)); // The last words' pause, cut and decode.

            string lastStatus = controller.Panel!.Status;
            controller.Toggle();
            WaitUntil(() => !controller.IsRunning, 900);
            Console.WriteLine($"Status before stopping: {lastStatus}");
            controller.Panel?.Close();
            lock (log) File.WriteAllLines(Path.Combine(runFolder, "lines.tsv"), ["start_s\tshown_after_s\tspeaker\ttext", .. log]);
            Console.WriteLine($"{log.Count} lines; notes in {runFolder}");
        });
    }

    private static void WaitUntil(Func<bool> condition, int seconds)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed.TotalSeconds < seconds) StaTestThread.WaitFor(Task.Delay(100));
        Assert.True(condition(), $"Timed out after {seconds} s.");
    }

    private static void Play(string wavPath)
    {
        using WaveFileReader reader = new(wavPath);
        using WaveOutEvent output = new();
        output.Init(reader);
        output.Play();
        while (output.PlaybackState == PlaybackState.Playing) StaTestThread.WaitFor(Task.Delay(100));
    }
}
