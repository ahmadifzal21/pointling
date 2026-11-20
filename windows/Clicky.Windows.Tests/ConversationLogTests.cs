using System.Globalization;
using System.IO;
using Clicky.Windows.Companion;

namespace Clicky.Windows.Tests;

public sealed class ConversationLogTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "clicky-history-test-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset now = new(2026, 11, 19, 14, 14, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 19, 14, 14, 0)));

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private ConversationLog NewLog() => new(folder, () => now);

    [Fact]
    public void AppendedTurns_ReadBackInOrder_AndTheFileHoldsNoPlainText()
    {
        ConversationLog log = NewLog();
        log.Append("where is the export button?", "Top right, next to **Share**.", true, "ClaudeCodeCli");
        now = now.AddMinutes(1);
        log.Append("", "Now pick CSV.", true, "ClaudeCodeCli");

        ConversationSession session = Assert.Single(log.Sessions());
        // A fresh log (as after a restart) reads the file, not this run's memory.
        ConversationRead read = NewLog().Read(session);
        Assert.False(read.IsUnreadable);
        Assert.Equal(["where is the export button?", ""], read.Turns.Select(turn => turn.User));
        Assert.Equal("Top right, next to **Share**.", read.Turns[0].Reply);
        Assert.True(read.Turns[0].Voice);
        Assert.Equal("ClaudeCodeCli", read.Turns[0].Backend);

        string fileText = File.ReadAllText(Path.Combine(folder, session.Id + ".jsonl"));
        Assert.DoesNotContain("export", fileText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Share", fileText);
    }

    [Fact]
    public void AGapLongerThanThirtyMinutes_StartsANewSession()
    {
        ConversationLog log = NewLog();
        log.Append("q1", "a1", false, "CodexCli");
        now = now.AddMinutes(30);
        log.Append("q2", "a2", false, "CodexCli");
        now = now.AddMinutes(31);
        (ConversationSession newer, _) = log.Append("q3", "a3", false, "CodexCli");

        IReadOnlyList<ConversationSession> sessions = log.Sessions();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(newer.Id, sessions[0].Id); // Newest first.
        Assert.Equal(2, NewLog().Read(sessions[1]).Turns.Count);
    }

    [Fact]
    public void ACorruptLine_IsSkipped_AndAFileOfOnlyCorruptLinesIsUnreadable()
    {
        ConversationLog log = NewLog();
        (ConversationSession session, _) = log.Append("q1", "a1", false, "CodexCli");
        File.AppendAllText(Path.Combine(folder, session.Id + ".jsonl"), "not base64 at all\n");
        log.Append("q2", "a2", false, "CodexCli");

        Assert.Equal(["q1", "q2"], NewLog().Read(session).Turns.Select(turn => turn.User));

        File.WriteAllText(Path.Combine(folder, "20261101-090000.jsonl"), "AAAA\n");
        ConversationSession broken = NewLog().Sessions().Single(listed => listed.Id == "20261101-090000");
        Assert.True(NewLog().Read(broken).IsUnreadable);
    }

    [Fact]
    public void Retention_DeletesOldSessions_AndClearDeletesEverything()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "20261001-090000.jsonl"), "");
        File.WriteAllText(Path.Combine(folder, "20261110-090000.jsonl"), "");
        ConversationLog log = NewLog();

        log.DeleteOlderThan(30);
        Assert.Equal(["20261110-090000"], log.Sessions().Select(session => session.Id));

        log.Append("q", "a", false, "CodexCli");
        log.Clear();
        Assert.Empty(log.Sessions());
        Assert.Empty(Directory.GetFiles(folder));
    }

    [Fact]
    public void WithKeepOff_NothingIsWritten_ButThisRunsTurnsStillShow()
    {
        ConversationLog log = NewLog();
        log.Keep = false;
        (ConversationSession session, _) = log.Append("q", "a", false, "CodexCli");

        Assert.False(Directory.Exists(folder) && Directory.GetFiles(folder).Length > 0);
        Assert.Equal("q", Assert.Single(log.Read(session).Turns).User);
        Assert.Empty(NewLog().Sessions());
    }

    [Fact]
    public void ALockedFolderOrFile_NeverThrows_AndTheTurnStillShowsThisRun()
    {
        File.WriteAllText(folder, "a file where the folder should be");
        try
        {
            ConversationLog log = NewLog();
            (ConversationSession session, _) = log.Append("q", "a", false, "CodexCli"); // Can't save: kept in memory.
            Assert.Equal("q", Assert.Single(log.Read(session).Turns).User);
            Assert.Single(log.Sessions()); // Listing a "folder" that is a file finds nothing saved.
        }
        finally
        {
            File.Delete(folder);
        }
    }

    [Fact]
    public void AFileThatCantBeReadOrDeleted_ShowsAsUnreadable_AndClearLeavesIt()
    {
        ConversationLog log = NewLog();
        (ConversationSession session, _) = log.Append("q", "a", false, "CodexCli");
        string path = Path.Combine(folder, session.Id + ".jsonl");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.True(NewLog().Read(session).IsUnreadable);
            log.Clear();
            Assert.True(File.Exists(path));
        }
        Assert.True(NewLog().Read(new ConversationSession("20990101-000000", now)).IsUnreadable); // Listed, then deleted.
    }

    [Fact]
    public void Read_SkipsBlankAndTamperedLines()
    {
        ConversationLog log = NewLog();
        (ConversationSession session, _) = log.Append("kept", "a", false, "CodexCli");
        File.AppendAllLines(Path.Combine(folder, session.Id + ".jsonl"),
        [
            "",
            Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),                         // base64, but not encrypted by us
            ConversationLog.ProtectJson("null"u8.ToArray()),                            // encrypted, but no turn
            ConversationLog.ProtectJson("""{"user":null,"reply":"x"}"""u8.ToArray()),  // a turn missing its question
            ConversationLog.ProtectJson("{ not json"u8.ToArray())
        ]);

        ConversationRead read = NewLog().Read(session);
        Assert.False(read.IsUnreadable);
        Assert.Equal(["kept"], read.Turns.Select(turn => turn.User));
    }

    [Fact]
    public void Sessions_IgnoreFilesThatArentSessions_AndANameAlreadyTakenMovesOnASecond()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.jsonl"), "");
        string takenId = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        File.WriteAllText(Path.Combine(folder, takenId + ".jsonl"), "");

        (ConversationSession session, _) = NewLog().Append("q", "a", false, "CodexCli");
        Assert.Equal(now.AddSeconds(1).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), session.Id);
        Assert.Equal([session.Id, takenId], NewLog().Sessions().Select(listed => listed.Id));
    }

    [Fact]
    public void ASessionFileOfBlankLines_IsEmptyNotUnreadable()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "20261101-090000.jsonl"), "\n\n");
        ConversationRead read = NewLog().Read(NewLog().Sessions().Single());
        Assert.Empty(read.Turns);
        Assert.False(read.IsUnreadable);
    }

    [Fact]
    public void DeleteOlderThan_ZeroDays_KeepsEverything()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "20200101-090000.jsonl"), "");
        NewLog().DeleteOlderThan(0);
        Assert.Single(NewLog().Sessions());
    }

    [Fact]
    public void FolderNextTo_IsTheHistoryFolderBesideTheConfigFile()
    {
        Assert.Equal(Path.Combine(@"C:\Users\x\AppData\Roaming\Clicky", "history"),
            ConversationLog.FolderNextTo(@"C:\Users\x\AppData\Roaming\Clicky\clicky.config.json"));
        Assert.Equal(Path.Combine(".", "history"), ConversationLog.FolderNextTo(@"C:\"));
        Assert.Equal(folder, NewLog().HistoryFolder);
    }

    [Theory]
    [InlineData(0, "Today, 2:14 PM")]
    [InlineData(1, "Yesterday, 2:14 PM")]
    [InlineData(2, "Tue 17 Nov, 2:14 PM")]
    [InlineData(9, "10 Nov 2026, 2:14 PM")]
    public void SessionLabels_NameTheDayAndTime(int daysAgo, string expected)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo("en-US");
        Assert.Equal(expected, ConversationLabels.Session(now.AddDays(-daysAgo), now, culture));
    }
}
