using System.IO;
using Clicky.Windows.Configuration;
using Clicky.Windows.Logging;

namespace Clicky.Windows.Tests;

public class ClickyLogFileTests
{
    [Fact]
    public void GetLogFilesToDelete_TakesFilesDatedMoreThanSevenDaysBack_HoweverFewThereAre()
    {
        static string LogPath(string name) => Path.Combine("logs", name);
        DateTime today = new(2026, 11, 28, 9, 30, 0);
        string[] logFiles = [LogPath("clicky-20261118.log"), LogPath("clicky-20261119.log"), LogPath("clicky-20261120.log"),
            LogPath("clicky-20261121.log"), LogPath("clicky-20261128.log"), LogPath("clicky-notes.log")];

        // 10, 9 and 8 days old go; 7 days old stays, as do today's and a file whose name holds no date.
        Assert.Equal([LogPath("clicky-20261118.log"), LogPath("clicky-20261119.log"), LogPath("clicky-20261120.log")],
            ClickyLogFile.GetLogFilesToDelete(logFiles, today, LogPath("clicky-20261128.log")));
    }

    [Fact]
    public void GetLogFilesToDelete_NeverTakesTheOpenFile_EvenAnOldOne()
    {
        string openLogPath = Path.Combine("logs", "clicky-20261101.log"); // A day whose next file couldn't be opened.

        Assert.Empty(ClickyLogFile.GetLogFilesToDelete([openLogPath], new DateTime(2026, 11, 28), openLogPath.ToUpperInvariant()));
    }

    [Fact]
    public void TeeWriter_ASessionAcrossMidnight_WritesEachDayToItsOwnFile()
    {
        DateTime now = new(2026, 11, 27, 23, 59, 59, 500);
        StringWriter console = new(), firstDayFile = new();
        Dictionary<DateTime, StringWriter> openedDayFiles = [];
        ClickyLogFile.TimestampedTeeWriter tee = new(console, firstDayFile, () => now,
            day => openedDayFiles[day.Date] = new StringWriter());

        tee.Write("before ");
        now = now.AddSeconds(1); // Midnight passes mid-line: the line stays in the file it started in.
        tee.WriteLine("midnight");
        tee.WriteLine("after");

        string newLine = Environment.NewLine;
        Assert.Equal($"23:59:59.500 before midnight{newLine}", firstDayFile.ToString());
        Assert.Equal([new DateTime(2026, 11, 28)], openedDayFiles.Keys);
        Assert.Equal($"00:00:00.500 after{newLine}", openedDayFiles[new DateTime(2026, 11, 28)].ToString());
        Assert.Equal($"before midnight{newLine}after{newLine}", console.ToString());
    }

    [Fact]
    public void TeeWriter_WhenTheNewDaysFileCannotBeOpened_SaysSoOnceAndKeepsTheOldFile()
    {
        DateTime now = new(2026, 11, 27, 23, 0, 0);
        StringWriter console = new(), file = new();
        int openAttempts = 0;
        ClickyLogFile.TimestampedTeeWriter tee = new(console, file, () => now,
            _ => { openAttempts++; throw new IOException("disk full"); });

        now = now.AddHours(2);
        tee.WriteLine("one");
        tee.WriteLine("two");

        Assert.Equal(1, openAttempts);
        Assert.Contains("Pointling couldn't start the log file for 2026-11-28; still writing to the last one: disk full", console.ToString());
        Assert.Contains("01:00:00.000 two", file.ToString());

        StringWriter onlyFile = new(); // Without a way to open day files (tests), one file takes every day.
        ClickyLogFile.TimestampedTeeWriter singleFileTee = new(new StringWriter(), onlyFile, () => now);
        now = now.AddDays(1);
        singleFileTee.WriteLine("next day");
        Assert.Contains("next day", onlyFile.ToString());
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
