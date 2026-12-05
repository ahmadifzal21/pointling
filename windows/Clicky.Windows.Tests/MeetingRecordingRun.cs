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
/// (sound output loopback, Silero, Whisper base.en, speaker labels, echo check). Automatic answers are off. Writes the notes file and
/// a timing log of every line into the output folder, for comparing transcripts against a reference or another service.
/// CLICKY_MEETING_STT=deepgram (or another provider) with CLICKY_MEETING_STT_KEY_FILE=path hears it through that paid service
/// instead; the key is read from the file and kept in memory only, encrypted, never written to the run folder.
/// CLICKY_MEETING_PEOPLE=5 sets "People on the call" (you included) as the panel's − / + would; the run folder gets "-5people".
/// CLICKY_MEETING_ECHO=off switches the echo canceller off, as with headphones; the run folder gets "-echooff". Every "Me" line
/// of such a run is the speakers coming back through the mic: the count is printed.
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
            (int.TryParse(Environment.GetEnvironmentVariable("CLICKY_MEETING_PEOPLE"), out int people) ? $"-{people}people" : "") +
            (Environment.GetEnvironmentVariable("CLICKY_MEETING_ECHO") == "off" ? "-echooff" : ""));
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
            if (Environment.GetEnvironmentVariable("CLICKY_MEETING_ECHO") == "off") controller.EchoCanceller!.Enabled = false;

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
            Console.WriteLine($"{log.Count} lines ({log.Count(entry => entry.Split('\t')[2] == "Me")} \"Me\"); notes in {runFolder}");
        });
    }

    /// <summary>
    /// Opt-in (CLICKY_MEETING_LISTEN_MINUTES=10, CLICKY_MEETING_OUT=folder, plus CLICKY_MEETING_STT and its key file): joins the
    /// meeting already running on this PC the way Clicky does, with names read from the meeting window, for that long. It keeps
    /// timings and speaker labels only, no words, and prints counts: a real call's transcript is the user's, not a test log's.
    /// The notes file is written as usual, into the output folder.
    /// </summary>
    [Fact]
    public void ListenToALiveMeeting_AndKeepItsTimings()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CLICKY_MEETING_LISTEN_MINUTES"), out int minutes)) return;
        string provider = Environment.GetEnvironmentVariable("CLICKY_MEETING_STT") ?? MeetingTranscriptionSettings.LocalProvider;
        string runFolder = Path.Combine(Environment.GetEnvironmentVariable("CLICKY_MEETING_OUT")!, $"live-{DateTime.Now:HHmm}-{provider}");
        Directory.CreateDirectory(runFolder);
        string configCopy = Path.Combine(runFolder, "clicky.config.json");
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "clicky.config.json"), configCopy, overwrite: true);

        StaTestThread.Run(() =>
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configCopy);
            store.CurrentConfiguration.Meeting.Folder = runFolder;
            store.CurrentConfiguration.Meeting.AutoAnswer = false;
            store.CurrentConfiguration.Meeting.ReadNames = true;
            store.CurrentConfiguration.LogText = false;
            MeetingTranscriptionSettings transcription = store.CurrentConfiguration.Meeting.Transcription;
            transcription.Provider = provider;
            if (transcription.GetService(transcription.GetProvider()) is { } service)
                service.ApiKey = UserSecret.ProtectKey(File.ReadAllText(Environment.GetEnvironmentVariable("CLICKY_MEETING_STT_KEY_FILE")!));
            ModelFileDownload.UseModelsFolder(store.CurrentConfiguration.ModelsFolder);
            MeetingController controller = new(store, () => false, Dispatcher.CurrentDispatcher);
            controller.Toggle();
            WaitUntil(() => controller.Panel?.Status.StartsWith("Listening") == true || controller.Panel?.Status.StartsWith("Couldn't") == true, 180);
            Assert.StartsWith("Listening", controller.Panel!.Status);

            List<string> log = [];
            controller.Session!.LineAdded += line =>
            {
                double shownAfter = (controller.MeetingTime - line.Start).TotalSeconds;
                lock (log) log.Add($"{line.Start.TotalSeconds:F1}	{shownAfter:F1}	{line.Speaker}");
            };
            // Until the time is up, or someone presses Stop & save on the panel.
            for (int waited = 0; waited < minutes * 60 && controller.IsRunning; waited++) StaTestThread.WaitFor(Task.Delay(1000));

            string lastStatus = controller.Panel?.Status ?? "stopped from the panel";
            int peopleShown = controller.Panel?.PeopleCount ?? 0;
            if (controller.IsRunning) controller.Toggle();
            WaitUntil(() => !controller.IsRunning, 900);
            controller.Panel?.Close();
            lock (log)
            {
                File.WriteAllLines(Path.Combine(runFolder, "timings.tsv"), ["start_s	shown_after_s	speaker", .. log]);
                Console.WriteLine($"{log.Count} lines, {log.Select(entry => entry.Split('	')[2]).Distinct().Count()} labels live; " +
                    $"people shown {peopleShown}; status before stopping: {(lastStatus.StartsWith("Listening") ? "listening" : "a service or key problem")}");
            }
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
