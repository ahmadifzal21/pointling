using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

public sealed class BackendRoutingPickerRowsTests
{
    [Fact]
    public void Rows_AreBackendsThenModels_OnlyFallbackOffersNone()
    {
        Assert.Equal(["Answer", "Fallback", "Claude", "Codex", "API format", "Dictation", "Meetings"], BackendRoutingPickerRows.All.Select(pickerRow => pickerRow.Title));
        Assert.Equal(["Claude", "Codex", "API"], BackendRoutingPickerRows.All[0].Options.Select(option => option.Label)); // No Worker.
        Assert.Equal(["Claude", "Codex", "API", "None"], BackendRoutingPickerRows.All[1].Options.Select(option => option.Label));
        Assert.DoesNotContain(BackendRoutingPickerRows.All[0].Options, option => option.Value is null);
        Assert.Contains(BackendRoutingPickerRows.All[1].Options, option => option.Value is null);
    }

    [Fact]
    public void EachRow_WritesItsOwnSetting()
    {
        ClickyConfiguration clickyConfiguration = new();

        BackendRoutingPickerRows.All[0].SetSelectedValue(clickyConfiguration, ChatBackendKind.ApiEndpoint);
        BackendRoutingPickerRows.All[1].SetSelectedValue(clickyConfiguration, null);
        BackendRoutingPickerRows.All[2].SetSelectedValue(clickyConfiguration, "opus");
        BackendRoutingPickerRows.All[3].SetSelectedValue(clickyConfiguration, null);
        BackendRoutingPickerRows.All[4].SetSelectedValue(clickyConfiguration, "anthropic");

        Assert.Equal(ChatBackendKind.ApiEndpoint, clickyConfiguration.JobRouting.Answer);
        Assert.Null(clickyConfiguration.JobRouting.Fallback);
        Assert.Equal("opus", clickyConfiguration.ClaudeCodeCli.Model);
        Assert.Null(clickyConfiguration.CodexCli.Model);
        Assert.Equal("anthropic", clickyConfiguration.ApiEndpoint.ApiFormat);
    }

    [Theory]
    [InlineData(ChatBackendKind.ClaudeCodeCli, "Claude")]
    [InlineData(ChatBackendKind.CodexCli, "Codex")]
    [InlineData(ChatBackendKind.ApiEndpoint, "API format")]
    public void OnlyTheAnsweringBackendsOwnRowIsShown(ChatBackendKind answer, string ownRowTitle)
    {
        ClickyConfiguration clickyConfiguration = new() { JobRouting = new JobBackendRouting { Answer = answer } };

        string[] shownTitles = BackendRoutingPickerRows.All.Where(pickerRow => pickerRow.IsShown(clickyConfiguration))
            .Select(pickerRow => pickerRow.Title).ToArray();

        Assert.Equal(["Answer", "Fallback", ownRowTitle, "Dictation", "Meetings"], shownTitles); // Dictation and meetings always show.
    }

    [Theory]
    [InlineData("anthropic", "Claude")]
    [InlineData("openai", "OpenAI")]
    [InlineData("typo", "OpenAI")] // Anything but "anthropic" is the OpenAI format, and its button shows selected.
    public void ApiFormatRow_ShowsTheFormatInUse(string apiFormat, string selectedLabel)
    {
        ClickyConfiguration clickyConfiguration = new() { ApiEndpoint = new ApiEndpointSettings { ApiFormat = apiFormat } };
        BackendRoutingPickerRow apiFormatRow = BackendRoutingPickerRows.All[4];

        Assert.Equal(selectedLabel, apiFormatRow.Options.Single(option => apiFormatRow.IsSelected(clickyConfiguration, option)).Label);
    }

    [Fact]
    public void Defaults_SelectExactlyOneOptionPerRow_SonnetAndLuna()
    {
        ClickyConfiguration clickyConfiguration = new();

        foreach (BackendRoutingPickerRow pickerRow in BackendRoutingPickerRows.All)
            Assert.Single(pickerRow.Options, option => pickerRow.IsSelected(clickyConfiguration, option));
        Assert.Equal("Sonnet", BackendRoutingPickerRows.All[2].Options.Single(option => BackendRoutingPickerRows.All[2].IsSelected(clickyConfiguration, option)).Label);
        Assert.Equal("Luna", BackendRoutingPickerRows.All[3].Options.Single(option => BackendRoutingPickerRows.All[3].IsSelected(clickyConfiguration, option)).Label);
    }

    [Theory]
    [InlineData("nemotron", "Nemotron")]
    [InlineData(" API ", "API")]
    [InlineData("api", "API")]
    [InlineData("parakeet", "Nemotron")] // Parakeet is gone: dictation uses Nemotron for anything else, and its choice shows checked.
    public void DictationRow_ShowsAndWritesTheSpeechModel(string speechModel, string selectedLabel)
    {
        ClickyConfiguration clickyConfiguration = new() { Dictation = new DictationSettings { SpeechModel = speechModel } };
        BackendRoutingPickerRow dictationRow = BackendRoutingPickerRows.DictationModel;

        Assert.Equal(selectedLabel, dictationRow.Options.Single(option => dictationRow.IsSelected(clickyConfiguration, option)).Label);
        dictationRow.SetSelectedValue(clickyConfiguration, "api");
        Assert.Equal("api", clickyConfiguration.Dictation.SpeechModel);
    }

    [Fact]
    public void MeetingRow_OffersEveryService_IsTrayOnly_AndTreatsATypoAsLocal()
    {
        BackendRoutingPickerRow meetingRow = BackendRoutingPickerRows.MeetingTranscription;
        ClickyConfiguration clickyConfiguration = new();

        Assert.Equal(["Local (free)", "ElevenLabs (best for talk-over)", "AssemblyAI", "Deepgram", "OpenAI-compatible", "Gemini-compatible"],
            meetingRow.Options.Select(option => option.Label));
        Assert.False(meetingRow.ShownInPanel);
        Assert.True(BackendRoutingPickerRows.DictationModel.ShownInPanel);
        meetingRow.SetSelectedValue(clickyConfiguration, "deepgram");
        Assert.Equal("deepgram", clickyConfiguration.Meeting.Transcription.Provider);
        clickyConfiguration.Meeting.Transcription.Provider = "typo";
        Assert.Equal("Local (free)", meetingRow.Options.Single(option => meetingRow.IsSelected(clickyConfiguration, option)).Label);
    }
}
