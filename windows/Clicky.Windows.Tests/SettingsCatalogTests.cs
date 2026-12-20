using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;
using Clicky.Windows.Settings;

namespace Clicky.Windows.Tests;

public sealed class SettingsCatalogTests
{
    private static readonly IReadOnlyList<SettingDescriptor> Catalog = SettingsCatalog.Create(["af_heart", "am_michael"],
        [new(MeetingChannel.Me, null, MeetingAudioDevices.DefaultLabel, true), new(MeetingChannel.Me, "usb", "USB mic", false),
         new(MeetingChannel.Them, null, MeetingAudioDevices.DefaultLabel, true), new(MeetingChannel.Them, "buds", "Headphones (Buds Pro)", false)]);

    [Fact]
    public void EverySettableConfigProperty_AppearsExactlyOnce_AndKeysAreAllOnTheKeysPage()
    {
        List<string> configurationPaths = [];
        CollectSettablePaths(typeof(ClickyConfiguration), "", configurationPaths);
        // The "service.…" switches are a second way to set who does a job, not a property of their own.
        string[] nonKeyPaths = Catalog.Where(setting => setting.Kind != SettingKind.Key && !setting.JsonPath.StartsWith("service."))
            .Select(setting => setting.JsonPath).ToArray();

        Assert.Equal(configurationPaths.Where(path => !path.EndsWith(".apiKey")).Order(), nonKeyPaths.Order());
        Assert.Equal(new ClickyConfiguration().ApiKeySlots().Select(slot => slot.SettingName).Order(),
            Catalog.Where(setting => setting.Kind == SettingKind.Key && setting.Page == SettingsCatalog.ApiKeysPage).Select(setting => setting.JsonPath).Order());
        Assert.All(Catalog.Where(setting => setting.Kind == SettingKind.Key), keySetting => Assert.EndsWith(".apiKey", keySetting.JsonPath));
        Assert.All(Catalog, setting => Assert.Contains(setting.Page, SettingsCatalog.Pages));
        Assert.All(Catalog, setting => Assert.False(string.IsNullOrWhiteSpace(setting.Help)));
        Assert.Equal("Setting.voice.kokoroSpeed", Catalog.Single(setting => setting.JsonPath == "voice.kokoroSpeed").AutomationId);
    }

