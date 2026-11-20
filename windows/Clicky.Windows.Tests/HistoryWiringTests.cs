using System.IO;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

/// <summary>What connects the history peek to the rest of Clicky: its settings, the tray items, and the answer runner's report.</summary>
public sealed class HistoryWiringTests
{
    [Fact]
    public void HistorySettings_DefaultToKeepingHalfASecondRevealAndThirtyDays_AndReadFromTheConfigFile()
    {
        HistorySettings defaults = new ClickyConfiguration().History;
        Assert.Equal((true, true, 0.5, 30), (defaults.Keep, defaults.HoverReveal, defaults.RevealSeconds, defaults.RetentionDays));

        HistorySettings parsed = ClickyConfigurationStore.ParseConfigurationJson(
            """{ "history": { "keep": false, "hoverReveal": false, "revealSeconds": 1.2, "retentionDays": 7 } }""").History;
        Assert.Equal((false, false, 1.2, 7), (parsed.Keep, parsed.HoverReveal, parsed.RevealSeconds, parsed.RetentionDays));
    }

    [Fact]
    public void TrayMenu_ShowConversationAndClearHistory_CallTheirActions() => StaTestThread.Run(() =>
    {
        string configurationPath = Path.Combine(Path.GetTempPath(), "clicky-tray-test-" + Guid.NewGuid().ToString("N"), "clicky.config.json");
        using ClickyConfigurationStore store = ClickyConfigurationStore.LoadOrCreate(configurationPath);
        int shown = 0, cleared = 0;
        using TrayContextMenu menu = new(store, () => { }, () => { }, () => { }, () => { }, () => { },
            showConversationRequested: () => shown++, clearConversationHistoryRequested: () => cleared++);
        System.Windows.Forms.ToolStripItem Item(string text) => menu.ContextMenuStrip.Items.Cast<System.Windows.Forms.ToolStripItem>().Single(item => item.Text == text);

        Item("Show conversation").PerformClick();
        Item("Clear conversation history…").PerformClick();
        Assert.Equal((1, 1), (shown, cleared));
        Directory.Delete(Path.GetDirectoryName(configurationPath)!, recursive: true);
    });

    private sealed class ScriptedBackend(ChatBackendKind backendKind, string? reply) : ICompanionChatBackend
    {
        public ChatBackendKind BackendKind => backendKind;
        public string DisplayName => backendKind.ToString();

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null) =>
            reply is null ? Task.FromException<string>(new InvalidOperationException("backend down")) : Task.FromResult(reply);
    }

    [Fact]
    public void AnsweredTurns_AreReportedForTheHistory_WithTheShownReply_AndFailedOnesAreNot() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        string? reply = "```clicky\nsay(\"Top right, next to Share.\")\nseen(\"a spreadsheet\")\n```";
        ChatBackendRouter router = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null, Complex = null },
            [new ScriptedBackend(ChatBackendKind.ClaudeCodeCli, reply)]);
        TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory());
        List<(string Question, string Reply, bool IsVoice, string Backend)> reported = [];
        runner.TurnFinished = (question, shown, isVoice, backend) => reported.Add((question, shown, isVoice, backend));

        StaTestThread.WaitFor(runner.AnswerAsync("where is the export button"));
        StaTestThread.WaitFor(runner.AnswerFollowUpAsync(new TurnTrigger(TurnTriggerKind.ClickedTarget, WalkthroughStep: 1)));

        Assert.Equal(2, reported.Count);
        Assert.Equal(("where is the export button", false, "ClaudeCodeCli"), (reported[0].Question, reported[0].IsVoice, reported[0].Backend));
        Assert.Contains("Top right, next to Share.", reported[0].Reply);
        Assert.DoesNotContain("seen", reported[0].Reply); // The model's notes to itself aren't shown.
        Assert.Equal("", reported[1].Question); // A walkthrough step has no question.

        ChatBackendRouter failingRouter = new(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null, Complex = null },
            [new ScriptedBackend(ChatBackendKind.ClaudeCodeCli, null)]);
        TypedScreenQuestionRunner failingRunner = new(cursorOverlayManager, displayMonitorCatalog, failingRouter, new CompanionConversationHistory());
        failingRunner.TurnFinished = (question, shown, isVoice, backend) => reported.Add((question, shown, isVoice, backend));
        StaTestThread.WaitFor(failingRunner.AnswerAsync("this one fails"));
        Assert.Equal(2, reported.Count);
    });
}
