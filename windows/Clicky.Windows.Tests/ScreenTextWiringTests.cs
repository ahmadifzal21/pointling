using System.IO;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

public sealed class ScreenTextWiringTests : IDisposable
{
    private readonly string temporaryTestDirectoryPath =
        Path.Combine(Path.GetTempPath(), "ScreenTextWiringTests-" + Guid.NewGuid().ToString("N"));

    private string TemporaryConfigurationFilePath => Path.Combine(temporaryTestDirectoryPath, ClickyConfigurationStore.ConfigurationFileName);

    public void Dispose()
    {
        if (Directory.Exists(temporaryTestDirectoryPath))
        {
            Directory.Delete(temporaryTestDirectoryPath, recursive: true);
        }
    }

    [Fact]
    public void ReadScreenText_IsOnByDefault_AndWrittenToANewFile()
    {
        Assert.True(new ClickyConfiguration().ReadScreenText);
        Assert.True(ClickyConfigurationStore.ParseConfigurationJson("{}").ReadScreenText);

        using ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        Assert.True(clickyConfigurationStore.CurrentConfiguration.ReadScreenText);
        Assert.Contains("\"readScreenText\": true", File.ReadAllText(TemporaryConfigurationFilePath));
    }

    [Fact]
    public void ReadScreenText_TurnedOff_SurvivesSaveAndReload()
    {
        using (ClickyConfigurationStore clickyConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath))
        {
            clickyConfigurationStore.UpdateAndSave(configuration => configuration.ReadScreenText = false);
        }

        using ClickyConfigurationStore reloadedConfigurationStore = ClickyConfigurationStore.LoadOrCreate(TemporaryConfigurationFilePath);

        Assert.False(reloadedConfigurationStore.CurrentConfiguration.ReadScreenText);
        Assert.False(ClickyConfigurationStore.ParseConfigurationJson("{ \"readScreenText\": false }").ReadScreenText);
    }
}