    [Fact]
    public void EverySetting_RoundTripsThroughTheConfigFile()
    {
        string configurationFolder = Path.Combine(Path.GetTempPath(), "clicky-settings-catalog-test-" + Guid.NewGuid().ToString("N"));
        string configurationFilePath = Path.Combine(configurationFolder, ClickyConfigurationStore.ConfigurationFileName);
        try
        {
            // The old dictation API's address, model and key move to the custom API when the file is read, so they don't come back.
            foreach (SettingDescriptor setting in Catalog.Where(setting => setting.JsonPath is not ("dictation.api.baseUrl" or "dictation.api.model" or "dictation.api.apiKey")))
            {
                if (File.Exists(configurationFilePath)) File.Delete(configurationFilePath);
                using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configurationFilePath);
                object? changedValue = ChangedValue(setting, setting.Get(store.CurrentConfiguration));

                store.UpdateAndSave(configuration => setting.Set(configuration, changedValue));
                using ClickyConfigurationStore reloadedStore = ClickyConfigurationStore.LoadOrCreate(configurationFilePath);

                Assert.True(Equals(changedValue, setting.Get(reloadedStore.CurrentConfiguration)), $"{setting.JsonPath} did not round-trip");
                Assert.True(setting.IsShown(reloadedStore.CurrentConfiguration) || setting.JsonPath.Contains(".voice")); // A service without a voice has no voice fields.
            }
        }
        finally
        {
            Directory.Delete(configurationFolder, recursive: true);
        }
    }

    [Theory]
    [InlineData("claudeCodeCli.model")]
    [InlineData("codexCli.model")]
    [InlineData("codexCli.reasoningEffort")]
    [InlineData("modelsFolder")]
    [InlineData("meeting.folder")]
    [InlineData("agents.model")]
    public void AnEmptyBox_ClearsANullableSetting_SoItsDefaultApplies(string jsonPath)
    {
        ClickyConfiguration configuration = new();
        SettingDescriptor setting = Catalog.Single(descriptor => descriptor.JsonPath == jsonPath);

        setting.Set(configuration, "");

        Assert.Null(setting.Get(configuration));
        Assert.Contains($"\"{jsonPath.Split('.').Last()}\": null", ClickyConfigurationStore.SerializeConfigurationJson(configuration));
    }

    [Fact]
    public void AService_IsOfferedForAJobOnceItsKeyIsSavedAndCanDoIt_AndGivesItsJobsBackWhenTheKeyGoes()
    {
        ClickyConfiguration configuration = new();
        SettingDescriptor Setting(string jsonPath) => Catalog.Single(setting => setting.JsonPath == jsonPath);
        string[] Offered(string jsonPath) => Setting(jsonPath).ChoicesFor!(configuration).Select(choice => choice.Label).ToArray();
        SettingDescriptor meetings = Setting("meeting.transcription.provider");
        SettingDescriptor deepgramKey = Setting("meeting.transcription.deepgram.apiKey");
        SettingDescriptor deepgramSpeaks = Setting("service.deepgram.voice");

        Assert.Equal(["This PC (free)"], Offered("meeting.transcription.provider"));
        Assert.StartsWith(SettingsCatalog.AddServiceNote + " Free", meetings.Note!(configuration));
        Assert.False(deepgramSpeaks.IsEnabled!(configuration));

        deepgramKey.Set(configuration, "dpapi:deepgram-test-key"); // Not checked yet: offered for everything it might do.
        Assert.Equal(["This PC (free)", "Deepgram"], Offered("meeting.transcription.provider"));
        Assert.Equal(["This PC (free)", "Deepgram"], Offered("voice.voiceService"));
        Assert.Equal("", deepgramKey.Note!(configuration));

        ServiceCheck.Remember(ServiceCheck.Signature("deepgram", configuration.Meeting.Transcription.Deepgram), new(true, "Works (model nova-3).", false, "No voice on this plan."));
        Assert.Equal(["This PC (free)", "Deepgram"], Offered("dictation.speechModel"));
        Assert.Equal(["This PC (free)"], Offered("voice.voiceService"));
        Assert.False(deepgramSpeaks.IsEnabled!(configuration));
        Assert.Contains("No voice on this plan.", deepgramKey.Note!(configuration));

        Setting("service.deepgram.meetings").Set(configuration, true);
        Setting("service.deepgram.dictation").Set(configuration, true);
        Assert.Equal(("deepgram", "deepgram"), (configuration.Meeting.Transcription.Provider, configuration.Dictation.SpeechModel));
        Assert.Contains("$0.29", meetings.Note!(configuration));
        Setting("service.assemblyAi.meetings").Set(configuration, false); // Not AssemblyAI's job to give back.
        Assert.Equal("deepgram", meetings.Get(configuration));
        Setting("service.deepgram.dictation").Set(configuration, false); // Its own switch gives the job back to this PC.
        Assert.Equal(("deepgram", "nemotron"), (configuration.Meeting.Transcription.Provider, configuration.Dictation.SpeechModel));
        Setting("service.deepgram.dictation").Set(configuration, true);

        deepgramKey.Set(configuration, "");
        Assert.Equal(("local", "nemotron"), (configuration.Meeting.Transcription.Provider, configuration.Dictation.SpeechModel));
        Assert.DoesNotContain(Catalog, setting => setting.JsonPath == "service.assemblyAi.voice"); // AssemblyAI has no voice.
        Assert.True(Setting("voice.kokoroSpeed").IsAdvanced);
        Assert.False(Setting("voice.voiceService").IsAdvanced);
        Assert.False(Setting("meeting.transcription.openAiCompatible.baseUrl").IsAdvanced); // The custom API needs its address up front.
        Assert.True(Setting("meeting.transcription.elevenLabs.voiceModel").IsAdvanced);
    }

    [Fact]
    public void MeetingDevices_OfferTheDefaultThenTheListedDevicesOfTheirChannel_AndSaveTheId()
    {
        SettingDescriptor microphone = Catalog.Single(setting => setting.JsonPath == "meeting.microphoneDevice");
        SettingDescriptor output = Catalog.Single(setting => setting.JsonPath == "meeting.outputDevice");
        ClickyConfiguration configuration = new();

        Assert.Equal([new SettingChoice(MeetingAudioDevices.DefaultLabel, null), new SettingChoice("USB mic", "usb")], microphone.Choices);
        Assert.Equal([MeetingAudioDevices.DefaultLabel, "Headphones (Buds Pro)"], output.Choices.Select(choice => choice.Label));
        output.Set(configuration, "buds");
        Assert.Equal("buds", configuration.Meeting.OutputDevice);
        Assert.Null(microphone.Get(configuration));
        Assert.Equal([MeetingAudioDevices.DefaultLabel],
            SettingsCatalog.Create([]).Single(setting => setting.JsonPath == "meeting.outputDevice").Choices.Select(choice => choice.Label));
    }

    [Theory]
    [InlineData("local", "Free")]
    [InlineData("deepgram", "$0.29")]
    [InlineData("assemblyai", "$0.30")]
    [InlineData("elevenlabs", "$0.22")]
    [InlineData("openai-compatible", "$0.27")]
    [InlineData("gemini-compatible", "$0.04")]
    public void EveryServiceHasAPriceLine_AndPaidOnesSayBothSidesAreSent(string provider, string expectedPrice)
    {
        string priceNote = SettingsCatalog.MeetingPriceNote(provider);

        Assert.Contains(expectedPrice, priceNote);
        Assert.Equal(provider != "local", priceNote.Contains("132 audio hours"));
    }

    [Theory]
    [InlineData("5", null, 5)]
    [InlineData(" 200 ", null, 200)]
    [InlineData("0", "Use a whole number from 1 to 200.", null)]
    [InlineData("201", "Use a whole number from 1 to 200.", null)]
    [InlineData("2.5", "Use a whole number from 1 to 200.", null)]
    [InlineData("lots", "Type a number.", null)]
    public void WholeNumbers_AreCheckedAgainstTheirRange(string text, string? expectedError, int? expectedValue)
    {
        SettingDescriptor setting = Catalog.Single(descriptor => descriptor.JsonPath == "jobRouting.complexWordCount");

        Assert.Equal(expectedError, setting.TryParseText(text, out object? value));
        Assert.Equal(expectedValue, (int?)value);
    }

    [Fact]
    public void DecimalNumbers_TakeAPointOnACommaPcToo_AndSayTheirRange()
    {
        SettingDescriptor setting = Catalog.Single(descriptor => descriptor.JsonPath == "voice.kokoroSpeed");
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Null(setting.TryParseText("0,9", out object? commaValue));
            Assert.Equal(0.9, commaValue);
            Assert.Equal("Use a number from 0,8 to 1,2.", setting.TryParseText("1,5", out _));
            Assert.Null(setting.TryParseText("1.1", out object? pointValue)); // A point still works on a comma PC.
            Assert.Equal(1.1, pointValue);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void Text_IsTrimmed_AndShortcutsAreCheckedByTheirParser()
    {
        SettingDescriptor pushToTalk = Catalog.Single(descriptor => descriptor.JsonPath == "pushToTalkShortcut");
        SettingDescriptor dictation = Catalog.Single(descriptor => descriptor.JsonPath == "dictation.shortcut");
        SettingDescriptor plainText = Catalog.Single(descriptor => descriptor.JsonPath == "voice.whisperModel");

        Assert.Null(plainText.TryParseText("  small.en ", out object? trimmed));
        Assert.Equal("small.en", trimmed);
        Assert.Null(pushToTalk.TryParseText("ctrl+shift", out _));
        Assert.StartsWith("Use modifiers joined by +", pushToTalk.TryParseText("k", out object? refused));
        Assert.Null(refused);
        Assert.Null(dictation.TryParseText("ctrl+alt+space", out _));
        Assert.Null(dictation.TryParseText("", out _)); // Off.
        Assert.StartsWith("Use modifiers and one key", dictation.TryParseText("ctrl+alt", out _)); // The dictation shortcut needs a key.
        Assert.StartsWith("Use modifiers and one key", dictation.TryParseText("nonsense", out _));
    }

    [Fact]
    public void Values_AreFormattedForTheirBox()
    {
        SettingDescriptor setting = Catalog[0];
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Equal("1.5", setting.FormatText(1.5));
            Assert.Equal("12", setting.FormatText(12));
            Assert.Equal("12 Dec 2026 18:30", setting.FormatText(new DateTime(2026, 12, 12, 18, 30, 0)));
            Assert.Equal("text", setting.FormatText("text"));
            Assert.Equal("", setting.FormatText(null));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void KokoroVoices_AreTheNpyFilesInTheVoicesFolder_InOrder()
    {
        string voicesFolder = Path.Combine(Path.GetTempPath(), "clicky-voices-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(voicesFolder);
        try
        {
            File.WriteAllText(Path.Combine(voicesFolder, "bf_emma.npy"), "");
            File.WriteAllText(Path.Combine(voicesFolder, "af_heart.npy"), "");
            File.WriteAllText(Path.Combine(voicesFolder, "readme.txt"), "");

            Assert.Equal(["af_heart", "bf_emma"], SettingsCatalog.ListKokoroVoices(voicesFolder));
            Assert.Empty(SettingsCatalog.ListKokoroVoices(Path.Combine(voicesFolder, "missing")));
        }
        finally
        {
            Directory.Delete(voicesFolder, recursive: true);
        }
    }

    [Fact]
    public void KeySettings_ReadAndWriteTheSlotOfTheConfigurationTheyAreGiven()
    {
        SettingDescriptor keySetting = Catalog.Single(setting => setting.Page == SettingsCatalog.ApiKeysPage && setting.JsonPath == "meeting.transcription.geminiCompatible.apiKey");
        ClickyConfiguration first = new();
        ClickyConfiguration second = new();

        keySetting.Set(second, "dpapi:abc");

        Assert.Equal("", keySetting.Get(first));
        Assert.Equal("dpapi:abc", second.Meeting.Transcription.GeminiCompatible.ApiKey);
        Assert.Equal("meeting.transcription.geminiCompatible.apiKey", keySetting.KeySlotIn(second).SettingName);
        Assert.Equal("Meetings: Gemini-compatible", keySetting.Label);
    }

    // ---- helpers ----

    /// <summary>A value different from <paramref name="currentValue"/> that the setting accepts.</summary>
    private static object? ChangedValue(SettingDescriptor setting, object? currentValue) => setting.Kind switch
    {
        SettingKind.Toggle => !(bool)currentValue!,
        SettingKind.Number when setting.Step >= 1 => Equals(currentValue, (int)setting.Maximum) ? (int)setting.Minimum : (int)setting.Maximum,
        SettingKind.Number => Equals(currentValue, setting.Maximum) ? setting.Minimum : setting.Maximum,
        SettingKind.Choice => setting.Choices.First(choice => !Equals(choice.Value, currentValue)).Value,
        SettingKind.Shortcut => "ctrl+shift+k",
        SettingKind.Folder => @"C:\Clicky test folder",
        SettingKind.Key => UserSecret.ProtectKey("test-key"),
        SettingKind.ReadOnly => new DateTime(2026, 12, 12, 18, 30, 0),
        _ => "changed text"
    };

    /// <summary>The JSON path of every public property with a public setter, walking into the settings classes.</summary>
    private static void CollectSettablePaths(Type settingsType, string pathPrefix, List<string> paths)
    {
        foreach (PropertyInfo property in settingsType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.SetMethod is not { IsPublic: true }) continue;
            string path = pathPrefix + JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            bool isSettingsClass = property.PropertyType.IsClass && property.PropertyType != typeof(string)
                && property.PropertyType.Namespace == typeof(ClickyConfiguration).Namespace;
            if (isSettingsClass) CollectSettablePaths(property.PropertyType, path + ".", paths);
            else paths.Add(path);
        }
    }
}
