using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

/// <summary>
/// The CLI backends against tiny fake CLIs (.cmd scripts that echo canned stream-json and wait on stdin with findstr; never the
/// real claude or codex), the process plumbing's failure paths, the API protocols' edge cases on a fake HTTP handler, and the
/// MiniLM embedder on a hand-built two-dimensional ONNX model.
/// </summary>
public sealed class AiBackendCoverageTests
{
    // ---- Shared fakes ------------------------------------------------------------------------------------------------------

    /// <summary>A clock that moves when told to, or when a timer is started (each Task.Delay jumps it by its own length).</summary>
    private sealed class SteppingTimeProvider : TimeProvider
    {
        private long elapsedTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref elapsedTicks);

        public void Advance(TimeSpan duration) => Interlocked.Add(ref elapsedTicks, duration.Ticks);

        public int TimersStarted;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref TimersStarted);
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Advance(dueTime);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>A temp folder of fake CLI scripts; each can log a line per start to starts.log next to it.</summary>
    private sealed class FakeCliFolder : IDisposable
    {
        public string FolderPath { get; } = Directory.CreateTempSubdirectory("clicky-fake-cli-").FullName;

        public string WriteScript(string fileName, params string[] lines)
        {
            string scriptPath = Path.Combine(FolderPath, fileName);
            File.WriteAllText(scriptPath, string.Join("\r\n", lines) + "\r\n");
            return scriptPath;
        }

        public int CountLines(string fileName)
        {
            try
            {
                string logPath = Path.Combine(FolderPath, fileName);
                return File.Exists(logPath) ? File.ReadAllLines(logPath).Length : 0;
            }
            catch (IOException)
            {
                return -1; // A fake CLI is appending to it right now; the caller polls again.
            }
        }

        public void Dispose()
        {
            try { Directory.Delete(FolderPath, recursive: true); }
            catch (IOException) { } // A killed fake may hold its folder a moment longer; it's in %TEMP%.
            catch (UnauthorizedAccessException) { }
        }
    }

    private const string LogStart = "@echo started>> \"%~dp0starts.log\"";
    private const string WaitForStdin = "@findstr /c:clicky-never-matches >nul";

    private static ProcessStartInfo RedirectedStartInfo(string fileName, params string[] arguments)
    {
        ProcessStartInfo startInfo = new(fileName)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>A process that reads stdin until it closes and prints nothing.</summary>
    private static ProcessStartInfo WaitsOnStdin() => RedirectedStartInfo("findstr.exe", "/c:clicky-never-matches");

    private static async Task WaitUntil(Func<bool> condition, string what)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (!condition() && waited.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(25);
        Assert.True(condition(), $"Timed out waiting until {what}.");
    }

    private static Process? FindProcess(int processId)
    {
        try { return Process.GetProcessById(processId); }
        catch (ArgumentException) { return null; }
    }

    // ---- CliChatProcess ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task StartedProcess_RejectsANonPositiveTimeout()
    {
        using CliChatProcess chatProcess = CliChatProcess.Start(WaitsOnStdin());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => chatProcess.SendAsync("question", TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task AProcessThatExitsCleanlyWithoutReadingItsInput_ReportsTheUnsentInput()
    {
        await Assert.ThrowsAsync<IOException>(() => CliChatProcess.RunAsync(
            RedirectedStartInfo("cmd.exe", "/c", "exit", "0"), new string('i', 4194304), TimeSpan.FromSeconds(15), CancellationToken.None));
    }

    [Fact]
    public void ResolveExecutablePath_WithNoPathVariable_KeepsTheBareName()
    {
        Assert.Equal("codex", CliChatProcess.ResolveExecutablePath("codex", null));
    }

    [Fact]
    public async Task ACancelledRequest_WhoseKillReportsAFailure_IsStillCancelled()
    {
        int killCalls = 0;
        using CliChatProcess chatProcess = CliChatProcess.Start(WaitsOnStdin(), process =>
        {
            killCalls++;
            process.Kill(entireProcessTree: true);
            throw new Win32Exception(5, "Access is denied.");
        });
        using CancellationTokenSource cancellation = new();

        Task<(string StandardOutput, string StandardError, int ExitCode)> sending =
            chatProcess.SendAsync("question", TimeSpan.FromSeconds(30), cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        Assert.InRange(killCalls, 1, 2); // The clean-up after the cancel kills again if the process is still on its way out.
        Assert.True(chatProcess.HasExited);
    }

    [Fact]
    public void Dispose_WhenTheKillReportsAFailure_StillWaitsForTheProcess()
    {
        int killedProcessId = 0;
        CliChatProcess chatProcess = CliChatProcess.Start(WaitsOnStdin(), process =>
        {
            killedProcessId = process.Id;
            process.Kill(entireProcessTree: true);
            throw new Win32Exception(5, "Access is denied.");
        });

        chatProcess.Dispose();

        using Process? killedProcess = FindProcess(killedProcessId);
        Assert.True(killedProcess is null || killedProcess.HasExited);
    }

    [Fact]
    public void Dispose_AKillThatFailsBecauseTheProcessJustExited_IsIgnored()
    {
        int killCalls = 0;
        CliChatProcess chatProcess = CliChatProcess.Start(WaitsOnStdin(), process =>
        {
            killCalls++;
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new InvalidOperationException("No process is associated with this object.");
        });

        chatProcess.Dispose();

        Assert.Equal(1, killCalls);
    }

    [Fact]
    public void Dispose_AKillThatFailsOutright_IsLoggedNotThrown()
    {
        int stuckProcessId = 0;
        CliChatProcess chatProcess = CliChatProcess.Start(WaitsOnStdin(), process =>
        {
            stuckProcessId = process.Id;
            throw new InvalidOperationException("cannot stop it");
        });

        chatProcess.Dispose(); // Must not throw: it runs when a prestarted process is discarded.

        using Process? stuckProcess = FindProcess(stuckProcessId);
        Assert.NotNull(stuckProcess);
        Assert.False(stuckProcess.HasExited);
        stuckProcess.Kill(entireProcessTree: true);
    }

    [Fact]
    public void PrestartSlot_AnIdleTimerForAProcessNoLongerHeld_DiscardsNothing()
    {
        static (PrestartedCliProcess Prestarted, List<string> CleanedUp) Prestart(string key)
        {
            List<string> cleanedUp = [];
            return (new PrestartedCliProcess(CliChatProcess.Start(WaitsOnStdin()), key, key, () => cleanedUp.Add(key)), cleanedUp);
        }

        using PrestartedCliProcessSlot slot = new(idleTimeout: TimeSpan.FromHours(1));
        var (held, heldCleanedUp) = Prestart("held");
        var (replaced, replacedCleanedUp) = Prestart("replaced");
        slot.Put(held);

        slot.DiscardIfStillHeld(replaced); // Its timer fired just after a newer press replaced it.
        Assert.Empty(replacedCleanedUp);
        Assert.Empty(heldCleanedUp);

        slot.DiscardIfStillHeld(held);
        Assert.Equal(["held"], heldCleanedUp);
        Assert.Null(slot.Take(_ => true));
        replaced.Dispose();
    }

    // ---- ClaudeSessionProcess ----------------------------------------------------------------------------------------------

    private static string MissingPromptFilePath() => Path.Combine(Path.GetTempPath(), $"clicky-claude-test-{Guid.NewGuid():N}.txt");

    [Fact]
    public async Task Session_WhoseOutputCantBeRead_SaysItStoppedMidConversation_WithNoErrorOutput()
    {
        ProcessStartInfo startInfo = WaitsOnStdin();
        startInfo.RedirectStandardOutput = false; // Both pumps fail at once, so the output channel is already closed.
        startInfo.RedirectStandardError = false;
        startInfo.StandardOutputEncoding = startInfo.StandardErrorEncoding = null;
        using ClaudeSessionProcess session = ClaudeSessionProcess.Start(startInfo, "key", MissingPromptFilePath());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(10), CancellationToken.None, onOutputLine: null));

        Assert.Equal("Claude Code stopped mid-conversation: no error output", exception.Message);
    }

    [Fact]
    public async Task Session_ThatDoesntAnswerInTime_TimesOut_AndTakesOneTurnAtATime()
    {
        using ClaudeSessionProcess session = ClaudeSessionProcess.Start(WaitsOnStdin(), "key", MissingPromptFilePath());

        Task<string> firstTurn = session.RunTurnAsync("{}\n", TimeSpan.FromMilliseconds(300), CancellationToken.None, null);
        var busy = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(10), CancellationToken.None, null));
        Assert.Equal("This Claude session is already answering.", busy.Message);

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => firstTurn);
        Assert.Equal("Claude Code exceeded the 0.3 second response timeout.", timeout.Message);
        Assert.False(session.IsInTurn);
    }

    [Fact]
    public async Task Session_ThatExited_ReportsTheTailOfItsErrorOutput()
    {
        using FakeCliFolder folder = new();
        string errorLine = new('e', 100);
        string script = folder.WriteScript("claude.cmd",
            "@echo FIRST-ERROR-LINE 1>&2",
            $"@for /l %%n in (1,1,60) do @echo {errorLine} 1>&2",
            "@echo LAST-ERROR-LINE 1>&2",
            "@exit /b 3");
        using ClaudeSessionProcess session = ClaudeSessionProcess.Start(RedirectedStartInfo(script), "key", MissingPromptFilePath());

        // The fake never reads stdin, so 4 MB can't be written: the write fails once it exits. Its error output is read
        // concurrently, so ask again until the last line has arrived.
        InvalidOperationException? stopped = null;
        await WaitUntil(() =>
        {
            stopped = Assert.Throws<InvalidOperationException>(() =>
                session.RunTurnAsync(new string('i', 4194304), TimeSpan.FromSeconds(10), CancellationToken.None, null).GetAwaiter().GetResult());
            return stopped.Message.Contains("LAST-ERROR-LINE");
        }, "the session's error output was read");

        Assert.StartsWith("Claude Code stopped mid-conversation: ", stopped!.Message);
        Assert.IsAssignableFrom<IOException>(stopped.InnerException);
        Assert.DoesNotContain("FIRST-ERROR-LINE", stopped.Message); // Only the last 4000 characters are kept.
        Assert.True(stopped.Message.Length <= "Claude Code stopped mid-conversation: ".Length + 4000);
    }

    [Fact]
    public void Session_DisposedTwice_AndAPromptFileThatCantBeDeleted_DoNotThrow()
    {
        string promptFolderPath = Directory.CreateTempSubdirectory("clicky-prompt-").FullName; // A folder: File.Delete refuses it.
        try
        {
            ClaudeSessionProcess session = ClaudeSessionProcess.Start(WaitsOnStdin(), "key", promptFolderPath);
            Assert.True(session.IsAlive);

            session.Dispose();
            session.Dispose(); // The process object is gone now: stopping it again is only logged.

            Assert.True(Directory.Exists(promptFolderPath));
        }
        finally
        {
            Directory.Delete(promptFolderPath);
        }
    }

    [Fact]
    public void ResultLine_EdgeCases()
    {
        Assert.False(ClaudeSessionProcess.IsResultLine("\"result\"", out _));
        Assert.False(ClaudeSessionProcess.IsResultLine("""{"result":"no type"}""", out _));
        Assert.False(ClaudeSessionProcess.IsResultLine("""{"type":"result","result":"cut off""", out _));
        Assert.False(ClaudeSessionProcess.IsResultLine("""{"type":"result","num_turns":0}""", out _));
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","num_turns":"0"}""", out _));
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","num_turns":2}""", out _));
        Assert.False(ClaudeSessionProcess.IsResultLine("""{"type":"result","num_turns":0,"is_error":"yes"}""", out _));
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","usage":"lots"}""", out TokenUsage? notCounted));
        Assert.Null(notCounted);
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","usage":{"input_tokens":5000000000,"cache_read_input_tokens":7}}""",
            out TokenUsage? tooBigSkipped));
        Assert.Equal(new TokenUsage(7, 7, 0, 0), tooBigSkipped);
    }

    // Every output line now passes through IsResultLine (for its token counts), so a well-formed line with an odd value type is
    // skipped or counted as 0 instead of failing the turn.
    [Fact]
    public void ResultLine_WithWrongValueTypes_IsSkippedOrCountedAsZero()
    {
        Assert.False(ClaudeSessionProcess.IsResultLine("""{"type":7,"result":1}""", out _));
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","usage":{"input_tokens":"12","output_tokens":3}}""", out TokenUsage? usage));
        Assert.Equal(new TokenUsage(0, 0, 0, 3), usage);
        Assert.True(ClaudeSessionProcess.IsResultLine("""{"type":"result","num_turns":1.5}""", out _)); // Not a zero-turn acknowledgement.
    }

    // ---- ClaudeCodeCliChatBackend ------------------------------------------------------------------------------------------

    private static string ResultLine(string result, int inputTokens) =>
        "@echo {\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"" + result + "\",\"usage\":{\"input_tokens\":" + inputTokens + "}}";

    [Fact]
    public async Task ASessionResultWithoutUsage_CountsNoInputTokens()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", "@echo {\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"plain\"}", WaitForStdin);
        using ClaudeSessionProcess session = ClaudeSessionProcess.Start(RedirectedStartInfo(script), "key", MissingPromptFilePath());

        Assert.Contains("\"plain\"", await session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(15), CancellationToken.None, null));
        Assert.Equal(0, session.LastInputTokens);
    }

    [Fact]
    public async Task WornOutAndReplacementReasons_FollowTheSessionsState()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", ResultLine("first", 10), ResultLine("second", 60_000), WaitForStdin);
        SteppingTimeProvider clock = new();
        object matchKey = ("system", "claude", (string?)null, (string?)null);
        using ClaudeSessionProcess session = ClaudeSessionProcess.Start(RedirectedStartInfo(script), matchKey, MissingPromptFilePath(), clock);
        Assert.False(ClaudeCodeCliChatBackend.IsWornOut(session)); // No conversation yet: a fresh session is never worn out.

        string firstOutput = await session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(15), CancellationToken.None, null);
        Assert.Contains("\"first\"", firstOutput);
        Assert.Equal(10, session.LastInputTokens);
        session.HistoryVersion = 3;
        Assert.False(ClaudeCodeCliChatBackend.IsWornOut(session));
        Assert.Equal("conversation moved on (session 3, request 5)", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 5));
        Assert.Equal("the prompt or settings changed", ClaudeCodeCliChatBackend.DescribeWhy(session, "another prompt", 3));

        session.ScreenshotCount = ClaudeCodeCliChatBackend.SessionScreenshotLimit;
        Assert.True(ClaudeCodeCliChatBackend.IsWornOut(session));
        Assert.Equal("32 screenshots, compacting", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3));
        session.ScreenshotCount = 0;

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(ClaudeCodeCliChatBackend.IsWornOut(session));
        Assert.True(ClaudeCodeCliChatBackend.IsWornOut(session, TimeSpan.FromMinutes(2))); // claudeCodeCli.sessionIdleMinutes = 2
        Assert.Equal("idle 2 min", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3, TimeSpan.FromMinutes(2)));
        clock.Advance(ClaudeCodeCliChatBackend.SessionIdleLimit - TimeSpan.FromMinutes(2));
        Assert.True(ClaudeCodeCliChatBackend.IsWornOut(session));
        Assert.Equal("idle 10 min", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3));

        await session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(15), CancellationToken.None, null); // Answering resets the idle clock.
        Assert.Equal(TimeSpan.Zero, session.IdleTime);
        Assert.True(ClaudeCodeCliChatBackend.IsWornOut(session));
        Assert.Equal("60k input tokens, compacting", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3));
        Assert.False(ClaudeCodeCliChatBackend.IsWornOut(session, inputTokenLimit: 150_000)); // A meeting session's own, bigger limit.
        Assert.Equal("conversation moved on (session 3, request 5)", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 5, inputTokenLimit: 150_000));

        using CancellationTokenSource cancellation = new();
        Task<string> unansweredTurn = session.RunTurnAsync("{}\n", TimeSpan.FromSeconds(15), cancellation.Token, null);
        Assert.Equal("it was still answering", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unansweredTurn);
        await WaitUntil(() => !session.IsAlive, "the cancelled session was killed");
        Assert.Equal("it had exited", ClaudeCodeCliChatBackend.DescribeWhy(session, matchKey, 3));
    }

    private static string[] StreamingClaudeSession =>
    [
        LogStart,
        "@echo {\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"server_tool_use\",\"name\":\"web_search\"}}}",
        "@echo {\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"\"}}}",
        "@echo {\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"hi\"}}}",
        ResultLine("hi there", 70_000),
        WaitForStdin
    ];

    private static ClaudeCodeCliChatBackend ClaudeBackend(Func<string> getExecutablePath, bool keepSessionAlive, int responseTimeoutSeconds = 20) =>
        new(() => new ClaudeCodeCliBackendSettings
        {
            ExecutablePath = getExecutablePath(), Model = null, Effort = null, KeepSessionAlive = keepSessionAlive,
            ResponseTimeoutSeconds = responseTimeoutSeconds
        });

    [Fact]
    public async Task KeptSession_StreamsItsAnswer_IsCompactedWhenTooBig_AndPressesStartOnlyWhatIsMissing()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", StreamingClaudeSession);
        ClaudeCodeCliChatBackend backend = ClaudeBackend(() => script, keepSessionAlive: true);
        try
        {
            int webContentCalls = 0;
            List<string> textDeltas = [];
            List<TokenUsage> usages = [];
            string reply = await backend.GetResponseTextAsync(
                new CompanionChatRequest("system", [], [], "what's new?") { HistoryVersion = 0, OnWebContent = () => webContentCalls++, OnTokenUsage = usages.Add },
                CancellationToken.None, textDeltas.Add);
            Assert.Equal("hi there", reply);
            Assert.Equal(1, webContentCalls);
            Assert.Equal([new TokenUsage(70_000, 0, 0, 0)], usages);
            Assert.Equal(["hi"], textDeltas); // The empty delta is not passed on.

            backend.Prestart("system", []); // 70k input tokens: worn out, so a fresh session starts now.
            await WaitUntil(() => folder.CountLines("starts.log") >= 2, "the worn-out session was replaced");
            backend.Prestart("system", []); // That one is fresh and alive: kept.
            backend.Prestart("another system prompt", []); // The prompt changed: replaced.
            await WaitUntil(() => folder.CountLines("starts.log") >= 3, "the session for the new prompt started");

            backend.DiscardPrestarted(); // A session with no conversation is dropped...
            backend.DiscardPrestarted(); // ...and with none held there is nothing to drop.
            string followUp = await backend.GetResponseTextAsync(
                new CompanionChatRequest("system", [], [new("earlier", "answer")], "and now?") { HistoryVersion = 1 }, CancellationToken.None);
            Assert.Equal("hi there", followUp);
            backend.DiscardPrestarted(); // A session holding a conversation stays.
            await WaitUntil(() => folder.CountLines("starts.log") >= 4, "the follow-up's session started");
            Assert.Equal(4, folder.CountLines("starts.log"));
        }
        finally
        {
            backend.Shutdown();
        }
    }

    [Fact]
    public async Task KeptSession_ThatExited_IsReplacedByTheNextPress()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", LogStart, "@exit /b 0");
        ClaudeCodeCliChatBackend backend = ClaudeBackend(() => script, keepSessionAlive: true);
        try
        {
            backend.Prestart("system", []);
            await WaitUntil(() =>
            {
                backend.Prestart("system", []); // Kept while it runs; replaced once it has exited.
                return folder.CountLines("starts.log") >= 2;
            }, "a press replaced the exited session");
        }
        finally
        {
            backend.Shutdown();
        }
    }

    [Fact]
    public async Task KeptSession_WithAMissingExecutable_PressIsQuiet_AndTheRequestExplains()
    {
        ClaudeCodeCliChatBackend backend = ClaudeBackend(
            () => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "claude.exe"), keepSessionAlive: true);

        backend.Prestart("system", []);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => backend.GetResponseTextAsync(
            new CompanionChatRequest("system", [], [], "hello") { HistoryVersion = 0 }, CancellationToken.None));

        Assert.Contains("Install Claude Code", exception.Message);
        backend.Shutdown();
    }

    [Fact]
    public async Task KeptSession_ThatDoesntAnswer_TimesOutWithTheConfiguredSeconds()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", WaitForStdin);
        ClaudeCodeCliChatBackend backend = ClaudeBackend(() => script, keepSessionAlive: true, responseTimeoutSeconds: 1);
        try
        {
            var exception = await Assert.ThrowsAsync<TimeoutException>(() => backend.GetResponseTextAsync(
                new CompanionChatRequest("system", [], [], "hello") { HistoryVersion = 0 }, CancellationToken.None));

            Assert.Equal("Claude Code did not respond within 1 seconds.", exception.Message);
        }
        finally
        {
            backend.Shutdown();
        }
    }

    [Fact]
    public async Task OneProcessPerRequest_UsesAPrestartedProcess_AndDiscardKillsAnUnusedOne()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("claude.cmd", LogStart, WaitForStdin,
            "@echo {\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"one process answer\"}", "@exit /b 0");
        string executablePath = script;
        ClaudeCodeCliChatBackend backend = ClaudeBackend(() => executablePath, keepSessionAlive: false);

        backend.Prestart("system", []);
        Assert.Equal("one process answer", await backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));
        Assert.Equal(1, folder.CountLines("starts.log")); // The request took the prestarted process.

        List<TokenUsage> usages = [];
        Assert.Equal("one process answer", await backend.GetResponseTextAsync(new("system", [], [], "again") { OnTokenUsage = usages.Add }, CancellationToken.None));
        Assert.Equal(2, folder.CountLines("starts.log"));
        Assert.Empty(usages); // Its result line has no usage.

        backend.Prestart("system", []);
        await WaitUntil(() => folder.CountLines("starts.log") >= 3, "the prestarted process started");
        backend.DiscardPrestarted();

        executablePath = Path.Combine(folder.FolderPath, "missing", "claude.exe");
        backend.Prestart("system", []); // Can't start: logged; the request reports it.
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));
        Assert.Contains("Install Claude Code", exception.Message);
    }

    [Fact]
    public void SystemPromptFile_ThatCantBeDeleted_IsLeftQuietly()
    {
        string promptFilePath = Path.Combine(Path.GetTempPath(), $"clicky-claude-test-{Guid.NewGuid():N}.txt");
        try
        {
            using (FileStream lockedFile = new(promptFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ClaudeCodeCliChatBackend.DeleteSystemPromptFile(promptFilePath);
                Assert.True(File.Exists(promptFilePath));
            }
            ClaudeCodeCliChatBackend.DeleteSystemPromptFile(promptFilePath);
            Assert.False(File.Exists(promptFilePath));
        }
        finally
        {
            File.Delete(promptFilePath);
        }
    }

    // ---- ClaudeCodeCliProtocol ---------------------------------------------------------------------------------------------

    [Fact]
    public void ClaudeFailure_WithLongErrorOutput_IsCutTo1500Characters()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ClaudeCodeCliProtocol.ParseResponse("", new string('x', 2000), 1));

        Assert.Equal("Claude Code exited with code 1. " + new string('x', 1500) + "…", exception.Message);
    }

    [Fact]
    public void ClaudeStreamLines_EdgeCases()
    {
        Assert.Equal("\n", ClaudeCodeCliProtocol.TryGetTextDelta("""{"type":"stream_event","event":{"type":"message_start"}}"""));
        Assert.Null(ClaudeCodeCliProtocol.TryGetTextDelta("""{"type":"message_start"}"""));
        Assert.Null(ClaudeCodeCliProtocol.TryGetTextDelta("""{"type":"stream_event","event":{"delta":{"type":"text_delta" broken"""));
        Assert.Null(ClaudeCodeCliProtocol.TryGetTextDelta("""{"type":5,"event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"x"}}}"""));

        Assert.True(ClaudeCodeCliProtocol.IsToolUse("""{"event":{"type":"content_block_start","content_block":{"type":"tool_use"}}}"""));
        Assert.False(ClaudeCodeCliProtocol.IsToolUse("""{"event":{"type":"content_block_start","content_block":{"type":"text"}}}"""));
        Assert.False(ClaudeCodeCliProtocol.IsToolUse("""{"event":{"type":"content_block_delta","content_block":{"type":"tool_use"}}}"""));
    }

    // ---- CodexCliChatBackend -----------------------------------------------------------------------------------------------

    private static string[] AnsweringCodex(string answer) =>
    [
        LogStart,
        WaitForStdin,
        "@if exist screen-1.jpg echo image>> \"%~dp0images.log\"",
        "@echo {\"type\":\"item.started\",\"item\":{\"type\":\"web_search\"}}",
        "@echo {\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"" + answer + "\"}}",
        "@echo {\"type\":\"turn.completed\",\"usage\":{\"input_tokens\":19351,\"cached_input_tokens\":11776,\"cache_write_input_tokens\":0,\"output_tokens\":5}}",
        $"@echo {answer}> last-message.txt",
        "@exit /b 0"
    ];

    private static CodexCliChatBackend CodexBackend(Func<string> getExecutablePath, int responseTimeoutSeconds = 20) =>
        new(() => new CodexCliBackendSettings
        {
            ExecutablePath = getExecutablePath(), Model = null, ReasoningEffort = null, WebSearch = false, ResponseTimeoutSeconds = responseTimeoutSeconds
        });

    [Fact]
    public async Task Codex_APrestartedRun_GetsItsScreenshotJustBeforeThePrompt_AndStreamsItsAnswer()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("codex.cmd", AnsweringCodex("from codex"));
        CodexCliChatBackend backend = CodexBackend(() => script);

        backend.Prestart("system", [new([], "screen 1 of 1")]); // A walkthrough step: the screenshot doesn't exist yet.
        int webContentCalls = 0;
        List<string> textDeltas = [];
        List<TokenUsage> usages = [];
        string reply = await backend.GetResponseTextAsync(
            new CompanionChatRequest("system", [new([0xFF, 0xD8], "screen 1 of 1")], [], "hello") { OnWebContent = () => webContentCalls++, OnTokenUsage = usages.Add },
            CancellationToken.None, textDeltas.Add);

        Assert.Equal("from codex", reply);
        Assert.Equal(1, webContentCalls);
        Assert.Equal([new TokenUsage(19351, 11776, 0, 5)], usages); // Only the turn.completed line carries counts.
        Assert.Equal(["from codex"], textDeltas);
        Assert.Equal(1, folder.CountLines("starts.log"));
        Assert.Equal(1, folder.CountLines("images.log"));
    }

    [Fact]
    public async Task Codex_AFallbackRequest_StartsItsOwnRunWithoutSearch_LeavingThePrestartedOne()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("codex.cmd", ["@echo %1>> \"%~dp0first-arguments.log\"", .. AnsweringCodex("fallback answer")]);
        CodexCliChatBackend backend = new(() => new CodexCliBackendSettings
        {
            ExecutablePath = script, Model = null, ReasoningEffort = null, WebSearch = true, ResponseTimeoutSeconds = 20
        });

        backend.Prestart("system", []);
        string reply = await backend.GetResponseTextAsync(new CompanionChatRequest("system", [], [], "hello") { IsFallback = true }, CancellationToken.None);

        Assert.Equal("fallback answer", reply);
        await WaitUntil(() => folder.CountLines("first-arguments.log") >= 2, "both runs started");
        backend.DiscardPrestarted();
        Assert.Equal(["--search", "exec"], File.ReadAllLines(Path.Combine(folder.FolderPath, "first-arguments.log")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Codex_WithoutAPrestart_RunsOnce_AndANoAnswerRunIsAnError()
    {
        using FakeCliFolder folder = new();
        string answering = folder.WriteScript("codex.cmd", AnsweringCodex("plain answer"));
        string silent = folder.WriteScript("silent-codex.cmd", WaitForStdin, "@exit /b 0");
        string executablePath = answering;
        CodexCliChatBackend backend = CodexBackend(() => executablePath);

        Assert.Equal("plain answer", await backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));

        executablePath = silent;
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));
        Assert.Equal("Codex returned an empty answer.", exception.Message);
    }

    [Fact]
    public async Task Codex_DiscardKillsAnUnusedPrestart_AndAPrestartThatCantStartIsQuiet()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("codex.cmd", AnsweringCodex("unused"));
        string executablePath = script;
        CodexCliChatBackend backend = CodexBackend(() => executablePath);

        backend.Prestart("system", []);
        await WaitUntil(() => folder.CountLines("starts.log") >= 1, "the prestarted run started");
        backend.DiscardPrestarted();

        executablePath = Path.Combine(folder.FolderPath, "missing", "codex.exe");
        backend.Prestart("system", []);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));
        Assert.Contains("Install Codex", exception.Message);
    }

    [Fact]
    public async Task Codex_ThatDoesntAnswer_TimesOutWithTheConfiguredSeconds()
    {
        using FakeCliFolder folder = new();
        string script = folder.WriteScript("codex.cmd", "@powershell -NoProfile -NonInteractive -Command \"Start-Sleep -Seconds 60\"");
        CodexCliChatBackend backend = CodexBackend(() => script, responseTimeoutSeconds: 1);

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));

        Assert.Equal("Codex did not respond within 1 seconds.", exception.Message);
    }

    [Fact]
    public void Codex_APrestartOnlySuitsTheSameExecutableModelEffortAndScreenshotCount()
    {
        CodexCliChatBackend.PrestartKey prestartKey = new(1, "codex", "luna", "low");
        IReadOnlyList<LabeledScreenshotImage> oneScreenshot = [new([], "screen")];
        CodexCliBackendSettings Settings(string executablePath = "codex", string? model = "luna", string? reasoningEffort = "low") =>
            new() { ExecutablePath = executablePath, Model = model, ReasoningEffort = reasoningEffort };

        Assert.True(CodexCliChatBackend.PrestartKey.MatchKeySuits(prestartKey, oneScreenshot, Settings()));
        Assert.False(CodexCliChatBackend.PrestartKey.MatchKeySuits(prestartKey, oneScreenshot, Settings(executablePath: "other-codex")));
        Assert.False(CodexCliChatBackend.PrestartKey.MatchKeySuits(prestartKey, oneScreenshot, Settings(model: "other")));
        Assert.False(CodexCliChatBackend.PrestartKey.MatchKeySuits(prestartKey, oneScreenshot, Settings(reasoningEffort: "high")));
        Assert.False(CodexCliChatBackend.PrestartKey.MatchKeySuits(prestartKey, [], Settings()));
        Assert.False(CodexCliChatBackend.PrestartKey.MatchKeySuits("a Claude prompt key", oneScreenshot, Settings()));
    }

    [Fact]
    public async Task Codex_TempFolderDeletion_RetriesALockedFolderThenGivesUp_AndIgnoresAMissingOne()
    {
        string requestDirectory = Directory.CreateTempSubdirectory("clicky-codex-test-").FullName;
        SteppingTimeProvider clock = new();
        try
        {
            using (new FileStream(Path.Combine(requestDirectory, "screen-1.jpg"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await CodexCliChatBackend.DeleteRequestDirectoryAsync(requestDirectory, clock);
            }
            Assert.True(Directory.Exists(requestDirectory));
            Assert.Equal(9, clock.TimersStarted); // Ten attempts, 200 ms apart.
            Assert.Equal(TimeSpan.FromMilliseconds(1800), clock.GetElapsedTime(0));

            await CodexCliChatBackend.DeleteRequestDirectoryAsync(requestDirectory, clock);
            Assert.False(Directory.Exists(requestDirectory));
            await CodexCliChatBackend.DeleteRequestDirectoryAsync(requestDirectory, clock); // Already gone: fine.
        }
        finally
        {
            if (Directory.Exists(requestDirectory)) Directory.Delete(requestDirectory, recursive: true);
        }
    }

    [Fact]
    public void DeleteOldFolders_RemovesOnlyOldMatchingFolders_AndLeavesOnesInUse()
    {
        string parent = Directory.CreateTempSubdirectory("clicky-sweep-test-").FullName;
        try
        {
            string Folder(string name, bool isOld)
            {
                string folder = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
                File.WriteAllText(Path.Combine(folder, "screen-1.jpg"), "");
                if (isOld) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-2));
                return folder;
            }
            string old = Folder("clicky-codex-old", isOld: true);
            string recent = Folder("clicky-codex-recent", isOld: false);
            string other = Folder("not-ours", isOld: true);
            string held = Folder("clicky-codex-held", isOld: true);
            string readOnly = Folder("clicky-codex-readonly", isOld: true);
            File.SetAttributes(Path.Combine(readOnly, "screen-1.jpg"), FileAttributes.ReadOnly);
            Directory.SetLastWriteTimeUtc(readOnly, DateTime.UtcNow.AddDays(-2));

            using (new FileStream(Path.Combine(held, "screen-1.jpg"), FileMode.Open, FileAccess.Read, FileShare.None))
                CodexCliChatBackend.DeleteOldFolders(parent, "clicky-codex-*", DateTime.UtcNow.AddHours(-1));

            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(recent));
            Assert.True(Directory.Exists(other));
            Assert.True(Directory.Exists(held)); // IOException: in use, left for the next run.
            Assert.True(Directory.Exists(readOnly)); // UnauthorizedAccessException: left too.
        }
        finally
        {
            foreach (string file in Directory.GetFiles(parent, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(parent, recursive: true);
        }
    }

    // ---- CodexCliProtocol --------------------------------------------------------------------------------------------------

    [Fact]
    public void CodexProtocol_SkipsABrokenEventLine_AndPutsTheTurnContextBeforeTheQuestion()
    {
        Assert.Null(CodexCliProtocol.TryGetAgentMessageText("""{"type":"item.completed","item":{"type":"agent_message" """));

        string prompt = CodexCliProtocol.BuildPrompt(new("system", [], [], "where is save?") { TurnContext = "  [context] app: Word  " });

        Assert.Contains("[context] app: Word\r\n\r\nUser: where is save?", prompt.Replace(Environment.NewLine, "\r\n"));
    }

    // ---- ICompanionChatBackend defaults and ChatBackendRouter --------------------------------------------------------------

    private sealed class RecordingBackend(ChatBackendKind backendKind, bool fails = false) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => backendKind;
        public string DisplayName => $"{backendKind} backend";
        public int DiscardCount;
        public int PrestartCount;

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null) =>
            fails ? throw new InvalidOperationException($"{backendKind} broke.") : Task.FromResult($"reply from {backendKind}");

        void ICompanionChatBackend.DiscardPrestarted() => DiscardCount++;

        void ICompanionChatBackend.Prestart(string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots) => PrestartCount++;
    }

    private sealed class MinimalBackend : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => ChatBackendKind.ApiEndpoint;
        public string DisplayName => "minimal";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null) => Task.FromResult("ok");
    }

    [Fact]
    public async Task BackendDefaults_ShutdownDiscardsThePrestart_AndAnHttpBackendHasNothingToStart()
    {
        ICompanionChatBackend recording = new RecordingBackend(ChatBackendKind.CodexCli);
        recording.Shutdown();
        Assert.Equal(1, ((RecordingBackend)recording).DiscardCount);

        ICompanionChatBackend minimal = new MinimalBackend();
        minimal.Prestart("system", []);
        minimal.DiscardPrestarted();
        minimal.Shutdown();
        Assert.Equal("ok", await minimal.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));
    }

    [Fact]
    public void Router_ShutdownReachesEveryBackend_AndAComplexBackendSameAsTheJobsIsPrestartedOnce()
    {
        RecordingBackend claude = new(ChatBackendKind.ClaudeCodeCli), codex = new(ChatBackendKind.CodexCli);
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.CodexCli, Complex = ChatBackendKind.CodexCli },
            [claude, codex]);

        router.Prestart(CompanionJobKind.Answer, "system", []);
        router.Shutdown();

        Assert.Equal((0, 1), (claude.PrestartCount, codex.PrestartCount));
        Assert.Equal((1, 1), (claude.DiscardCount, codex.DiscardCount));
    }

    [Fact]
    public void Router_WithRoutingOff_PrestartsOnlyTheJobsBackend()
    {
        RecordingBackend claude = new(ChatBackendKind.ClaudeCodeCli), codex = new(ChatBackendKind.CodexCli);
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Complex = null }, [claude, codex]);

        router.Prestart(CompanionJobKind.Answer, "system", []);

        Assert.Equal((1, 0), (claude.PrestartCount, codex.PrestartCount));
    }

    [Fact]
    public async Task Router_AFallbackWithNoBackend_IsNamedByItsKind()
    {
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = ChatBackendKind.ApiEndpoint },
            [new RecordingBackend(ChatBackendKind.ClaudeCodeCli, fails: true)]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.GetResponseAsync(CompanionJobKind.Answer, new("system", [], [], "hello"), CancellationToken.None));

        Assert.Equal("ClaudeCodeCli broke. Fallback ApiEndpoint also failed: No ApiEndpoint backend is available.", exception.Message);
    }

    // ---- ApiEndpointChatBackend, AnthropicMessagesProtocol, OpenAiChatProtocol --------------------------------------------

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return respond(request, cancellationToken);
        }
    }

    [Fact]
    public void ApiBackend_WithoutAClient_UsesItsSharedOne_AndAMissingFormatIsOpenAi()
    {
        ApiEndpointChatBackend backend = new(() => new ApiEndpointSettings());

        Assert.Equal("API endpoint", backend.DisplayName);
        Assert.Equal(ChatBackendKind.ApiEndpoint, backend.BackendKind);
        Assert.False(ApiEndpointChatBackend.IsAnthropicFormat(new ApiEndpointSettings { ApiFormat = null! }));
    }

    [Fact]
    public async Task ApiBackend_ThatDoesntAnswerInTime_TimesOut()
    {
        RecordingHttpHandler handler = new(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        ApiEndpointChatBackend backend = new(() => new ApiEndpointSettings
        {
            BaseUrl = "http://127.0.0.1:9/v1", ApiFormat = "openai", ResponseTimeoutSeconds = 0
        }, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));

        Assert.Equal("The API endpoint did not answer within 0 seconds.", exception.Message);
    }

    [Fact]
    public async Task ApiBackend_WithNoKeySet_SendsNoKeyHeader()
    {
        RecordingHttpHandler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"ok\"}}\n")
        }));
        ApiEndpointChatBackend backend = new(() => new ApiEndpointSettings
        {
            BaseUrl = "http://127.0.0.1:9/v1", ApiFormat = "anthropic", ApiKey = null!
        }, new HttpClient(handler));

        Assert.Equal("ok", await backend.GetResponseTextAsync(new("system", [], [], "hello"), CancellationToken.None));

        HttpRequestMessage request = Assert.Single(handler.Requests);
        Assert.False(request.Headers.Contains("x-api-key"));
        Assert.Equal(AnthropicMessagesProtocol.ApiVersion, Assert.Single(request.Headers.GetValues("anthropic-version")));
    }

    [Fact]
    public void ApiHttpError_WithNoHintAndNoBody_IsJustTheStatus()
    {
        Assert.Equal("The API endpoint returned HTTP 500.", ApiEndpointChatBackend.DescribeHttpError(500, "  "));
    }

    private static Task<string> ReadAnthropic(string eventStream, Action<string>? onTextDelta = null) =>
        AnthropicMessagesProtocol.ReadResponseTextAsync(new StringReader(eventStream), "The test server", CancellationToken.None, onTextDelta);

    [Fact]
    public async Task AnthropicStream_EndsAtDoneOrTheEndOfTheStream_AndSkipsWhatIsntText()
    {
        Assert.Equal("Hi", await ReadAnthropic(
            "data: 5\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{}\"}}\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\"}}\n" +
            "data: {\"type\":\"content_block_delta\"}\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}\n" +
            "data: [DONE]\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\" ignored\"}}\n"));
        Assert.Equal("Hi", await ReadAnthropic("data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}\n"));
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAnthropic("event: ping\n"));
        Assert.Equal("The test server returned an empty answer.", empty.Message);
    }

    [Fact]
    public void ApiErrorBodies_AreDescribedAsWellAsTheyCanBe()
    {
        Assert.Equal("overloaded", AnthropicMessagesProtocol.DescribeApiError("""{"error":"overloaded"}"""));
        Assert.Equal("""{"error":42}""", AnthropicMessagesProtocol.DescribeApiError("""{"error":42}"""));
        Assert.Equal("bad model", AnthropicMessagesProtocol.DescribeApiError("""{"error":{"message":"bad model"}}"""));
        Assert.Equal("""{"error":{"code":42}}""", AnthropicMessagesProtocol.DescribeApiError(""" {"error":{"code":42}} """));
        Assert.Equal("[1,2]", AnthropicMessagesProtocol.DescribeApiError("[1,2]"));
        Assert.Equal("<html>Bad Gateway</html>", AnthropicMessagesProtocol.DescribeApiError(" <html>Bad Gateway</html>\n"));
        string longBody = new('x', 2000);
        Assert.Equal(new string('x', 1500) + "…", AnthropicMessagesProtocol.DescribeApiError(longBody));
        Assert.Equal("Incorrect API key provided: [key].", AnthropicMessagesProtocol.DescribeApiError(
            """{"error":{"message":"Incorrect API key provided: sk-proj-abcdef123456."}}"""));
    }

    [Theory]
    [InlineData("auth failed for sk-ant-api03-ABCDEFGHijklmnop_qr", "auth failed for [key]")]
    [InlineData("header x-api-key: abc123secret was refused", "header x-api-key: [key] was refused")]
    [InlineData("Authorization: Bearer eyJhbGciOi.payload.sig", "Authorization: Bearer [key]")]
    [InlineData("sent Bearer abc.def as the token", "sent [key] as the token")]
    [InlineData("{\"api_key\": \"abc123\", \"model\": \"x\"}", "{\"api_key\": \"[key]\", \"model\": \"x\"}")]
    [InlineData("line one\nline\u001b[31m two\ttabbed\u0007", "line one\nline[31m two\ttabbed")]
    [InlineData("sk-short stays: the model is gpt-4o", "sk-short stays: the model is gpt-4o")]
    public void ErrorText_HidesKeysAndControlCharacters(string text, string expected)
    {
        Assert.Equal(expected, ErrorText.Redact(text));
    }

    [Fact]
    public async Task ErrorText_ReadsOnlyTheStartOfAHugeErrorBody()
    {
        using StringContent huge = new(new string('e', ErrorText.MaximumBodyCharacters + 5000));
        using StringContent small = new("bad request");

        Assert.Equal(ErrorText.MaximumBodyCharacters, (await ErrorText.ReadBodyStartAsync(huge, CancellationToken.None)).Length);
        Assert.Equal("bad request", await ErrorText.ReadBodyStartAsync(small, CancellationToken.None));
    }

    [Fact]
    public async Task OpenAiStream_SkipsEveryChunkThatHasNoText()
    {
        string eventStream =
            "data: {\"id\":\"chatcmpl-1\"}\n" +
            "data: {\"choices\":\"none\"}\n" +
            "data: {\"choices\":[]}\n" +
            "data: {\"choices\":[{\"index\":0}]}\n" +
            "data: {\"choices\":[{\"delta\":\"text\"}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":7}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n" +
            "data: [DONE]\n";
        List<string> textDeltas = [];

        string reply = await OpenAiChatProtocol.ReadResponseTextAsync(new StringReader(eventStream), CancellationToken.None, textDeltas.Add);

        Assert.Equal("Hello", reply);
        Assert.Equal(["Hello"], textDeltas);
    }

    // A "delta" that isn't an object (Anthropic format) or a "choices" entry that isn't one (OpenAI format) is skipped like other
    // malformed lines, so one odd chunk from the server doesn't fail the whole answer.
    [Fact]
    public async Task StreamReaders_SkipAChunkOfTheWrongShape()
    {
        Assert.Equal("Hi", await ReadAnthropic("data: {\"type\":\"content_block_delta\",\"delta\":\"text\"}\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hi\"}}\n"));
        Assert.Equal("Hi", await OpenAiChatProtocol.ReadResponseTextAsync(new StringReader(
            "data: {\"choices\":[1]}\ndata: {\"choices\":[{\"delta\":{\"content\":\"Hi\"}}]}\n"), CancellationToken.None));
    }

    // ---- MiniLmSentenceEmbedder --------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes an ONNX model with MiniLM's three inputs whose "last hidden state" for each token is [token id + token type, 1]:
    /// the embedding is then the L2-normalised [mean token id, 1], which says exactly which ids went in. Protobuf written by hand
    /// (ONNX's ModelProto / GraphProto / NodeProto field numbers), so no model is downloaded.
    /// </summary>
    private static byte[] BuildTwoDimensionalOnnxModel()
    {
        static byte[] Varint(ulong value)
        {
            List<byte> encoded = [];
            while (value >= 0x80)
            {
                encoded.Add((byte)(value | 0x80));
                value >>= 7;
            }
            encoded.Add((byte)value);
            return encoded.ToArray();
        }
        static byte[] VarintField(int fieldNumber, long value) => [.. Varint((ulong)(fieldNumber << 3)), .. Varint((ulong)value)];
        static byte[] BytesField(int fieldNumber, byte[] payload) =>
            [.. Varint((ulong)((fieldNumber << 3) | 2)), .. Varint((ulong)payload.Length), .. payload];
        static byte[] TextField(int fieldNumber, string text) => BytesField(fieldNumber, Encoding.UTF8.GetBytes(text));
        static byte[] Join(IEnumerable<byte[]> fields) => fields.SelectMany(field => field).ToArray();
        static byte[] IntAttribute(string name, long value) => Join([TextField(1, name), VarintField(20, 2), VarintField(3, value)]);
        static byte[] IntsAttribute(string name, long value) => Join([TextField(1, name), VarintField(20, 7), VarintField(8, value)]);
        static byte[] Node(string operatorType, string[] inputs, string output, params byte[][] attributes) =>
            BytesField(1, Join([.. inputs.Select(input => TextField(1, input)), TextField(2, output), TextField(4, operatorType),
                .. attributes.Select(attribute => BytesField(5, attribute))]));
        static byte[] TensorValueInfo(int fieldNumber, string name, int elementType) =>
            BytesField(fieldNumber, Join([TextField(1, name), BytesField(2, BytesField(1, VarintField(1, elementType)))]));
        const int floatType = 1, int64Type = 7;

        byte[] graph = Join(
        [
            Node("Cast", ["input_ids"], "ids", IntAttribute("to", floatType)),
            Node("Cast", ["token_type_ids"], "types", IntAttribute("to", floatType)),
            Node("Add", ["ids", "types"], "ids_and_types", []),
            Node("Unsqueeze", ["ids_and_types"], "id_column", IntsAttribute("axes", 2)),
            Node("Cast", ["attention_mask"], "mask", IntAttribute("to", floatType)),
            Node("Unsqueeze", ["mask"], "mask_column", IntsAttribute("axes", 2)),
            Node("Concat", ["id_column", "mask_column"], "last_hidden_state", IntAttribute("axis", 2)),
            TextField(2, "fake-minilm"),
            TensorValueInfo(11, "input_ids", int64Type),
            TensorValueInfo(11, "attention_mask", int64Type),
            TensorValueInfo(11, "token_type_ids", int64Type),
            TensorValueInfo(12, "last_hidden_state", floatType)
        ]);
        return Join([VarintField(1, 7), BytesField(8, VarintField(2, 11)), BytesField(7, graph)]);
    }

    [Fact]
    public void MiniLm_EmbedsTheMeanOfTheTokenStates_NormalisedAndCappedAt128Tokens()
    {
        string modelFolderPath = Directory.CreateTempSubdirectory("clicky-minilm-").FullName;
        try
        {
            string modelFilePath = Path.Combine(modelFolderPath, MiniLmSentenceEmbedder.ModelFileName);
            string vocabFilePath = Path.Combine(modelFolderPath, MiniLmSentenceEmbedder.VocabFileName);
            File.WriteAllBytes(modelFilePath, BuildTwoDimensionalOnnxModel());
            File.WriteAllLines(vocabFilePath, ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "hello", "world", "##s"]);

            using MiniLmSentenceEmbedder embedder = MiniLmSentenceEmbedder.Load(modelFilePath, vocabFilePath);

            // [CLS] hello world ##s [SEP] = ids 2, 4, 5, 6, 3: mean 4, so [4, 1] / sqrt(17).
            float[] embedding = embedder.Embed("Hello worlds");
            Assert.Equal(2, embedding.Length);
            Assert.Equal(4 / MathF.Sqrt(17), embedding[0], 4);
            Assert.Equal(1 / MathF.Sqrt(17), embedding[1], 4);

            // 200 words: [CLS], the first 126 "hello"s, [SEP].
            float[] longEmbedding = embedder.Embed(string.Join(" ", Enumerable.Repeat("hello", 200)));
            Assert.Equal((2 + 126 * 4 + 3) / 128.0, longEmbedding[0] / longEmbedding[1], 4);
        }
        finally
        {
            Directory.Delete(modelFolderPath, recursive: true);
        }
    }

    [Fact]
    public void MiniLm_Tokenize_SplitsEveryKindOfPunctuationAndDropsAccentsAndControls()
    {
        Dictionary<string, int> vocabulary = new[] { "[UNK]", "cafe", "!", "?", "^", "~", "¿", "a", "##b" }
            .Select((token, index) => (token, index)).ToDictionary(entry => entry.token, entry => entry.index);
        string[] tokens = vocabulary.Keys.ToArray();

        IEnumerable<string> pieces = MiniLmSentenceEmbedder.Tokenize("Café!?^~¿ab\u0007� zz", vocabulary).Select(id => tokens[id]);

        Assert.Equal(["cafe", "!", "?", "^", "~", "¿", "a", "##b", "[UNK]"], pieces);
    }
}
