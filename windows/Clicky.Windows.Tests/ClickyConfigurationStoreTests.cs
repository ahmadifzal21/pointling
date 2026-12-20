using System.IO;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

public sealed class ClickyConfigurationStoreTests : IDisposable
{
    private readonly string temporaryTestDirectoryPath =
        Path.Combine(Path.GetTempPath(), "ClickyConfigurationStoreTests-" + Guid.NewGuid().ToString("N"));

    private string TemporaryConfigurationFilePath => Path.Combine(temporaryTestDirectoryPath, ClickyConfigurationStore.ConfigurationFileName);

    public void Dispose()
    {
        if (Directory.Exists(temporaryTestDirectoryPath))
        {
            Directory.Delete(temporaryTestDirectoryPath, recursive: true);
        }
    }

    [Fact]
    public void PlainApiEndpointKey_IsEncryptedInTheFile_AndAnEmptyKeyStaysEmpty()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        File.WriteAllText(TemporaryConfigurationFilePath, """{ "apiEndpoint": { "apiKey": "sk-endpoint-plain" } }""");

        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        string savedApiEndpointKey = clickyConfigurationStore.CurrentConfiguration.ApiEndpoint.ApiKey;
        Assert.StartsWith(UserSecret.KeyPrefix, savedApiEndpointKey);
        Assert.DoesNotContain("sk-endpoint-plain", File.ReadAllText(TemporaryConfigurationFilePath));
        Assert.Equal("sk-endpoint-plain", UserSecret.RevealKey(savedApiEndpointKey, "apiEndpoint.apiKey"));
        Assert.Equal("", clickyConfigurationStore.CurrentConfiguration.Dictation.Api.ApiKey);
        Assert.Equal(savedApiEndpointKey,
            ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath).CurrentConfiguration.ApiEndpoint.ApiKey); // Not encrypted twice.
    }

    [Fact]
    public void PlainMeetingServiceKeys_AreEncryptedInTheFile_EachInItsOwnSlot()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        File.WriteAllText(TemporaryConfigurationFilePath, """
            { "meeting": { "transcription": { "provider": "deepgram",
              "deepgram": { "apiKey": "dg-plain" }, "geminiCompatible": { "apiKey": "gm-plain" } } } }
            """);

        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        MeetingTranscriptionSettings transcription = clickyConfigurationStore.CurrentConfiguration.Meeting.Transcription;
        string fileText = File.ReadAllText(TemporaryConfigurationFilePath);
        Assert.DoesNotContain("dg-plain", fileText);
        Assert.DoesNotContain("gm-plain", fileText);
        Assert.Equal("dg-plain", UserSecret.RevealKey(transcription.Deepgram.ApiKey, "deepgram"));
        Assert.Equal("gm-plain", UserSecret.RevealKey(transcription.GeminiCompatible.ApiKey, "gemini"));
        Assert.False(transcription.AssemblyAi.HasKey);
        Assert.Equal("nova-3", transcription.Deepgram.Model); // Unset fields keep their defaults.
    }

    [Fact]
    public void NullVoiceServices_InAHandEditedFile_LeaveQuestionsAndTheVoiceOnThisPC()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        File.WriteAllText(TemporaryConfigurationFilePath, """{ "voice": { "speechService": null, "voiceService": null } }""");

        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        ClickyConfiguration loadedConfiguration = clickyConfigurationStore.CurrentConfiguration;
        Assert.Null(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Null(loadedConfiguration.Voice.SpeechService); // System.Text.Json keeps the null in a non-nullable string.
        Assert.Equal("", loadedConfiguration.GetServiceFor(ServiceJob.Questions));
        Assert.Equal("", loadedConfiguration.GetServiceFor(ServiceJob.Voice));
    }

    [Fact]
    public void MeetingDevices_DefaultToWindowsDefault_AndRoundTripTheirIds()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        using (ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath))
        {
            Assert.Null(store.CurrentConfiguration.Meeting.MicrophoneDevice);
            Assert.Null(store.CurrentConfiguration.Meeting.OutputDevice);
            store.UpdateAndSave(configuration =>
            {
                configuration.Meeting.MicrophoneDevice = "{0.0.1.00000000}.{mic}";
                configuration.Meeting.OutputDevice = "{0.0.0.00000000}.{buds}";
            });
        }
        Assert.Contains("\"microphoneDevice\": \"{0.0.1.00000000}.{mic}\"", File.ReadAllText(TemporaryConfigurationFilePath));

        using ClickyConfigurationStore reloaded = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        Assert.Equal("{0.0.1.00000000}.{mic}", reloaded.CurrentConfiguration.Meeting.MicrophoneDevice);
        Assert.Equal("{0.0.0.00000000}.{buds}", reloaded.CurrentConfiguration.Meeting.OutputDevice);
    }

    [Fact]
    public void ApiKeySlots_ListEveryKey_AndReadAndWriteTheirOwnField()
    {
        ClickyConfiguration configuration = new();
        IReadOnlyList<ApiKeySlot> slots = configuration.ApiKeySlots();

        Assert.Equal(
            ["apiEndpoint.apiKey", "dictation.api.apiKey", "meeting.transcription.elevenLabs.apiKey", "meeting.transcription.assemblyAi.apiKey",
             "meeting.transcription.deepgram.apiKey", "meeting.transcription.openAiCompatible.apiKey", "meeting.transcription.geminiCompatible.apiKey"],
            slots.Select(slot => slot.SettingName));
        for (int index = 0; index < slots.Count; index++) slots[index].Set($"key-{index}");

        Assert.Equal("key-0", configuration.ApiEndpoint.ApiKey);
        Assert.Equal("key-1", configuration.Dictation.Api.ApiKey);
        MeetingTranscriptionSettings transcription = configuration.Meeting.Transcription;
        Assert.Equal(["key-2", "key-3", "key-4", "key-5", "key-6"],
            new[] { transcription.ElevenLabs, transcription.AssemblyAi, transcription.Deepgram, transcription.OpenAiCompatible, transcription.GeminiCompatible }
                .Select(service => service.ApiKey));
        Assert.Equal(slots.Select(slot => slot.Get()), slots.Select((_, index) => $"key-{index}"));
        Assert.Equal("Meetings: ElevenLabs", slots[2].Title);
    }

    [Theory]
    [InlineData("deepgram", "deepgram")]
    [InlineData(" Gemini-Compatible ", "gemini-compatible")]
    [InlineData("whisper-cloud", "local")]
    [InlineData("", "local")]
    [InlineData(null, "local")]
    public void MeetingProvider_UnknownOrEmpty_IsLocal(string? provider, string expectedProvider)
    {
        MeetingTranscriptionSettings transcription = new() { Provider = provider! };

        Assert.Equal(expectedProvider, transcription.GetProvider());
    }

    [Fact]
    public void MeetingServices_HaveTheirOwnSettings_DisplayNames_AndLocalHasNone()
    {
        MeetingTranscriptionSettings transcription = new();

        Assert.Null(transcription.GetService(MeetingTranscriptionSettings.LocalProvider));
        Assert.Same(transcription.Deepgram, transcription.GetService("deepgram"));
        Assert.Same(transcription.AssemblyAi, transcription.GetService("assemblyai"));
        Assert.Same(transcription.ElevenLabs, transcription.GetService("elevenlabs"));
        Assert.Same(transcription.OpenAiCompatible, transcription.GetService("openai-compatible"));
        Assert.Same(transcription.GeminiCompatible, transcription.GetService("gemini-compatible"));
        Assert.Equal(["Local (free)", "ElevenLabs", "AssemblyAI", "Deepgram", "OpenAI-compatible", "Gemini-compatible"],
            MeetingTranscriptionSettings.Providers.Select(MeetingTranscriptionSettings.DisplayName));
        Assert.Equal("ElevenLabs (best for talk-over)", MeetingTranscriptionSettings.PickerLabel("elevenlabs"));
        Assert.Equal("Deepgram", MeetingTranscriptionSettings.PickerLabel("deepgram"));
    }

    [Fact]
    public void OldMeetingLocalModel_IsIgnored_AndDroppedOnTheNextSave()
    {
        // Meetings always use Whisper base.en now; "whisper-small" and "parakeet" were the other choices.
        ClickyConfiguration configuration = ClickyConfigurationStore.ParseConfigurationJson("""{ "meeting": { "transcription": { "localModel": "parakeet" } } }""");

        Assert.DoesNotContain("localModel", ClickyConfigurationStore.SerializeConfigurationJson(configuration));
        Assert.Equal("Whisper base.en", MeetingTranscriptionSettings.LocalModelName);
    }

    [Theory]
    [InlineData("qwen2.5-1.5b-gguf", "qwen2.5-1.5b-gguf")] // The default.
    [InlineData(" qwen2.5-0.5b ", "qwen2.5-0.5b")] // A saved lighter choice is kept.
    [InlineData("phi-4-mini", "phi-4-mini")] // Another Foundry Local alias still works.
    [InlineData("Gemma-3-4b", "qwen2.5-1.5b-gguf")]
    [InlineData("quill-0.8b", "qwen2.5-1.5b-gguf")]
    [InlineData("qwen2.5-0.5b-gguf", "qwen2.5-1.5b-gguf")]
    public void PolishModel_DefaultsToBestQuality_KeepsAValidSavedChoice_AndReadsARemovedModelAsTheDefault(string savedPolishModel, string expected)
    {
        Assert.Equal(DictationSettings.BestPolishModel, new DictationSettings().PolishModel);
        Assert.Equal(expected, new DictationSettings { PolishModel = savedPolishModel }.GetPolishModel());
    }

    [Fact]
    public void MissingFile_IsCreatedWithDefaults()
    {
        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        Assert.True(File.Exists(TemporaryConfigurationFilePath));
        Assert.Equal(ChatBackendKind.ClaudeCodeCli, clickyConfigurationStore.CurrentConfiguration.JobRouting.Answer);

        string writtenConfigurationJson = File.ReadAllText(TemporaryConfigurationFilePath);
        Assert.Contains("\"answer\": \"claude-code-cli\"", writtenConfigurationJson);
        Assert.Contains("\"speechToText\": \"foundry-local\"", writtenConfigurationJson);
        Assert.Contains("\"pushToTalkShortcut\": \"ctrl+alt\"", writtenConfigurationJson);
        Assert.DoesNotContain("ApiKey", writtenConfigurationJson); // No key fields for engines that don't exist.
        Assert.Contains("\"kokoroVoice\": \"af_heart\"", writtenConfigurationJson);
    }

    [Fact]
    public void ANewConfig_HasNoBackupOrHardQuestionAi_ButASavedOneKeepsBoth()
    {
        ClickyConfigurationStore created = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        Assert.Equal(((ChatBackendKind?)null, (ChatBackendKind?)null), (created.CurrentConfiguration.JobRouting.Fallback, created.CurrentConfiguration.JobRouting.Complex));
        Assert.Contains("\"fallback\": null", File.ReadAllText(TemporaryConfigurationFilePath));

        string savedConfigurationFilePath = Path.Combine(temporaryTestDirectoryPath, "saved.json");
        File.WriteAllText(savedConfigurationFilePath, """{"jobRouting":{"answer":"claude-code-cli","fallback":"codex-cli","complex":"codex-cli"}}""");
        ClickyConfigurationStore saved = ClickyConfigurationStore.LoadOrCreate(savedConfigurationFilePath);
        Assert.Equal((ChatBackendKind.CodexCli, ChatBackendKind.CodexCli), (saved.CurrentConfiguration.JobRouting.Fallback, saved.CurrentConfiguration.JobRouting.Complex));
    }

    [Fact]
    public void FileFromAnOlderBuild_WithRemovedVoiceKeys_StillLoads_KeepingTheUsersOtherSettings()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        File.WriteAllText(TemporaryConfigurationFilePath, """
            { "jobRouting": { "answer": "codex-cli" },
              "voice": { "textToSpeech": "edge-tts", "kokoroVoice": "bf_emma", "assemblyAiApiKey": "", "elevenLabsVoiceId": "" } }
            """);

        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        Assert.Null(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Equal(ChatBackendKind.CodexCli, clickyConfigurationStore.CurrentConfiguration.JobRouting.Answer);
        Assert.Equal("bf_emma", clickyConfigurationStore.CurrentConfiguration.Voice.KokoroVoice);
    }

    [Fact]
    public void UnknownSpeechToTextValue_IsStillAnError_AndTheFileIsLeftAlone()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        const string unknownEngineJson = "{ \"voice\": { \"speechToText\": \"assembly-ai\" } }";
        File.WriteAllText(TemporaryConfigurationFilePath, unknownEngineJson);

        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        Assert.NotNull(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Equal(unknownEngineJson, File.ReadAllText(TemporaryConfigurationFilePath));
    }

    [Fact]
    public void PartialJson_FillsInDefaults()
    {
        ClickyConfiguration parsedConfiguration = ClickyConfigurationStore.ParseConfigurationJson(
            """
            {
              // comments and trailing commas are allowed for hand editing
              "jobRouting": { "answer": "codex-cli", "pointing": "codex-cli", "fallback": null, }, // "pointing" is an old, dropped key
            }
            """);

        Assert.Equal(ChatBackendKind.CodexCli, parsedConfiguration.JobRouting.Answer);
        Assert.Null(parsedConfiguration.JobRouting.Fallback);
        Assert.Equal("ctrl+alt", parsedConfiguration.PushToTalkShortcut);
    }

    [Fact]
    public void UpdateAndSave_PersistsAndNotifies()
    {
        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        ClickyConfiguration? configurationReceivedByListener = null;
        clickyConfigurationStore.ConfigurationChanged += changedConfiguration => configurationReceivedByListener = changedConfiguration;

        clickyConfigurationStore.UpdateAndSave(configuration =>
            configuration.JobRouting.SetBackendForJob(CompanionJobKind.Answer, ChatBackendKind.ApiEndpoint));

        Assert.NotNull(configurationReceivedByListener);
        ClickyConfigurationStore reloadedConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        Assert.Equal(ChatBackendKind.ApiEndpoint, reloadedConfigurationStore.CurrentConfiguration.JobRouting.Answer);
    }

    [Fact]
    public void BrokenFile_FallsBackToDefaults_AndIsNotOverwritten()
    {
        Directory.CreateDirectory(temporaryTestDirectoryPath);
        const string brokenConfigurationJson = "{ \"jobRouting\": { \"answer\": \"not-a-backend\" } }";
        File.WriteAllText(TemporaryConfigurationFilePath, brokenConfigurationJson);

        ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        clickyConfigurationStore.UpdateAndSave(configuration => configuration.PushToTalkShortcut = "ctrl+shift");

        Assert.NotNull(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Equal(brokenConfigurationJson, File.ReadAllText(TemporaryConfigurationFilePath));
    }
    private void EditFileByHand(string oldText, string newText) =>
        File.WriteAllText(TemporaryConfigurationFilePath, File.ReadAllText(TemporaryConfigurationFilePath).Replace(oldText, newText));

    [Fact]
    public void HandEdit_IsReloadedAndNotified_Once()
    {
        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        List<string> whisperModelsReceivedByListener = [];
        clickyConfigurationStore.ConfigurationChanged += changedConfiguration => whisperModelsReceivedByListener.Add(changedConfiguration.Voice.WhisperModel);

        EditFileByHand("\"base.en\"", "\"small.en\"");

        Assert.True(clickyConfigurationStore.ReloadFromDisk());
        Assert.False(clickyConfigurationStore.ReloadFromDisk()); // Nothing new on disk.
        Assert.Equal(["small.en"], whisperModelsReceivedByListener);
        Assert.Equal("small.en", clickyConfigurationStore.CurrentConfiguration.Voice.WhisperModel);
    }

    [Fact]
    public void OwnSave_IsNotMistakenForAHandEdit()
    {
        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        clickyConfigurationStore.UpdateAndSave(configuration => configuration.PushToTalkShortcut = "ctrl+shift");

        Assert.False(clickyConfigurationStore.ReloadFromDisk());
    }

    [Fact]
    public void TraySave_AfterAHandEdit_KeepsTheHandEdit()
    {
        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        EditFileByHand("\"base.en\"", "\"small.en\"");
        clickyConfigurationStore.ReloadFromDisk();

        clickyConfigurationStore.UpdateAndSave(configuration =>
            configuration.JobRouting.SetBackendForJob(CompanionJobKind.Answer, ChatBackendKind.ApiEndpoint));

        ClickyConfiguration savedConfiguration = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath).CurrentConfiguration;
        Assert.Equal("small.en", savedConfiguration.Voice.WhisperModel);
        Assert.Equal(ChatBackendKind.ApiEndpoint, savedConfiguration.JobRouting.Answer);
    }

    [Fact]
    public void BrokenHandEdit_KeepsSettingsAndTheFile_UntilItIsFixed()
    {
        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
        int notificationCount = 0;
        clickyConfigurationStore.ConfigurationChanged += _ => notificationCount++;
        EditFileByHand("\"base.en\"", "\"small.en"); // Saved mid-edit: unterminated string.
        string brokenConfigurationJson = File.ReadAllText(TemporaryConfigurationFilePath);

        Assert.False(clickyConfigurationStore.ReloadFromDisk());
        Assert.NotNull(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Equal("base.en", clickyConfigurationStore.CurrentConfiguration.Voice.WhisperModel);
        clickyConfigurationStore.UpdateAndSave(configuration => configuration.PushToTalkShortcut = "ctrl+shift");
        Assert.Equal(brokenConfigurationJson, File.ReadAllText(TemporaryConfigurationFilePath)); // Tray save didn't clobber it.

        EditFileByHand("\"small.en", "\"small.en\"");
        Assert.True(clickyConfigurationStore.ReloadFromDisk());
        Assert.Null(clickyConfigurationStore.ConfigurationLoadErrorMessage);
        Assert.Equal("small.en", clickyConfigurationStore.CurrentConfiguration.Voice.WhisperModel);
        Assert.Equal(2, notificationCount); // The tray change and the fixed edit.
    }

    [Fact]
    public void WatchForHandEdits_AppliesAnEditorSave_OnTheDispatcherThread()
    {
        StaTestThread.Run(() =>
        {
            using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);
            int dispatcherThreadId = Environment.CurrentManagedThreadId;
            TaskCompletionSource<(string WhisperModel, int ThreadId)> reloaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            clickyConfigurationStore.ConfigurationChanged += changedConfiguration =>
                reloaded.TrySetResult((changedConfiguration.Voice.WhisperModel, Environment.CurrentManagedThreadId));
            clickyConfigurationStore.WatchForHandEdits(System.Windows.Threading.Dispatcher.CurrentDispatcher);

            EditFileByHand("\"base.en\"", "\"small.en\"");
            StaTestThread.WaitFor(reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Equal(("small.en", dispatcherThreadId), reloaded.Task.Result);
        });
    }
}
