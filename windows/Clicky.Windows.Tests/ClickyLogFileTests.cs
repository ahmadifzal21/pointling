using System.IO;
using Clicky.Windows.Configuration;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Tests;

public class ClickyLogFileTests
{
    [Fact]
    public void GetLogFilesToDelete_KeepsTheNewestSeven()
    {
        string[] logFiles = Enumerable.Range(1, 9).Select(day => Path.Combine("logs", $"clicky-202611{day:00}.log")).Reverse().ToArray();

        Assert.Equal([Path.Combine("logs", "clicky-20261102.log"), Path.Combine("logs", "clicky-20261101.log")],
            ClickyLogFile.GetLogFilesToDelete(logFiles));
        Assert.Empty(ClickyLogFile.GetLogFilesToDelete(logFiles.Take(7)));
    }

    [Fact]
    public void TeeWriter_CopiesToBoth_TimestampingEachFileLine()
    {
        StringWriter console = new(), file = new();
        ClickyLogFile.TimestampedTeeWriter tee = new(console, file, () => new DateTime(2026, 11, 6, 9, 5, 7, 42));

        tee.WriteLine("first");
        tee.Write("second ");
        tee.WriteLine("line");

        string newLine = Environment.NewLine;
        Assert.Equal($"first{newLine}second line{newLine}", console.ToString());
        Assert.Equal($"09:05:07.042 first{newLine}09:05:07.042 second line{newLine}", file.ToString());
    }

    [Fact]
    public void ResolveLogsFolderPath_UsesTheExeFolderOnlyWhenAConfigSitsBesideTheExe()
    {
        string executableDirectoryPath = Path.Combine(Path.GetTempPath(), "clicky-log-folder-" + Guid.NewGuid().ToString("N"));
        string localApplicationDataDirectoryPath = Path.Combine(executableDirectoryPath, "local-app-data");
        Directory.CreateDirectory(executableDirectoryPath);
        try
        {
            Assert.Equal(Path.Combine(localApplicationDataDirectoryPath, "Clicky", "logs"),
                ClickyLogFile.ResolveLogsFolderPath(executableDirectoryPath, localApplicationDataDirectoryPath));

            File.WriteAllText(Path.Combine(executableDirectoryPath, ClickyConfigurationStore.ConfigurationFileName), "{}");

            Assert.Equal(Path.Combine(executableDirectoryPath, "logs"),
                ClickyLogFile.ResolveLogsFolderPath(executableDirectoryPath, localApplicationDataDirectoryPath));
        }
        finally
        {
            Directory.Delete(executableDirectoryPath, recursive: true);
        }
    }

    [Fact]
    public void ConfigurationHash_IsStable_ChangesWithASetting_AndIgnoresApiKeys()
    {
        string defaultHash = ClickyLogFile.HashConfigurationWithoutApiKeys(new ClickyConfiguration());

        Assert.Matches("^[0-9a-f]{12}$", defaultHash);
        Assert.Equal(defaultHash, ClickyLogFile.HashConfigurationWithoutApiKeys(new ClickyConfiguration()));
        ClickyConfiguration configurationWithKeys = new();
        configurationWithKeys.ApiEndpoint.ApiKey = "sk-endpoint-secret";
        configurationWithKeys.Dictation.Api.ApiKey = "dpapi:dictation-secret";
        Assert.Equal(defaultHash, ClickyLogFile.HashConfigurationWithoutApiKeys(configurationWithKeys));
        Assert.NotEqual(defaultHash, ClickyLogFile.HashConfigurationWithoutApiKeys(new ClickyConfiguration { PushToTalkShortcut = "ctrl+shift+space" }));
    }

    [Fact]
    public void BuildIdentity_NamesVersionConfigurationRuntimeExeFolderAndConfigHash()
    {
        ClickyConfiguration clickyConfiguration = new();
        clickyConfiguration.ApiEndpoint.ApiKey = "sk-never-logged";

        string buildIdentity = ClickyLogFile.DescribeBuildIdentity(clickyConfiguration);

        Assert.Matches(@"^Build: \S+ (Debug|Release) \.NET \d+\.\d+\.\d+ exe=.+ config=[0-9a-f]{12}$", buildIdentity);
        Assert.Contains($".NET {Environment.Version} exe={AppContext.BaseDirectory} ", buildIdentity);
        Assert.EndsWith(ClickyLogFile.HashConfigurationWithoutApiKeys(new ClickyConfiguration()), buildIdentity);
        Assert.DoesNotContain("sk-never-logged", buildIdentity);
    }
}
