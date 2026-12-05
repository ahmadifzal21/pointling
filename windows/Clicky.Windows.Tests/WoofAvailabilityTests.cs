using Clicky.Windows.Configuration;
using Clicky.Windows.Guide;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Settings;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Tests that flip <see cref="WoofSpeaker.IsAvailableInThisBuild"/> (process-wide) run alone, after the rest.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WoofAvailabilityCollection
{
    public const string Name = "Woof Juno availability switch";
}

/// <summary>A build with Woof switched off: a saved Woof reads as Kokoro, and neither the tour nor Settings offers it.</summary>
[Collection(WoofAvailabilityCollection.Name)]
public sealed class WoofAvailabilityTests : IDisposable
{
    private static readonly VoiceSettings WoofAccepted = new() { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true };

    public WoofAvailabilityTests() => WoofSpeaker.IsAvailableInThisBuild = false;

    public void Dispose() => WoofSpeaker.IsAvailableInThisBuild = true;

    [Fact]
    public void ASavedWoof_ReadsAsKokoro_AndNothingIsSetUpOrAsked()
    {
        KokoroLocalSpeakerTests.RecordingFallbackSpeaker kokoro = new();
        int starts = 0, licenseAsks = 0;
        WoofSpeaker speaker = new(kokoro, (_, _) => { starts++; return Task.FromException<IWoofVoice>(new InvalidOperationException("not in this build")); },
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", []);
        speaker.LicenseNeeded += () => licenseAsks++;

        speaker.Prepare(WoofAccepted);
        speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno }); // Not accepted: still nothing to ask.

        Assert.Equal(TextToSpeechEngineKind.Kokoro, WoofSpeaker.EngineToUse(WoofAccepted));
        Assert.Equal((0, 0), (starts, licenseAsks));
        Assert.Equal(["load", "load"], kokoro.Calls);
        Assert.False(speaker.IsWoofReady);

        WoofSpeaker.IsAvailableInThisBuild = true; // The same settings in a build with Woof.
        Assert.Equal(TextToSpeechEngineKind.WoofJuno, WoofSpeaker.EngineToUse(WoofAccepted));
    }

    [Fact]
    public void TheTour_OffersKokoroOnly_WithNoLicenceToRead()
    {
        GuideStep voice = TalkChapter.Steps(new ClickyConfiguration())[^1];
        Assert.Equal(TalkChapter.VoiceStepId, voice.Id);
        Assert.Equal(["Kokoro"], voice.Choices.Select(choice => choice.Label));
        Assert.Null(voice.Action);
        Assert.DoesNotContain("Woof", voice.Body);
        Assert.True(voice.Body.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 26);
        Assert.True(voice.IsDone(new GuideSignal.ChoiceMade(TalkChapter.VoiceStepId, TalkChapter.KokoroChoice)));
    }

    [Fact]
    public void Settings_HasNoEngineOrLicenceRow()
    {
        IReadOnlyList<SettingDescriptor> catalog = SettingsCatalog.Create(["af_heart"]);
        Assert.DoesNotContain(catalog, setting => setting.JsonPath is "voice.voiceEngine" or "voice.woofLicenseAccepted");
        Assert.Contains(catalog, setting => setting.JsonPath == "voice.kokoroVoice");
    }
}
