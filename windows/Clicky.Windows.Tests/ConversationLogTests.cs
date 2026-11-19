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
