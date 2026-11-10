using Clicky.Windows.Configuration;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

public sealed class BackendRoutingPickerRowsTests
{
    [Fact]
    public void Rows_AreBackendsThenModels_OnlyFallbackOffersNone()
    {
        Assert.Equal(["Answer", "Fallback", "Claude", "Codex", "API format"], BackendRoutingPickerRows.All.Select(pickerRow => pickerRow.Title));
        Assert.Equal(["Claude", "Codex", "Worker", "API"], BackendRoutingPickerRows.All[0].Options.Select(option => option.Label));
        Assert.DoesNotContain(BackendRoutingPickerRows.All[0].Options, option => option.Value is null);
        Assert.Contains(BackendRoutingPickerRows.All[1].Options, option => option.Value is null);
    }

    [Fact]
    public void EachRow_WritesItsOwnSetting()
    {
        ClickyConfiguration clickyConfiguration = new();

        BackendRoutingPickerRows.All[0].SetSelectedValue(clickyConfiguration, ChatBackendKind.CloudflareWorker);
        BackendRoutingPickerRows.All[1].SetSelectedValue(clickyConfiguration, null);
        BackendRoutingPickerRows.All[2].SetSelectedValue(clickyConfiguration, "opus");
        BackendRoutingPickerRows.All[3].SetSelectedValue(clickyConfiguration, null);
        BackendRoutingPickerRows.All[4].SetSelectedValue(clickyConfiguration, "anthropic");

        Assert.Equal(ChatBackendKind.CloudflareWorker, clickyConfiguration.JobRouting.Answer);
        Assert.Null(clickyConfiguration.JobRouting.Fallback);
        Assert.Equal("opus", clickyConfiguration.ClaudeCodeCli.Model);
        Assert.Null(clickyConfiguration.CodexCli.Model);
        Assert.Equal("anthropic", clickyConfiguration.ApiEndpoint.ApiFormat);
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
}
