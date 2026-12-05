using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using Clicky.Windows.Agents;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

/// <summary>
/// Background jobs end to end against fake agents (small .cmd scripts in a temp folder; never the real claude or codex CLI):
/// follow-ups, stopping, launch failures, how a finished job is judged, and the [jobs] context line.
/// </summary>
public sealed class AgentsJobManagerCoverageTests : IDisposable
{
    private static readonly TimeSpan JobTimeout = TimeSpan.FromSeconds(30);
    private readonly string root = Path.Combine(Path.GetTempPath(), "clicky-job-coverage-" + Guid.NewGuid().ToString("N"));
    private readonly BlockingCollection<AgentJob> finishedJobs = [];
    private string claudeExecutablePath = "";
    private string codexExecutablePath = "";
    private ChatBackendKind backend = ChatBackendKind.ClaudeCodeCli;

    public AgentsJobManagerCoverageTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try { Directory.Delete(root, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    private AgentJobManager NewManager() => new(() => new AgentSettings { JobsFolder = Path.Combine(root, "jobs"), Backend = backend },
        () => new ClaudeCodeCliBackendSettings { ExecutablePath = claudeExecutablePath, Model = null },
        () => new CodexCliBackendSettings { ExecutablePath = codexExecutablePath, Model = null }, finishedJobs.Add);

    /// <summary>A fake agent: reads the first line of its task from stdin, then runs the given batch lines.</summary>
    private string FakeAgent(string name, params string[] batchLines)
    {
        string path = Path.Combine(root, name + ".cmd");
        File.WriteAllText(path, string.Join("\r\n", ["@set /p task=", .. batchLines]) + "\r\n");
        return path;
    }

    private string FinishingClaude() => FakeAgent("finishing-claude",
        """@echo {"type":"system","subtype":"init","session_id":"s1"}""",
        """@echo {"type":"result","is_error":false,"result":"Did: %task%"}""");

    /// <summary>Keeps running until killed (stdin is closed right after the task, so it can't just wait on input).</summary>
    private string SleepingAgent() => FakeAgent("sleeping-agent", "@powershell -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\"");

    private AgentJob NextFinishedJob()
    {
        Assert.True(finishedJobs.TryTake(out AgentJob? job, JobTimeout), "no job finished");
        return job!;
    }

    [Fact]
    public void AFollowUp_ResumesAFinishedJob_InTheSameFolder()
    {
        claudeExecutablePath = FinishingClaude();
        using AgentJobManager manager = NewManager();
        int changes = 0;
        manager.JobsChanged += () => Interlocked.Increment(ref changes);

        AgentJob job = manager.Start("  ", "first");
        Assert.Equal("Background job", job.Title);
        Assert.Same(job, NextFinishedJob());
        Assert.Equal(("Did: first", AgentJobStatus.Done), (job.LastMessage, job.Status));

        Assert.True(manager.Send(" J1 ", " second "));
        Assert.Same(job, NextFinishedJob());
        Assert.Equal(("Did: second", AgentJobStatus.Done), (job.LastMessage, job.Status));
        Assert.Single(manager.Jobs);
        Assert.True(Volatile.Read(ref changes) >= 4); // Each run and each finish tells the panel.
    }

    [Fact]
    public void AFollowUp_ToARunningJob_ReplacesItsRun()
    {
        claudeExecutablePath = SleepingAgent();
        using AgentJobManager manager = NewManager();
        AgentJob job = manager.Start("Site", "make it");
        Process firstRun = job.Process!;

        claudeExecutablePath = FinishingClaude();
        Assert.True(manager.Send("j1", "make it blue"));

        Assert.Same(job, NextFinishedJob());
        Assert.Equal("Did: make it blue", job.LastMessage);
        Assert.True(firstRun.WaitForExit(JobTimeout)); // Killed, and its exit doesn't finish the job a second time.
        Assert.False(finishedJobs.TryTake(out _, TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public void Send_RefusesAnUnknownJobAndAnEmptyMessage()
    {
        claudeExecutablePath = FinishingClaude();
        using AgentJobManager manager = NewManager();
        Assert.False(manager.Send("j1", "hello"));

        manager.Start("Site", "first");
        NextFinishedJob();
        Assert.False(manager.Send("j1", "   "));
        Assert.False(manager.Send("j9", "hello"));
    }

    [Fact]
    public void Stop_KillsAWorkingJob_WithoutAnnouncingIt_AndOnlyOnce()
    {
        claudeExecutablePath = SleepingAgent();
        using AgentJobManager manager = NewManager();
        AgentJob job = manager.Start("Site", "make it");
        Process run = job.Process!;
        Assert.Equal(AgentJobStatus.Working, job.Status);
        Assert.Matches("""^\[jobs\] j1 "Site" working \(\d+ min\)$""", manager.ContextLine());

        Assert.True(manager.Stop("j1"));

        Assert.Equal(AgentJobStatus.Stopped, job.Status);
        Assert.NotNull(job.FinishedAt);
        Assert.Null(job.Process);
        Assert.True(run.WaitForExit(JobTimeout));
        Assert.Equal(AgentJobStatus.Stopped, job.Status); // The killed run's exit is ignored.
        Assert.Empty(finishedJobs);
        Assert.False(manager.Stop("j1")); // Not working any more.
        Assert.False(manager.Stop("j7"));
    }

    [Fact]
    public void Stop_StillStopsAJob_WhoseProcessCanNotBeQueried()
    {
        claudeExecutablePath = SleepingAgent();
        using AgentJobManager manager = NewManager();
        AgentJob job = manager.Start("Site", "make it");
        Process realRun = job.Process!;
        try
        {
            job.Process = new Process(); // Never started: asking whether it exited throws.
            Assert.True(manager.Stop("j1"));
            Assert.Equal(AgentJobStatus.Stopped, job.Status);
        }
        finally
        {
            realRun.Kill(entireProcessTree: true);
            realRun.WaitForExit(JobTimeout);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAgentThatCanNotBeStarted_FailsTheJobRightAway(bool missingFile)
    {
        claudeExecutablePath = missingFile ? Path.Combine(root, "no-such-claude.exe") : ""; // Missing file, or no file name at all.
        using AgentJobManager manager = NewManager();

        AgentJob job = manager.Start("Site", "make it");

        Assert.Same(job, NextFinishedJob());
        Assert.Equal(AgentJobStatus.Failed, job.Status);
        Assert.StartsWith("Couldn't start the agent: ", job.LastMessage);
        Assert.Null(job.Process);
    }

    [Theory]
    [InlineData("""@echo {"type":"result","is_error":true,"result":"Rate limited."}""", "Failed", "Rate limited.")]
    [InlineData("@echo boom 1>&2\r\n@exit /b 3", "Failed", "boom")] // No result: stderr explains the failure.
    [InlineData("@exit /b 0", "Done", "")] // Nothing said, nothing wrong.
    public void AFinishedRun_IsJudgedByItsResultExitCodeAndErrors(string batchLines, string expectedStatus, string expectedMessage)
    {
        claudeExecutablePath = FakeAgent("judged-claude", batchLines);
        using AgentJobManager manager = NewManager();

        AgentJob job = manager.Start("Site", "make it");

        Assert.Same(job, NextFinishedJob());
        Assert.Equal((Enum.Parse<AgentJobStatus>(expectedStatus), expectedMessage), (job.Status, job.LastMessage));
    }

    [Fact]
    public void AFailingRunsErrorOutput_IsKeptToAbout4000Characters()
    {
        claudeExecutablePath = FakeAgent("noisy-claude",
            "@for /l %%i in (1,1,150) do @echo 0123456789012345678901234567890123456789 1>&2",
            "@exit /b 1");
        using AgentJobManager manager = NewManager();

        AgentJob job = manager.Start("Site", "make it");

        Assert.Same(job, NextFinishedJob());
        Assert.Equal(AgentJobStatus.Failed, job.Status);
        Assert.InRange(job.LastMessage.Length, 3900, 4100); // 150 lines (6300 characters) were written.
    }

    [Fact]
    public void ACodexJob_ReportsItsAgentMessage_AndAFollowUpRepeatsTheEarlierTask()
    {
        backend = ChatBackendKind.CodexCli;
        // This fake saves its whole task (several lines on a follow-up) and answers with a fixed message.
        string savedTask = Path.Combine(root, "codex-task.txt");
        codexExecutablePath = Path.Combine(root, "finishing-codex.cmd");
        File.WriteAllText(codexExecutablePath, $"@findstr \"^\" > \"{savedTask}\"\r\n"
            + """@echo {"type":"item.completed","item":{"type":"agent_message","text":"Codex made it"}}""" + "\r\n");
        using AgentJobManager manager = NewManager();

        AgentJob job = manager.Start("Files", "list files");
        Assert.Same(job, NextFinishedJob());
        Assert.Equal(("Codex made it", AgentJobStatus.Done), (job.LastMessage, job.Status));
        Assert.Equal("list files", File.ReadAllText(savedTask).Trim());

        Assert.True(manager.Send("j1", "add more"));
        Assert.Same(job, NextFinishedJob());
        Assert.Equal(["Earlier task in this folder: list files", "", "Now: add more"], File.ReadAllLines(savedTask));
    }

    [Fact]
    public void TheContextLine_NamesEachRecentJobsStatus_AndDropsOldOnes()
    {
        claudeExecutablePath = FinishingClaude();
        using AgentJobManager manager = NewManager();
        Assert.Null(manager.ContextLine());
        AgentJob job = manager.Start("Site", "make it");
        NextFinishedJob();

        foreach ((AgentJobStatus status, string words) in new[]
        {
            (AgentJobStatus.NeedsYou, "needs you"), (AgentJobStatus.Done, "done"), (AgentJobStatus.Failed, "failed"),
            (AgentJobStatus.Stopped, "stopped")
        })
        {
            job.Status = status;
            Assert.Equal($"[jobs] j1 \"Site\" {words}", manager.ContextLine());
        }

        job.FinishedAt = null; // A finished job with no finish time counts as just finished.
        Assert.Equal("""[jobs] j1 "Site" stopped""", manager.ContextLine());
        job.FinishedAt = DateTime.Now - TimeSpan.FromMinutes(31);
        Assert.Null(manager.ContextLine()); // Finished more than 30 minutes ago.
        job.Status = AgentJobStatus.NeedsYou;
        Assert.NotNull(manager.ContextLine()); // Still waiting on the user, however long ago.
    }

    [Fact]
    public void ALongTitle_GivesAFolderNameOfAtMost40Characters() =>
        Assert.Equal("a-very-long-title-that-keeps-going-on-an", AgentJobManager.Slug("A very long title that keeps going on and on and on"));

    [Fact]
    public void ALargeTaskForAnAgentThatExitsWithoutReadingIt_StillFinishesTheJob()
    {
        claudeExecutablePath = Path.Combine(root, "quitting-claude.cmd");
        File.WriteAllText(claudeExecutablePath, "@exit /b 0\r\n");
        using AgentJobManager manager = NewManager();

        AgentJob job = manager.Start("Site", new string('x', 1_000_000)); // Far more than the pipe holds: the write fails.

        Assert.Same(job, NextFinishedJob());
        Assert.Equal(AgentJobStatus.Done, job.Status);
    }

    [Fact]
    public void Progress_IgnoresLinesThatAreNotItsEvents()
    {
        AgentJob job = new("j1", "x", "t", root) { LastMessage = "earlier" };
        string? result = null;
        bool isError = false;

        foreach (string line in new[]
        {
            "not json", "[1,2]", """{"no_type":true}""", """{"type":"system","session_id":""}""", """{"type":"system","session_id":null}""",
            """{"type":"assistant"}""", """{"type":"assistant","message":{}}""", """{"type":"assistant","message":{"content":"text"}}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"   "}]}}""",
            """{"type":"item.completed","item":{"type":"agent_message","text":""}}""", """{"type":"other"}"""
        })
        {
            AgentJobManager.ReadProgress(job, line, ref result, ref isError);
        }

        Assert.Equal(("earlier", (string?)null), (job.LastMessage, job.SessionId));
        Assert.Null(result);
        Assert.False(isError);
    }

    [Fact]
    public void Progress_ReadsTextBlocksOnly_ErrorResults_AndCodexMessages()
    {
        AgentJob job = new("j1", "x", "t", root);
        string? result = "stale";
        bool isError = false;

        AgentJobManager.ReadProgress(job, """{"type":"assistant","message":{"content":[{"text":"no type"},{"type":"tool_use"},{"type":"text","text":" Hi "}]}}""",
            ref result, ref isError);
        Assert.Equal("Hi", job.LastMessage);

        AgentJobManager.ReadProgress(job, """{"type":"result","is_error":true}""", ref result, ref isError);
        Assert.Null(result);
        Assert.True(isError);

        AgentJobManager.ReadProgress(job, """{"type":"result","result":"Made it."}""", ref result, ref isError);
        Assert.Equal("Made it.", result);
        Assert.False(isError); // No is_error field: not an error.

        AgentJobManager.ReadProgress(job, """{"type":"item.completed","item":{"type":"agent_message","text":" Codex says hi "}}""", ref result, ref isError);
        Assert.Equal("Codex says hi", job.LastMessage);
    }

    // A field of the wrong JSON type skips the line instead of throwing on the process's output thread (which would end Pointling).
    [Theory]
    [InlineData("""{"type":"system","session_id":5}""")] // InvalidOperationException: a number read as a string.
    [InlineData("""{"type":"assistant","message":{"content":[{"type":"text"}]}}""")] // KeyNotFoundException: no "text".
    [InlineData("""{"type":"assistant","message":"just text"}""")] // InvalidOperationException: not an object.
    public void Progress_SkipsALineWithAFieldOfTheWrongType(string line)
    {
        AgentJob job = new("j1", "x", "t", root) { LastMessage = "before" };
        string? result = null;
        bool isError = false;

        AgentJobManager.ReadProgress(job, line, ref result, ref isError);

        Assert.Equal(("before", null, null), (job.LastMessage, job.SessionId, result));
    }
}
