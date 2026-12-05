using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingTranscriberChoicesTests
{
    [Fact]
    public void WithNoServiceKey_TheListIsLocal_AndAnOfferToAddAKey()
    {
        IReadOnlyList<MeetingTranscriberChoice> choices = MeetingTranscriberChoices.For(new MeetingTranscriptionSettings(), "local", "Whisper base.en");

        Assert.Equal([new MeetingTranscriberChoice("Local (Whisper base.en)", "local", IsCurrent: true), new MeetingTranscriberChoice("Add a service key…", null)],
            choices);
    }

    [Fact]
    public void EveryServiceWithAKey_IsListedAfterLocal_InTheTraysOrder_TheCurrentOneChecked()
    {
        MeetingTranscriptionSettings transcription = new();
        transcription.GeminiCompatible.ApiKey = "g";
        transcription.ElevenLabs.ApiKey = "e";

        IReadOnlyList<MeetingTranscriberChoice> choices = MeetingTranscriberChoices.For(transcription, "gemini-compatible", "Whisper base.en");

        Assert.Equal([new MeetingTranscriberChoice("Local (Whisper base.en)", "local"), new MeetingTranscriberChoice("ElevenLabs (best for talk-over)", "elevenlabs"),
            new MeetingTranscriberChoice("Gemini-compatible", "gemini-compatible", IsCurrent: true)], choices);
    }

    [Fact]
    public void AServiceWithNoKey_IsHeardLocally()
    {
        MeetingTranscriptionSettings transcription = new();
        transcription.Deepgram.ApiKey = "d";

        Assert.Equal("local", MeetingTranscriberChoices.Resolve(transcription, "assemblyai"));
        Assert.Equal("deepgram", MeetingTranscriberChoices.Resolve(transcription, "deepgram"));
        Assert.Equal("local", MeetingTranscriberChoices.Resolve(transcription, "local"));
    }

    [Theory]
    [InlineData("local", null, "Local (Whisper small.en)")]
    [InlineData("deepgram", "Deepgram", "Connecting to Deepgram…")]
    [InlineData("openai-compatible", "OpenAI-compatible", "OpenAI-compatible, piece by piece")]
    public void TheSourceLine_AndTheConsentNotesService_FollowTheProvider(string provider, string? cloudName, string sourceLabel)
    {
        Assert.Equal(cloudName, MeetingTranscriberChoices.CloudName(provider));
        Assert.Equal(sourceLabel, MeetingTranscriberChoices.SourceLabel(provider, "Whisper small.en"));
    }

    [Fact]
    public void ASwitchToAService_AsksForTheConsentNoteAgain_AndASwitchToLocalSaysTheAudioStaysHere()
    {
        Assert.Equal("Switched to ElevenLabs: the audio now goes there, so copy the consent note again and paste it in the meeting chat.",
            MeetingTranscriberChoices.SwitchedStatus("elevenlabs", "Whisper base.en"));
        Assert.Equal("Switched to this PC (Whisper base.en): the audio no longer leaves it.",
            MeetingTranscriberChoices.SwitchedStatus("local", "Whisper base.en"));
    }

    [Fact]
    public void AServiceWhoseSettingsCantBeUsed_StartsTheMeetingOnThisPC_AndSaysWhy()
    {
        List<string> planned = [];
        MeetingTranscriberPlan PlanFor(string provider)
        {
            planned.Add(provider);
            return provider == "gemini-compatible"
                ? throw new InvalidOperationException("Set meeting.transcription.geminiCompatible.model, e.g. gemini-3.5-flash-lite.")
                : new MeetingTranscriberPlan(provider, _ => "");
        }

        (MeetingTranscriberPlan plan, string? problem) = MeetingTranscriberChoices.StartingPlan("gemini-compatible", PlanFor);

        Assert.Equal("local", plan.Provider);
        Assert.Equal(["gemini-compatible", "local"], planned);
        Assert.Equal("Couldn't use Gemini-compatible (Set meeting.transcription.geminiCompatible.model, e.g. gemini-3.5-flash-lite.), " +
            "so this PC transcribes the meeting. Check its address and model in Settings.", problem);
    }

    [Fact]
    public void AServiceThatCanBeUsed_StartsTheMeeting_WithNoProblem()
    {
        (MeetingTranscriberPlan plan, string? problem) = MeetingTranscriberChoices.StartingPlan("deepgram", provider => new MeetingTranscriberPlan(provider, _ => ""));

        Assert.Equal("deepgram", plan.Provider);
        Assert.Null(problem);
    }
}
