using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Voice;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in (CLICKY_MEETING_E2E=1, audible, about 2 min, calls Claude): a whole meeting through the app's own controller with
/// the real microphone, sound output, Whisper base.en, the speaker model and Claude. Two synthetic voices play through the speakers
/// as "the call": a greeting, then a question the meeting document answers. Checks the transcript, the live suggestion and
/// the notes file. Uses a copy of the user's config in memory and a temporary meetings folder; saves no audio.
/// </summary>
public sealed class MeetingEndToEndSmoke
{
    [Fact]
    public void AMeeting_TranscribesTheCall_SuggestsAnAnswerFromTheDocuments_AndWritesNotes()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_MEETING_E2E") is not { Length: > 0 }) return;
        string folder = Path.Combine(Path.GetTempPath(), $"clicky-meeting-e2e-{Guid.NewGuid():N}");
        string configCopy = Path.Combine(folder, "clicky.config.json");
        Directory.CreateDirectory(Path.Combine(folder, "meetings", "docs"));
        File.Copy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "clicky.config.json"), configCopy);
        File.WriteAllText(Path.Combine(folder, "meetings", "docs", "project brief.md"),
            "# Dashboard project\nThe new dashboard launches on Friday 12 December. The owner is Priya. Budget: 40,000 dollars.");
        float[] greeting = Speak("Hello everyone, thanks for joining the call today.", "Female");
        float[] question = Speak("Can you confirm the launch date for the new dashboard project?", "Male");

        StaTestThread.Run(() =>
        {
            using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configCopy);
            store.CurrentConfiguration.Meeting.Folder = Path.Combine(folder, "meetings");
            ModelFileDownload.UseModelsFolder(store.CurrentConfiguration.ModelsFolder);
            MeetingController controller = new(store, () => false, Dispatcher.CurrentDispatcher);
            Stopwatch clock = Stopwatch.StartNew();
            controller.Toggle();
            WaitUntil(() => controller.Panel?.Status.StartsWith("Listening") == true || controller.Panel?.Status.StartsWith("Couldn't") == true, 180);
            Console.WriteLine($"Ready after {clock.Elapsed.TotalSeconds:F1} s: {controller.Panel!.Status}");
            Assert.StartsWith("Listening", controller.Panel.Status);

            List<string> events = [];
            MeetingSession session = controller.Session!;
            session.LineAdded += line => { lock (events) events.Add($"{clock.Elapsed.TotalSeconds:F1}s line {line.Speaker}: {line.Text}"); };
            session.SuggestionChanged += suggestion =>
            {
                if (suggestion.State is MeetingSuggestionState.Done or MeetingSuggestionState.Failed or MeetingSuggestionState.Passed)
                    lock (events) events.Add($"{clock.Elapsed.TotalSeconds:F1}s suggestion {suggestion.State}: {suggestion.Text}");
            };
            Play(greeting);
            StaTestThread.WaitFor(Task.Delay(1500));
            Play(question);
            WaitUntil(() => { lock (events) return events.Any(entry => entry.Contains(" suggestion ")); }, 90);
            StaTestThread.WaitFor(Task.Delay(1000));

            controller.Toggle();
            WaitUntil(() => !controller.IsRunning, 600);
            lock (events) foreach (string entry in events) Console.WriteLine(entry);
            string notesFile = Directory.GetFiles(Path.Combine(folder, "meetings"), "*.md").Single();
            string notes = File.ReadAllText(notesFile);
            Console.WriteLine(notes);
            controller.Panel?.Close();

            lock (events)
            {
                Assert.Contains(events, entry => entry.Contains("line Speaker") && entry.Contains("launch date", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(events, entry => entry.Contains("suggestion Done") && entry.Contains("12"));
            }
            Assert.Contains("launch date", notes, StringComparison.OrdinalIgnoreCase);
        });
        Directory.Delete(folder, recursive: true);
    }

    private static void WaitUntil(Func<bool> condition, int seconds)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed.TotalSeconds < seconds) StaTestThread.WaitFor(Task.Delay(100));
        Assert.True(condition(), $"Timed out after {seconds} s.");
    }

    private static void Play(float[] samples)
    {
        byte[] bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        using RawSourceWaveStream stream = new(new MemoryStream(bytes), WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        using WaveOutEvent output = new();
        output.Init(stream);
        output.Play();
        while (output.PlaybackState == PlaybackState.Playing) StaTestThread.WaitFor(Task.Delay(50));
    }

    /// <summary>One sentence in a Windows voice of the given gender, as 16 kHz mono.</summary>
    private static float[] Speak(string sentence, string gender)
    {
        string wavFilePath = Path.Combine(Path.GetTempPath(), $"clicky-e2e-{Guid.NewGuid():N}.wav");
        try
        {
            string script = "Add-Type -AssemblyName System.Speech; $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
                            $"$synth.SelectVoiceByHints([System.Speech.Synthesis.VoiceGender]::{gender}); " +
                            "$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 16000, ([System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen), ([System.Speech.AudioFormat.AudioChannel]::Mono); " +
                            $"$synth.SetOutputToWaveFile('{wavFilePath}', $format); $synth.Speak('{sentence}'); $synth.Dispose()";
            using Process synthesis = Process.Start(new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script }, CreateNoWindow = true, UseShellExecute = false
            })!;
            Assert.True(synthesis.WaitForExit(60_000));
            using WaveFileReader reader = new(wavFilePath);
            ISampleProvider provider = reader.ToSampleProvider();
            List<float> samples = [];
            float[] buffer = new float[16000];
            int read;
            while ((read = provider.Read(buffer, 0, buffer.Length)) > 0) samples.AddRange(buffer.Take(read));
            return [.. samples];
        }
        finally
        {
            File.Delete(wavFilePath);
        }
    }
}
